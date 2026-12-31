using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    int[] blindIds=[];
    int blindAt,blindDelta;
    bool blindVisible,blindSaving;
    Frame? blindFrame;
    Point? blindAnchor;
    readonly List<BlindStroke> blindStrokes=[];
    int BlindId=>blindIds[blindAt];
    void BlindStartClick(object sender,RoutedEventArgs e)
    {
        if(PlayingSection||SurveyBusy||surveyReview==null||!surveyOpen||blindVisible)return;
        ClearSurveyPhoto();
        SurveyPanel.Visibility=Visibility.Collapsed;
        BlindPanel.Visibility=Visibility.Visible;
        BlindScope.SelectedIndex=0;
        blindVisible=true;
        BlindExit.Focus(FocusState.Programmatic);
        BeginBlind();
    }
    void BlindScopeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(blindVisible&&!blindSaving)BeginBlind();
    }
    void BeginBlind()
    {
        var r=surveyReview!;
        blindIds=r.BlindIndices((BlindSet)BlindScope.SelectedIndex);
        blindAt=Math.Max(0,Array.FindIndex(blindIds,i=>r.SampleAt(i)==null));
        ShowBlind();
    }
    void ShowBlind()
    {
        surveyRead.Cancel();
        blindFrame=null;blindAnchor=null;blindStrokes.Clear();
        BlindImage.Source=null;BlindInk.Children.Clear();
        BlindKind.SelectedIndex=0;
        BlindNotice.Text="记录仅写入当前复核清单。请用「保存样本」保留盲审。";
        BlindPrev.IsEnabled=BlindNext.IsEnabled=BlindPending.IsEnabled=blindIds.Length>1;
        BlindSubmit.IsEnabled=BlindEarlier.IsEnabled=BlindLater.IsEnabled=BlindDelta.IsEnabled=false;
        if(blindIds.Length==0)
        {
            BlindEmpty.Text="此范围没有可复核样本";BlindProgressText.Text="无样本";BlindViewTitle.Text=BlindDrawing.Text="";
            return;
        }
        var r=surveyReview!;
        if(r.SampleAt(BlindId) is {Origin:BlindOrigin.Reviewer} own)
        {
            BlindKind.SelectedIndex=(int)own.Kind;blindStrokes.AddRange(own.Strokes);
        }
        int marked=blindIds.Count(i=>r.SampleAt(i)?.Origin==BlindOrigin.Reviewer);
        BlindProgressText.Text=$"样本 {blindAt+1} / {blindIds.Length}     ·     已记录 {marked}";
        blindDelta=0;
        BlindEarlier.IsEnabled=BlindId>0;
        BlindLater.IsEnabled=BlindId+1<surveyData!.Files.Length;
        BlindDelta.IsEnabled=BlindEarlier.IsEnabled&&BlindLater.IsEnabled;
        if(!BlindDelta.IsEnabled)BlindDelta.IsChecked=false;
        RequestBlind();
    }
    void BlindViewClick(object sender,RoutedEventArgs e)
    {
        if(!blindVisible||blindSaving||blindIds.Length==0)return;
        blindDelta=ReferenceEquals(sender,BlindEarlier)?-1:ReferenceEquals(sender,BlindLater)?1:0;
        if(!ReferenceEquals(sender,BlindDelta))BlindDelta.IsChecked=false;
        RequestBlind();
    }
    void RequestBlind()
    {
        blindFrame=null;BlindImage.Source=null;BlindInk.Children.Clear();
        BlindSubmit.IsEnabled=false;
        BlindEmpty.Text="正在读图…";
        BlindViewTitle.Text=blindDelta<0?"前一张曝光":blindDelta>0?"后一张曝光":
            BlindDelta.IsChecked==true?"本帧增亮为白色，前帧为青色，后帧为红色":"当前曝光";
        surveyRendering=LoadBlindPicture(BlindId,blindDelta,BlindDelta.IsChecked==true,Renew(ref surveyRead));
    }
    async Task LoadBlindPicture(int id,int delta,bool difference,CancellationToken ct)
    {
        var data=surveyData!;
        try
        {
            await surveyGate.WaitAsync(ct);
            try
            {
                var f=await Task.Run(async ()=>
                {
                    async Task<Frame> Load(int i)
                    {
                        var input=data.Files[i];
                        using var hold=Landscape.Lock(input);
                        return Reader.IsRaw(input.Path)?await MeteorScan.Preview(input,8280,5512,ct):Reader.Preview(input.Path,1620,ct);
                    }
                    var image=await Load(id+delta);
                    if(!difference)return image;
                    var before=await Load(id-1);var after=await Load(id+1);
                    ct.ThrowIfCancellationRequested();
                    return BlindProof.Difference(before,image,after,1,true);
                },ct);
                if(ct.IsCancellationRequested||closed||!blindVisible||data!=surveyData||id!=BlindId)return;
                blindFrame=f;BlindImage.Source=f.ToImage();BlindEmpty.Text="";
                BlindSubmit.IsEnabled=delta==0;
                DrawBlindStrokes();
            }
            finally{surveyGate.Release();}
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested||closed)return;
            BlindEmpty.Text="此曝光读取失败，请重试或跳过。";App.Diagnostic(ex);
        }
    }
    Rect BlindBox()
    {
        if(blindFrame is not {} f)return default;
        double w=BlindImageBox.ActualWidth,h=BlindImageBox.ActualHeight,k=Math.Min(w/f.Width,h/f.Height);
        return new((w-k*f.Width)/2,(h-k*f.Height)/2,k*f.Width,k*f.Height);
    }
    void BlindTap(object sender,TappedRoutedEventArgs e)
    {
        if(!blindVisible||blindSaving||blindFrame==null||blindDelta!=0)return;
        if(BlindKind.SelectedIndex<=0){BlindNotice.Text="请先选择这条亮线的类别。";return;}
        if(blindStrokes.Count>=8){BlindNotice.Text="每帧最多标注 8 条亮线。";return;}
        var box=BlindBox();var point=e.GetPosition(BlindImageBox);
        if(box.Width<=0||box.Height<=0||!box.Contains(point))return;
        Point uv=new((point.X-box.X)/box.Width,(point.Y-box.Y)/box.Height);
        if(blindAnchor is {} from)
        {
            if(Math.Abs(from.X-uv.X)+Math.Abs(from.Y-uv.Y)<.002)return;
            bool nikon=surveyReview!.At(BlindId).Sample.Source=="NEF 14 位";
            float U(double x)=>(float)(nikon?(x*8256+12)/8280:x);
            float V(double y)=>(float)(nikon?(y*5504+4)/5512:y);
            var t=new MeteorTrail(BlindId,U(from.X),V(from.Y),U(uv.X),V(uv.Y),.005f);
            if(!blindStrokes.Any(s=>MeteorScan.SameTrace(s.Line,t)))blindStrokes.Add(new(t,(TrailKind)BlindKind.SelectedIndex));
            blindAnchor=null;
        }
        else blindAnchor=uv;
        DrawBlindStrokes();
    }
    void BlindResize(object sender,SizeChangedEventArgs e){if(blindVisible)DrawBlindStrokes();}
    void DrawBlindStrokes()
    {
        BlindInk.Children.Clear();BlindDrawing.Text="";
        if(blindFrame==null||blindDelta!=0)return;
        var b=BlindBox();
        if(blindAnchor is {} a)
        {
            var dot=new Ellipse{Width=8,Height=8,Fill=Gold};
            Canvas.SetLeft(dot,b.X+a.X*b.Width-4);Canvas.SetTop(dot,b.Y+a.Y*b.Height-4);BlindInk.Children.Add(dot);
        }
        bool nikon=surveyReview!.At(BlindId).Sample.Source=="NEF 14 位";
        double X(float x)=>b.X+(nikon?(x*8280d-12)/8256:x)*b.Width;
        double Y(float y)=>b.Y+(nikon?(y*5512d-4)/5504:y)*b.Height;
        foreach(var s in blindStrokes)
        {
            var t=s.Line;
            BlindInk.Children.Add(new Line{X1=X(t.X1),Y1=Y(t.Y1),X2=X(t.X2),Y2=Y(t.Y2),
                Stroke=reviewBlue,Opacity=.72,StrokeThickness=1.4});
        }
        BlindDrawing.Text=blindAnchor.HasValue?"请点选终点":string.Join(" · ",blindStrokes.Select(s=>SurveyReview.KindName(s.Kind)));
    }
    void BlindPop(object sender,RoutedEventArgs e)
    {
        if(blindAnchor.HasValue)blindAnchor=null;
        else if(blindStrokes.Count>0)blindStrokes.RemoveAt(blindStrokes.Count-1);
        DrawBlindStrokes();
    }
    void BlindClear(object sender,RoutedEventArgs e)
    {
        if(blindIds.Length==0||blindSaving)return;
        if(surveyReview!.SampleAt(BlindId)?.Origin==BlindOrigin.Reviewer)surveyReview.RecordBlind(BlindId,null);
        ShowBlind();
    }
    void BlindCommit(object sender,RoutedEventArgs e)
    {
        if(!blindVisible||blindSaving||!BlindSubmit.IsEnabled||blindDelta!=0||blindFrame==null||blindIds.Length==0)return;
        if(blindAnchor.HasValue){BlindNotice.Text="请补上亮线的终点，或撤回一笔。";return;}
        if(BlindKind.SelectedIndex<1){BlindNotice.Text="请选择类别或存疑。";return;}
        try
        {
            var kind=BlindVote.Aggregate((TrailKind)BlindKind.SelectedIndex,blindStrokes);
            surveyReview!.RecordBlind(BlindId,new(BlindId,kind,blindStrokes.ToArray(),BlindOrigin.Reviewer,(BlindSet)BlindScope.SelectedIndex));
            BlindNavigate(BlindPending,e);
        }
        catch(Exception ex){BlindNotice.Text=ex.Message;}
    }
    void BlindNavigate(object sender,RoutedEventArgs e)
    {
        if(blindIds.Length==0||blindSaving)return;
        int move=ReferenceEquals(sender,BlindPrev)?-1:1;
        bool missing=ReferenceEquals(sender,BlindPending);
        for(int step=1;step<=blindIds.Length;step++)
        {
            int next=(blindAt+step*move+blindIds.Length)%blindIds.Length;
            if(missing&&surveyReview!.SampleAt(blindIds[next])?.Origin==BlindOrigin.Reviewer)continue;
            blindAt=next;ShowBlind();return;
        }
        ShowBlind();BlindNotice.Text="本组已全部记录，请保存样本。退出盲审后可查看结果。";
    }
    void BlindKey(object sender,KeyRoutedEventArgs e)
    {
        if(!blindVisible||blindSaving||e.Handled||BlindKind.IsDropDownOpen||BlindScope.IsDropDownOpen)return;
        if(e.Key==VirtualKey.Escape)BlindExitClick(sender,new());
        else if(e.Key is VirtualKey.Left or VirtualKey.Right)BlindNavigate(e.Key==VirtualKey.Left?BlindPrev:BlindNext,new());
        else if(e.Key is >=VirtualKey.Number1 and <=VirtualKey.Number6)BlindKind.SelectedIndex=(int)e.Key-(int)VirtualKey.Number0;
        else if(e.Key==VirtualKey.Enter)BlindCommit(sender,new());
        else return;
        e.Handled=true;
    }
    async void BlindSaveClick(object sender,RoutedEventArgs e)
    {
        if(blindSaving||surveyReview==null||!blindVisible)return;
        blindSaving=true;BlindPanel.IsHitTestVisible=false;
        try
        {
            await ReviewOperation(async ct=>
            {
                if(await TimeFolder() is not string folder)return;
                await SaveReview(folder,ct);
                BlindNotice.Text="样本与当前巡检已另存。";
            });
            if(surveyReview.Dirty)BlindNotice.Text="未保存。请核对保存位置或原片是否变化后重试。";
        }
        finally{blindSaving=false;BlindPanel.IsHitTestVisible=true;}
    }
    void EndBlind()
    {
        blindVisible=false;surveyRead.Cancel();
        blindFrame=null;blindIds=[];blindStrokes.Clear();blindAnchor=null;
        BlindPanel.Visibility=Visibility.Collapsed;BlindImage.Source=null;BlindInk.Children.Clear();
    }
    void BlindExitClick(object sender,RoutedEventArgs e)
    {
        if(!blindVisible||blindSaving)return;
        EndBlind();
        SurveyPanel.Visibility=Visibility.Visible;
        var r=surveyReview!;
        RefreshDecision(r,surveySelected!.Index,surveySelected);
        RequestSurveyPhoto(surveySelected,false);
        BlindStart.Focus(FocusState.Programmatic);
        SurveyStatus.Text=$"人工盲审已记录 {r.ReviewerCount} 帧。点击「样本库」查看指标或复用样本。";
    }
    async void BlindReportClick(object sender,RoutedEventArgs e)
    {
        if(!surveyOpen||blindVisible||PlayingSection||SurveyBusy||surveyReview is not {} r)return;
        var info=new TextBlock{TextWrapping=TextWrapping.Wrap};
        var scope=new ComboBox{ItemsSource=new[]{"全段受检帧","后 20% 留出区间","按轨迹均衡抽样"},SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch};
        void Report()
        {
            var s=(BlindSet)Math.Max(0,scope.SelectedIndex);
            info.Text=$"人工盲审\n{r.BlindStats(BlindOrigin.Reviewer,s).Report()}\n\n"+
                (r.Samples.Any(v=>v.Origin==BlindOrigin.Assistant)?$"助手看图复核\n{r.BlindStats(BlindOrigin.Assistant,s).Report()}\n\n":"")+
                "按帧比较。存疑与未标注不入分母。留出按时间划分，排除跨界轨迹。均衡抽样和已用于调参的序列不能代表总体准确率。助手复核单列。";
        }
        Report();scope.SelectionChanged+=(_,_)=>Report();
        var content=new StackPanel{Spacing=10,Children={scope,info}};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="盲审样本库",Content=new ScrollViewer{Content=content,MaxHeight=420},
            PrimaryButtonText="导出明细…",SecondaryButtonText="合入旧样本…",CloseButtonText="关闭"};
        var action=await dialog.ShowAsync();
        if(action==ContentDialogResult.None||!surveyOpen||closed||r!=surveyReview||SurveyBusy)return;
        await ReviewOperation(async ct=>
        {
            if(action==ContentDialogResult.Primary)
            {
                if(await TimeFolder() is not string folder)return;
                var path=await Task.Run(()=>TrailReportFile.Save(folder,r,ct),ct);
                SurveyStatus.Text="已导出全段盲审明细    "+path;
                return;
            }
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".tcsurvey");
            if((await picker.PickSingleFileAsync())?.Path is not string file)return;
            var data=surveyData!;
            var old=await Task.Run(()=>SurveyArchive.Open(file,data.Files,data.Owner?.Id??"",_=>SurveyRisk.None,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(!surveyOpen||closed||surveyData!=data||surveyReview!=r)return;
            int n=r.MergeSamples(old.Review);
            RefreshDecision(r,surveySelected!.Index,surveySelected);
            SurveyStatus.Text=$"合入 {n} 条盲审样本。同来源的已有标注、当前测量与处理决定保持原样。";
        });
    }
}
