using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    enum StackViewMode { Before, After, Compare, Mask }
    StackViewMode stackMode=StackViewMode.Mask;
    StackInput? centerInput;
    StackInput[] stackFiles=[];
    Develop? stackEngine;
    CancellationTokenSource stackJob=new(), stackThumbs=new();
    Task inputTask=Task.CompletedTask;
    WriteableBitmap? beforeStack,afterStack,smallBefore,smallAfter;
    byte[]? stackRgb;
    int singleKept;
    int[] autoLine=[],skyLine=[];
    enum Workbench { Photo, Stack, Time, Edit, Library }
    bool inEdit=>workspace==Workbench.Edit;
    Workbench workspace;
    bool stacking=>workspace==Workbench.Stack;
    bool inTime=>workspace==Workbench.Time;
    bool stackBusy,stackSaving;
    string stackError="",stackLog="";
    int SkyN=>(int)SkyRadius.Value;
    int LandN=>(int)GroundRadius.Value;
    int Radius=>Math.Max(SkyN,LandN);
    bool Drawing=>StackPen.IsChecked==true;
    WorkItem? stackItem;
    bool StackLocked=>stackSaving||stackBusy||stackItem!=null&&(!batchMode||stackItem.State!=JobState.Waiting);
    void CancelStack()
    {
        if(stackItem!=null&&(!stackBusy||stackItem.State!=JobState.Waiting))jobs.Cancel(stackItem);
        else stackJob.Cancel();
    }
    void BindStack(WorkItem item)
    {
        stackItem=item;
        item.Release=()=>{
            if(stackItem!=item)return;
            stackItem=null;
            if(closed)return;
            if(item.Clock.ElapsedTicks==0)StackState.Text="已取消排队";
            StackControls();
        };
    }
    readonly Dictionary<int,TextBlock> inputChecks=[];

    void CloseStack()
    {
        // A mode change or project restore must unbind the old job before
        // updating batchMode, even if the new view is a single photo.
        if(stackItem?.State==JobState.Waiting)stackItem=null;
        ClearTrails();
        ReleaseCompare();stackJob.Cancel();stackThumbs.Cancel();batchRead.Cancel();stackEngine?.Dispose();stackEngine=null;
    }
    async void SwitchTab(object sender,RoutedEventArgs e)
    {
        if(librarySending)return;
        if(ReferenceEquals(sender,LibraryTab)){SetWorkspace(Workbench.Library);return;}
        if(ReferenceEquals(sender,EditTab)){SetWorkspace(Workbench.Edit);return;}
        if(ReferenceEquals(sender,TimeTab)){SetWorkspace(Workbench.Time);return;}
        bool next=ReferenceEquals(sender,StackTab);
        if(workspace==(next?Workbench.Stack:Workbench.Photo))return;
        SetWorkspace(next);
        if(next && !batchMode && centerInput==null && source!=null && Reader.IsRaw(source))await SelectCenter(source);
    }
    void SetWorkspace(bool next)=>SetWorkspace(next?Workbench.Stack:Workbench.Photo);
    void SetWorkspace(Workbench next)
    {
        if(next==workspace)return;
        FinishHistoryGesture();CurrentActions.EndGroup();
        if(stacking){ReleaseCompare();StackA.Source=null;}
        if(inLibrary)LeaveLibrary();
        if(workspace==Workbench.Photo){CancelPhotoGesture();ClearClips();}
        if(inEdit)LeaveEdit();
        if(inTime)LeaveTime();
        workspace=next;
        LayoutStudio();
        if(CachePanel.Visibility==Visibility.Visible)UpdateCacheForecast();
        RefreshDeskTabs();
        LibraryWorkspace.Visibility=inLibrary?Visibility.Visible:Visibility.Collapsed;
        EditWorkspace.Visibility=EditBackend.Visibility=inEdit?Visibility.Visible:Visibility.Collapsed;
        PhotoWorkspace.Visibility=PhotoFilm.Visibility=Backend.Visibility=next==Workbench.Photo?Visibility.Visible:Visibility.Collapsed;
        StackWorkspace.Visibility=StackBackend.Visibility=stacking?Visibility.Visible:Visibility.Collapsed;
        TimeWorkspace.Visibility=TimeBackend.Visibility=inTime?Visibility.Visible:Visibility.Collapsed;
        if(stacking){StackControls();DrawStack();RefreshTracks();}
        else if(inTime)EnterTime();
        else if(inEdit)EnterEdit();
        else if(inLibrary)EnterLibrary();
        else Draw();
        RefreshHistory();
    }
    void StackShortcut(VirtualKey key,VirtualKeyModifiers mods)
    {
        if(mods!=VirtualKeyModifiers.Control)return;
        if(key==VirtualKey.O)PickStack(this,new RoutedEventArgs());
        if(key==VirtualKey.Number0)StackScaleClick(StackFit,new RoutedEventArgs());
        if(key==VirtualKey.Number1)StackScaleClick(StackOne,new RoutedEventArgs());
        if(key==VirtualKey.Enter && StartStack.IsEnabled)RunStack(this,new RoutedEventArgs());
    }
    async void PickStack(object sender,RoutedEventArgs e)
    {
        if(StackLocked)return;
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".nef");
            if(batchMode)
            {
                var selected=await picker.PickMultipleFilesAsync();
                if(selected.Count>0)await SelectBatch(selected.Select(f=>f.Path).ToArray());
                return;
            }
            if((await picker.PickSingleFileAsync())?.Path is string file && !closed && !StackLocked)
                await SelectCenter(file);
        }
        catch(Exception ex){if(!closed)StackMessage(ex.Message);}
    }
    void StackMessage(string message="")
    {
        StackTipText.Text=message;
        StackTip.Visibility=message.Length==0?Visibility.Collapsed:Visibility.Visible;
    }
    void StackControls()
    {
        RefreshHistory();
        bool has=beforeStack!=null,done=afterStack!=null;
        CenterButton.IsEnabled=SkyRadius.IsEnabled=GroundRadius.IsEnabled=Feather.IsEnabled=StackCpu.IsEnabled=StackColorButton.IsEnabled=StackFiles.IsHitTestVisible=!StackLocked;
        StackOriginal.IsEnabled=StackMask.IsEnabled=has;
        StackPen.IsEnabled=ResetLine.IsEnabled=has&&!StackLocked;
        StackOutput.IsEnabled=StackCompare.IsEnabled=done;
        StartStack.IsEnabled=!stackSaving && (stackBusy || (has && Radius>0 && stackFiles.Length==2*Radius+1));
        StartStack.Content=stackItem?.State==JobState.Waiting?"取消排队":stackBusy||stackItem!=null?"取消计算":"生成堆栈照片";
        ExportStack.IsEnabled=!StackLocked && done && stackRgb!=null;
        StackWelcome.Visibility=!has&&!stackBusy?Visibility.Visible:Visibility.Collapsed;
        string Description(int r,string method)=>r==0?"关闭  ·  仅使用中心帧":$"前后各 {r} 张  ·  {method}";
        SkyTotal.Text=$"{2*SkyN+1} 张";GroundTotal.Text=$"{2*LandN+1} 张";
        SkyDescription.Text=Description(SkyN,"星点对齐加权");
        GroundDescription.Text=Description(LandN,"固定机位 · 运动保护");
        FeatherLabel.Text=$"{Feather.Value:0} px";
        BatchControls();StackDeskControls();
        TrailImport.IsEnabled=FindTrails.IsEnabled=has&&!StackLocked&&SkyN>0&&(batchMode?BatchCount>0:stackFiles.Length==2*Radius+1);
        TrailReview.Visibility=!StackLocked&&SkyN>0&&candidates.Length>0?Visibility.Visible:Visibility.Collapsed;
        TrailSummary.Visibility=SkyN>0?Visibility.Visible:Visibility.Collapsed;
        if(candidates.Length>0&&beforeStack!=null)TrailStatus();
        Highlight(StackOriginal,stackMode==StackViewMode.Before);
        Highlight(StackOutput,stackMode==StackViewMode.After);
        Highlight(StackCompare,stackMode==StackViewMode.Compare);
        Highlight(StackMask,stackMode==StackViewMode.Mask);
    }
    void InvalidateResult()
    {
        // A pending batch owns a frozen plan. Changing the selection detaches
        // that plan from the editor, but leaves it in the queue.
        if(batchMode&&stackItem?.State==JobState.Waiting)stackItem=null;
        ReleaseCompare();batchRead.Cancel();batchResult=null;retryFolder=null;batchRadii=null;reducedFrames=[];
        singleKept=0;stackRgb=null;StackB.Source=null;afterStack=smallAfter=null;
        StackStats.Text="";StackBar.Value=0;
        foreach(var (k,check) in inputChecks)if(k!=0)check.Text="";
        if(stackMode is StackViewMode.After or StackViewMode.Compare)stackMode=StackViewMode.Mask;
        if(beforeStack!=null)StackState.Text="检查天地分界后开始堆栈";
    }
    string[]? stackLimit;
    sealed record StackGuide(StackInput Input,StackedFrame Result,Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap Preview,
        Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? Small);
    async Task SelectCenter(string file,StackInput[]? savedInputs=null,string[]? limit=null,StackGuide? prepared=null)
    {
        if(StackLocked||closed)return;
        if(!Reader.IsRaw(file)){StackMessage("请选择一张 NEF 作为中心帧");return;}
        CloseStack();stackHistory.Clear();
        stackLimit=limit;
        var token=Renew(ref stackJob);
        stackBusy=true;stackError=stackLog="";stackMode=StackViewMode.Mask;
        StackA.Source=null;beforeStack=smallBefore=null;centerInput=null;
        StackPen.IsChecked=false;autoLine=skyLine=[];InvalidateResult();
        StackState.Text="正在显影中心帧…";StackBar.IsIndeterminate=true;
        CenterLabel.Text=Path.GetFileName(file);CenterInfo.Text="正在读取拍摄信息";
        MaskType.Text="自动估计";StackMessage();StackControls();DrawStack();
        StackFiles.Children.Clear();stackFiles=[];RefreshTracks();
        try
        {
            var input=prepared?.Input??await Task.Run(()=>StackInput.Read(file),token);
            token.ThrowIfCancellationRequested();
            centerInput=input;
            inputTask=batchMode?ShowBatchInputs():RefreshInputs(savedInputs);
            StackedFrame result;
            if(prepared==null)
            {
                var worker=stackEngine=new Develop(input.Path);
                bool cpu=StackCpu.IsChecked==true;
                result=await Task.Run(()=>worker.StackAsync(null,cpu,_=>{},token),token);
            }
            else result=prepared.Result;
            token.ThrowIfCancellationRequested();
            stackLog=result.Log;
            autoLine=result.Ridge!;skyLine=(int[])autoLine.Clone();
            beforeStack=prepared?.Preview??result.Frame.ToImage();smallBefore=prepared==null?result.Small?.ToImage():prepared.Small;
            CenterInfo.Text=result.Summary;
            stackX=stackY=stackZoom=0;stackSplit=.5;
            StackState.Text="检查天地分界后开始堆栈";
        }
        catch(Exception ex)
        {
            stackEngine?.Dispose();stackEngine=null;centerInput=null;stackThumbs.Cancel();
            if(closed)return;
            CenterInfo.Text="未载入";StackState.Text=token.IsCancellationRequested?"已取消":"中心帧不可用";
            if(!token.IsCancellationRequested)StackMessage(stackError=ex.Message);
        }
        finally
        {
            stackBusy=false;
            if(!closed){StackBar.IsIndeterminate=false;StackControls();DrawStack();}
        }
    }
    async Task RefreshInputs(StackInput[]? savedInputs=null)
    {
        ClearTrails();
        var token=Renew(ref stackThumbs);
        var input=centerInput;
        int r=Radius;
        stackFiles=[];inputChecks.Clear();StackFiles.Children.Clear();
        StackCount.Text="正在检查取帧范围…";RefreshTracks();StackControls();
        if(input==null)return;
        try
        {
            if(stackLimit is {} allowed)
            {
                int position=Array.FindIndex(allowed,p=>Library.Paths.Equals(p,input.Path));
                if(position<r||position+r>=allowed.Length)
                    throw new IOException("当前窗口超出素材库选区，请缩小半径或重新选片");
            }
            var frames=savedInputs;
            if(frames==null)
            {
                resolvingStillInputs++;
                try{frames=await Task.Run(()=>StackInput.Window(input.Path,r),token);}
                finally{resolvingStillInputs--;}
            }
            token.ThrowIfCancellationRequested();
            if(frames.Length!=2*r+1)
                throw new IOException("取帧范围不完整");
            if(frames[r]!=input)throw new IOException("中心帧已变化，请重新选择");
            stackFiles=frames;
            StackCount.Text=$"连续 {frames.Length} 张   ·   按编号排列";
            var thumbs=new List<(Image,string)>();
            for(int j=0;j<frames.Length;j++)
            {
                string file=frames[j].Path;int k=j-r;
                var thumb=new Image{Width=48,Height=35,Stretch=Stretch.UniformToFill};
                var info=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Spacing=1};
                info.Children.Add(new TextBlock{Text=Path.GetFileName(file),FontSize=12,Foreground=k==0?Gold:WhiteText,
                    TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=115});
                var check=new TextBlock{FontSize=11,Text=k==0?"◉  中心帧":"",Foreground=k==0?Gold:Brush(113,203,187)};
                inputChecks[k]=check;info.Children.Add(check);
                var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};
                row.Children.Add(thumb);row.Children.Add(info);
                var button=new Button{Content=row,Padding=new Thickness(7,5,4,5),BorderThickness=new Thickness(3,0,0,0),
                    HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Left,
                    Background=k==0?Brush(69,57,44):Brush(32,35,39),BorderBrush=k==0?Gold:Brush(32,35,39)};
                ToolTipService.SetToolTip(button,"设为中心帧  ·  "+Path.GetFileName(file));
                button.Click+=async(_,_)=>{if(k!=0)await SelectCenter(file,limit:stackLimit);};
                StackFiles.Children.Add(button);thumbs.Add((thumb,file));
            }
            StackMessage(r==0?"请至少为一侧选取邻帧":"");RefreshTracks();StackControls();
            InputsScroll.ChangeView(null,Math.Max(0,(r+.5)*47-InputsScroll.ViewportHeight/2),null,true);
            foreach(var (thumb,file) in thumbs)
            {
                try
                {
                    var frame=await Task.Run(()=>Reader.Preview(file,160,token),token);
                    token.ThrowIfCancellationRequested();thumb.Source=frame.ToImage();
                }
                catch(Exception) when(!token.IsCancellationRequested){ToolTipService.SetToolTip(thumb,"缩略图不可用");}
            }
        }
        catch(Exception ex)
        {
            if(token.IsCancellationRequested)return;
            StackCount.Text="取帧范围不完整";StackMessage(ex.Message);StackControls();
        }
    }
    void RefreshTracks()
    {
        if(batchMode){BatchTracks();return;}
        int r=Radius;
        bool ok=stackFiles.Length==r*2+1;
        string Label(int i)=>Path.GetFileNameWithoutExtension(stackFiles[i].Path);
        RangeLabel.Text=ok?$"{Label(0)}  —  {Label(2*r)}      ·      中心帧  {Label(r)}":"请选择编号连续的 NEF 序列";
        void Track(int n,TextBlock title,Border bar,TextBlock text,string name)
        {
            title.Text=$"{name}     {n*2+1} 张";
            double pad=Math.Max(0,Root.ActualWidth-153)*(r-n)/(r*2+1);
            bar.Margin=new Thickness(pad,0,pad,0);
            bar.Visibility=ok?Visibility.Visible:Visibility.Collapsed;
            text.Text=!ok?"":n==0?"中心":$"{Label(r-n)}   —   {Label(r+n)}";
        }
        Track(SkyN,SkyTrackLabel,SkyTrack,SkySpan,"天空");
        Track(LandN,GroundTrackLabel,GroundTrack,GroundSpan,"地景");
        if(singleKept>0&&singleKept<2*LandN+1)GroundTrackLabel.Text=$"地景  {2*LandN+1} → {singleKept} 张";
    }
    void StackChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!ready||StackLocked||restoringStack)return;
        string label=ReferenceEquals(sender,SkyRadius)?"天空堆栈张数":ReferenceEquals(sender,GroundRadius)?"地景堆栈张数":"分界羽化";
        RememberStack(label,s=>ReferenceEquals(sender,SkyRadius)?s with{Sky=(int)e.OldValue}:ReferenceEquals(sender,GroundRadius)?
            s with{Ground=(int)e.OldValue}:s with{Feather=(int)e.OldValue},label);
        InvalidateResult();
        if(!batchMode && centerInput!=null && !ReferenceEquals(sender,Feather))inputTask=RefreshInputs();
        else RefreshTracks();
        StackControls();DrawStack();
    }
    void StackCpuChanged(object sender,RoutedEventArgs e)
    {
        if(StackLocked||restoringStack)return;
        RememberStack("切换堆栈计算方式",s=>s with{Cpu=!s.Cpu});
        DetachPendingBatch();
        stackEngine?.Dispose();stackEngine=null;
    }
    async void RunStack(object sender,RoutedEventArgs e)
    {
        if(stackBusy||stackItem!=null){CancelStack();return;}
        if(batchMode){await ChooseBatchOutput();return;}
        await ProcessStack();
    }
    async Task ProcessStack()
    {
        if(StackLocked||centerInput==null||beforeStack==null||Radius==0||stackFiles.Length!=2*Radius+1)return;
        var request=new StackRequest(SkyN,LandN,(int)Feather.Value,(int[])skyLine.Clone(),verifying,ChosenTrails());
        bool cpu=StackCpu.IsChecked==true;
        var inputs=stackFiles;
        var capturedColor=stackColor;
        StackPen.IsChecked=false;
        void Reserve(WorkItem item)
        {
            if(StackLocked||batchMode||inputs!=stackFiles||stackColor!=capturedColor||SkyN!=request.Sky||LandN!=request.Ground||
                (int)Feather.Value!=request.Feather||!skyLine.SequenceEqual(request.Boundary)||
                !request.Active.SequenceEqual(ChosenTrails())||cpu!=(StackCpu.IsChecked==true))
                throw new InvalidOperationException("堆栈选片或配方已变化，请从堆栈工作台重新提交");
            BindStack(item);
            StackState.Text=$"任务 #{item.Number}  ·  等待堆栈";
            StackControls();
        }
        var job=jobs.Submit("单张堆栈",$"{Path.GetFileName(centerInput.Path)}  ·  天空 {SkyN*2+1} 张  ·  地景 {LandN*2+1} 张",
            inputs.Length,item=>RunSingleStack(item,request,cpu,inputs),Reserve);
        await job.Completion;
    }

    async Task RunSingleStack(WorkItem item,StackRequest request,bool cpu,StackInput[] inputs)
    {
        int r=inputs.Length/2;
        var token=item.Token;
        if(stackEngine!=null&&stackEngine.Color!=stackColor){stackEngine.Dispose();stackEngine=null;}
        var worker=stackEngine??=new Develop(inputs[r].Path,stackColor);
        int active=0,completed=1;
        string backend="";
        bool weakTerrain=false;
        var isolated=new HashSet<int>();
        var sw=Stopwatch.StartNew();
        var queue=DispatcherQueue;
        void ShowProgress(string msg)
        {
            if(closed||token.IsCancellationRequested||worker!=stackEngine)return;
            var fields=msg.Split(' ');
            switch(fields[1])
            {
                case "START":
                    backend=fields[2];
                    StackStats.Text=request.Sky==0?"仅叠加地景":$"{fields[3]} 颗参考星";
                    break;
                case "FRAME":
                    active=int.Parse(fields[2]);
                    var name=Path.GetFileNameWithoutExtension(inputs[r+active].Path);
                    StackState.Text=$"{name}   ·   {completed+1} / {inputs.Length}   ·   {backend}";
                    inputChecks[active].Text="处理中…";break;
                case "TRIPOD":
                    if(int.Parse(fields[3])<3)weakTerrain=true;
                    break;
                case "GROUND_LIGHT":isolated.Add(int.Parse(fields[2]));break;
                case "FIT":
                    int k=int.Parse(fields[2]);
                    inputChecks[k].Text=isolated.Contains(k)?"地景光照不同":fields[3]=="0"?"✓  固定地景":$"✓  {fields[3]} 星   {fields[5]} px";
                    StackBar.Value=100.0*(++completed)/inputs.Length;
                    if(completed==inputs.Length)StackState.Text="合成全尺寸照片…";
                    break;
            }
            item.Report(StackState.Text,completed);
        }
        try
        {
            stackBusy=true;stackError="";StackPen.IsChecked=false;
            InvalidateResult();StackMessage();StackControls();DrawStack();
            StackState.Text="正在检查原片…";
            var result=await Task.Run(async()=>{
                void Validate()
                {
                    foreach(var file in inputs)
                        if(StackInput.Read(file.Path)!=file)throw new IOException("计算期间原片发生变化，请重新选择中心帧");
                }
                Validate();
                var output=await worker.StackAsync(request,cpu,msg=>queue.TryEnqueue(()=>ShowProgress(msg)),token);
                Validate();return output;
            },token);
            token.ThrowIfCancellationRequested();
            stackLog+=result.Log;
            item.Detail="已送回堆栈工作台，可导出 16 位 TIFF";
            afterStack=result.Frame.ToImage();smallAfter=result.Small?.ToImage();stackRgb=result.Rgb16;singleKept=result.GroundKept;RefreshTracks();
            if(weakTerrain)StackMessage("部分照片的地景纹理不足，请放大检查机位是否稳定");
            stackMode=StackViewMode.Compare;
            StackBar.Value=100;
            StackState.Text=$"已完成  ·  {result.Summary}";
            stackLog+=$"ViewerJobMs {sw.ElapsedMilliseconds}\n";
        }
        catch(Exception ex)
        {
            if(closed)return;
            StackBar.Value=0;
            var name=Path.GetFileName(inputs[active+r].Path);
            StackState.Text=token.IsCancellationRequested?"已取消，原片未更改":"堆栈中止";
            if(!token.IsCancellationRequested)StackMessage(stackError=$"{name}  ·  {ex.Message}");
            if(active!=0)inputChecks[active].Text=token.IsCancellationRequested?"已取消":"未完成";
            throw;
        }
        finally
        {
            stackEngine=null;
            try{await worker.DisposeAsync();}
            finally{stackBusy=false;}
            if(!closed){StackControls();DrawStack();}
        }
    }
    async void SaveStack(object sender,RoutedEventArgs e)
    {
        if(StackLocked||afterStack==null||stackRgb==null||centerInput==null)return;
        stackSaving=true;StackControls();
        try
        {
            var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder=await picker.PickSingleFolderAsync();
            if(folder==null||closed)return;
            string target=await PublishStack(folder.Path);
            if(ReferenceEquals(sender,StackToPhoto))
            {
                try{await DeliverPhoto(target);}
                catch(Exception ex){if(!closed)StackMessage($"已保存 {target}，照片处理打开失败  ·  {ex.Message}");}
            }
        }
        catch(Exception ex){if(!closed){StackState.Text="导出中止";StackMessage(ex.Message);}}
        finally{stackSaving=false;if(!closed)StackControls();}
    }

    double stackZoom,stackX,stackY,stackSplit=.5;
    Rect stackRect;
    Point stackPointer;
    bool stackDrag,stackDivider,stackInk;
    double StackDpi=>Root.XamlRoot?.RasterizationScale??1;
    void StackLayer(object sender,RoutedEventArgs e)
    {
        stackViewRevision++;
        stackMode=ReferenceEquals(sender,StackOriginal)?StackViewMode.Before:ReferenceEquals(sender,StackOutput)?StackViewMode.After:
            ReferenceEquals(sender,StackCompare)?StackViewMode.Compare:StackViewMode.Mask;
        StackPen.IsChecked=false;
        StackControls();DrawStack();BatchDetail();
    }
    void EditMask(object sender,RoutedEventArgs e)
    {
        stackViewRevision++;
        stackMode=StackViewMode.Mask;
        StackControls();DrawStack();
    }
    void ResetMask(object sender,RoutedEventArgs e)
    {
        if(autoLine.Length==0||StackLocked)return;
        if(MaskType.Text=="自动估计"&&autoLine.SequenceEqual(skyLine)&&candidates.Length==0)return;
        RememberStack("恢复自动分界");
        ClearTrails();
        skyLine=(int[])autoLine.Clone();MaskType.Text="自动估计";
        StackPen.IsChecked=false;stackMode=StackViewMode.Mask;
        InvalidateResult();StackControls();DrawStack();
    }
    void StackSized(object sender,SizeChangedEventArgs e){if(ready && stacking)DrawStack();}
    void DrawStack()
    {
        if(!ready||!stacking||closed)return;
        var vw=StackView.ActualWidth;var vh=StackView.ActualHeight;
        if(vw<=0||vh<=0)return;
        StackView.Clip=new RectangleGeometry{Rect=new Rect(0,0,vw,vh)};
        PrepareCompare();
        bool split=StackPairReady;
        bool mask=stackMode==StackViewMode.Mask&&beforeStack!=null;
        StackTags.Visibility=StackGrip.Visibility=StackSeam.Visibility=split?Visibility.Visible:Visibility.Collapsed;
        SkyTint.Visibility=Ridge.Visibility=mask?Visibility.Visible:Visibility.Collapsed;
        StackB.Visibility=afterStack!=null&&CurrentBatchOutput&&stackMode is StackViewMode.Compare or StackViewMode.After?Visibility.Visible:Visibility.Collapsed;
        if(beforeStack==null){StackZoomText.Text="";return;}
        double iw=StackDisplayWidth,ih=StackDisplayHeight;
        double scale=stackZoom==0?Math.Max(.0001,Math.Min((vw-16)/iw,(vh-16)/ih)):stackZoom/StackDpi;
        double w=iw*scale,h=ih*scale;
        double dx=Math.Max(0,(w-vw)/2),dy=Math.Max(0,(h-vh)/2);
        stackX=Math.Clamp(stackX,-dx,dx);stackY=Math.Clamp(stackY,-dy,dy);
        double x=Math.Round(((vw-w)/2+stackX)*StackDpi)/StackDpi;
        double y=Math.Round(((vh-h)/2+stackY)*StackDpi)/StackDpi;
        stackRect=new Rect(x,y,w,h);
        if(split)StackA.Source=matchedSmall!=null&&w*StackDpi<=matchedSmall.PixelWidth?matchedSmall:matchedCenter;
        else if(stackMode is StackViewMode.Compare or StackViewMode.After)StackA.Source=null;
        else StackA.Source=smallBefore!=null&&w*StackDpi<=smallBefore.PixelWidth?smallBefore:beforeStack;
        StackB.Source=smallAfter!=null&&w*StackDpi<=smallAfter.PixelWidth?smallAfter:afterStack;
        StackA.Width=StackB.Width=w;StackA.Height=StackB.Height=h;
        Canvas.SetLeft(StackA,x);Canvas.SetLeft(StackB,x);
        Canvas.SetTop(StackA,y);Canvas.SetTop(StackB,y);
        double seam=vw*stackSplit,cut=Math.Clamp(seam-x,0,w);
        StackB.Clip=split?new RectangleGeometry{Rect=new Rect(cut,0,w-cut,h)}:null;
        StackSeam.Height=vh;Canvas.SetLeft(StackSeam,seam-1);
        Canvas.SetLeft(StackGrip,seam-15);Canvas.SetTop(StackGrip,vh/2-15);
        StackZoomText.Text=$"{scale*100*StackDpi:0.#}%";
        Highlight(StackFit,stackZoom==0);Highlight(StackOne,stackZoom==1);
        if(!mask)return;
        var line=new PointCollection();var area=new PointCollection();
        int first=Math.Clamp((int)(-x/scale)-1,0,skyLine.Length-1);
        int last=Math.Clamp((int)((vw-x)/scale)+1,first,skyLine.Length-1);
        int step=Math.Max(1,(last-first)/1400);
        area.Add(new Point(x+first*scale,y));
        for(int i=first;;i=Math.Min(i+step,last))
        {
            var point=new Point(x+i*scale,y+skyLine[i]*scale);
            line.Add(point);area.Add(point);
            if(i==last)break;
        }
        area.Add(new Point(x+last*scale,y));
        Ridge.Points=line;SkyTint.Points=area;
    }
    void StackScaleClick(object sender,RoutedEventArgs e)
    {
        stackZoom=ReferenceEquals(sender,StackOne)?1:0;
        if(stackZoom==0)stackX=stackY=0;
        DrawStack();BatchDetail();
    }
    void StackZoomAt(Point pos,double target)
    {
        if(beforeStack==null||stackRect.Width<=0)return;
        var ratio=target*StackDisplayWidth/(StackDpi*stackRect.Width);
        stackX=stackX*ratio+(pos.X-StackView.ActualWidth/2)*(1-ratio);
        stackY=stackY*ratio+(pos.Y-StackView.ActualHeight/2)*(1-ratio);
        stackZoom=target;DrawStack();BatchDetail();
    }
    void StackDouble(object sender,DoubleTappedRoutedEventArgs e)
    {
        if(Drawing)return;
        if(stackZoom==0)StackZoomAt(e.GetPosition(StackStage),1);
        else StackScaleClick(StackFit,new RoutedEventArgs());
    }
    void StackWheel(object sender,PointerRoutedEventArgs e)
    {
        if(beforeStack==null)return;
        var pt=e.GetCurrentPoint(StackStage);
        double factor=Math.Pow(1.18,pt.Properties.MouseWheelDelta/120.0);
        var fit=StackDpi*Math.Max(.0001,Math.Min((StackView.ActualWidth-16)/StackDisplayWidth,(StackView.ActualHeight-16)/StackDisplayHeight));
        StackZoomAt(pt.Position,Math.Clamp(stackRect.Width*StackDpi/StackDisplayWidth*factor,Math.Min(.03,fit),6));
        e.Handled=true;
    }
    void Ink(Point from,Point to)
    {
        if(beforeStack==null||StackLocked||skyLine.Length==0)return;
        int Column(Point p)=>Math.Clamp((int)((p.X-stackRect.X)*skyLine.Length/stackRect.Width),0,skyLine.Length-1);
        int Row(Point p)=>Math.Clamp((int)((p.Y-stackRect.Y)*beforeStack.PixelHeight/stackRect.Height),0,beforeStack.PixelHeight);
        int a=Column(from),b=Column(to),u=Row(from),v=Row(to);
        if(a>b){(a,b)=(b,a);(u,v)=(v,u);}
        for(int i=a;i<=b;i++)skyLine[i]=a==b?v:u+(v-u)*(i-a)/(b-a);
        MaskType.Text="手绘修正";
    }
    void StackDown(object sender,PointerRoutedEventArgs e)
    {
        if(beforeStack==null)return;
        stackPointer=e.GetCurrentPoint(StackStage).Position;
        stackInk=Drawing&&!StackLocked&&stackMode==StackViewMode.Mask;
        if(stackInk&&!stackRect.Contains(stackPointer))return;
        stackDivider=StackPairReady&&Math.Abs(stackPointer.X-StackView.ActualWidth*stackSplit)<22;
        stackDrag=StackStage.CapturePointer(e.Pointer);
        if(stackInk&&stackDrag){RememberStack("手绘天地分界");ClearTrails();InvalidateResult();Ink(stackPointer,stackPointer);StackControls();DrawStack();}
    }
    void StackMove(object sender,PointerRoutedEventArgs e)
    {
        if(!stackDrag)return;
        var pos=e.GetCurrentPoint(StackStage).Position;
        if(stackInk)Ink(stackPointer,pos);
        else if(stackDivider)stackSplit=Math.Clamp(pos.X/Math.Max(1,StackView.ActualWidth),.03,.97);
        else{stackX+=pos.X-stackPointer.X;stackY+=pos.Y-stackPointer.Y;}
        stackPointer=pos;DrawStack();
    }
    void StackUp(object sender,PointerRoutedEventArgs e){stackDrag=false;StackStage.ReleasePointerCapture(e.Pointer);}
    void StackLost(object sender,PointerRoutedEventArgs e)=>stackDrag=false;
}
