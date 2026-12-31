using Microsoft.UI.Xaml;
using System.Text;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static bool SameEvents(SurveyEvent[] actual,SurveyEvent[] expected)=>actual.Length==expected.Length&&
        actual.Zip(expected).All(pair=>pair.First with{Additional=null}==pair.Second with{Additional=null}&&
            (pair.First.Additional??[]).SequenceEqual(pair.Second.Additional??[]));
    static bool ReviewRefused(Action action)
    {
        try{action();return false;}
        catch(Exception ex)when(ex is IOException or InvalidOperationException or InvalidDataException){return true;}
    }

    async Task CheckReview52(string[] args,StreamWriter log,Action<bool,string> check)
    {
        string root=Directory.CreateDirectory(Path.Combine(App.Results,"复核-"+Guid.NewGuid().ToString("N"))).FullName;
        var ct=CancellationToken.None;
        var e=new RoutedEventArgs();
        var dark=new byte[128*128];var dense=Enumerable.Repeat((byte)19,dark.Length).ToArray();
        var line=MeteorScan.Find(0,dark,dense,dark,128,128,Enumerable.Repeat(128,128).ToArray(),128,out bool crowded);
        check(line==null&&crowded,"过密亮点触发保守保护，不当作无事件");
        SetWorkspace(Workbench.Time);SurveyOpen(this,e);
        if(args.Length>1)
        {
            var records=File.ReadLines(Path.Combine(App.Results,"raw51.jsonl")).Select(line=>JsonSerializer.Deserialize<SurveyRecord>(line)!)
                .OrderBy(r=>r.Index).ToArray();
            var signals=JsonSerializer.Deserialize<SurveyEvent[]>(File.ReadAllBytes(Path.Combine(App.Results,"events52.json")))!;
            await ChooseSurvey(token=>Task.Run(()=>SurveyDirectory(args[1],token),token));
            var take=surveyTakes.First(t=>t.Files.Contains(records[0].Input));
            SurveyTake.SelectedIndex=Array.IndexOf(surveyTakes,take);
            int offset=Array.IndexOf(take.Files,records[0].Input);
            check(records.Length==1200&&signals.Length==1200&&take.Files.Skip(offset).Take(1200).SequenceEqual(records.Select(r=>r.Input)),
                $"门涯 1200 张原片与事件清单绑定，第 {offset+1}–{offset+1200} 帧");
            var points=SurveyAnalysis.Analyze(records.Select(r=>r with{Index=r.Index+offset}).ToArray());
            var events=signals.Select(s=>s.Shift(offset)).ToArray();
            var r=new SurveyReview(points,events);
            int start=offset+6673-6301;
            int protectedCount=points.Count(p=>r.Locked(p.Index));
            log.WriteLine($"亮线 {events.Count(s=>s.Trail!=null)}   增亮 {events.Count(s=>s.Risk.HasFlag(SurveyRisk.Pulse))}   保护 {protectedCount}");
            check(Enumerable.Range(start,7).All(i=>r.At(i).Has(SurveyFlag.Background)&&r.Locked(i))&&
                new[]{6447,6609,6802,7367,7378}.All(n=>r.Event(n-6301+offset).Trail!=null),"7 张已知光照及 5 条历史亮线均在保护范围");
            check(points.Where(p=>r.Locked(p.Index)).All(p=>ReviewRefused(()=>r.Decide(p.Index,SurveyDecision.Skip))
                &&ReviewRefused(()=>r.Decide(p.Index,SurveyDecision.Replace,p.Index-1)))&&r.Marks.Length==0,
                "受保护帧不可直接跳过、替换，原始数据未写入模拟标记");
            var before=r.Neighbour(start,-1);var after=r.Neighbour(start,1);
            check(before!=null&&after!=null&&before.Index<start&&after.Index>start+6&&r.Normal(before)&&r.Normal(after),
                $"正常参照帧避开光照区间  {before?.Name} / {after?.Name}");
            PublishSurvey(points,r,start);
            string archive=await SaveReview(root,ct);
            log.WriteLine("门涯归档 "+archive);
            var lines=new List<string>{"区间帧号,目录帧号,文件名,亮线候选,短时增亮,背景变化,保护,前正常帧,后正常帧,状态"};
            foreach(var p in points)
            {
                int i=p.Index;var ev=r.Event(i);
                lines.Add($"{i-offset+1},{i+1},{p.Name},{ev.Trail!=null},{ev.Risk.HasFlag(SurveyRisk.Pulse)},{p.Has(SurveyFlag.Background)},{r.Locked(i)},{r.Neighbour(i,-1)?.Name},{r.Neighbour(i,1)?.Name},{r.Describe(p)}");
            }
            File.WriteAllLines(Path.Combine(App.Results,"review52.csv"),lines,new UTF8Encoding(true));
            ClearSurveyResults();
            await LoadReview(archive,ct);
            check(surveyReview!=null&&surveySelected!.Index==start&&surveyPoints.Length==1200&&
                SameEvents(surveyReview.Events,events)&&surveyPoints.All(p=>p.Sample.Zones.SequenceEqual(records[p.Index-offset].Sample.Zones)),
                "巡检文件重开，1200 帧 9600 区读数、事件、选中帧均还原");
            SurveyFilter.SelectedIndex=11;
            check(surveyMatches.Length==events.Count(s=>s.Trail!=null)&&!ReviewSkip.IsEnabled,"亮线筛选和处理按钮保护");
            SurveyFilter.SelectedIndex=12;
            SelectSurvey(surveyReview!.At(start));
            await surveyRendering;
            check(surveyPhoto!=null&&SurveyList.Items.Count>=7&&!ReviewPrevious.IsEnabled&&!ReviewFollowing.IsEnabled,
                "复用清单后可直接回看原片及短时光照");
            await Snapshot("review52-overview.png");
            ReviewCompareClick(ReviewCompare,e);
            await surveyRendering;
            log.WriteLine(string.Join(" | ",ReviewHints.Select(t=>t.Text)));
            check(comparingSurvey&&reviewAt[0]?.Index==before!.Index&&reviewAt[2]?.Index==after!.Index&&
                reviewFrames.All(f=>f is {Width:>8000})&&ReviewImages.All(img=>img.Source!=null),
                "门涯三帧原片显影，前正常帧、当前光照帧、后正常帧同一坐标");
            ReviewScale.SelectedIndex=1;
            surveyPhotoX=.83;surveyPhotoY=.57;DrawComparison();
            check(ReviewZoom==2&&ReviewImages.Select(img=>img.Width).Distinct().Count()==1,"三帧同步 200% 与相同取景");
            await Snapshot("review52.png");
            ReviewCompareClick(ReviewCompare,e);
            var simulation=new SurveyReview(points,events);
            int[] clean=points.Where(p=>simulation.Normal(p)).Select(p=>p.Index).Where(i=>i>start+15).Take(6).ToArray();
            simulation.Decide(clean[1],SurveyDecision.Defect);simulation.Decide(clean[1],SurveyDecision.Skip);
            simulation.Decide(clean[3],SurveyDecision.Defect);simulation.Decide(clean[3],SurveyDecision.Replace,clean[2]);
            var map=simulation.Plan(offset,offset+1200).SelectMany(s=>Enumerable.Range(s.First,s.End-s.First)).ToArray();
            check(map.Length==1199&&!map.Contains(clean[1])&&map.Count(i=>i==clean[2])==2&&
                points.Where(p=>r.Locked(p.Index)).All(p=>map.Count(i=>i==p.Index)==1)&&r.Marks.Length==0,
                "独立模拟清单 1200 → 1199 帧，跳过和替换不影响任何受保护帧或原始巡检文件");
            check(ReviewRefused(()=>new SurveyReview(points,events,[new(start,SurveyDecision.Skip)]))&&
                ReviewRefused(()=>new SurveyReview(points,events,[new(clean[4],SurveyDecision.Replace,start)])),
                "载入清单拒绝绕过事件保护和借用事件帧");
            log.WriteLine("门涯复核完成");
        }
        HideSurvey();ResetSurvey();await DrainSurvey();
        string still=await SampleSequence(root);
        string[] paths=Directory.GetFiles(still,"*.tif").Order().ToArray();
        await OpenTime("",3,paths);await timeStripTask;await timeSeekTask;
        SurveyOpen(this,e);
        SurveyStart(this,e);
        await surveyJob!.Completion;await Task.Delay(100);
        check(surveyJob.State==JobState.Done&&SurveyLinked&&surveyReview!=null,"当前 TIFF 序列完成画质与事件分析  "+surveyJob.Detail);
        var linked=surveyReview!;
        void Click(int i,Microsoft.UI.Xaml.Controls.Button button)
        {
            SelectSurvey(surveyReview!.At(i));
            if(!button.IsEnabled)throw new InvalidDataException($"{i} 无法复核 {button.Content} {SurveyLabel.Text} {SurveyStatus.Text}");
            ReviewMarkClick(button,e);
        }
        Click(1,ReviewNormal);Click(5,ReviewNormal);
        Click(2,ReviewDefect);Click(2,ReviewSkip);
        Click(3,ReviewDefect);Click(3,ReviewPrevious);
        Click(4,ReviewDefect);Click(4,ReviewFollowing);
        Click(6,ReviewKeep);
        check(linked.Mark(3).Donor==1&&linked.Mark(4).Donor==5&&linked.Locked(6)&&
            linked.Neighbour(0,-1)==null&&linked.Neighbour(7,1)==null,"前后正常帧选择、两端缺位及人工保护");
        check(ReviewRefused(()=>linked.Decide(1,SurveyDecision.Defect))&&linked.Normal(linked.At(1)),
            "正在被引用的正常帧不能变为异常或形成替换链");
        Click(6,ReviewUndo);
        check(!linked.Locked(6)&&linked.Dirty,"人工复核可逐步撤销");
        Click(6,ReviewKeep);
        string saved=await SaveReview(root,ct);
        ClearSurveyResults();await LoadReview(saved,ct);
        check(linked.Marks.SequenceEqual(surveyReview!.Marks)&&!surveyReview.Dirty&&surveySelected!.Index==6,
            "人工决定、精确供帧与定位可恢复");
        var bad=File.ReadAllBytes(saved);bad[^1]^=1;
        string damaged=Path.Combine(root,"损坏.tcsurvey");
        File.WriteAllBytes(damaged,bad);
        var data=surveyData!;string id=clip!.Id;
        check(ReviewRefused(()=>SurveyArchive.Open(damaged,data.Files,id,_=>0,ct))&&
            ReviewRefused(()=>SurveyArchive.Open(saved,data.Files.Reverse().ToArray(),id,_=>0,ct))&&
            ReviewRefused(()=>SurveyArchive.Open(saved,data.Files,id+"changed",_=>0,ct)),
            "拒绝损坏报告、序列重排和错配工程");
        var guarded=ReadGuardArchive(saved,data.Files[1..5],"",ct);
        check(guarded.Marks.SequenceEqual(linked.Marks)&&guarded.At(3).Record.Input==data.Files[3],
            "关联巡检只允许保护入口跨工作台按整段原片核验，区间偏移正确");
        var changed=SurveyArchive.Open(saved,data.Files,id,i=>i is 1 or 2?SurveyRisk.Line:0,ct).Review;
        check(changed.Suspended==2&&changed.Locked(2)&&changed.Decision(3)==SurveyDecision.Defect&&changed.Mark(4).Donor==5,
            "新增事件保护只暂停冲突决定，保留其他读数与替换");
        check(ReviewRefused(()=>SurveyArchive.CheckFiles([data.Files[0] with{Modified=1}],ct)),"素材时间变化中止交接");
        SurveyFilter.SelectedIndex=15;
        check(surveyMatches.Length==3,"单列跳过和替换清单");
        await surveyRendering;
        await Snapshot("review52-actions.png");
        var original=keys;
        await ApplyReview(ct);await editSeekTask;await editThumbTask;
        int[] expected=[0,1,1,5,5,6,7];
        int[] Actual()=>Enumerable.Range(0,film.Total).Select(i=>film.Locate(i).Frame).ToArray();
        check(inEdit&&ReferenceEquals(original,keys)&&Actual().SequenceEqual(expected),"加入剪辑按原时序输出 0 1 1 5 5 6 7");
        film.History(true);check(film.Total==0,"整份处理一次撤销");
        film.History(false);check(Actual().SequenceEqual(expected),"整份处理一次重做");
        var source=film.Sources.Single();
        var online=new EditProxy();
        for(int i=0;i<expected.Length;i++)
        {
            int j=expected[i];var pos=film.Locate(i);
            var rendered=await EditComposition.Read(online,film.Project,pos.Index,pos.Local,i,ct);
            var direct=source.Clip.Output(await source.Clip.Read(j,1280,ct),source.Keys,j,ct);
            check(rendered.Bgra.SequenceEqual(direct.Bgra),$"剪辑第 {i+1} 帧与调色后的原供帧 {j+1} 像素一致");
        }
        string project=film.Project.Save(root,ct);
        var loaded=await EditProject.Load(project,_=>{},ct);
        film.Reset(loaded);RefreshEdit();await editSeekTask;await editThumbTask;
        check(Actual().SequenceEqual(expected)&&film.Project.MainRenders().SelectMany(c=>Enumerable.Range(c.Render.Start,c.Render.Count)).SequenceEqual(expected),
            "剪辑重开后代理与回算范围一致");
        var movie=await ExportEdit(root);
        check(movie!=null,"按清单执行原片 4K 回算 "+EditNotice.Text);
        await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
        film.Reset();SetWorkspace(Workbench.Time);ResetSurvey();SurveyOpen(this,e);
        await ChooseSurvey(token=>Task.Run(()=>SurveyDirectory(still,token),token));
        SurveyFirst.Value=2;SurveyLast.Value=7;SurveyStart(this,e);
        await surveyJob!.Completion;await Task.Delay(100);
        Click(3,ReviewDefect);Click(3,ReviewSkip);
        await ApplyReview(ct);await editSeekTask;await editThumbTask;
        check(Actual().SequenceEqual(new[]{0,1,3,4,5})&&film.Sources[0].Clip.Files[0].Path==paths[1],
            "独立目录区间只生成对应源素材，首帧偏移与跳过点正确");
        check(!surveyOpen&&jobs.ActiveCount==0&&paths.All(File.Exists),"巡检复核验收完成");
    }
}
