using Microsoft.UI.Xaml;
using System.Text.Json;
using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void BlindRules(Action<bool,string> check)
    {
        const int w=480,h=256;
        byte[] b=new byte[w*h],a=new byte[w*h];
        var ridge=Enumerable.Repeat(h,w).ToArray();
        for(int i=60;i<195;i++)b[70*w+i]=112;
        for(int i=85;i<200;i++)b[i*w+370]=62;
        for(int i=90;i<186;i++)b[160*w+i]=14;
        var found=MeteorScan.FindAll(2,a,b,a,w,h,ridge,h,out bool crowded);
        check(!crowded&&found.Length==3&&found.All(t=>t.Index==2),"同帧两条强亮线和一条弱亮线各保留一次");
        MeteorTrail.Validate(found,3);
        check(ReviewRefused(()=>MeteorTrail.Validate([found[0],found[0]],3))&&
            ReviewRefused(()=>MeteorTrail.Validate([found[0],found[0] with{X1=found[0].X2,X2=found[0].X1,Y1=found[0].Y2,Y2=found[0].Y1}],3)),
            "同帧允许独立几何，不接受重复或反向重复");
        BlindStroke[] inconclusive=[new(found[0],TrailKind.Unsure),new(found[1],TrailKind.Satellite)];
        check(BlindVote.Aggregate(TrailKind.Satellite,inconclusive)==TrailKind.Unsure&&
            BlindVote.Aggregate(TrailKind.Unsure,inconclusive.Reverse())==TrailKind.Unsure&&
            BlindVote.Aggregate(TrailKind.Meteor,inconclusive)==TrailKind.Meteor,"多条不同标签顺序不改变流星或存疑结论");
        var next=found[0] with{Index=3,X1=found[0].X1+.23f,X2=found[0].X2+.23f};
        check(MeteorTrail.Continuing([..found,next],w,h)[0],"同帧多个候选不截断邻帧关联");
        check(MeteorScan.FindAll(2,a,a,a,w,h,ridge,h,out _).Length==0,"空帧不产生候选");
        var broad=new byte[w*h];
        for(int i=40;i<60;i++)Array.Fill(broad,(byte)14,i*w+10,240);
        check(MeteorScan.FindAll(2,a,broad,a,w,h,ridge,h,out _).Length==0,"低对比宽光带不当作微弱亮线");
        var p=Enumerable.Range(0,10).Select(i=>new SurveyPoint(new(i,new($"frame{i}.NEF",1,0),new("测试",w,h,[])))).ToArray();
        var events=p.Select(s=>new SurveyEvent(s.Index,SurveyRisk.None)).ToArray();
        check(ReviewRefused(()=>BlindProof.ValidateReceipt(p.Select(s=>s.Record.Input).ToArray(),Enumerable.Range(0,10).ToArray(),
            new("另一组相同帧数",Enumerable.Repeat(1,10).ToArray()))),"相同长度异源或错序盲审不能计分");
        var t=new SurveyTrace(60,100,95,32,36,11,0,0,0,false,w,h,46);
        var steady=t with{Flat=82,Edge=60,StrongerEnd=70,Extension=68};
        foreach(bool reverse in new[]{false,true})
        {
            MeteorTrail Segment(int i,int x,int y)=>new(i,(float)x/w,(float)y/h,(float)(x+60)/w,(float)y/h,.0045f);
            var a1=Segment(2,40,100);var a2=Segment(2,40,106);var b1=Segment(3,101,102);var b2=Segment(3,101,97);
            events[2]=new(2,SurveyRisk.Line,a1,steady,[new(a2,steady)]);
            events[3]=new(3,SurveyRisk.Line,reverse?b1:b2,steady,[new(reverse?b2:b1,steady)]);
            var match=new SurveyReview(p,events);
            check(match.TrackCount==2&&ReferenceEquals(match.GuessLine(a1),match.GuessLine(b2))&&
                ReferenceEquals(match.GuessLine(a2),match.GuessLine(b1)),"相邻双线一一连接，交换主次顺序不丢失弱线");
        }
        var track=new MeteorTrail(2,.1f,.5f,.225f,.5f,.005f);
        events[2]=new(2,SurveyRisk.Line,track,steady,[new(found[1],t)]);
        events[3]=new(3,SurveyRisk.Line,track with{Index=3,X1=.215f,X2=.34f},steady);
        events[5]=new(5,SurveyRisk.Line,found[0] with{Index=5},t);
        var r=new SurveyReview(p,events);
        check(r.Guess(2).Kind==TrailKind.Meteor&&r.GuessLine(track).Kind==TrailKind.Satellite&&r.Guess(3).Kind==TrailKind.Satellite,
            "同帧流星与跨帧轨迹分别分类，按帧统计命中一次");
        check(r.HasKind(2,TrailKind.Meteor)&&r.HasKind(2,TrailKind.Satellite)&&r.FocusLine(2,TrailKind.None)==found[1]&&
            r.FocusLine(2,TrailKind.Satellite)==track&&r.Measurement(2,r.Primary(2))==t,"多线同时可筛选，三帧放大默认和所选类别分别定位");
        check(ReviewRefused(()=>r.Classify(3,TrailKind.Aircraft,true))&&r.Tags.Length==0,"多线交叉轨迹不批量覆盖人工结论");
        int[] all=r.BlindIndices(BlindSet.Full),mixed=r.BlindIndices(BlindSet.Mixed),held=r.BlindIndices(BlindSet.Holdout);
        check(all.Order().SequenceEqual(Enumerable.Range(0,10))&&held.Length==2&&!mixed.Intersect(held).Any()&&
            mixed.Any(i=>r.Event(i).Trail==null)&&mixed.Any(i=>r.Event(i).Trail!=null),"全段随机覆盖、按轨样本包含阴性、时间留出隔离");
        BlindAudit Stats()=>r.BlindStats(BlindOrigin.Reviewer,BlindSet.Full);
        check(Stats().Reviewed==0&&Stats().Report().Contains("暂无样本"),"空分母不显示虚构准确率");
        void Mark(int i,TrailKind k,BlindOrigin o=BlindOrigin.Reviewer)=>r.RecordBlind(i,new(i,k,[],o,BlindSet.Full));
        Mark(2,TrailKind.Meteor);Mark(5,TrailKind.Aircraft);Mark(6,TrailKind.Meteor);
        Mark(7,TrailKind.Other);Mark(8,TrailKind.Unsure);Mark(9,TrailKind.Meteor,BlindOrigin.Assistant);
        check(Stats() is {Hit:1,Wrong:1,Miss:1,Negative:1,Reviewed:4,Pending:5,Unsure:1}&&r.Audit().Reviewed==0&&r.Locked(6)&&
            r.BlindStats(BlindOrigin.Assistant,BlindSet.Full).Reviewed==1,"盲审四格、分母、漏检保护与人工及助手分开统计");
        var copy=new SurveyReview(p,events);
        check(copy.MergeSamples(r)==6&&copy.MergeSamples(r)==0&&copy.CanUndo&&copy.ReviewerCount==5,"样本库去重合入");
        copy.Undo();check(copy.Samples.Length==0,"样本合入可一次撤销");
        Mark(9,TrailKind.Other);
        check(r.SampleAt(9)?.Kind==TrailKind.Other&&r.SampleAt(9,BlindOrigin.Assistant)?.Kind==TrailKind.Meteor&&
            r.Samples.Length==7&&Stats().Reviewed==5&&r.BlindMismatch(9,BlindOrigin.Assistant)&&
            !r.BlindMismatch(9,BlindOrigin.Reviewer)&&r.Locked(9),"同帧双来源互不覆盖，保护和分歧按来源保留");
        r.RecordBlind(9,null);r.Undo();r.Undo();
        check(r.SampleAt(9)==null&&r.SampleAt(9,BlindOrigin.Assistant)!=null&&r.Samples.Length==6,
            "清除与撤销仅恢复当前来源的盲审结论");
        var both=r.Samples.Append(new BlindVote(9,TrailKind.Other,[],BlindOrigin.Reviewer,BlindSet.Mixed)).ToArray();
        check(new SurveyReview(p,events,samples:both).Samples.Length==7&&ReviewRefused(()=>new SurveyReview(p,events,samples:[..both,both[^1]])),
            "允许一帧两种来源，拒绝重复来源");
        r.Decide(1,SurveyDecision.Defect);r.Decide(1,SurveyDecision.Skip);
        check(ReviewRefused(()=>Mark(1,TrailKind.Meteor))&&r.SampleAt(1)==null,"补记与跳过冲突保持原决定");
    }

    async Task CheckBlind54(string[] args,StreamWriter log,Action<bool,string> check)
    {
        BlindRules(check);
        var ct=CancellationToken.None;
        var click=new RoutedEventArgs();
        string root=Directory.CreateDirectory(Path.Combine(App.Results,"盲审-"+Guid.NewGuid().ToString("N"))).FullName;
        SetWorkspace(Workbench.Time);SurveyOpen(this,click);
        var still=await SampleSequence(root);
        await ChooseSurvey(token=>Task.Run(()=>SurveyDirectory(still,token),token));
        SurveyStart(this,click);await surveyJob!.Completion;await Task.Delay(80);
        var r=surveyReview!;
        BlindStartClick(this,click);await surveyRendering;
        check(blindVisible&&BlindImage.Source!=null&&BlindInk.Children.Count==0&&SurveyPanel.Visibility==Visibility.Collapsed&&
            BlindKind.SelectedIndex==0&&blindIds.Length==8,"盲审画面隐藏自动预测、名称、保护及分类");
        blindAt=Array.IndexOf(blindIds,3);ShowBlind();await surveyRendering;
        BlindDelta.IsChecked=true;BlindViewClick(BlindDelta,click);await surveyRendering;
        check(blindFrame?.Kind=="三帧差分"&&BlindSubmit.IsEnabled,"三帧差分不使用预测");
        BlindViewClick(BlindEarlier,click);await surveyRendering;
        check(blindDelta==-1&&blindFrame!=null&&!BlindSubmit.IsEnabled,"查看前帧禁止误标");
        BlindViewClick(BlindCenter,click);await surveyRendering;
        BlindKind.SelectedIndex=1;
        blindStrokes.Add(new(new(3,.3f,.25f,.45f,.34f,.004f),TrailKind.Meteor));
        BlindCommit(this,click);await surveyRendering;
        check(r.ReviewerCount==1&&r.SampleAt(3)?.Kind==TrailKind.Meteor&&BlindId!=3&&r.Tags.Length==0,"标记本帧后定位未审帧，常规分类不变");
        BlindExitClick(this,click);await surveyRendering;
        check(!blindVisible&&SurveyPanel.Visibility==Visibility.Visible&&ReviewSave.IsEnabled&&r.Locked(3),"返回巡检并保护手画轨迹");
        r.RecordBlind(3,new(3,TrailKind.Other,[],BlindOrigin.Assistant,BlindSet.Full));
        var archive=await SaveReview(root,ct);
        ClearSurveyResults();await LoadReview(archive,ct);
        check(surveyReview!.SampleAt(3)?.Strokes.Single()==r.SampleAt(3)!.Strokes.Single()&&surveyReview.SampleAt(3,BlindOrigin.Assistant)?.Kind==TrailKind.Other&&!surveyReview.Dirty,"样本和轨迹持久化");
        HideSurvey();ResetSurvey();await DrainSurvey();
        if(args.Length>1)await BlindOriginals(args,root,log,check);
        check(!surveyOpen&&!blindVisible&&!PlayingSection&&jobs.ActiveCount==0,"盲审及多亮线检查完成");
    }

    async Task BlindOriginals(string[] args,string root,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var click=new RoutedEventArgs();
        SurveyOpen(this,click);
        var raw=File.ReadLines(Path.Combine(App.Results,"raw51.jsonl")).Select(s=>JsonSerializer.Deserialize<SurveyRecord>(s)!).OrderBy(r=>r.Index).ToArray();
        var events=JsonSerializer.Deserialize<SurveyEvent[]>(File.ReadAllBytes(Path.Combine(App.Results,"events52.json")))!;
        await ChooseSurvey(token=>Task.Run(()=>SurveyDirectory(args[1],token),token));
        var data=surveyTakes.First(s=>s.Files.Contains(raw[0].Input));
        SurveyTake.SelectedIndex=Array.IndexOf(surveyTakes,data);
        int offset=Array.IndexOf(data.Files,raw[0].Input);
        check(raw.Length==1200&&events.Length==1200&&raw.Select((s,k)=>s.Index==k&&s.Input==data.Files[k+offset]).All(v=>v),
            "全段清单及每一张 NEF 绑定一致");
        await LoadReview(args[2],ct);
        var prior=surveyReview!;
        var points=SurveyAnalysis.Analyze(raw.Select(p=>p with{Index=p.Index+offset}).ToArray());
        var adjusted=events.Select(e=>e.Shift(offset)).ToArray();
        var r=new SurveyReview(points,adjusted);
        check(prior.Points.Length==1200&&prior.Events.All(e=>!prior.Locked(e.Index)||r.Locked(e.Index))&&
            prior.Events.All(e=>e.Trail==null||r.Event(e.Index).Lines().Contains(e.Trail))&&
            prior.Points.All(p=>p.Sample.Zones.SequenceEqual(r.At(p.Index).Sample.Zones)),"旧巡检 v2 打开，保护、主轨迹和分区记录不丢失");
        check(r.Events.Any(e=>e.Additional!=null)&&r.Events.All(e=>(e.Additional??[]).All(s=>s.Trace.Valid)),"原片多条亮线可分别测量");
        var first=r.Events.First(e=>e.Additional!=null).Index;
        ClearSurveyResults();PublishSurvey(points,r,first);
        var neutral=await SaveReview(root,ct);
        log.WriteLine($"无标签清单 {neutral}");
        ClearSurveyResults();await LoadReview(neutral,ct);
        check(SameEvents(surveyReview!.Events,adjusted)&&surveyReview.Samples.Length==0&&surveyReview.Audit()==r.Audit(),"v4 全段轨迹与统计重开一致，无预填标注");
        await surveyRendering;
        check(surveyPhoto!=null&&SurveyZones.Children.Count>=4,"真实多线定位可见");
        await Snapshot("multi54.png");
        BlindStartClick(this,click);await surveyRendering;
        check(BlindImage.Source!=null&&BlindInk.Children.Count==0&&BlindKind.SelectedIndex==0,"随机匿名实片不带分类提示");
        await Snapshot("blind54.png");
        BlindExitClick(this,click);
        int segments=adjusted.Sum(e=>e.Lines().Count());
        log.WriteLine($"受检 {points.Length} 帧，有线 {r.Audit().Lines} 帧，合计 {segments} 条，轨迹 {r.TrackCount} 组，流星候选 {r.Audit().Predicted} 帧，保护 {points.Count(p=>r.Locked(p.Index))} 帧");
        if(args.Length>3)
        {
            var files=raw.Select(p=>p.Input).ToArray();
            var (order,id)=BlindProof.Sequence(Path.Combine(App.Results,"blind"),files,false);
            var labels=BlindProof.ValidateReceipt(files,order,JsonSerializer.Deserialize<BlindProof.Receipt>(File.ReadAllBytes(args[3])));
            log.WriteLine("匿名会话 "+id);
            check(order.Order().SequenceEqual(Enumerable.Range(0,1200))&&labels.Length==1200&&labels.All(k=>k is >=1 and <=6),
                "随机盲审与封存结果一一对应 "+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[3]))));
            for(int j=0;j<labels.Length;j++)
            {
                int i=order[j]+offset;
                r.RecordBlind(i,new(i,(TrailKind)labels[j],[],BlindOrigin.Assistant,BlindSet.Full));
            }
            PublishSurvey(points,r,first);
            var scored=await SaveReview(root,ct);
            var csv=TrailReportFile.Save(root,r,ct);
            log.WriteLine($"助手复核 {scored}");log.WriteLine($"明细 {csv}");
            log.WriteLine("全段 "+r.BlindStats(BlindOrigin.Assistant,BlindSet.Full).Report());
            log.WriteLine("留出 "+r.BlindStats(BlindOrigin.Assistant,BlindSet.Holdout).Report());
            ClearSurveyResults();await LoadReview(scored,ct);
            check(surveyReview!.ReviewerCount==0&&surveyReview.Samples.Length==1200&&surveyReview.Tags.Length==0&&
                surveyReview.BlindStats(BlindOrigin.Assistant,BlindSet.Full)==r.BlindStats(BlindOrigin.Assistant,BlindSet.Full)&&
                File.ReadLines(csv).Count()==1201,"助手盲审不冒充人工真值，完整样本可复查");
            SurveyFilter.SelectedIndex=28;
            var stats=r.BlindStats(BlindOrigin.Assistant,BlindSet.Full);
            check(surveyMatches.Length==stats.Miss+stats.Wrong,"分歧筛选与统计逐帧一致");
            SurveyFilter.SelectedIndex=26;
            check(surveyMatches.Length==adjusted.Count(e=>e.Additional!=null),"多条亮线可单独筛选");
        }
        HideSurvey();ResetSurvey();await DrainSurvey();
    }
}
