namespace TimeCraft;

// The V1 worker waits synchronously when delivering its RGB16 image. Decode a
// bounded group off that call stack. At most one extra RAW worker at a time,
// and 4 fitted YUV planes per occupied lane, even on a full-length project.
internal sealed class LayerRenderer(EditProject project,int total,Action<string> report,CancellationToken ct,bool cpuStack=false)
{
    const int Block=4;
    sealed class Lane
    {
        internal readonly byte[][] Images=new byte[Block][];
        internal Guid Owner;
        internal int First,Past;
    }
    readonly Lane[] lanes=[new(),new(),new()];
    internal void Composite(byte[] frame,int time)
    {
        foreach(var layer in project.At(time))
        {
            ct.ThrowIfCancellationRequested();
            var location=layer.Location(time);
            if(location.Opacity==0)continue;
            var lane=lanes[layer.Track-2];
            if(lane.Owner!=layer.Id||time<lane.First||time>=lane.Past)
            {
                int count=Math.Min(Block,Math.Min(layer.End,total)-time);
                var slice=layer.Shot.Window(time-layer.Start,time-layer.Start+count);
                var source=slice.Source;
                var render=new MasterRender(source.Clip,source.Keys,slice.Start,slice.End){CpuStack=cpuStack};
                int filled=0;
                Task.Run(()=>render.RenderShot(slice,source.Originals,(local,index,image)=>{
                    ct.ThrowIfCancellationRequested();
                    if(local!=filled||local>=count||index!=slice.SourceAt(local))throw new IOException("叠加轨回算顺序异常");
                    var buffer=lane.Images[local]??=GC.AllocateUninitializedArray<byte>(project.Options.FrameBytes);
                    VideoExport.ConvertFrame(image,project.Options,buffer);
                    filled++;
                },s=>report($"V{layer.Track}  ·  第 {time+1}–{time+count} 帧  ·  {s}"),ct),ct).GetAwaiter().GetResult();
                if(filled!=count)throw new IOException("叠加轨回算输出不完整");
                lane.Owner=layer.Id;lane.First=time;lane.Past=time+count;
            }
            VideoMixer.Output(frame,lane.Images[time-lane.First],location,project.Options,ct);
        }
    }
}
