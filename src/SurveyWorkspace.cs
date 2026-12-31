using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record SurveyTakeData(StackInput[] Files,string Title,TimeClip? Owner=null,string? OriginalRoot=null,string? BoundRoot=null)
    {
        public override string ToString()=>$"{Path.GetFileName(Files[0].Path)}  –  {Path.GetFileName(Files[^1].Path)}    ·    {Files.Length} 帧";
    }
    bool surveyOpen,surveySync,surveyPicking;
    TaskCompletionSource? surveyDismissed;
    WorkItem? surveyJob;
    SurveyTakeData? surveyData;
    SurveyPoint[] surveyPoints=[],surveyMatches=[];
    SurveyPoint? surveySelected;
    int surveyUpper=12,surveyLower=36;
    CancellationTokenSource surveyPicker=new();
    bool SurveyBusy=>reviewWorking||surveyPicking||surveyJob?.Active==true;
    bool SurveyLinked=>surveyData?.Owner!=null&&ReferenceEquals(surveyData.Owner,clip)&&
        (clip!.Source!=null||TimeOriginals==surveyData.OriginalRoot);

    void RefreshSurveyEntry()
    {
        if(surveyData?.Owner!=null&&!SurveyLinked)
        {
            if(surveyReview?.Dirty==true)
            {
                TimeSurvey.Content="上次复核 · 未保存";TimeSurveyMarks.Children.Clear();
                TimeSurvey.IsEnabled=!timeBusy;return;
            }
            ResetSurvey();
        }
        TimeSurvey.IsEnabled=!timeBusy;
        TimeSurvey.Content=surveyJob?.Active==true?"画质巡检  ·  进行中":surveyPoints.Length>0?
            $"画质巡检  ·  {surveyPoints.Count(ReviewTagged)} 标记":"星空画质巡检";
    }
    void ResetSurvey()
    {
        surveyPicker.Cancel();
        if(surveyJob?.Active==true)jobs.Cancel(surveyJob);
        surveyJob=null;
        surveyTakes=[];SurveyTake.ItemsSource=null;
        SelectTake(null);
    }
    void SurveyOpen(object sender,RoutedEventArgs e)
    {
        if(!inTime||timeBusy||framingOpen||InProof||surveyOpen||closed)return;
        StopTimePlay();
        surveyDismissed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        surveyOpen=true;
        Root.AllowDrop=WorkbenchHeader.IsHitTestVisible=false;
        foreach(var owner in new UIElement[]{Root,PhotoWorkspace,TimeWorkspace,EditWorkspace})
            foreach(var key in owner.KeyboardAccelerators)key.IsEnabled=false;
        SurveyPanel.Visibility=Visibility.Visible;SurveyExit.Focus(FocusState.Programmatic);
        RefreshHistory();
        if(surveyData==null&&!SurveyBusy)
        {
            SelectTake(null);
            if(clip!=null&&(clip.Source!=null||TimeOriginals!=null||clip.Scale==1))SurveyUseCurrent(sender,e);
            else if(clip!=null)SurveyStatus.Text="点击「当前序列」核对堆栈原片目录，或单独选择原片文件夹。";
        }
        else
        {
            if(SurveyLinked&&surveyReview is {} r&&r.AddProtection(KnownSurveyRisk()))
            {
                PublishSurvey(r.Points,r,surveySelected?.Index);
                SurveyStatus.Text=$"已合并当前保护标记，{r.Suspended} 条冲突决定已停止应用。";
                return;
            }
            UpdateSurveyButtons();DrawSurveyGraph();
            if(surveySelected!=null)SelectSurvey(surveySelected);
            if(surveyData?.Owner!=null&&!SurveyLinked)
                SurveyStatus.Text="这是上一段序列尚未保存的复核清单。请先保存，或选择当前序列。";
        }
    }
    void SurveyKey(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key==VirtualKey.Space&&PlayingSection){SectionPlay(EventPlay,new());e.Handled=true;return;}
        if(e.Key==VirtualKey.Escape&&!reviewWorking){HideSurvey();e.Handled=true;}
    }
    void SurveyClose(object sender,RoutedEventArgs e)=>HideSurvey();
    void HideSurvey()
    {
        if(blindVisible)EndBlind();
        StopSection();surveyPicker.Cancel();ClearSurveyPhoto();
        surveyOpen=false;SurveyPanel.Visibility=Visibility.Collapsed;
        surveyDismissed?.TrySetResult();surveyDismissed=null;
        Root.AllowDrop=WorkbenchHeader.IsHitTestVisible=true;
        foreach(var owner in new UIElement[]{Root,PhotoWorkspace,TimeWorkspace,EditWorkspace})
            foreach(var key in owner.KeyboardAccelerators)key.IsEnabled=true;
        RefreshHistory();TimeSurvey.Focus(FocusState.Programmatic);
    }
    void UpdateSurveyButtons()
    {
        bool ready=surveyData!=null,busy=SurveyBusy||PlayingSection,results=surveyPoints.Length>0;
        SurveyCurrent.IsEnabled=clip!=null&&!busy;
        SurveyFolder.IsEnabled=!busy;
        SurveyOptions.IsEnabled=ready&&!busy;
        SurveyInclude.IsEnabled=SurveyLinked;
        SurveyTake.IsEnabled=!busy&&SurveyTake.Items.Count>1;
        SurveyRun.IsEnabled=ready&&!PlayingSection&&!reviewWorking&&!surveyPicking&&surveyJob?.State!=JobState.Stopping;
        SurveyRun.Content=surveyJob?.State==JobState.Stopping?"正在取消":surveyJob?.Active==true?"取消巡检":results?"重新巡检":"开始巡检";
        SurveyProgress.Visibility=SurveyBusy?Visibility.Visible:Visibility.Collapsed;
        SurveyProgress.IsIndeterminate=surveyPicking||reviewWorking||surveyJob?.State==JobState.Waiting;
        SurveyProgress.Value=surveyJob?.Active==true?100d*surveyJob.Count/surveyJob.Total:0;
        SurveyFilter.IsEnabled=results;
        SurveyBack.IsEnabled=SurveyNextAvailable(-1);SurveyNext.IsEnabled=SurveyNextAvailable(1);
        SurveyZoom.IsEnabled=!PlayingSection&&surveySelected is {} point&&!point.Has(SurveyFlag.Failed);
        SurveyLocate.Visibility=SurveyLinked?Visibility.Visible:Visibility.Collapsed;
        SurveyLocate.IsEnabled=SurveyLinked&&surveySelected!=null&&!timeBusy&&timeProxy==null;
        SurveyLocate.Content=timeProxy==null?"定位到延时时间线":"返回后接收新序列";
        UpdateReviewControls();
        bool SurveyNextAvailable(int delta)=>surveySelected!=null&&
            (delta<0?surveySelected!=surveyPoints[0]:surveySelected!=surveyPoints[^1]);
    }
    async void SurveyUseCurrent(object sender,RoutedEventArgs e)
    {
        if(SurveyBusy||clip is not {} current||!await MayReplaceReview())return;
        await ChooseSurvey(async ct=>
        {
            string? original=TimeOriginals;
            if(current.Source!=null||current.Scale==1&&original==null)
                return [new(current.Files,current.Source!=null?"当前序列 · 原始素材":"当前序列 · 全尺寸堆栈 TIFF",current,original)];
            if(current.Origin==null)throw new IOException("缺少堆栈原片清单");
            string? root=original??await TimeFolder();
            if(root==null)return [];
            var plan=await Task.Run(()=>current.Origin.Bind(current,root,ct),ct);
            var files=plan.Inputs.Skip(plan.Radius).Take(current.Count).ToArray();
            if(files.Length!=current.Count||!files.Select(f=>Path.GetFileName(f.Path)).SequenceEqual(current.Centers))
                throw new IOException("堆栈中心帧与原片不匹配");
            return [new(files,"当前序列 · 堆栈前的中心原片",current,original,root)];
        });
    }
    async void SurveyBrowse(object sender,RoutedEventArgs e)
    {
        if(SurveyBusy||!await MayReplaceReview())return;
        await ChooseSurvey(async ct=>await TimeFolder() is string root?
            await Task.Run(()=>SurveyDirectory(root,ct),ct):[]);
    }
    static SurveyTakeData[] SurveyDirectory(string folder,CancellationToken ct)
    {
        var entries=new Dictionary<string,FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in new DirectoryInfo(folder).EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if(Reader.Supports(f.FullName))entries[f.FullName]=f;
        }
        var groups=Landscape.Groups(entries.Keys);
        if(groups.Count==0)throw new IOException("未找到至少 3 张连续编号的 NEF 或 TIFF");
        return groups.Select(group=>new SurveyTakeData(group.Select(path=>
        {
            ct.ThrowIfCancellationRequested();
            var f=entries[path];
            return new StackInput(f.FullName,f.Length,f.LastWriteTimeUtc.Ticks);
        }).ToArray(),"独立原片 · "+Path.GetFileName(folder))).ToArray();
    }
    async Task ChooseSurvey(Func<CancellationToken,Task<SurveyTakeData[]>> load)
    {
        var ct=Renew(ref surveyPicker);
        surveyPicking=true;UpdateSurveyButtons();
        try
        {
            var choices=await load(ct);
            if(!ct.IsCancellationRequested&&surveyOpen&&choices.Length>0)
            {
                surveySync=true;
                try{SurveyTake.ItemsSource=choices.Select(s=>s.ToString()).ToArray();SurveyTake.SelectedIndex=0;}
                finally{surveySync=false;}
                surveyTakes=choices;
                SelectTake(choices[0]);
            }
        }
        catch(Exception ex){if(!ct.IsCancellationRequested)SurveyStatus.Text=ex.Message;}
        finally{surveyPicking=false;UpdateSurveyButtons();}
    }
    SurveyTakeData[] surveyTakes=[];
    async void SurveyChangeTake(object sender,SelectionChangedEventArgs e)
    {
        int i=SurveyTake.SelectedIndex;
        if(!surveyOpen||surveySync||SurveyBusy||i<0||i>=surveyTakes.Length)return;
        if(await MayReplaceReview())SelectTake(surveyTakes[i]);
        else
        {
            surveySync=true;
            try{SurveyTake.SelectedIndex=Array.IndexOf(surveyTakes,surveyData!);}
            finally{surveySync=false;}
        }
    }
    void SelectTake(SurveyTakeData? data)
    {
        surveyData=data;
        int n=data?.Files.Length??1;
        SurveyFirst.Maximum=SurveyLast.Maximum=SurveyStep.Maximum=n;
        SurveyFirst.Value=1;SurveyLast.Value=n;SurveyStep.Value=1;
        SurveyCaption.Text=data?.Title??"选择当前序列，或直接检查未导入的原片";
        SurveyStatus.Text="默认逐帧检查上方 12% 和 36% 处的天空。可在取样设置中调整范围和位置。";
        ClearSurveyResults();RefreshSurveyEntry();
    }
    void ClearSurveyResults()
    {
        SurveyCaption.Text=surveyData?.Title??"选择当前序列，或直接检查未导入的原片";
        surveyReview=null;surveyPoints=[];surveyMatches=[];surveySelected=null;
        LoadSections();
        ClearSurveyPhoto();
        SurveyStats.Text="检查星点变宽、同向拉长和背景噪声升高。";
        SurveyLabel.Text="等待巡检";SurveyWhy.Text="只标记供复查，不修改原片、评级和调色。";
        SurveyTrend.Text="星点质量变化";SurveyName.Text=SurveySource.Text=SurveyAxisStart.Text=SurveyAxisEnd.Text=SurveyTip.Text="";
        SurveyEmpty.Text=surveyData==null?"选择原片文件夹，或打开当前序列":"点击「开始巡检」分析星空";
        SurveyList.ItemsSource=SurveyFilter.ItemsSource=null;
        SurveyPriorMark.IsEnabled=SurveyAfterMark.IsEnabled=false;
        SurveyListHint.Text="";
        TimeSurveyMarks.Children.Clear();
        DrawSurveyGraph();UpdateSurveyButtons();
    }
    async void SurveyStart(object sender,RoutedEventArgs e)
    {
        if(PlayingSection)return;
        if(surveyJob?.Active==true){jobs.Cancel(surveyJob);UpdateSurveyButtons();return;}
        if(surveyData is not {} data||SurveyBusy||!await MayReplaceReview())return;
        int Num(NumberBox box)=>double.IsFinite(box.Value)?(int)Math.Round(box.Value):0;
        int first=Num(SurveyFirst)-1,last=Num(SurveyLast)-1,step=Num(SurveyStep);
        if(first<0||first>last||last>=data.Files.Length||step<=0)
        {SurveyStatus.Text="请检查起止帧与步长。";return;}
        int[] extra=SurveyLinked&&SurveyInclude.IsChecked==true?
            keys.EveryKey().ToArray():[];
        var indices=SurveyAnalysis.Indices(first,last,step,extra);
        var (upper,lower)=SurveyBands.SelectedIndex switch{1=>(9,28),2=>(26,56),_=>(12,36)};
        SubmitSurvey(data,indices,upper,lower);
    }
    void SubmitSurvey(SurveyTakeData data,int[] indices,int upper,int lower)
    {
        if(SurveyBusy||!ReferenceEquals(data,surveyData)||closed||jobs.Closing)return;
        ClearSurveyResults();
        surveyUpper=upper;surveyLower=lower;
        SurveyEmpty.Text="正在取样…";SurveyStatus.Text="任务已加入队列。返回延时摄影后会继续巡检。";
        var job=jobs.Submit("星空画质巡检",data.ToString(),indices.Length*2,async item=>
        {
            IProgress<(int Count,string File)> progress=new Progress<(int Count,string File)>(value=>
            {
                if(item!=surveyJob||item.State!=JobState.Running||closed)return;
                item.Report(value.File,value.Count);
                SurveyStatus.Text=$"巡检   {value.Count*100/item.Total}%   ·   {value.File}    返回延时摄影后会继续运行";
                UpdateSurveyButtons();
            });
            var records=await SurveyScan.Run(data.Files,indices,upper,lower,(n,r)=>
                progress.Report((n,Path.GetFileName(r.Input.Path))),item.Token);
            var events=await SurveyEvents.Inspect(data.Files,records,(n,total)=>
                progress.Report((indices.Length+(int)((long)n*indices.Length/total),$"亮线与短时光照   {n} / {total}")),item.Token);
            var points=await Task.Run(()=>SurveyAnalysis.Analyze(records,item.Token),item.Token);
            item.Token.ThrowIfCancellationRequested();
            if(item!=surveyJob||!ReferenceEquals(data,surveyData)||closed)return;
            var known=KnownSurveyRisk();
            PublishSurvey(points,new SurveyReview(points,events.Select(s=>s with{Risk=s.Risk|known(s.Index)}).ToArray()));
            item.Report($"检查 {points.Length} 帧 · {points.Count(ReviewTagged)} 个标记",item.Total);
        },retry:()=>{if(surveyReview==null)SubmitSurvey(data,indices,upper,lower);});
        surveyJob=job;
        _=FinishSurvey(job);
        UpdateSurveyButtons();RefreshSurveyEntry();
    }
    async Task FinishSurvey(WorkItem job)
    {
        await job.Completion;
        if(surveyJob!=job||closed)return;
        if(job.State!=JobState.Done)
        {
            ClearSurveyResults();
            SurveyStatus.Text=job.Detail;SurveyEmpty.Text=job.State==JobState.Cancelled?"已取消巡检":"巡检未完成";
        }
        UpdateSurveyButtons();RefreshSurveyEntry();
    }
}
