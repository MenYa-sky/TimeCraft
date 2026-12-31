using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static SurveyReview GuardSamples(StackInput[] files)
    {
        var p=files.Select((f,i)=>new SurveyPoint(new(i,f,new("测试",480,256,[])))).ToArray();
        var events=p.Select(s=>new SurveyEvent(s.Index,SurveyRisk.None)).ToArray();
        var t=new SurveyTrace(62,22,32,47,34,5,0,0,8,false,480,256,68);
        MeteorTrail Line(int i)=>new(i,.26f,.15f,.51f,.25f,.0045f);
        events[1]=new(1,SurveyRisk.Line,Line(1),t);
        events[2]=new(2,SurveyRisk.Line,Line(2),t);
        events[4]=new(4,SurveyRisk.Pulse);
        events[5]=new(5,SurveyRisk.Line,Line(5),t with{Extension=79});
        events[6]=new(6,SurveyRisk.Line,Line(6),t);
        var r=new SurveyReview(p,events);
        r.RecordBlind(2,new(2,TrailKind.Meteor,[new(new(2,.15f,.27f,.5f,.36f,.006f),TrailKind.Meteor),
            new(Line(2),TrailKind.Satellite)],BlindOrigin.Reviewer,BlindSet.Full));
        r.RecordBlind(3,new(3,TrailKind.Meteor,[],BlindOrigin.Assistant,BlindSet.Full));
        r.RecordBlind(5,new(5,TrailKind.Meteor,[],BlindOrigin.Reviewer,BlindSet.Full));
        r.Classify(6,TrailKind.Aircraft);
        return r;
    }

    async Task CheckProtection55(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var root=Directory.CreateDirectory(Path.Combine(App.Results,"联动-"+Guid.NewGuid().ToString("N"))).FullName;
        var frames=await SampleSequence(root);
        var paths=Directory.GetFiles(frames,"*.tif").Order().ToArray();
        var files=paths.Select(StackInput.Read).ToArray();
        var r=GuardSamples(files);
        check(r.Guess(1).Kind==TrailKind.Meteor&&r.Guess(5).Kind!=TrailKind.Meteor,"识别细弱轨迹，邻帧连续轨迹保留待核");
        var map=SurveyProtection.Map(r,files,new(true,false,true));
        check(map.Lines.Length==2&&map.Sky.SequenceEqual([1,2,5])&&map.Pulses.SequenceEqual([4])&&map.Unlocated==1,
            "手绘覆盖、飞机否决、无匹配弱线只保护去闪、短闪分开处理");
        check(map.Lines[0].X1<.26f&&map.Lines[0].X2>.51f&&map.Lines[1].Y1==.27f&&map.Manual==1,
            "弱轨迹的暗尾扩展，手绘几何不改变");
        var subset=SurveyProtection.Map(r,files[1..6],new(false,true,true));
        check(subset.Match==5&&subset.Lines.Single().Index==1&&subset.Sky.SequenceEqual([1,2,4])&&
            subset.Pulses.SequenceEqual([3]),"按素材身份换算，单独启用助手不会改变明确人工位置");
        check(ReviewRefused(()=>SurveyProtection.Map(r,[files[1] with{Modified=0}],default))&&
            ReviewRefused(()=>SurveyProtection.Map(r,[files[1],files[1]],default))&&
            ReviewRefused(()=>SurveyProtection.Map(r,[files[1] with{Path=Path.Combine(root,"different.tif")}],default)),
            "拒绝同名已变化、无交集或重复的原片");
        r.RecordBlind(1,new(1,TrailKind.Meteor,[new(r.Event(1).Trail!,TrailKind.Satellite)],BlindOrigin.Reviewer,BlindSet.Full));
        var veto=SurveyProtection.Map(r,files,new(false,false,false));
        check(veto.Lines.All(t=>t.Index!=1)&&veto.Sky.Contains(1),"人工否决的几何不会因同帧另有流星重新勾选");
        r.Undo();
        var own=map.Lines[0] with{Radius=.010f};
        var first=map.Merge([own],[true],files.Length);
        var second=map.Merge(first.All,first.All.Select(first.Selected.Contains).ToArray(),files.Length);
        check(first.All.Length==2&&first.All[0]==own&&first.All.SequenceEqual(second.All)&&first.Selected.SetEquals(second.Selected),
            "已有勾选和保护半径保留，二次合入不重复");
        check(map.Merge([own],[false],files.Length).Selected.Contains(own),"重新勾选保持原手调半径");
        var levels=new float[]{-5.03f,-4.76f,-5.10f,-4.82f,-4.96f,-4.7f,-4.99f,-4.8f};
        var band=new LightBand(levels,new byte[8],new byte[8],true,true,false,4,90,[]).Fit();
        var before=new LayerLight("test",false,band,band.Pin(7));
        var split=map.Apply(before);
        check(split.Valid(8)&&split.Split&&split.Sky.Manual[1]==1&&split.Ground.Manual[1]==0&&split.Sky.Manual[4]==1&&
            split.Ground.Manual[4]==1&&split.Ground.Manual[7]==1&&split.Sky.Ev(1)==0&&Math.Abs(split.Ground.Ev(1))>.01&&
            before.Sky.Manual.All(v=>v==0)&&map.Apply(split)==split,"独立去闪，标记不可被自动保护开关抹掉，不改原快照");
        SetWorkspace(Workbench.Time);await OpenTime("",2,paths);await timeSeekTask;await timeStripTask;
        var current=clip!;
        check(current?.Count==8&&LightGuard.IsEnabled,"延时保护入口与八帧实片代理");
        keys=keys.WithLight(keys.Light!.Update(2,30,20,true));
        var unguarded=keys;
        lightDraft=new LightAnalysisOptions(null,null,2,1);
        await ApplyTimeGuard(current!,keys,map);await timeSeekTask;
        var global=keys.Light!;
        check(global is {GlobalPins:not null,Layers:null,Radius:30,Strength:20,Region:2}&&lightDraft?.SkyRounds==2&&
            global.LayerEv(1,true)==0&&global.LayerEv(1,false)==unguarded.Light!.Correction[1]&&
            global.LayerEv(4,false)==0&&global.LayerEv(3,true)==unguarded.Light.Correction[3]&&
            global.Update(0,8,33,false).GlobalPins![4]==3,"合入保护保持旧全局去闪、未标记帧和测光草稿");
        var globalFile=Path.Combine(root,"全局保护.json");keys.Write(globalFile);
        check(TimeKeys.Read(globalFile,current!).Light!.GlobalPins!.SequenceEqual(global.GlobalPins!)&&
            !(global with{GlobalPins=[1,4]}).Matches(8),"全局保护重开一致，拒绝损坏的帧表");
        check(ReplayEdit(false)&&keys.Light==unguarded.Light&&ReplayEdit(true)&&keys.Light!.GlobalPins![2]==1,
            "合入去闪保护可一次撤销及重做");
        await timeSeekTask;lightDraft=null;await AnalyzeTime();await timeSeekTask;
        check(keys.Light!.Layers is {Split:true} pair&&pair.Sky.Manual[2]==1&&pair.Ground.Manual[4]==1&&
            pair.Sky.Manual[3]==0&&pair.Valid(current!.Count),"实际分层测光后保留手绘和光照，助手默认不并入");
        var saved=Path.Combine(root,"保护.json");
        keys.Write(saved);
        var restored=TimeKeys.Read(saved,current!);
        check(restored.Light!.Layers!.Sky.Manual.SequenceEqual(keys.Light!.Layers!.Sky.Manual)&&
            restored.Light.LayerEv(2,true)==0&&restored.Light.LayerEv(4,false)==0,"配方重开和原片回算沿用保护");
        await ApplyTimeGuard(current!,keys,map);await timeSeekTask;
        check(keys.Light!.Layers!.Sky.Manual[2]==1&&keys.Light.Layers.Ground.Manual[4]==1,"重新分析后仍保留手动保护");
        if(args.Length<3)return;
        var originals=await Task.Run(()=>SurveyCheck.Originals(args[1]));
        var review=await Task.Run(()=>ReadGuardArchive(args[2],originals,"",ct));
        var auto=SurveyProtection.Map(review,originals,new(true,false,true));
        var plus=SurveyProtection.Map(review,originals,new(true,true,true));
        log.WriteLine($"1200 张独立选片   自动轨迹 {auto.Lines.Length} 条 / {auto.Sky.Length} 帧   短闪 {auto.Pulses.Length} 帧   含助手 {plus.Lines.Length} 条 / {plus.Sky.Length} 帧   无坐标 {plus.Unlocated} 帧");
        check(auto.Match==1200&&auto.Sky.Contains(6609-6301)&&auto.Pulses.Contains(6784-6301)&&
            review.Samples.Where(s=>s.Origin==BlindOrigin.Assistant&&s.Kind==TrailKind.Meteor)
                .All(s=>plus.Sky.Contains(s.Index-review.Points[0].Index)),"完整巡检与不同偏移的 1200 张原片逐张对应，无坐标流星只锁天空");
        int at=6538-6301;
        var seven=originals[(at-3)..(at+4)];
        var focus=SurveyProtection.Map(review,seven,new(true,true,true));
        check(focus.Lines.Any(t=>t.Index==3)&&focus.Sky.Contains(3),"选择 DSC_6538 弱流星的 7 张窗口，对应第 4 张");
        SetWorkspace(Workbench.Stack);ChangeStackMode(StackBatch,new());
        SkyRadius.Value=2;GroundRadius.Value=2;
        var guide=await PrepareGuide(seven[2],ct);
        await UseBatchSelection(seven,guide);await inputTask;
        check(TrailImport.IsEnabled&&beforeStack!=null&&BatchCount==3,"门涯 NEF 载入批量堆栈");
        MergeStackGuard(seven,focus);
        int count=stackHistory.Count;
        MergeStackGuard(seven,focus);
        check(ChosenTrails().SequenceEqual(focus.Lines)&&stackHistory.Count==count&&ReplayEdit(false)&&ChosenTrails().Length==0&&
            ReplayEdit(true)&&ChosenTrails().SequenceEqual(focus.Lines),"实片轨迹可重复导入，撤销重做不丢失");
        await Snapshot("guard55.png");
        await ProcessBatch(root);
        check(batchResult!=null&&afterStack!=null,"含弱流星的三帧批量堆栈 "+StackTipText.Text);
        var movie=await Task.Run(()=>TimeClip.Open(batchResult!.Folder,ct));
        check(movie.MeteorProtected(1)&&movie.Origin!.Trails!.SequenceEqual(focus.Lines)&&movie.Origin.Bind(movie,args[1],ct).Recipe.Active.SequenceEqual(focus.Lines),
            "代理、计划文件和原片回算共用轨迹，中心帧偏移正确");
        var curve=await Task.Run(()=>LayerLight.Analyze(movie,TimeKeys.Create(movie.Id),new Progress<int>(),ct));
        check(curve.Layers!.Sky.Locked(1)&&curve.LayerEv(1,true)==0,"堆栈确认流星自动进入天空去闪保护");
        log.WriteLine("弱流星堆栈 "+batchResult!.Folder);
        var noMask=CurrentPlan();
        noMask=noMask with{Recipe=noMask.Recipe with{Trails=[]}};
        var clean=await RenderGuardPlan(noMask,Path.Combine(root,"无保护"),ct);
        var line=focus.Lines.First(t=>t.Index==3);
        double[] contrast=new double[6];
        for(int i=0;i<movie.Count;i++)
        {
            var a=await clean.Read(i,clean.W,ct);
            var b=await movie.Read(i,movie.W,ct);
            contrast[2*i]=GuardContrast(a,line);contrast[2*i+1]=GuardContrast(b,line);
            log.WriteLine($"第 {i+1} 帧原始窗口局部线对比（0–255）  无保护 {contrast[2*i]:F3}  有保护 {contrast[2*i+1]:F3}");
        }
        check(contrast[3]>contrast[2]+.2&&contrast[3]>Math.Max(contrast[1],contrast[5]),
            "同源两轮 5 张叠加，中心细弱亮线增强，相邻两帧无同等亮线");
        check(movie.Origin!.SkyRadii.SequenceEqual(clean.Origin!.SkyRadii),"有无保护的堆栈窗口一致");
        log.WriteLine("无保护堆栈 "+clean.Folder);
    }

    static async Task<TimeClip> RenderGuardPlan(BatchPlan plan,string folder,CancellationToken ct,bool cpu=false)
    {
        using var worker=new Develop(plan.Inputs[plan.Radius].Path,plan.Color);
        await Task.Run(()=>worker.BatchAsync(plan,folder,cpu,_=>Task.CompletedTask,ct,true,null),ct);
        return await Task.Run(()=>TimeClip.Open(folder,ct),ct);
    }

    // Robust against a small number of bright stars. Compare the same thin
    // strip and two parallel background strips in each matched exposure.
    static double GuardContrast(Frame frame,MeteorTrail t)
    {
        double x=t.X1*frame.Width,y=t.Y1*frame.Height,dx=t.X2*frame.Width-x,dy=t.Y2*frame.Height-y;
        double length=Math.Sqrt(dx*dx+dy*dy),u=-dy/length,v=dx/length;
        double scale=frame.Width/2064.0;
        List<double> samples=[];
        for(int p=0;p<96;p++)
        {
            double k=.17+.66*p/95;
            double L(int n)
            {
                int col=(int)Math.Clamp(x+dx*k+n*scale*u,0,frame.Width-1);
                int row=(int)Math.Clamp(y+dy*k+n*scale*v,0,frame.Height-1);
                int i=(row*frame.Width+col)*4;
                return (.299*frame.Bgra[i+2]+.587*frame.Bgra[i+1]+.114*frame.Bgra[i]);
            }
            double Peak(int offset)=>Enumerable.Range(offset-3,7).Max(L);
            samples.Add(Peak(0)-.5*(Peak(-11)+Peak(11)));
        }
        samples.Sort();
        return samples.Skip(12).Take(72).Average();
    }
}
