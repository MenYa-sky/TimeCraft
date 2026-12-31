namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckReview(TrackingSession s,Action<bool,string> check,StreamWriter log)
    {
        var track=s.Result!;
        var motion=s.Motion!;
        check(s.Quality.Length==1170&&QualityGraph.Children.Count>0,
            $"工作台 1170 帧曲线，预警 {s.Quality.Count(q=>q.Warning)} 帧，最低 {s.Quality.Min(q=>q.Confidence):P2}");
        // Simulate lost observations, keeping the original draft for undo.
        var fits=new Dictionary<int,SkyFit>(track.Fits);
        for(int i=790;i<=805;i++)fits.Remove(i);
        UpdateReview(s,track with{Fits=fits,Bridged=16},s.Fixes);
        DrawTarget();
        TargetScrub.Value=789;await targetSeekTask;
        JumpWarning(QualityForward,new());await targetSeekTask;
        check(s.Showing==790&&s.First==775&&s.Last==820,"点击下一处异常跳至连续缺口首帧，同时留出两端余量");
        await Snapshot("review39-gap.png");
        TargetScrub.Value=770;await targetSeekTask;SetReviewRange(RangeStart,new());
        TargetScrub.Value=850;await targetSeekTask;SetReviewRange(RangeEnd,new());
        TargetScrub.Value=810;await targetSeekTask;
        TogglePin(this,new());check(s.Fixes.ContainsKey(810),"锁定当前位置");
        TogglePin(this,new());check(!s.Fixes.ContainsKey(810),"解除锁定");
        FixTarget(s,.75,-.5);DrawTarget();
        var locked=s.Motion!.At(810,true);
        TargetScrub.Value=813;await targetSeekTask;
        var visible=s.Motion.At(813,true);
        FixTarget(s,-.25,.5);
        var adjusted=s.Motion.At(813,true);
        check(Math.Abs((adjusted.X-visible.X)*track.Width+.25)<1e-8&&
            Math.Abs((adjusted.Y-visible.Y)*track.Height-.5)<1e-8&&s.Motion.At(810,true)==locked,
            "相邻锚点从当前画面拖动，已设锚点不动");
        TargetUndoClick(this,new());
        TargetScrub.Value=810;await targetSeekTask;
        int steps=s.History.Count;
        var task=RetrackRange(s);TargetCancelClick(this,new());await task;
        check(ReferenceEquals(s,tracking)&&s.History.Count==steps&&s.Motion!.At(810,true)==locked&&
            s.Result!.Bridged==16,"取消区间任务保留复核、锚点与历史");
        await RetrackRange(s);
        check(s.History.Count==steps+1&&s.Motion!.At(810,true)==locked&&s.Result!.Bridged==0&&
            !s.Quality.Skip(790).Take(16).Any(q=>q.Warning),"重测 81 帧，缺口恢复且人工修正保留 "+TargetWarning.Text);
        TargetUndoClick(this,new());
        check(s.Result!.Bridged==16&&s.Motion!.At(810,true)==locked,"撤销重跟踪同步恢复诊断");
        await RetrackRange(s,true);
        check(s.Result!.Bridged==0&&motion.At(585,true)==s.Motion!.At(585,true)&&
            s.Motion.At(810,true)==locked,"自动纠正异常后保留参考帧及人工锚点");
        ReviewWide(s.Result!,s.Motion!,log,check);
        await Snapshot("review39.png");
        await Task.Run(async ()=>{
            var local=await TargetTrack.Analyze(s.Clip,s.Reference,new(576,224,128,128),s.Anchor,
                s.Original,true,0,false,(_,_,_)=>{},default,TargetMode.Stars,(561,609));
            var rebuilt=await local.Retrack(s.Clip,s.Reference,565,582,[],(_,_,_)=>{},default);
            check(!local.Partial&&rebuilt.Refined!=null&&rebuilt.Automatic().At(s.Anchor,true)==local.Automatic().At(s.Anchor,true),
                "局部星点群重跟踪非参考区间，保留原参考帧");
        });
    }

    static async Task CheckQualityRaw(StarField[] fields,StreamWriter log,Action<bool,string> check)
    {
        TrackingQuality.Check(check);
        WideRefit.Check(check);
        const int w=1620,h=1080,anchor=600;
        var original=new GroupMotion(.5,390d/h,w,h,new());
        var box=new TargetBox(360,180,900,420);
        var reference=fields[anchor];
        Task<StarField> Read(int i)=>Task.FromResult(fields[i]);
        Task<TargetTrack> Run(Func<int,Task<StarField>> read)=>TargetTrack.AnalyzeWide(reference,read,
            fields.Length,box,anchor,original,true,0,false,(_,_,_)=>{},default);
        var track=await Run(Read);
        var baseline=track.Automatic();
        ReviewWide(track,baseline,log,check);
        var quality=TrackingQuality.Evaluate(track,baseline);
        check(!track.Partial&&quality.Length==1200&&track.Fits.Count==1199,
            $"1200 帧，预警 {quality.Count(q=>q.Warning)}，置信度最低 {quality.Min(q=>q.Confidence):P2}，中位 {quality.OrderBy(q=>q.Confidence).ElementAt(600).Confidence:P2}");
        static double Error(GroupMotion a,GroupMotion b,TargetBox box,IEnumerable<int> frames)
        {
            double worst=0;
            foreach(var p in Grid38(box))
                foreach(int i in frames)
                {
                    var x=Sample38(a,i,p);var y=Sample38(b,i,p);
                    worst=Math.Max(worst,double.Hypot(x.X-y.X,x.Y-y.Y));
                }
            return worst;
        }
        const int start=750,end=875,pin=761;
        var range=Enumerable.Range(start,end-start+1).ToArray();
        var outside=Enumerable.Range(0,1200).Except(range).ToArray();
        var fixes=new Dictionary<int,(double X,double Y)>{{pin,(.7,-.3)},{219,(-.5,.2)}};
        // Inject a wrong trajectory, without changing the measured stars.
        var keys=baseline.Keys;
        foreach(int i in range)
        {
            var p=baseline.At(i,true);
            var shift=SkyMap.Identity with{C=10d/w*Math.Pow(Math.Sin(Math.PI*(i-start)/(end-start)),4)};
            keys[i]=new SkyWarp(p.Warp!.Map.Then(shift),track.Lens,(double)w/h,SkyMap.Identity,SkyMap.Identity).Pose(original);
        }
        var drift=baseline with{Keys=keys};
        var wrong=track with{Refined=drift,WideKeys=drift};
        var warnings=TrackingQuality.Evaluate(wrong,drift);
        check(warnings[812].Warning,$"模拟缓慢漂移被标记，预警 {warnings.Count(q=>q.Warning)} 帧");
        var reads=new List<int>();
        var corrected=await wrong.RefitWide(reference,i=>{reads.Add(i);return Read(i);},start,end,fixes.Keys,(_,_,_)=>{},default);
        var fixedMotion=corrected.Compose(fixes);
        var prior=wrong.Compose(fixes);
        double oldError=Error(drift,baseline,box,range);
        double newError=Error(corrected.Automatic(),baseline,box,range);
        double boundary=Error(fixedMotion,prior,box,outside);
        check(reads.SequenceEqual(range)&&boundary<1e-8,$"重读 {reads.Count} 帧，窗外 {outside.Length} 帧九点最大变动 {boundary:G4} px");
        check(fixes.Keys.Append(anchor).All(i=>fixedMotion.At(i,true)==prior.At(i,true)),"重跟踪原参考帧和区间内外两个人工锚点完全不变");
        check(newError<1&&newError<oldError*.25,$"九位置模拟漂移峰值 {oldError:F4}，重测后相对原轨迹最大差 {newError:F4} px，剩余预警 {TrackingQuality.Evaluate(corrected,fixedMotion).Count(q=>q.Warning)}");
        ReviewWide(corrected,fixedMotion,log,check);
        var spike=await Run(i=>Task.FromResult(i==681?
            fields[i] with{Stars=fields[i].Stars.Select(p=>p with{X=p.X+4}).ToArray()}:fields[i]));
        double peak=Error(spike.Automatic(),baseline,box,Enumerable.Range(640,90));
        check(spike.Excluded.Contains(681)&&TrackingQuality.Evaluate(spike,spike.Automatic())[681].Warning&&peak<.4,
            $"实拍星场注入单帧 4 px 假位移，自动排除并标记，邻近九位置最大差 {peak:F4} px");
        var cloud=await Run(i=>Task.FromResult(i is >=310 and <355 or >=780 and <840?
            fields[i] with{Stars=[]}:fields[i]));
        var marks=TrackingQuality.Evaluate(cloud,cloud.Automatic());
        check(cloud.Bridged==105&&marks.Count(q=>q.Warning&&q.Reason.Contains("插补"))==105,
            $"模拟遮挡 45 + 60 帧全部标记，预警总计 {marks.Count(q=>q.Warning)}");
        bool rejected=false;
        try{await cloud.RefitWide(reference,i=>Task.FromResult(fields[i] with{Stars=[]}),310,354,[],(_,_,_)=>{},default);}
        catch(InvalidDataException){rejected=true;}
        check(rejected&&cloud.Bridged==105,"整段无观测时不覆盖原结果");
        var recovered=await cloud.RefitWide(reference,Read,295,369,[],(_,_,_)=>{},default);
        var after=TrackingQuality.Evaluate(recovered,recovered.Automatic());
        check(recovered.Bridged==60&&after.Skip(780).Take(60).All(q=>q.Warning)&&after.Skip(310).Take(45).All(q=>!q.Warning),
            $"遮挡解除后只恢复指定的 45 帧，另 60 帧仍有标记，剩余预警 {after.Count(q=>q.Warning)}");
        var cross=await track.RefitWide(reference,Read,560,640,[],(_,_,_)=>{},default);
        var initial=await track.RefitWide(reference,Read,0,55,[],(_,_,_)=>{},default);
        double firstError=Error(initial.Automatic(),baseline,box,Enumerable.Range(0,56));
        check(cross.Automatic().At(anchor,true)==baseline.At(anchor,true)&&firstError<1,$"跨参考帧及片头重测，片头九点最大差 {firstError:F4} px");
        using var csv=new StreamWriter(Path.Combine(App.Results,"quality39.csv"));
        csv.WriteLine("frame,confidence,warning,reason,cloudWarning,driftWarning,correctedWarning");
        var final=TrackingQuality.Evaluate(corrected,fixedMotion);
        for(int i=0;i<quality.Length;i++)
            csv.WriteLine(FormattableString.Invariant($"{i+1},{quality[i].Confidence:F5},{quality[i].Warning},{quality[i].Reason},{marks[i].Warning},{warnings[i].Warning},{final[i].Warning}"));
    }
}
