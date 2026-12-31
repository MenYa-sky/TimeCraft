using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static async Task CheckRaw40(StarField[] fields,StreamWriter log,Action<bool,string> check)
    {
        TrackingArchive.Check(check);
        const int anchor=600,first=752,last=865,pin=851;
        const string id="menya-6301-7500";
        var original=new GroupMotion(.5,390d/1080,1620,1080,new());
        int reads=0;
        Task<StarField> Read(int i){reads++;return Task.FromResult(fields[i]);}
        var track=await TargetTrack.AnalyzeWide(fields[anchor],Read,fields.Length,new(360,180,900,420),anchor,
            original,true,0,false,(_,_,_)=>{},default);
        var motion=track.Automatic();
        ReviewWide(track,motion,log,check);
        check(!track.Partial&&reads==1199&&track.Fits.Count==1199,"门涯 1200 帧首次分析覆盖全段");
        var options=new JsonSerializerOptions{RespectRequiredConstructorParameters=true};
        var fixes=new Dictionary<int,(double X,double Y)>{{pin,(.75,-.45)},{330,(0,0)}};
        var applied=track.Compose(fixes);
        var curve=TrackingQuality.Evaluate(track,applied);
        var archive=TrackingArchive.Capture(track,fixes,curve,first,last,pin,fields.Length,id);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(archive,options);
        reads=0;
        var watch=Stopwatch.StartNew();
        var reopened=JsonSerializer.Deserialize<TrackingArchive>(bytes,options)!.Restore(applied,fields.Length,id);
        watch.Stop();
        check(reads==0&&reopened.Track.Fits.SequenceEqual(track.Fits)&&reopened.Track.Points.SequenceEqual(track.Points)&&
            reopened.Fixes.SequenceEqual(fixes)&&reopened.Quality.SequenceEqual(curve)&&reopened.First==first&&
            reopened.Last==last&&reopened.Showing==pin,$"存档 {bytes.Length} 字节，内存反序列化与校验 {watch.Elapsed.TotalMilliseconds:F1} ms，跟踪读帧 {reads}，1199 次拟合和 1200 帧置信度一致");
        var path=reopened.Track.Compose(reopened.Fixes);
        double error=0;
        foreach(var p in Grid38(track.Box))
            for(int i=0;i<fields.Length;i++)
            {
                var a=Sample38(applied,i,p);var b=Sample38(path,i,p);
                error=Math.Max(error,double.Hypot(a.X-b.X,a.Y-b.Y));
            }
        check(error==0&&applied.Same(path),$"1200 帧九位置共 10800 次对照，重开最大偏差 {error:G4} px");
        var gap=await TargetTrack.AnalyzeWide(fields[anchor],i=>Task.FromResult(i is >=780 and <840?fields[i] with{Stars=[]}:fields[i]),
            fields.Length,track.Box,anchor,original,true,0,false,(_,_,_)=>{},default);
        var obscured=gap.Compose(fixes);
        var flags=TrackingQuality.Evaluate(gap,obscured);
        var cloudy=TrackingArchive.Capture(gap,fixes,flags,first,last,800,fields.Length,id);
        var copy=JsonSerializer.Deserialize<TrackingArchive>(JsonSerializer.SerializeToUtf8Bytes(cloudy,options),options)!
            .Restore(obscured,fields.Length,id);
        check(copy.Quality.Count(q=>q.Warning)==60&&copy.Quality.SequenceEqual(flags)&&copy.Track.Bridged==60,
            "模拟 60 帧遮挡，重开保留全部插补预警、原因和曲线");
        reads=0;
        var repaired=await copy.Track.RefitWide(fields[anchor],i=>i>=first&&i<=last?Read(i):throw new InvalidOperationException(),
            first,last,copy.Fixes.Keys,(_,_,_)=>{},default);
        var refined=repaired.Compose(copy.Fixes);
        check(reads==last-first+1&&repaired.Bridged==0&&copy.Fixes.Keys.All(i=>refined.At(i,true)==obscured.At(i,true)),
            $"重开后只重测选段 {reads} 帧，恢复缺口并保留两个锚点");
        var changed=TrackingArchive.Capture(repaired,copy.Fixes,TrackingQuality.Evaluate(repaired,refined),first,last,pin,fields.Length,id);
        var second=JsonSerializer.Deserialize<TrackingArchive>(JsonSerializer.SerializeToUtf8Bytes(changed,options),options)!
            .Restore(refined,fields.Length,id);
        check(second.Track.Compose(second.Fixes).Same(refined)&&second.Track.Refined!=null&&second.Quality.All(q=>!q.Warning),
            "二次存档恢复局部重测轨迹，原预警已清除");
        ReviewWide(second.Track,refined,log,check);
    }

    static void CheckStorage40(TimeKeys recipe,TimeClip current,Guid member,Action<bool,string> check)
    {
        var stored=recipe.ForStorage();
        var target=recipe.Grades!.Single(g=>g.Id==member);
        string group=target.Group!;
        var applied=target.Motion!;
        check(stored.Version==18&&stored.Tracking?.Count==1&&stored.Tracking[group].BeforeEdits==null,
            "v18 组级存档不重复写入未修改的应用结果");
        bool Invalid(TimeKeys malformed)
        {
            try{TimeKeys.ValidateStored(malformed,current);}
            catch(InvalidDataException){return true;}
            return false;
        }
        check(Invalid(stored with{Tracking=null})&&Invalid(stored with{Version=17})&&
            Invalid(stored with{Tracking=new(){{"missing",stored.Tracking![group]}}}),"拒绝缺失跟踪、错误版本与孤立组");
        TimeKeys Read(TimeKeys input)=>TimeKeys.ValidateStored(JsonSerializer.Deserialize<TimeKeys>(
            JsonSerializer.SerializeToUtf8Bytes(input)),current);
        var legacy=Read(stored with{Version=17,Tracking=null});
        var old=legacy.Grades!.Single(t=>t.Id==member).Motion!;
        check(old.Same(applied)&&old.Review==null&&legacy.ForStorage().Version==17,
            "旧版 v17 广角配方保留动画，不伪造复核数据");
        int i=applied.Frames[0];
        var edited=applied.Set(i,applied.At(i,true) with{X=.48});
        var revised=recipe.WithGrades(recipe.Grades!.Select(g=>g.Group==group?g with{Motion=edited}:g).ToArray());
        var loaded=Read(revised.ForStorage()).Grades!.Single(t=>t.Id==member).Motion!;
        check(loaded.Same(edited)&&!loaded.Same(applied)&&applied.Same(loaded.Review?.BeforeEdits),
            "单独编辑组键后当前动画与跟踪原稿均保留");
        var duplicate=target.Copy() with{Id=Guid.NewGuid(),Group="独立跟踪副本",Motion=applied.Copy()};
        var pair=Read(recipe.WithGrades([..recipe.Grades!,duplicate]).ForStorage());
        check(pair.ForStorage().Tracking?.Count==2&&pair.Grades![^1].Motion!.Same(applied),"复制组按各自组名存储复核记录");
    }

    async Task CheckSave40(TrackingSession s,string output,StreamWriter log,Action<bool,string> check)
    {
        var track=s.Result!;
        var fits=new Dictionary<int,SkyFit>(track.Fits);
        for(int i=790;i<=805;i++)fits.Remove(i);
        UpdateReview(s,track with{Fits=fits,Bridged=16},s.Fixes);
        TargetScrub.Value=810;await targetSeekTask;
        FixTarget(s,.75,-.5);
        s.First=770;s.Last=850;DrawTarget();
        var motion=s.Motion!;
        ApplyTarget(s);await timeSeekTask;
        check(tracking==null&&motion.Same(LocalGrade?.Motion)&&LocalGrade!.Motion!.Review!=null,
            "应用跟踪写入复核数据 "+TargetWarning.Text);
        var snapshot=keys.Snapshot();
        var path=Path.Combine(output,"Tracking-"+NewTimeName()+".json");
        var back=await Task.Run(()=>{
            CheckStorage40(snapshot,s.Clip,s.Member.Id,check);
            snapshot.Write(path);return TimeKeys.Read(path,s.Clip);
        });
        log.WriteLine(path);
        var archive=back.Grades!.Single(t=>t.Id==s.Member.Id).Motion!.Review!.Data;
        check(archive.Quality.SequenceEqual(s.Quality)&&archive.Quality.Count(q=>q.Warning)==16&&archive.Fixes.Count==1,
            "独立配方重新加载，保存了模拟的 16 个预警和人工锚点");
        EditAddClick(TimeUpdateEdit,new());await editSeekTask;await editThumbTask;
        var root=film.Project;
        check(root.Sources.Single().Keys.ForStorage().Tracking?.Count==1,"更新剪辑素材携带复核记录");
        string project=await Task.Run(()=>root.Save(output,default));
        log.WriteLine(project);
        check(File.Exists(project),"已生成供独立进程复核的门涯工程");
    }

    async Task CheckReopen40(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var source=film.Cuts.Single().Source;
        var current=source.Clip;
        var member=source.Keys.Grades!.Single(t=>t.Motion?.Review!=null);
        var saved=member.Motion!.Review!;
        await ReturnToTime(source,22);await timeStripTask;await timeSeekTask;
        GradeTabClick(GradeLocal,new());await timeSeekTask;
        SelectMaskRow(Array.FindIndex(AllGrades,g=>g.Id==member.Id));await timeSeekTask;
        check(ResumeTracking.Visibility==Visibility.Visible&&ResumeTracking.IsEnabled,"独立进程从非参考帧进入局部蒙版，继续复核可用");
        await Snapshot("resume40-button.png");
        var watch=Stopwatch.StartNew();
        await ResumeReview();
        watch.Stop();
        var s=tracking!;
        check(s is {Showing:810,First:770,Last:850,Anchor:585,Entry:22}&&s.Quality.SequenceEqual(saved.Data.Quality)&&
            s.Warnings.SequenceEqual(new[]{(790,805)})&&s.Fixes[810]==(.75,-.5)&&s.Motion!.Same(member.Motion),
            $"复核恢复 {watch.Elapsed.TotalMilliseconds:F0} ms，区间、当前帧、原参考、锚点、预警和曲线一致");
        await Snapshot("resume40.png");
        var prior=keys;
        FixTarget(s,.5,0);CloseTarget();
        check(ReferenceEquals(keys,prior)&&frameIndex==22,"取消二次编辑不动已保存数据和工作台帧");
        await ResumeReview();s=tracking!;
        JumpWarning(QualityForward,new());await targetSeekTask;
        check(s.Showing==790&&s.First==775&&s.Last==820,"重开后直接定位连续异常");
        await RetrackRange(s,true);
        check(s.Warnings.Length==0&&s.Motion!.At(810,true)==member.Motion.At(810,true),"重开后自动修正 16 帧，保留原锚点");
        TargetUndoClick(this,new());check(s.Warnings.Length==1,"撤销恢复已保存预警");
        await RetrackRange(s);
        TargetScrub.Value=824;await targetSeekTask;
        FixTarget(s,-.4,.2);DrawTarget();
        check(s.Fixes.Count==2&&s.Warnings.Length==0,"重跟踪后新增第二个人工锚点");
        await Snapshot("resume40-fixed.png");
        ApplyTarget(s);await timeSeekTask;
        check(tracking==null&&frameIndex==824&&s.Motion!.Same(LocalGrade?.Motion),"从非参考帧恢复后提交成功");
        var snapshot=keys.Snapshot();
        var path=Path.Combine(args[2],"Revised-"+NewTimeName()+".json");
        var back=await Task.Run(()=>{snapshot.Write(path);return TimeKeys.Read(path,current);});
        log.WriteLine(path);
        EditAddClick(TimeUpdateEdit,new());await editSeekTask;await editThumbTask;
        var project=film.Project;
        var final=await Task.Run(()=>project.Save(args[2],default));
        log.WriteLine(final);
        var reopened=await Task.Run(()=>EditProject.Load(final,_=>{},default));
        var result=reopened.Sources.Single();
        foreach(var recipe in new[]{back,result.Keys})
        {
            var motion=recipe.Grades!.Single(g=>g.Id==member.Id).Motion!;
            var again=motion.Review!.Data.Restore(motion,current.Count,current.Id);
            check(again.Track.Refined!=null&&again.Quality.SequenceEqual(s.Quality)&&again.Fixes.Count==2&&
                again.Showing==824&&again.Track.Compose(again.Fixes).Same(s.Motion),"二次保存后修正、曲线及两个人工锚点完整");
        }
        var proxy=new EditProxy();
        foreach(int i in new[]{824,810,775,820,0,1169,585,790,805})
        {
            var raw=await current.Read(i,1280,default);
            var image=await Task.Run(()=>current.Apply(raw,snapshot,i));
            check((await proxy.Read(result,i,default)).Bgra.SequenceEqual(image.Bgra),$"剪辑回读逐字节对照第 {i+1} 帧");
        }
        await Task.Run(()=>{
            int layer=Array.FindIndex(snapshot.Grades!,t=>t.Id==member.Id)+5;
            foreach(int i in new[]{0,810,824,1169})
            {
                var a=ProofMask.Render(current,snapshot,i,layer,current.Width,current.Height,default);
                var b=ProofMask.Render(current,result.Keys,i,layer,current.Width,current.Height,default);
                check(a.Any(v=>v>0)&&a.SequenceEqual(b),$"原片 {current.Width} × {current.Height} 蒙版重开一致，第 {i+1} 帧");
            }
        });
        ReviewWide(s.Result!,s.Motion!,log,check);
    }
}
