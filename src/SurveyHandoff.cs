using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async void ReviewApplyClick(object sender,RoutedEventArgs e)
    {
        if(reviewPrepare?.Active==true){jobs.Cancel(reviewPrepare);return;}
        if(SurveyBusy||surveyReview is not {} r||surveyData is not {} data||editBusy||timeBusy)return;
        await ReviewOperation(async ct=>
        {
            int first=SurveyLinked?0:r.Points[0].Index;
            int end=SurveyLinked?data.Files.Length:r.Points[^1].Index+1;
            var spans=r.Plan(first,end);
            int skip=r.Marks.Count(m=>m.Decision==SurveyDecision.Skip);
            int replace=r.Marks.Count(m=>m.Decision==SurveyDecision.Replace);
            string source=SurveyLinked?"当前序列整段，沿用原调色、去闪和堆栈。":"独立原片的巡检区间，先生成剪辑代理。";
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="将处理结果追加到剪辑时间线？",
                Content=$"{source}\n第 {first+1}–{end} 帧   ·   跳过 {skip} 帧   ·   替换 {replace} 帧\n"+
                    $"输出 {spans.Sum(s=>s.End-s.First)} 帧。未检查的区间内帧保持原样。替换会重复使用所选正常帧的成像和调色。\n\n"+
                    "本次追加可在剪辑中一次撤销。原时间线和原片保持不变。要保留复核标记，请另存巡检文件。",
                PrimaryButtonText="追加到剪辑",CloseButtonText="返回复核",DefaultButton=ContentDialogButton.Close};
            if(await dialog.ShowAsync()==ContentDialogResult.Primary)await ApplyReview(ct);
        });
    }
    async Task ApplyReview(CancellationToken ct)
    {
        var data=surveyData!;var r=surveyReview!;
        bool linked=SurveyLinked;
        if(data.Owner!=null&&!linked)throw new IOException("当前序列已切换，请重新打开巡检");
        int first=linked?0:r.Points[0].Index;
        int end=linked?data.Files.Length:r.Points[^1].Index+1;
        var spans=r.Plan(first,end);
        var snapshot=film.Project;
        var recipe=keys;
        var active=clip;
        var inputColor=!linked&&Reader.IsRaw(data.Files[first].Path)?sequenceColor:null;
        long session=film.Session;
        EditSource source;
        SurveyStatus.Text="正在核对源文件和处理清单…";
        await Task.Run(()=>SurveyArchive.CheckFiles(data.Files,ct),ct);
        ct.ThrowIfCancellationRequested();
        if(linked)
        {
            var known=KnownSurveyRisk();
            if(r.Marks.Any(m=>(m.Decision is SurveyDecision.Skip or SurveyDecision.Replace)&&
                (known(m.Index)!=0||m.Donor>=0&&known(m.Donor)!=0)))
                throw new InvalidDataException("事件保护已更新，请先还原受影响的处理决定");
            source=new(data.Owner!,recipe.Snapshot(),data.BoundRoot??TimeOriginals);
        }
        else
        {
            if(end-first<3)throw new InvalidOperationException("独立原片交接需要至少三张连续原片");
            if(jobs.Paused)throw new InvalidOperationException("任务中心已暂停，请先恢复队列");
            TimeClip? raw=null;LightCurve? light=null;
            var job=reviewPrepare=QueueProxy(data.Files[first..end],(movie,curve)=>{raw=movie;light=curve;},"  ·  巡检处理",inputColor);
            UpdateSurveyButtons();
            SurveyStatus.Text=$"任务 #{job.Number} 正在为 {end-first} 张原片准备代理，完成后追加到剪辑。";
            await job.Completion;
            ct.ThrowIfCancellationRequested();
            if(job.State==JobState.Cancelled)throw new OperationCanceledException();
            if(job.State!=JobState.Done||raw?.Source==null||light==null)throw new IOException(job.Detail);
            var grading=TimeKeys.Create(raw.Id).WithLight(light) with{Version=3,Mask=raw.Source.AutoMask,ContentId=raw.Source.ContentId};
            source=new(raw,grading,null);
        }
        if(closed||!surveyOpen||!inTime||projectCommand||closePrompt||!ReferenceEquals(data,surveyData)||
            !ReferenceEquals(r,surveyReview)||!ReferenceEquals(snapshot,film.Project)||session!=film.Session||
            !ReferenceEquals(active,clip)||!ReferenceEquals(recipe,keys)||linked&&!SurveyLinked||editBusy||timeBusy)
            throw new InvalidOperationException("序列或工程已变更，未追加剪辑");
        ct.ThrowIfCancellationRequested();
        film.AppendSurvey(source,spans,first);
        if(linked){editBound=source;timeTransferred=true;timeSaveEpoch++;timeHistory.EndGroup();}
        source.Clip.Source?.ReleasePreviews();
        HideSurvey();SetWorkspace(Workbench.Edit);
        EditMessage($"已追加 {spans.Sum(s=>s.End-s.First)} 帧，保留所有受保护的原片。可一次撤销本次追加。");
    }
}
