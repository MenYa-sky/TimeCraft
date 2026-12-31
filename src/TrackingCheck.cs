using System.Diagnostics;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckTrackEdits(Action<bool,string> check)
    {
        var p=new GroupPose(.4,.5,1.25,25);
        var original=new GroupMotion(.5,.5,960,540,new(){{0,p},{25,p},{60,p},{72,p}}).WithEase(0,MotionEase.Smooth);
        check(TargetTrack.Limits(original,25,80,0,false)==(1,59)&&
            TargetTrack.Limits(original,25,80,-1,false)==(1,25)&&TargetTrack.Limits(original,25,80,1,true)==(25,79),
            "双向和单向范围保护既有组键");
        var result=new TargetTrack(25,new(20,50,100,100),960,540,original,true,
            [new(1,-12,-3,1),new(25,0,0,1),new(59,17,4,1)],0,0,1,59);
        var baseline=result.Compose(new Dictionary<int,(double,double)>());
        var fixedPath=result.Compose(new Dictionary<int,(double,double)>{{42,(4,-2)},{48,(3,1)}});
        check(original.Frames.All(f=>fixedPath.At(f,true)==p)&&fixedPath.EaseAt(0)==MotionEase.Smooth&&
            fixedPath.EaseAt(25)==MotionEase.Linear&&fixedPath.At(34,true)==fixedPath.At(34,false),
            "保留外部曲线及锚点位置、缩放和旋转，组键按实测时间线性插值");
        double Offset(int f)=>(fixedPath.At(f,true).X-baseline.At(f,true).X)*960;
        check(Math.Abs(Offset(42)-4)<1e-9&&Math.Abs(Offset(48)-3)<1e-9&&Math.Abs(Offset(36)-2)<1e-9&&
            Math.Abs(Offset(29))<1e-9&&Math.Abs(Offset(59))<1e-9,"多次修正精确命中并限制在邻近区间");
        bool invalid=false;
        try{result.Compose(new Dictionary<int,(double,double)>{{42,(5000,0)}});}
        catch(InvalidDataException){invalid=true;}
        check(invalid&&original.Frames.Count==4,"越界修正不改动原动画");
    }

    static async Task CheckRidge36(string folder,TargetBox box,StreamWriter log,Action<bool,string> check)
    {
        var clip=TimeClip.Open(folder,default);
        var frame=await clip.Read(0,1280,default);
        var original=new GroupMotion(.5,.5,frame.Width,frame.Height,new());
        var watch=Stopwatch.StartNew();
        int read=0;
        var track=await TargetTrack.Analyze(clip,frame,box,0,original,true,1,false,
            (done,total,i)=>{read=done;if(done%200==0)log.WriteLine($"山脊检查 {done}/{total}");},default);
        var motion=track.Compose(new Dictionary<int,(double,double)>());
        double max=track.Samples.Max(p=>double.Hypot(p.Dx,p.Dy));
        log.WriteLine($"门涯 {read+1}/{clip.Count}，截至 {track.Last+1}，{motion.Frames.Count} 键，最大偏移 {max:F3} px，插补 {track.Bridged}，异常 {track.Rejected}，{watch.Elapsed.TotalSeconds:F2} 秒");
        check(track.Last==clip.Count-1&&max<1,"门涯固定山脊从首帧到末帧未出现一像素以上偏移");
    }

    async Task CheckTracking36(string[] args,StreamWriter log,Action<bool,string> check)
    {
        await Task.Run(()=>{TargetMatcherCheck.Check(check);StablePathCheck.Check(check);CheckTrackEdits(check);});
        if(args.Length>3)
        {
            var boxArgs=args.Length==8?args[4..].Select(int.Parse).ToArray():[1060,588,160,132];
            await Task.Run(()=>CheckRidge36(args[3],new(boxArgs[0],boxArgs[1],boxArgs[2],boxArgs[3]),log,check));
        }
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        await ReturnToTime(cut.Source,3);await timeStripTask;await timeSeekTask;
        GradeTabClick(GradeLocal,new());await timeSeekTask;
        int precise=Array.FindIndex(AllGrades,t=>t.Group=="天地交界"&&t.Kind==4);
        SelectMaskRow(precise);await timeSeekTask;
        var before=keys;
        int step=earlierMasks.Count;
        var box=new TargetBox(727,277,124,176);
        BeginTargetClick(this,new());
        var cancel=tracking!;
        cancel.Box=box;
        var running=AnalyzeTarget(cancel);
        CloseTarget();await running;
        check(!timeBusy&&tracking==null&&ReferenceEquals(keys,before)&&earlierMasks.Count==step,"分析取消不写入组键和历史");
        GradeAdd(GradeRadial,new());await timeSeekTask;
        BeginTargetClick(this,new());
        var points=tracking!;
        TargetModeChoice.SelectedIndex=1;
        points.Box=box;SyncTargetOptions();
        await AnalyzeTarget(points);
        check(points.Result is {First:0,Last:6,Mode:TargetMode.Points}&&points.Result.Points.Length>=4,
            "上海多点双向跟踪 "+TargetWarning.Text);
        TargetScrub.Value=6;await targetSeekTask;
        await Snapshot("points37.png");
        points.First=1;points.Last=5;
        await RetrackRange(points);
        check(points.History.Count==1&&points.Quality.Length==7,"多点局部重跟踪 "+TargetWarning.Text);
        CloseTarget();
        check(ReferenceEquals(keys,points.Recipe),"退出多点复核不写入组键");
        BeginTargetClick(this,new());
        var single=tracking!;
        single.Box=box;
        await AnalyzeTarget(single);
        check(single.Result is {First:0,Last:6},"单个蒙版双向分析 "+TargetWarning.Text);
        single.First=1;single.Last=5;
        await RetrackRange(single);
        check(single.History.Count==1&&single.Quality.Length==7,"单点局部重跟踪 "+TargetWarning.Text);
        ApplyTarget(single);await timeSeekTask;
        check(MotionLane&&LocalGrade?.Motion!=null&&LocalGrade.Group==single.Group&&
            AllGrades.Count(g=>g.Group==single.Group)==1,"独立蒙版应用时建立单成员组");
        JumpToMask(step);await timeSeekTask;
        SelectMaskRow(precise);await timeSeekTask;
        var reference=LocalGrade!;
        BeginTargetClick(this,new());
        var s=tracking!;
        s.Box=box;
        TargetReplace.IsChecked=true;SyncTargetOptions();
        await AnalyzeTarget(s);
        check(s.Result is {First:0,Last:6,Replaced:2}&&s.Showing==3&&s.Motion!=null&&
            ReferenceEquals(reference.Motion,LocalGrade!.Motion),"双向跟踪结果在应用前独立复核 "+TargetWarning.Text);
        TargetScrub.Value=6;TargetScrub.Value=1;await targetSeekTask;
        check(s.Showing==1&&TargetRun.IsEnabled,"快速跳转不串帧");
        var auto=s.Motion!;
        FixTarget(s,1.25,-.75);DrawTarget();
        check(Math.Abs((s.Motion!.At(1,true).X-auto.At(1,true).X)*s.Reference.Width-1.25)<1e-9&&
            s.Motion.At(3,true)==auto.At(3,true),"人工修正只改变指定侧");
        TargetUndoClick(this,new());
        check(auto.Same(s.Motion),"草稿撤销恢复自动结果");
        FixTarget(s,1.25,-.75);DrawTarget();
        await Snapshot("tracking36.png");
        var final=s.Motion!;
        ApplyTarget(s);await timeSeekTask;
        check(!timeBusy&&MotionLane&&earlierMasks.Count==step+1&&frameIndex==1&&
            final.Same(LocalGrade!.Motion)&&LocalGrade.Motion!.Review!=null&&
            AllGrades.Where(t=>t.Group==s.Group).All(t=>ReferenceEquals(t.Motion,LocalGrade.Motion))&&SameRaster(reference,AllGrades[precise]),
            "一次应用跨层跟踪，原蒙版栅格不变");
        JumpToMask(step);await timeSeekTask;
        check(reference.Motion!.Same(AllGrades[precise].Motion),"撤销恢复先前手工组键与缓动");
        JumpToMask(step+1);await timeSeekTask;
        check(final.Same(AllGrades[precise].Motion),"重做恢复人工修正");
        await VerifyMotionPlayback(args,log,check,cut.Source,0,6,precise,final,reference,proofFrame:1);
    }
}
