using System.Diagnostics;
using Windows.Graphics.Imaging;

namespace TimeCraft;

// WinUI adaptation of ArchiveCraft's PreviewEngine. Cache display pixels only.
// Keep the native-size lane serial and separate from grid, viewer and read-ahead.
internal sealed class LibraryPreview
{
    readonly record struct Key(StackInput Stamp,int Edge);
    readonly Dictionary<Key,LinkedListNode<(Key Key,Frame Frame)>> memory=[];
    readonly LinkedList<(Key Key,Frame Frame)> lru=new();
    readonly SemaphoreSlim tiles=new(Math.Clamp(Environment.ProcessorCount/3,2,6)),
        focus=new(2),future=new(2),heavy=new(1),original=new(1),video=new(2);
    const long MiB=1024*1024;
    long used;
    internal long ResidentBytes { get {lock(memory)return used;} }

    Frame? Recall(Key key)
    {
        lock(memory)
        {
            if(!memory.TryGetValue(key,out var node))return null;
            lru.Remove(node);lru.AddFirst(node);
            return node.Value.Frame;
        }
    }
    void Keep(Key key,Frame frame)
    {
        if(key.Edge==0||frame.Bgra.Length>144*MiB)return;
        lock(memory)
        {
            if(memory.ContainsKey(key))return;
            used+=frame.Bgra.Length;
            memory.Add(key,lru.AddFirst((key,frame)));
            while(used>192*MiB||memory.Count>900)
            {
                var last=lru.Last!.Value;
                used-=last.Frame.Bgra.Length;
                memory.Remove(last.Key);lru.RemoveLast();
            }
        }
    }
    public void Clear()
    {
        lock(memory){memory.Clear();lru.Clear();used=0;}
    }

    public Task<Frame> Load(Asset item,int edge,CancellationToken ct,bool ahead=false)
    {
        var lane=item.Type==AssetType.Video?video:edge==0?original:ahead?future:
            edge>600?focus:item.Size>96*MiB?heavy:tiles;
        return Task.Run(async()=>{
            await lane.WaitAsync(ct);
            try
            {
                var stamp=StackInput.Read(item.FileName);
                if(item.Size!=stamp.Size||item.Modified!=stamp.Modified)throw new IOException("文件已改变，请核对原件");
                var key=new Key(stamp,edge);
                if(Recall(key) is {} cached)return cached;
                var frame=item.Type==AssetType.Video?await Poster(item.FileName,Math.Min(1280,edge),ct):
                    Reader.Preview(item.FileName,edge,ct,browse:true);
                ct.ThrowIfCancellationRequested();
                if(stamp!=StackInput.Read(item.FileName))throw new IOException("读取时文件已变化");
                Keep(key,frame);
                return frame;
            }
            finally{lane.Release();}
        },ct);
    }

    static async Task<Frame> Poster(string path,int edge,CancellationToken ct)
    {
        var psi=new ProcessStartInfo(VideoExport.Encoder){UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string arg in new[]{"-nostdin","-loglevel","error","-protocol_whitelist","file,pipe","-i",path,
            "-frames:v","1","-vf",$"scale='min({edge},iw)':'min({edge},ih)':force_original_aspect_ratio=decrease",
            "-f","image2pipe","-vcodec","png","pipe:1"})psi.ArgumentList.Add(arg);
        using var process=Process.Start(psi)??throw new IOException("无法读取视频");
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var stop=limit.Token.Register(()=>{try{process.Kill(true);}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}});
        using var stream=new MemoryStream();
        var errors=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        await process.StandardOutput.BaseStream.CopyToAsync(stream);
        await process.WaitForExitAsync();await errors;
        ct.ThrowIfCancellationRequested();
        if(process.ExitCode!=0||stream.Length<32)throw new IOException("视频封面不可用");
        stream.Position=0;
        var frame=await Landscape.DecodeStream(stream,BitmapDecoder.PngDecoderId,edge,ct);
        return frame with{Kind="视频首帧"};
    }
}
