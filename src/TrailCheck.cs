using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckTrailRules(Action<bool,string> check)
    {
        const int w=420,h=180;
        var dark=new byte[w*h];var gray=new byte[w*h];var color=new byte[w*h*4];
        for(int x=80;x<=180;x++)
        {
            int i=90*w+x;
            gray[i]=(byte)(22+2*(50-Math.Abs(x-130)));
            color[4*i]=color[4*i+1]=color[4*i+2]=gray[i];
        }
        var line=MeteorScan.Find(1,dark,gray,dark,w,h,Enumerable.Repeat(h,w).ToArray(),h)!;
        var background=new byte[color.Length];
        var profile=SurveyTrace.Measure(line,dark,gray,dark,background,color,background,w,h,false);
        for(int j=0;j<gray.Length;j++)
        {
            background[4*j+2]=75;
            color[4*j+2]+=75;
        }
        var neutral=SurveyTrace.Measure(line,dark,gray,dark,background,color,background,w,h,false);
        check(neutral.Red==0,"固定红光上的中性亮线不被标为红灯");
        profile=profile with{PreviewWidth=1620,PreviewHeight=1080};
        check(profile.Valid&&profile.Peak>100&&profile.Edge<50&&profile.Extension==0,"合成渐弱亮线经实际检测和剖面测量");
        var points=Enumerable.Range(0,13).Select(i=>new SurveyPoint(new(i,new($"test{i}.tif",1,0),
            new("模拟",1620,1080,[])))).ToArray();
        var events=points.Select(p=>new SurveyEvent(p.Index,SurveyRisk.None)).ToArray();
        var steady=profile with{Peak=65,Flat=80,Edge=82,StrongerEnd=87,Extension=95};
        var blinking=steady with{Flashes=3,Red=25};
        SurveyEvent Segment(int i,int x,SurveyTrace t,bool reverse=false,float y=.4f)
        {
            float a=x/1620f,b=(x+50)/1620f;
            return new(i,SurveyRisk.Line,new(i,reverse?b:a,y,reverse?a:b,y,.0045f),t);
        }
        events[1]=new(1,SurveyRisk.Line,line,profile);
        events[3]=Segment(3,100,steady);events[4]=Segment(4,145,steady,true);events[5]=Segment(5,190,steady);
        events[6]=Segment(6,145,steady);
        events[7]=Segment(7,450,blinking);events[8]=Segment(8,495,blinking);
        events[9]=Segment(9,520,steady,false,.41f);
        events[10]=Segment(10,20,profile) with{Risk=SurveyRisk.Line|SurveyRisk.Pulse};
        events[11]=Segment(11,80,profile with{Extension=80},false,.1f);
        var r=new SurveyReview(points,events);
        var oneSided=events.ToArray();
        oneSided[1]=oneSided[1] with{Trace=profile with{Edge=60,StrongerEnd=100}};
        check(new SurveyReview(points,oneSided).Guess(1).Kind==TrailKind.Unsure,"仅一端减弱不满足流星候选条件");
        check(r.Guess(1).Kind==TrailKind.Meteor&&r.Guess(3).Kind==TrailKind.Satellite&&r.Guess(7).Kind==TrailKind.Aircraft,
            "孤立渐弱、连续匀亮、连续红色闪点分别列为流星、卫星和飞机候选");
        check(r.Guess(3).Count==3&&r.Guess(6).Count==1&&r.Guess(7).Count==2&&r.Guess(9).Count==1,
            "端点倒序不影响连接，运动反向、平行错位和过度重叠不串轨");
        var small=steady with{PreviewWidth=360,PreviewHeight=240};
        var adjacent=new SurveyEvent[]{
            new(3,SurveyRisk.Line,new(3,50f/360,.5f,100f/360,.5f,.004f),small),
            new(4,SurveyRisk.Line,new(4,96f/360,.5f,146f/360,.5f,.004f),small)};
        check(new SurveyReview(points[3..5],adjacent).Guess(3).Count==2,"小尺寸预览按真实检测像素拼接");
        check(r.Guess(10).Kind==TrailKind.Light&&r.Guess(11).Kind==TrailKind.Unsure&&r.Guess(6).Kind==TrailKind.Unsure,
            "伴随光照、邻帧隐约延伸和缺少连续证据不自动列为流星");
        var ranges=ReviewSection.Build(r);
        check(ranges.SequenceEqual(new ReviewSection[]{new(1,2,0,4),new(3,12,1,13)}),"按连续异常归段，两侧参照不合并间隔");
        int[] sparse=[0,1,3,5,6,8,9,10,11,12];
        var split=new SurveyReview(sparse.Select(i=>points[i]).ToArray(),sparse.Select(i=>events[i]).ToArray());
        check(ReviewSection.Build(split)[0].PlayEnd==2&&split.Guess(3).Count==1&&split.Guess(1).Kind==TrailKind.Unsure,
            "真实抽检断点不跨越、不串轨、不冒充孤立流星");
        check(r.Audit().Reviewed==0&&r.Audit().Summary().Contains("暂无样本"),"零标注没有虚构的百分比");
        r.Classify(1,TrailKind.Unsure);
        check(r.Audit().Unsure==1&&r.Audit().Reviewed==0,"存疑帧排除于统计分母");
        r.Classify(1,TrailKind.Aircraft);
        r.Classify(3,TrailKind.Satellite,true);
        r.Classify(0,TrailKind.Meteor);
        var a=r.Audit();
        check(a.FalseAlarm==1&&a.Aircraft==1&&a.Miss==1&&a.Negative==3&&a.Reviewed==5&&r.Locked(0)&&r.Locked(1),
            "误报与人工补记分列，复核补记自动保护且不解除原保护");
        r.Undo();r.Undo();r.Undo();
        check(r.Tags.SequenceEqual(new TrailTag[]{new(1,TrailKind.Unsure)})&&!r.Locked(0),"整轨分类单步撤销，人工记录独立");
        r.Decide(2,SurveyDecision.Defect);r.Decide(2,SurveyDecision.Replace,0);
        check(ReviewRefused(()=>r.Classify(0,TrailKind.Meteor))&&r.Human(0)==TrailKind.None&&r.Mark(2).Donor==0,
            "分类保护与已借用正常帧冲突时保留原决定");
        check(ReviewRefused(()=>new SurveyReview(points,events,null,[new(1,TrailKind.Meteor),new(1,TrailKind.Other)]))&&
            ReviewRefused(()=>new SurveyReview(points,events,null,[new(15,TrailKind.Meteor)]))&&
            ReviewRefused(()=>new SurveyReview(points,events,null,[new(3,(TrailKind)40)])),
            "拒绝重复、越界和未知类别");
    }
    async Task CheckTrails53(string[] args,StreamWriter log,Action<bool,string> check)
    {
        CheckTrailRules(check);
        var ct=CancellationToken.None;
        var click=new RoutedEventArgs();
        string root=Directory.CreateDirectory(Path.Combine(App.Results,"分类-"+Guid.NewGuid().ToString("N"))).FullName;
        SetWorkspace(Workbench.Time);SurveyOpen(this,click);
        var still=await SampleSequence(root);
        await ChooseSurvey(token=>Task.Run(()=>SurveyDirectory(still,token),token));
        SurveyStart(this,click);await surveyJob!.Completion;await Task.Delay(100);
        var points=surveyPoints;
        check(points.Length==8&&surveyReview!=null,"独立 TIFF 目录进入复核");
        var events=surveyReview!.Events.ToArray();
        var t=new SurveyTrace(60,100,95,32,36,11,0,0,0,false,360,240,46);
        for(int i=1;i<=3;i++)
            events[i]=new(i,SurveyRisk.Line,new(i,.2f,.14f*i,.25f,.14f*i,.004f),t);
        var r=new SurveyReview(points,events);
        PublishSurvey(points,r,1);
        SurveyFilter.SelectedIndex=16;
        check(surveyMatches.Length==3&&TrailLabel.IsEnabled&&TrailGroup.IsEnabled==false,"流星候选筛选与单帧分类控件");
        void Label(int i,TrailKind kind)
        {
            SelectSurvey(r.At(i));
            TrailLabel.SelectedIndex=(int)kind;
        }
        Label(1,TrailKind.Meteor);Label(2,TrailKind.Aircraft);Label(3,TrailKind.Unsure);
        Label(4,TrailKind.Meteor);Label(5,TrailKind.Other);
        var audit=r.Audit();
        check(audit.Hit==1&&audit.FalseAlarm==1&&audit.Aircraft==1&&audit.Miss==1&&audit.Unsure==1&&
            audit.Negative==1&&audit.Reviewed==4&&audit.Summary().Contains("1/2"),"人工分类分母、误报去向和补记统计");
        SurveyFilter.SelectedIndex=22;
        check(surveyMatches.Single().Index==2&&!ReviewSkip.IsEnabled,"筛选误报保留自动保护");
        SurveyFilter.SelectedIndex=23;
        check(surveyMatches.Single().Index==4&&!ReviewDefect.IsEnabled,"定位补记流星并保护");
        ReviewMarkClick(ReviewUndo,click);
        check(r.Tags.Length==4&&r.Human(5)==TrailKind.None&&r.Decision(5)==SurveyDecision.Pending,"分类使用复核撤销且未覆盖质量决定");
        string saved=await SaveReview(root,ct);
        ClearSurveyResults();await LoadReview(saved,ct);
        check(surveyReview!.Tags.SequenceEqual(r.Tags)&&surveyReview.Audit()==r.Audit()&&
            surveyReview.Marks.Length==0&&!surveyReview.Dirty&&surveyReview.Events.SequenceEqual(events),
            "新巡检文件恢复人工分类、原始剖面和误报统计");
        string report=TrailReportFile.Save(root,surveyReview,ct);
        var rows=File.ReadAllLines(report);
        check(rows.Length==9&&rows[3].Contains("误报")&&rows[5].Contains("补记流星"),"逐帧 CSV 区分误报和补记");
        var shown=new List<int>();
        SelectSurvey(surveyReview.At(4));
        SectionPlay(EventPlay,click);SectionPlay(EventPlay,click);
        await sectionTask;await surveyRendering;
        check(!PlayingSection&&surveyPhoto!=null&&SurveyPhoto.Source!=null&&surveySelected!.Index==4,
            "首帧返回前立即暂停恢复所选画面");
        long key=SurveyPhoto.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Image.SourceProperty,(_,_)=>{
            if(PlayingSection&&SurveyPhoto.Source!=null)shown.Add(surveySelected!.Index);
        });
        async Task Until(Func<bool> ready)
        {
            for(int j=0;j<500&&!ready();j++)await Task.Delay(20);
            if(!ready())throw new InvalidDataException("等待区间播放超时 "+SurveyStatus.Text);
        }
        EventRate.SelectedIndex=3;EventLoop.IsChecked=true;
        SectionPlay(EventPlay,click);
        await Until(()=>shown.Count>=10);
        check(PlayingSection&&shown.Take(10).SequenceEqual(new[]{0,1,2,3,4,5,6,7,0,1})&&!TrailLabel.IsEnabled&&!ReviewApply.IsEnabled,
            "循环播放逐帧到达，不跳过，分类与处理冻结");
        SectionPlay(EventPlay,click);await sectionTask;
        var stopped=surveySelected;var count=shown.Count;
        await Task.Delay(170);
        check(!PlayingSection&&shown.Count==count&&stopped==surveySelected&&stopped!.Index==shown[^1]&&TrailLabel.IsEnabled,
            "暂停停在实际显示帧，解除编辑限制");
        EventLoop.IsChecked=false;
        SectionPlay(EventPlay,click);await sectionTask;
        check(shown.Skip(8).SequenceEqual(Enumerable.Range(0,8))&&surveySelected!.Index==7,"继续从下一张播放，非循环停在段末");
        SectionPlay(EventPlay,click);await Until(()=>shown.Count>16);
        SelectSurvey(surveyReview.At(4));await sectionTask;await surveyRendering;
        check(!PlayingSection&&surveySelected!.Index==4&&surveyPhoto!=null&&SurveyName.Text.Contains(points[4].Name),
            "播放中定位后不发布旧帧");
        SurveyPhoto.UnregisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Image.SourceProperty,key);
        var broken=points.ToArray();
        var original=points[3].Record;
        broken[3]=new(original with{Input=original.Input with{Modified=1}}){Flags=points[3].Flags};
        var failed=new SurveyReview(broken,events);
        PublishSurvey(broken,failed,1);
        SectionPlay(EventPlay,click);await sectionTask;
        check(!PlayingSection&&surveySelected!.Index==2&&failedSection==0&&resumeSection==3,
            "取图校验失败时停在上一张，未静默跳过");
        SelectSurvey(failed.At(4));SectionPlay(EventPlay,click);await sectionTask;
        check(!PlayingSection&&surveySelected!.Index==7&&failedSection<0&&failed.Marks.Length==0,
            "手动选择故障之后的帧可继续回看，不写入跳过决定");
        HideSurvey();ResetSurvey();await DrainSurvey();
        if(args.Length>1)await CheckMenyaTrails(args,root,log,check);
        check(!surveyOpen&&jobs.ActiveCount==0&&!PlayingSection,"区间与分类验收完成");
    }
    async Task CheckMenyaTrails(string[] args,string root,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var click=new RoutedEventArgs();
        SurveyOpen(this,click);
        var raw=File.ReadLines(Path.Combine(App.Results,"raw51.jsonl")).Select(line=>JsonSerializer.Deserialize<SurveyRecord>(line)!)
            .OrderBy(r=>r.Index).ToArray();
        var events=JsonSerializer.Deserialize<SurveyEvent[]>(File.ReadAllBytes(Path.Combine(App.Results,"events52.json")))!;
        await ChooseSurvey(token=>Task.Run(()=>SurveyDirectory(args[1],token),token));
        var data=surveyTakes.First(x=>x.Files.Contains(raw[0].Input));
        SurveyTake.SelectedIndex=Array.IndexOf(surveyTakes,data);
        int offset=Array.IndexOf(data.Files,raw[0].Input);
        check(raw.Length==1200&&events.Length==1200&&raw.Select((s,k)=>s.Index==k&&s.Input==data.Files[k+offset]).All(v=>v),
            "重新核对 1200 张原片清单");
        var points=SurveyAnalysis.Analyze(raw.Select(p=>p with{Index=p.Index+offset}).ToArray());
        var adjusted=events.Select(e=>e.Shift(offset)).ToArray();
        int At(int n)=>n-6301+offset;
        if(args.Length>2)
        {
            await LoadReview(args[2],ct);
            var prior=surveyReview!;
            check(prior.Points.Length==1200&&prior.Tags.Length==0&&prior.Events.All(e=>e.Trail==null||adjusted[e.Index-offset].Lines().Contains(e.Trail))&&
                prior.Points.Select((p,k)=>p.Sample.Zones.SequenceEqual(raw[k].Sample.Zones)).All(v=>v),
                "V0.0.52 旧档兼容，9600 区、126 条亮线和保护记录均与重测相符");
            check(prior.Guess(At(6609)).Kind==TrailKind.Unsure,"旧档缺少剖面不冒充已判定流星");
        }
        var r=new SurveyReview(points,adjusted);
        ClearSurveyResults();
        PublishSurvey(points,r,At(6609));
        var audit=r.Audit();
        int locked=points.Count(p=>r.Locked(p.Index));
        log.WriteLine($"复查区间 {sections.Length}   保护 {locked}   亮线 {audit.Lines}   轨迹 {audit.Tracks}");
        foreach(var group in adjusted.Where(e=>e.Trail!=null).GroupBy(e=>r.Guess(e.Index).Kind))
            log.WriteLine($"{group.Key}   {group.Count()} 帧   {group.Select(e=>r.Guess(e.Index).First).Distinct().Count()} 组   "+
                string.Join(" ",group.Select(e=>e.Index-offset+6301)));
        check(audit.Lines>=126&&locked>=140&&sections.Length>=1&&adjusted.Count(e=>e.Additional!=null)>0&&audit.Reviewed==0&&audit.Predicted>0&&
            audit.Pending==audit.Predicted&&r.Tags.Length==0&&r.Marks.Length==0&&
            adjusted.Where(e=>e.Risk!=0).All(e=>r.Locked(e.Index)&&!r.Normal(r.At(e.Index))),
            "原保护未减、分类不混入人工结论");
        var twin=r.Event(At(6322));
        var continuation=r.GuessLine(r.Event(At(6323)).Trail!);
        check(twin.Additional?.Length==1&&!ReferenceEquals(r.GuessLine(twin.Trail!),continuation)&&
            ReferenceEquals(r.GuessLine(twin.Additional[0].Line),continuation)&&r.Guess(At(6510)).Count>=3&&
            r.Guess(At(6447)).Kind!=TrailKind.Meteor&&r.Guess(At(6609)).Kind==TrailKind.Meteor,
            "排除错位连接，保留多帧延续、强亮线和独立流星候选的区别");
        check(r.Guess(At(6784)).Kind==TrailKind.Light&&r.Guess(At(6785)).Kind!=TrailKind.Meteor&&
            r.Guess(At(6787)).Kind==TrailKind.Light,"底边红光及增亮混合事件不计入流星候选");
        string archive=await SaveReview(root,ct);
        var csv=TrailReportFile.Save(root,r,ct);
        log.WriteLine("门涯归档 "+archive);log.WriteLine("门涯表格 "+csv);
        ClearSurveyResults();await LoadReview(archive,ct);
        check(surveySelected!.Index==At(6609)&&surveyReview!.Audit()==audit&&SameEvents(surveyReview.Events,adjusted)&&
            points.All(p=>r.Guess(p.Index)==surveyReview.Guess(p.Index))&&File.ReadLines(csv).Count()==1201,
            "1200 帧逐帧分类与轨迹重开一致，逐帧表完整");
        EventRate.SelectedIndex=1;
        SurveyFilter.SelectedIndex=16;
        SelectSurvey(surveyReview!.At(At(6609)));await surveyRendering;
        check(surveyPhoto!=null&&surveyMatches.Length==audit.Predicted&&TrailTitle.Text.Contains("流星")&&SurveyZones.Children.Count>=10,
            "按流星候选定位并显示亮线位置");
        await Snapshot("trails53.png");
        SurveyFilter.SelectedIndex=11;SelectSurvey(surveyReview.At(At(6447)));await surveyRendering;
        int k=EventSection.SelectedIndex;
        var s=sections[k];
        int[] frames=Enumerable.Range(s.PlayFirst,s.PlayEnd-s.PlayFirst).ToArray();
        List<int> shown=[];
        long key=SurveyPhoto.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Image.SourceProperty,(_,_)=>{
            if(PlayingSection&&SurveyPhoto.Source!=null)shown.Add(surveySelected!.Index);
        });
        EventRate.SelectedIndex=2;
        SectionPlay(EventPlay,click);await sectionTask;
        check(shown.SequenceEqual(frames)&&!PlayingSection&&surveySelected.Index==s.PlayEnd-1,
            $"门涯真实区间播放，含参照 {Path.GetFileName(data.Files[s.PlayFirst].Path)}–{Path.GetFileName(data.Files[s.PlayEnd-1].Path)}，实际显示 {shown.Count} 帧");
        SelectSurvey(surveyReview.At(At(6447)));await surveyRendering;await Snapshot("trails53-track.png");
        var size=AppWindow.Size;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1110,720));await Task.Delay(350);
        check(SurveyList.ActualHeight>85&&EventSection.ActualWidth>95&&TrailLabel.ActualWidth>70,
            $"小窗口保留清单、区间选择与分类控件 {SurveyList.ActualHeight:F0} / {EventSection.ActualWidth:F0} / {TrailLabel.ActualWidth:F0}");
        await Snapshot("trails53-small.png");
        AppWindow.Resize(size);await Task.Delay(250);
        EventLoop.IsChecked=true;
        SectionPlay(EventPlay,click);await Task.Delay(80);SectionMove(EventNext,click);
        await sectionTask;await surveyRendering;
        check(!PlayingSection&&EventSection.SelectedIndex==k+1&&surveySelected.Index==sections[k+1].First,
            "实际读盘中切段，旧任务不能覆盖目标");
        SurveyPhoto.UnregisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Image.SourceProperty,key);
        SectionPlay(EventPlay,click);HideSurvey();await DrainSurvey();
        check(!PlayingSection&&surveyPhoto==null&&surveyReview.Tags.Length==0,"退出时停止播放，未写入人工结论");
        ResetSurvey();
    }
}
