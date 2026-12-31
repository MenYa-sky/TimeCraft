using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckLayers74(string[] args,StreamWriter log,Action<bool,string> check)
    {
        VideoMixerCheck.Run(check);
        var ct=CancellationToken.None;
        var original=await EditProject.Load(args[1],_=>{},ct);
        var source=original.Sources[0];
        film.Reset(original);film.Seek(3);SetWorkspace(Workbench.Edit);
        await editSeekTask;await editThumbTask;
        check(film.Total==25&&film.Project.ExtraLanes==0,"原有 v3 倒放工程不添加叠加轨");
        check(film.CanSplit&&film.Position.Local==3,"在首段第 4 帧等待预览完成后分割");
        film.SetFade(9,6);
        var first=film.Cuts[0];
        film.Change("split");
        log.WriteLine($"分割点 {film.Cursor}，新片长 {film.Cuts[0].Count} + {film.Cuts[1].Count}，淡入 {film.Cuts[1].Fade}");
        var pieces=film.Cuts.Take(2).SelectMany(c=>Enumerable.Range(0,c.Count).Select(c.OpacityAt));
        check(pieces.SequenceEqual(Enumerable.Range(0,first.Count).Select(first.OpacityAt))&&film.Cuts[1].OpacityAt(0)>0,
            "渐变中间分割保留原取样位置和全段淡入淡出曲线");
        film.History(true);
        var left=film.AddLayer(source,4,selected:first.Window(3,11));
        var right=film.AddLayer(source,4,selected:first.Window(10,15));
        var top=film.AddLayer(source,3,selected:first.Window(2,8));
        check(film.Project.At(4).Select(o=>o.Track).SequenceEqual([2,3,4])&&!film.Project.At(12).Any()&&
            film.Project.At(9).Single()==left,"按层级逐帧取样，出点互不多取一帧");
        bool Bad(Action action){try{action();return false;}catch(Exception ex)when(ex is InvalidDataException or InvalidOperationException){return true;}}
        var before=film.Project;
        check(Bad(()=>film.AddLayer(source,5))&&Bad(()=>film.EditLayer(right,right with{Track=2}))&&
            Bad(()=>film.EditLayer(left,left with{Place=new(.3,.6,double.NaN,.5)}))&&Bad(()=>film.SetFade(12,10))&&
            ReferenceEquals(before,film.Project),"同轨冲突、非法缩放与过长渐变不会污染工程和历史");
        film.EditLayer(top,top with{Hidden=true});
        check(film.Project.At(4).Count()==2&&film.Project.ExtraLanes==3&&Bad(()=>film.EditLayer(top,null)),"隐藏叠加轨并阻止过期面板覆盖");
        film.History(true);film.History(false);check(film.Project.Overlays[^1].Hidden,"叠加轨整步撤销和重做");
        film.EditLayer(right,right with{Place=new(.007,.27,.34,.83)});
        var grab=new LaneGrip(film.Project,LaneKind.Inset,0,left.Start,left.End,GripSide.Start,[],new(10,3),10);
        ApplyLane(DragBlock(grab,30,0,film.Total,false));
        var trimmed=film.Project.Overlays[0];
        check(trimmed.Start==6&&trimmed.End==12&&trimmed.Shot.First==left.Shot.SourceAt(2)&&
            trimmed.Shot.OpacityAt(0)==left.Shot.OpacityAt(2),"画中画边缘修剪保留原帧和运镜相位");
        var move=grab with{Owner=film.Project,Start=6,Side=GripSide.Move,Anchors=[3,7,8]};
        ApplyLane(DragBlock(move,24,0,film.Total,true));
        check(film.Project.Overlays[0].Start==7&&film.Project.Overlays[0].End==13,"叠加片段整体拖动吸附与时长");
        film.Seek(20);film.SetTransition(BlendKind.PushLeft,3);
        film.SetCaptions([new(4,11,"门涯  ·  星迹",98,0)]);
        var upgraded=film.Project;
        var inactive=upgraded.Overlays[1] with{Place=new(.5,.5,1,0)};
        check(!inactive.Contributes(film.Total)&&inactive.Location(6).Opacity==0&&
            !upgraded.Overlays[^1].Contributes(film.Total)&&!left.Contributes(4),"隐藏、零不透明度和片尾以外的图层不请求重链");
        var data=upgraded.Pack(ct);
        var restored=await EditProject.Unpack(data,x=>x,_=>{},ct);
        using var doc=JsonDocument.Parse(data);
        check(doc.RootElement.GetProperty("Version").GetInt32()==4&&restored.Pack(ct).SequenceEqual(data)&&
            restored.MediaFiles().Count()==original.MediaFiles().Count(),"v4 统一工程与剪辑工程共用编解码，引用不重复收集");
        var damaged=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("\"Version\":4,","\"Version\":3,"));
        bool rejected=false;
        try{await EditProject.Unpack(damaged,x=>x,_=>{},ct);}catch(InvalidDataException){rejected=true;}
        check(rejected,"低版本工程拒绝未声明的新轨道");
        film.Reset(restored);film.Seek(7);layerId=right.Id;RefreshEdit();
        await editSeekTask;await editThumbTask;
        var layer=ActiveLayer!;
        var dialog=LayerDialog(layer,out var read);
        var show=dialog.ShowAsync();await Task.Delay(380);Root.UpdateLayout();
        try
        {
            check(read()==layer&&videoTop==120&&LayerList.Items.Count==3,"画中画编辑器无修改回读和四条视频轨布局");
            await Snapshot("layer74.png",(FrameworkElement)dialog.Content);
        }
        finally{dialog.Hide();await show;}
        byte[] midpoint=[128,128,128,255,23,23,23,255];
        FilmTransfer.ToScreen(midpoint);
        check(midpoint[0]==140&&midpoint[4] is >=38 and <=40&&midpoint[3]==255,"以 BT.709 码值混合后按 sRGB 显示，核对半灰与暗部");
        var a=await EditComposition.Read(editProxy,restored,film.Index,film.Position.Local,film.Cursor,ct);
        var b=await EditComposition.Read(editProxy,restored with{Overlays=[]},film.Index,film.Position.Local,film.Cursor,ct);
        check(a.Bgra.SequenceEqual(editFrame!.Bgra)&&!a.Bgra.SequenceEqual(b.Bgra),"多层代理叠加结果与画布逐像素比对");
        var noText=await EditComposition.Read(editProxy,restored with{Captions=[]},film.Index,film.Position.Local,film.Cursor,ct);
        FilmTransfer.ToVideo(noText.Bgra);EditPixels.PreviewTitle(noText,restored.Captions[0]);FilmTransfer.ToScreen(noText.Bgra);
        check(a.Bgra.Zip(noText.Bgra).All(p=>Math.Abs(p.First-p.Second)<=2),"字幕排在所有视频层之后");
        await Snapshot("layers74.png");
        film.Replace(restored.Sources[0],restored.Sources[0] with{Originals=null});
        check(film.Project.Overlays.All(t=>t.Shot.Source.Originals==null)&&film.Project.Uses(film.Sources[0])==6,
            "替换链接同步所有叠加轨及素材引用计数");
        if(args.Length>=4)await ExportLayers74(args[2],args[3],source,first,log,check,ct);
    }

    static async Task<EditSource> MorningSource(string root,int first,int count,CancellationToken ct)
    {
        var paths=Enumerable.Range(first,count).Select(i=>Path.Combine(root,$"DSC_{i:D4}.NEF")).ToArray();
        var (clip,light)=await Task.Run(()=>Landscape.Import(paths,new Progress<int>(),ct),ct);
        var settings=TimeKeys.Create(clip.Id).WithLight(light) with{Version=3,Mask=clip.Source!.AutoMask,ContentId=clip.Source.ContentId};
        settings.Tracks[1][0]=new(.15f,.47f,.77f);
        settings.Tracks[2][0]=new(.35f,.39f,1.09f);
        return new(clip,settings,null);
    }
    async Task ExportLayers74(string morning,string folder,EditSource night,EditCut shot,StreamWriter log,Action<bool,string> check,CancellationToken ct)
    {
        var source=await MorningSource(morning,9742,5,ct);
        var day=new EditCut(source,0,5);
        var push=new EditCut(source,0,5,BlendKind.PushLeft,2,new(100,true,1.5,2,.45,.40,.6,.55));
        var wipe=new EditCut(source,0,5,BlendKind.WipeSoft,2);
        var project=new EditProject([source,night],[day.SetFade(2,0),push,wipe.SetFade(0,2)],new(true,true));
        film.Reset(project);
        var inset=film.AddLayer(night,3,selected:(shot with{Fade=null}).Window(0,2));
        film.EditLayer(inset,inset with{Place=new(.75,.73,.46,1)});
        var twin=film.AddLayer(source,2,selected:new EditCut(source,0,5,Motion:new(80,true,2,2,.24,.55,.39,.41)));
        film.EditLayer(twin,twin with{Place=new(.19,.26,.31,.9),Shot=twin.Shot.SetFade(1,1)});
        film.SetCaptions([new(2,8,"星空与晨光",84,0)]);
        Directory.CreateDirectory(folder);
        check(film.Total==11&&film.Project.At(3).Count()==2,"双转场压缩后 11 帧主轨，同时回算三层画面");
        film.Replace(night,night with{Originals=null});
        bool missing=false;
        try{await VideoExport.ExportTimeline(film.Project,folder,_=>{},ct);}
        catch(IOException){missing=true;}
        check(missing,"只有叠加轨使用的堆栈代理缺失原片时，编码前中止");
        film.History(true);
        var path=film.Project.Save(folder,ct);log.WriteLine(path);
        var restored=await EditProject.Load(path,_=>{},ct);
        film.Reset(restored);film.Seek(4);RefreshEdit();await editSeekTask;await editThumbTask;
        await Snapshot("mix74.png");
        var encoded=0;
        var movie=await Task.Run(()=>VideoExport.ExportTimeline(restored,folder,s=>{if(s.Contains("4K 转换")||s.StartsWith("V"))log.WriteLine(s);},ct,n=>encoded=n),ct);
        check(encoded==11,"原片三层直接编码，不写中间 TIFF 或中间视频");
        await InspectVideo(movie,film.Total,restored.Options,log,check);
        await CompareFilm(movie,restored,log,check,ct);
    }

    async Task CompareFilm(string movie,EditProject project,StreamWriter log,Action<bool,string> check,CancellationToken ct,
        Action<int,Frame,byte[],double>? examine=null)
    {
        var position=new EditTimeline();
        position.Reset(project);
        var psi=new ProcessStartInfo(VideoExport.Encoder){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        psi.Environment.Remove("FFREPORT");
        foreach(var arg in new[]{"-hide_banner","-nostdin","-v","error","-xerror","-threads","4","-i",movie,
            "-an","-vf","scale=1280:720:flags=area:in_color_matrix=bt709:out_range=pc,format=bgra","-f","rawvideo","pipe:1"})psi.ArgumentList.Add(arg);
        using var group=new RenderGroup();
        using var decoder=Process.Start(psi)!;
        try{group.Attach(decoder);}catch{decoder.Kill(true);throw;}
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(8+position.Total/30));
        using var stop=timeout.Token.Register(group.Dispose);
        var errors=decoder.StandardError.ReadToEndAsync();
        var frame=new byte[1280*720*4];
        double total=0,worst=0;
        for(int n=0;n<position.Total;n++)
        {
            await decoder.StandardOutput.BaseStream.ReadExactlyAsync(frame,timeout.Token);
            var location=position.Locate(n);
            var reference=await EditComposition.Read(editProxy,project,location.Index,location.Local,n,timeout.Token,position.Total);
            if(reference.Width!=1280||reference.Height!=720)
                reference=EditPixels.Preview(reference,null,BlendKind.Cut,1,null,project.Options.Fill);
            FilmTransfer.ToScreen(frame,ct);
            long sum=0;
            for(int k=0;k<frame.Length;k++)if(k%4!=3)sum+=Math.Abs(reference.Bgra[k]-frame[k]);
            double average=sum/(1280d*720*3);
            total+=average;worst=Math.Max(average,worst);
            examine?.Invoke(n,reference,frame,average);
            log.WriteLine($"成片第 {n+1} 帧与代理 RGB 平均差 {average:F4} / 255");
        }
        if(await decoder.StandardOutput.BaseStream.ReadAsync(frame,timeout.Token)!=0)throw new IOException("成片多出未记录的画面");
        await decoder.WaitForExitAsync(timeout.Token);
        var detail=await errors;
        if(decoder.ExitCode!=0)throw new IOException("解码失败 "+detail);
        check(worst<10,$"解码画面对照代理 {position.Total} 帧，平均 {total/position.Total:F4}，最高 {worst:F4} / 255");
    }
}
