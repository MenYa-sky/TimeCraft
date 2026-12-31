using System.Text.Json;
using Microsoft.UI.Xaml;
using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckRetime73(string[] args,StreamWriter log,Action<bool,string> check)
    {
        ShotMotionCheck.Run(check);
        var ct=CancellationToken.None;
        var clip73=await Task.Run(()=>TimeClip.Open(args[1],ct));
        var recipe=TimeKeys.Read(args[2],clip73);
        var source=new EditSource(clip73,recipe,args[3]);
        var layer=recipe.Grades![0];
        var track=layer.SetTone(2,0,0).SetTone(2,10,.5f).EaseField(GradeTrack.Tone+2,0,new(false,MotionEase.SlowStart));
        var changed=recipe.WithGrades([track,..recipe.Grades!.Skip(1)]);
        source=source with{Keys=changed};
        var slow=new ShotMotion(50,true,1,1.18,.5,.5,.53,.48,true);
        var fast=new ShotMotion(200,false,1.1,1,.48,.5,.5,.5,false);
        EditCut alpha=new(source,0,11,Motion:slow),beta=new(source,0,11,BlendKind.Dissolve,3,fast);
        var project=new EditProject([source],[alpha,beta],new(true,true));
        film.Reset(project);film.Seek(7);SetWorkspace(Workbench.Edit);
        await editSeekTask;await editThumbTask;
        int[] Map()=>Enumerable.Range(0,film.Total).Select(i=>film.Locate(i).Frame).ToArray();
        var map=Map();
        check(film.Total==25&&alpha.Count==22&&beta.Count==6&&film.Position.Frame==7&&map[19]==0&&map[24]==10,
            "门涯实片慢速倒放与加速叠化，使用输出时钟并定位原照片");
        var pose=await editProxy.Read(source,film.Position.Frame,ct);
        var wnd=ShotDialog(alpha,pose,out var read);
        var show=wnd.ShowAsync();await Task.Delay(410);Root.UpdateLayout();
        try{
            check(read()==slow&&wnd.IsPrimaryButtonEnabled,"选中片段的运镜起点与终点回读");
            await Snapshot("shot73.png",(FrameworkElement)wnd.Content);
        }finally{wnd.Hide();await show;}
        var sample=await EditComposition.Read(editProxy,project,0,7,7,ct);
        check(sample.Bgra.SequenceEqual(slow.Apply(pose,7,22,ct).Bgra)&&!sample.Bgra.SequenceEqual(pose.Bgra),
            "运镜按输出帧应用于调色后的代理，未污染源缓存");
        film.Change("split");
        check(film.Cuts.Length==3&&map.SequenceEqual(Map())&&film.Total==25&&film.Index==1&&
            film.Position.Frame==7&&film.Cuts[1].Motion!.PoseAt(0,15)==slow.PoseAt(7,22),"拆分保留所有源序号、总长度和原运镜进度");
        var part=film.Selected!;
        var splitShot=new ShotMotion(85,false,1.15,1.4,.25,.48,.75,.56);
        var sampleCut=(alpha with{Motion=splitShot}).Window(4,13);
        _=ShotDialog(sampleCut,pose,out var untouched);
        var mirrored=sampleCut.Retime(sampleCut.Editable.Camera with{Reverse=true});
        check(ReferenceEquals(sampleCut.Retime(untouched()),sampleCut)&&
            mirrored.Retime(mirrored.Editable.Camera with{Reverse=false})==sampleCut&&
            Enumerable.Range(0,sampleCut.Count).All(i=>sampleCut.Camera.PoseAt(i,sampleCut.Count)==
                mirrored.Camera.PoseAt(i,mirrored.Count)),"打开切段不改值及两次倒放保持原曲线和所有运镜位置");
        var window=Enumerable.Range(0,part.Count).Select(part.SourceAt).ToArray();
        film.Retime(part.Editable.Camera with{Zoom0=1.5,X0=.3});
        check(window.SequenceEqual(Enumerable.Range(0,part.Count).Select(film.Selected!.SourceAt))&&
            film.Selected!.Motion!.PoseAt(0,part.Count).Zoom==1.5,"修剪后的运镜编辑不改变抽样位置");
        film.History(true);film.Retime(part.Editable.Camera with{Reverse=false});
        check(film.Selected!.Count==part.Count&&window.Reverse().SequenceEqual(Enumerable.Range(0,part.Count).Select(film.Selected.SourceAt)),
            "倒转切分片段只反转已选序列，保留取样相位");
        film.History(true);
        film.TrimLocal(3,11);
        check(film.Selected!.Count==8&&Enumerable.Range(0,8).Select(film.Selected.SourceAt).SequenceEqual(window.Skip(3).Take(8)),
            "按输出帧修剪没有丢失边界重复帧");
        film.History(true);film.History(false);
        check(film.Selected!.Count==8,"修剪整步重做");
        film.Reset(project);film.Seek(22);film.Change("split");
        check(film.Cuts.Length==2&&!film.CanSplit,"禁止拆分转场内最后一个重叠边界");
        film.Seek(23);film.Change("split");
        check(film.Cuts.Length==3&&map.SequenceEqual(Map())&&film.Cuts[1].Overlap==3,"保留入场后独占帧时可拆分");
        var folder=args.Length>4?Directory.CreateDirectory(args[4]).FullName:App.Results;
        var file=film.Project.Save(folder,ct);
        log.WriteLine(file);
        var saved=await File.ReadAllTextAsync(file);
        using var encoded=JsonDocument.Parse(saved);
        var restored=await EditProject.Load(file,_=>{},ct);
        film.Reset(restored);film.Seek(20);RefreshEdit();await editSeekTask;await editThumbTask;
        int version=encoded.RootElement.GetProperty("Version").GetInt32();
        check(version==3&&Map().SequenceEqual(map)&&restored.Cuts[2].Motion!.WindowStart==4&&film.Selected!.Source.Keys.HasIndependent,
            "剪辑 v3 重开保留局部窗口、v23 独立关键帧与倒放位置");
        var ix=film.Position;
        var start=await editProxy.Read(restored.Sources[0],beta.SourceAt(ix.Local),ct);
        var previous=await editProxy.Read(restored.Sources[0],alpha.SourceAt(20),ct);
        var outgoing=slow.Apply(previous,20,22,ct);
        var incoming=fast.Apply(start,ix.Local,6,ct);
        var composed=EditPixels.Preview(incoming,outgoing,BlendKind.Dissolve,.5,null,true);
        check(editFrame!.Bgra.SequenceEqual(composed.Bgra),"入场与出场分别取景后再合成转场");
        await Snapshot("retime73.png");
        bool Reject(EditCut bad)
        {
            try{EditTimeline.BuildOffsets([bad]);return false;}catch(InvalidDataException){return true;}
        }
        check(Reject(alpha with{Motion=slow with{WindowStart=10,WindowEnd=15,WindowTotal=30}})&&
            Reject(alpha with{Motion=slow with{ViewEnd=10}}),"拒绝时间窗口长度与源不符、孤立取景范围");
        var one=new EditTimeline();
        one.Reset(new([source],[new(source,0,11)],new(true,true)));
        one.Seek(3);one.Retime(new(200,true));
        check(one.Total==6&&one.Position.Frame is 2 or 4&&one.Selected!.First==10&&one.Selected.Last==0,"改速后播放头定位最接近的可见源帧");
        if(args.Length<5)return;
        int frames=film.Total;
        var outputs=new List<(int Source,Frame Image)>();
        foreach(var item in restored.Cuts)
        for(int j=0;j<item.Count;j++)
        {
            int id=item.SourceAt(j);
            var photo=await editProxy.Read(item.Source,id,ct);
            var sampleAt=item.Camera.Apply(photo,j,item.Count,ct);
            outputs.Add((id,sampleAt));
        }
        int checkedFrames=0,encodedCount=0;
        double worst=0,sum=0;
        var watch=Stopwatch.StartNew();
        void Inspect(int frame,MasterImage image)
        {
            var (expected,sampleAt)=outputs[checkedFrames++];
            if(expected!=frame||image.Width!=8280||image.Height!=5512)throw new IOException("实际抽帧序号或原片尺寸不符");
            var small=Rebin(image,sampleAt);double value=0;
            for(int k=0;k<sampleAt.Bgra.Length;k++)if(k%4!=3)value+=Math.Abs(sampleAt.Bgra[k]-small.Bgra[k]);
            value/=3d*sampleAt.Width*sampleAt.Height;
            log.WriteLine($"运镜回算 {checkedFrames}/{outputs.Count}  原片 {clip73.Centers[frame]}   RGB MAE {value:F4}   {watch.Elapsed.TotalSeconds:F1} s");
            worst=Math.Max(value,worst);sum+=value;
        }
        var movie=await Task.Run(()=>VideoExport.ExportTimeline(restored,folder,_=>{},ct,n=>encodedCount=n,Inspect));
        log.WriteLine(movie);
        check(encodedCount==frames&&checkedFrames==outputs.Count&&worst<7,
            $"代理运镜与全尺寸回算一致性，共 {checkedFrames} 帧，转场后 {frames} 帧，RGB 平均差 {sum/checkedFrames:F4}，最高 {worst:F4}/255");
        await InspectVideo(movie,frames,restored.Options,log,check);
    }
}
