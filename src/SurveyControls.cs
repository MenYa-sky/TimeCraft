using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    SurveyReview? surveyReview;
    bool reviewWorking,reviewRefreshing;
    WorkItem? reviewPrepare;
    readonly SolidColorBrush reviewBlue=Brush(121,196,242),reviewGreen=Brush(115,207,187);
    bool ReviewTagged(SurveyPoint p)=>surveyReview?.Tagged(p)??p.Flags!=0;
    string ReviewLabel(SurveyPoint p)=>surveyReview?.Describe(p)??p.Status;
    SolidColorBrush ReviewColor(SurveyPoint p)=>surveyReview?.Locked(p.Index)==true?reviewBlue:
        surveyReview?.Decision(p.Index) switch
        {
            SurveyDecision.Normal=>reviewGreen,
            SurveyDecision.Skip or SurveyDecision.Replace or SurveyDecision.Defect=>SurveyRed,
            _=>p.Has(SurveyPoint.Alerts)?SurveyRed:p.Flags!=0?Gold:reviewGreen
        };

    Func<int,SurveyRisk> KnownSurveyRisk()
    {
        var source=SurveyLinked?clip:null;
        var layers=source==null?null:keys.Light?.Layers;
        var pins=source==null?null:keys.Light?.GlobalPins;
        return i=>
        {
            var risk=source?.MeteorProtected(i)==true?SurveyRisk.Line:SurveyRisk.None;
            if(pins?[i]>0)risk|=pins[i]==3?SurveyRisk.Pulse:SurveyRisk.Line;
            if(layers!=null)
            {
                var sky=layers.Sky;var land=layers.Ground;
                int flags=sky.Events[i]|land.Events[i];
                if((flags&LightBand.Line)!=0)risk|=SurveyRisk.Line;
                if((flags&LightBand.Pulse)!=0||sky.Manual[i]!=0&&land.Manual[i]!=0)risk|=SurveyRisk.Pulse;
                else if(sky.Manual[i]!=0||land.Manual[i]!=0)risk|=SurveyRisk.Unknown;
            }
            return risk;
        };
    }
    void UpdateReviewControls()
    {
        var r=surveyReview;
        bool ready=r!=null&&surveySelected!=null&&!SurveyBusy;
        bool loaded=ready&&!PlayingSection;
        UpdateSectionControls(ready);
        UpdateTrailControls(loaded);
        int i=surveySelected?.Index??-1;
        bool locked=loaded&&r!.Locked(i);
        var mark=loaded?r!.Decision(i):SurveyDecision.Pending;
        bool allow=loaded&&!locked&&mark==SurveyDecision.Defect;
        ReviewLoad.IsEnabled=surveyData!=null&&!SurveyBusy&&!PlayingSection;
        ReviewSave.IsEnabled=BlindStart.IsEnabled=BlindReport.IsEnabled=loaded;
        ReviewSave.Content=r?.Dirty==true?"保存巡检 *":"保存巡检…";
        ReviewCompare.IsEnabled=loaded&&!surveySelected!.Has(SurveyFlag.Failed);
        ReviewNormal.IsEnabled=loaded&&!locked&&mark!=SurveyDecision.Normal;
        ReviewDefect.IsEnabled=loaded&&!locked&&mark!=SurveyDecision.Defect;
        ReviewKeep.IsEnabled=loaded&&mark!=SurveyDecision.Keep;
        ReviewReset.IsEnabled=loaded&&mark!=SurveyDecision.Pending;
        ReviewUndo.IsEnabled=loaded&&r!.CanUndo;
        ReviewSkip.IsEnabled=allow;
        var before=allow?r!.Neighbour(i,-1):null;
        var after=allow?r!.Neighbour(i,1):null;
        ReviewPrevious.IsEnabled=before!=null;ReviewFollowing.IsEnabled=after!=null;
        ToolTipService.SetToolTip(ReviewPrevious,before?.Name??"需先确认异常，且前方有正常受检帧");
        ToolTipService.SetToolTip(ReviewFollowing,after?.Name??"需先确认异常，且后方有正常受检帧");
        bool different=surveyData?.Owner!=null&&!SurveyLinked;
        if(different)SurveyRun.IsEnabled=false;
        ReviewProtect.IsEnabled=loaded&&!different&&!timeBusy&&!StackLocked&&timeProxy==null;
        ReviewApply.IsEnabled=reviewPrepare?.Active==true||loaded&&!different&&!editBusy&&!timeBusy&&timeProxy==null;
        ReviewApply.Content=reviewPrepare?.Active==true?"取消生成代理":"处理后加入剪辑…";
        SurveyExit.IsEnabled=!reviewWorking;
        SurveyLocate.IsEnabled=loaded&&SurveyLinked&&!timeBusy&&timeProxy==null;
        if(PlayingSection)SurveyListHint.Text="正在逐帧回看，暂停后可分类或处理。";
        if(!loaded)return;
        var changes=r!.Marks;
        int skips=changes.Count(m=>m.Decision==SurveyDecision.Skip);
        int swaps=changes.Count(m=>m.Decision==SurveyDecision.Replace);
        SurveyListHint.Text=$"筛选 {surveyMatches.Length}    已分类 {r.LabelCount}    跳过 {skips}    替换 {swaps}"+
            (locked?"\n此帧受保护，不可跳过、替换或借用。":mark==SurveyDecision.Pending?"\n先确认异常，再选择跳过或替换。":"");
    }

    async Task<bool> MayReplaceReview()
    {
        if(surveyReview?.Dirty!=true)return true;
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="当前复核标记尚未保存",
            Content="更换巡检结果会清除当前复核清单。可先返回，使用「保存巡检」保留它。",
            PrimaryButtonText="放弃本次标记",CloseButtonText="返回",DefaultButton=ContentDialogButton.Close};
        return await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed;
    }
    void ReviewMarkClick(object sender,RoutedEventArgs e)
    {
        if(PlayingSection||SurveyBusy||surveyReview is not {} r||surveySelected is not {} point)return;
        try
        {
            int index=point.Index;
            if(ReferenceEquals(sender,ReviewUndo))
            {
                if(!r.CanUndo)return;
                index=r.Undo();
            }
            else
            {
                int direction=ReferenceEquals(sender,ReviewPrevious)?-1:ReferenceEquals(sender,ReviewFollowing)?1:0;
                var action=direction!=0?SurveyDecision.Replace:ReferenceEquals(sender,ReviewNormal)?SurveyDecision.Normal:
                    ReferenceEquals(sender,ReviewDefect)?SurveyDecision.Defect:ReferenceEquals(sender,ReviewKeep)?SurveyDecision.Keep:
                    ReferenceEquals(sender,ReviewSkip)?SurveyDecision.Skip:SurveyDecision.Pending;
                r.Decide(index,action,direction==0?-1:r.Neighbour(index,direction)?.Index??-1);
            }
            RefreshDecision(r,index,point);
            SurveyStatus.Text=$"第 {index+1} 帧   ·   {r.Describe(r.At(index))}    仅修改清单。保存巡检可继续复核，加入剪辑后生效。";
        }
        catch(Exception ex){SurveyStatus.Text=ex.Message;}
    }
    void RefreshDecision(SurveyReview r,int index,SurveyPoint point)
    {
        LoadSections();
        reviewRefreshing=index==point.Index;
        try
        {
            int filter=SurveyFilter.SelectedIndex;
            surveySync=true;
            try
            {
                var labels=SurveyFilter.Items.Cast<string>().ToArray();
                labels[0]=$"所有标记    {r.Points.Count(ReviewTagged)}";
                SurveyFilter.ItemsSource=labels;SurveyFilter.SelectedIndex=filter;
            }
            finally{surveySync=false;}
            FilterSurvey();SelectSurvey(r.At(index));DrawSurveyGraph();DrawSurveyMarks();RefreshSurveyEntry();
        }
        finally{reviewRefreshing=false;}
    }

    Task reviewPending=Task.CompletedTask;
    Task ReviewOperation(Func<CancellationToken,Task> task)
    {
        if(PlayingSection||reviewWorking||!surveyOpen)return Task.CompletedTask;
        return reviewPending=RunReviewOperation(task);
    }
    async Task RunReviewOperation(Func<CancellationToken,Task> task)
    {
        if(reviewWorking||!surveyOpen)return;
        reviewWorking=true;UpdateSurveyButtons();
        var ct=Renew(ref surveyPicker);
        try{await task(ct);}
        catch(OperationCanceledException){if(!closed&&surveyOpen)SurveyStatus.Text="已取消，原片和已有剪辑保持不变。";}
        catch(Exception ex){if(!closed&&surveyOpen)SurveyStatus.Text=ex.Message;}
        finally
        {
            reviewWorking=false;reviewPrepare=null;
            if(!closed)UpdateSurveyButtons();
        }
    }
    async void ReviewSaveClick(object sender,RoutedEventArgs e)
    {
        if(SurveyBusy||surveyReview==null)return;
        await ReviewOperation(async ct=>
        {
            if(await TimeFolder() is not string folder)return;
            await SaveReview(folder,ct);
        });
    }
    async Task<string> SaveReview(string folder,CancellationToken ct)
    {
        var data=surveyData!;var r=surveyReview!;
        int selected=surveySelected!.Index,upper=surveyUpper,lower=surveyLower;
        SurveyStatus.Text="正在核对原片清单并保存…";
        string path=await Task.Run(()=>SurveyArchive.Save(folder,data.Files,data.Owner?.Id??"",r,upper,lower,selected,ct),ct);
        if(r==surveyReview&&!ct.IsCancellationRequested)
        {
            r.Saved();UpdateReviewControls();
            SurveyStatus.Text=$"巡检与复核清单已保存    {path}";
            ToolTipService.SetToolTip(SurveyStatus,path);
        }
        return path;
    }
    async void ReviewLoadClick(object sender,RoutedEventArgs e)
    {
        if(SurveyBusy||surveyData==null||!await MayReplaceReview())return;
        await ReviewOperation(async ct=>
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".tcsurvey");
            if((await picker.PickSingleFileAsync())?.Path is string path)await LoadReview(path,ct);
        });
    }
    async Task LoadReview(string path,CancellationToken ct)
    {
        var data=surveyData!;
        var known=KnownSurveyRisk();
        SurveyStatus.Text="正在检查巡检文件和原片清单…";
        var (review,upper,lower,selected)=await Task.Run(()=>SurveyArchive.Open(path,data.Files,data.Owner?.Id??"",known,ct),ct);
        ct.ThrowIfCancellationRequested();
        if(data!=surveyData||closed||!surveyOpen)return;
        ClearSurveyResults();
        surveyUpper=upper;surveyLower=lower;
        SurveyBands.SelectedIndex=upper switch{9=>1,26=>2,_=>0};
        SurveyFirst.Value=review.Points[0].Index+1;SurveyLast.Value=review.Points[^1].Index+1;
        SurveyStep.Value=1;
        PublishSurvey(review.Points,review,selected);
        RefreshSurveyEntry();UpdateReviewControls();
        SurveyStatus.Text=$"已复用 {review.Points.Length} 帧及 {review.Marks.Length} 条人工记录，无需重新分析。重新巡检默认逐帧取样。";
        if(review.Suspended>0)SurveyStatus.Text=$"已复用巡检。新增事件保护使 {review.Suspended} 条跳过或替换失效，已保留原帧，请复核后另存。";
        else if(review.Events.Any(x=>x.Trail!=null&&x.Trace==null))
            SurveyStatus.Text="已打开旧版清单，原有标记和保护均保留。亮线缺少亮度剖面，重新巡检可补齐。";
    }
}
