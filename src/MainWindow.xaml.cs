using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;

namespace TimeCraft;

public sealed partial class MainWindow : Window
{
    enum Layer { Original, Developed, Reference, Split }
    record Display(WriteableBitmap Bitmap, string Caption, int OriginWidth, int OriginHeight, int[][] Bins)
    {
        public int Width => Bitmap.PixelWidth;
        public int Height => Bitmap.PixelHeight;
        public static Display From(Frame f) => new(f.ToImage(),f.Kind,f.OriginalWidth,f.OriginalHeight,Histogram(f));
        public static int[][] Histogram(Frame f)
        {
            int[][] bins=[new int[256], new int[256], new int[256]];
            int step=Math.Max(1,f.Width*f.Height/210000)*4;
            for(int i=0;i<f.Bgra.Length;i+=step)
            {
                bins[0][f.Bgra[i+2]]++; bins[1][f.Bgra[i+1]]++; bins[2][f.Bgra[i]]++;
            }
            return bins;
        }
    }

    static readonly SolidColorBrush Gold = Brush(243,185,111), Muted = Brush(180,188,199), WhiteText = Brush(238,242,247);
    static SolidColorBrush Brush(byte r,byte g,byte b) => new(Color.FromArgb(255,r,g,b));
    string? source, referencePath;
    Display? original,developed,reference;
    Layer layer=Layer.Original;
    CancellationTokenSource load=new(), rendering=new(), refLoad=new(), thumbnails=new(), detail=new();
    Task stripTask=Task.CompletedTask;
    bool developedNative;
    Develop? engine;
    MetricsReport report;
    bool pending;
    int pendingRevision;
    uint? sliderPointer;
    bool refining,live;
    GpuPreview? gpu;
    bool gpuFailed;
    int rejectedEdge=-1,committedEdge=-1;
    readonly DispatcherTimer settle=new(){Interval=TimeSpan.FromMilliseconds(110)};
    string timings="";
    int viewRevision;
    bool ready,updating,busy,closed,dragging,dragLine,changed;
    string[] sequence=[];
    int index=-1;
    double zoom,offsetX,offsetY,seamRatio=.5,lastDpi;
    Point pointer;
    readonly Stopwatch uptime=Stopwatch.StartNew();
    readonly DispatcherTimer timer = new() { Interval=TimeSpan.FromSeconds(1) };
    TimeSpan previousCpu,previousTime;
    bool verifying;
    Recipe CurrentRecipe => new(Exposure.Value,White.SelectedIndex==0||photoColor?.Balance!=null?0:(int)Temperature.Value,(int)Contrast.Value,photoColor);
    int Edge => Resolution.SelectedIndex==0?2560:0;
    int RequestEdge => gpu?.Edge!=Edge && sliderPointer!=null && Edge==2560 && zoom==0 && developed!=null ? 1024 : Edge;
    Display? Primary => layer switch{Layer.Developed=>PhotoDeveloped,Layer.Reference=>reference,Layer.Split=>reference??original,_=>original};
    static string Size(double bytes) => bytes>=1073741824 ? $"{bytes/1073741824:0.00} GiB" : $"{bytes/1048576:0} MiB";
    static string Duration(long ms) => ms<1000?$"{ms} ms":$"{ms/1000.0:0.00} s";

    public MainWindow()
    {
        InitializeComponent();
        InitializeJobs();
        ExtendsContentIntoTitleBar=true;
        SetTitleBar(Caption);
        var bar=AppWindow.TitleBar;
        bar.ButtonBackgroundColor=Colors.Transparent;
        bar.ButtonInactiveBackgroundColor=Colors.Transparent;
        bar.ButtonForegroundColor=Colors.White;
        var bounds=DisplayArea.GetFromWindowId(AppWindow.Id,DisplayAreaFallback.Primary).WorkArea;
        StartFrame(bounds);
        Root.SizeChanged+=(_,e)=>{
            LayoutStudio();
            if(ready && sequence.Length>0 && index>=0) stripTask=DrawStripAsync();
        };
        var saveEdit=new KeyboardAccelerator{Key=VirtualKey.S,Modifiers=VirtualKeyModifiers.Control};
        saveEdit.Invoked+=(_,e)=>{if(inEdit){EditShortcut(VirtualKey.S,VirtualKeyModifiers.Control);e.Handled=true;}};
        EditWorkspace.KeyboardAccelerators.Add(saveEdit);
        AddShortcut(VirtualKey.O, VirtualKeyModifiers.Control,()=>ChooseSource(this,new RoutedEventArgs()));
        AddShortcut(VirtualKey.O, VirtualKeyModifiers.Control|VirtualKeyModifiers.Shift,()=>ChooseReference(this,new RoutedEventArgs()));
        AddShortcut(VirtualKey.Number0,VirtualKeyModifiers.Control,()=>FitView());
        AddShortcut(VirtualKey.Number1,VirtualKeyModifiers.Control,()=>OneClick(this,new RoutedEventArgs()));
        AddShortcut(VirtualKey.Enter,VirtualKeyModifiers.Control,()=>RenderClick(this,new RoutedEventArgs()));
        // Slider's inner thumb handles these pointer events itself. Listen to
        // handled events as well so leaving a slider still restores full quality.
        foreach(var slider in new[]{Exposure,Temperature,Contrast})
        {
            slider.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler(SliderDown),true);
        }
        Root.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler(SliderUp),true);
        Root.AddHandler(UIElement.PointerCaptureLostEvent,new PointerEventHandler(SliderUp),true);
        Root.AddHandler(UIElement.PointerCanceledEvent,new PointerEventHandler(SliderUp),true);
        Activated+=(_,e)=>{if(e.WindowActivationState==WindowActivationState.Deactivated)EndInteraction();};
        settle.Tick+=(_,_)=>{settle.Stop();if(sliderPointer==null && live)EndInteraction();};
        GpuPanel.CompositionScaleChanged+=(_,_)=>{if(ready && !closed)Draw();};
        timer.Tick+=(_,_)=>Metrics();
        Metrics(); timer.Start();
        Closed+=(_,_)=>{closed=true;CloseLibrary();LeaveEdit();editJob.Cancel();LeaveTime();timeExportJob.Cancel();CloseStack();timer.Stop();load.Cancel();refLoad.Cancel();thumbnails.Cancel();detail.Cancel();rendering.Cancel();photoGradeCancellation.Cancel();ReleaseEngine();gpu?.Dispose();};
        InitializeLibrary();
        InitializeTime();
        InitializePhotoGrade();
        InitializeMaskCanvas();
        ready=true;
        InitializeHistory();
        InitializeStudio();InitializePhotoView();InitializeStackDesk();InitializeReview();InitializeEditGestures();StackControls();
        StartCustomDesk();
        Labels();
        DisplayView();
    }

    void AddShortcut(VirtualKey key, VirtualKeyModifiers mods, Action action)
    {
        var a=new KeyboardAccelerator{Key=key,Modifiers=mods};
        a.Invoked+=(_,e)=>{if(inLibrary)LibraryShortcut(key,mods);else if(inEdit)EditShortcut(key,mods);else if(inTime)TimeShortcut(key,mods);else if(stacking)StackShortcut(key,mods);else action();e.Handled=true;};
        Root.KeyboardAccelerators.Add(a);
    }
    void Metrics()
    {
        using var p=Process.GetCurrentProcess();
        var elapsed=uptime.Elapsed;
        var t=p.TotalProcessorTime;
        Memory.Text=Size(p.WorkingSet64);
        if(previousTime!=default)
            CPU.Text=$"{(t-previousCpu).TotalMilliseconds*100/Math.Max(1,(elapsed-previousTime).TotalMilliseconds)/Environment.ProcessorCount:0.0}%";
        previousTime=elapsed;previousCpu=t;
    }
    async Task<string?> Pick(bool onlyTiff)
    {
        var picker=new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        if(!onlyTiff)picker.FileTypeFilter.Add(".nef");
        picker.FileTypeFilter.Add(".tif");picker.FileTypeFilter.Add(".tiff");
        return (await picker.PickSingleFileAsync())?.Path;
    }
    async void ChooseSource(object sender,RoutedEventArgs e)
    {
        try{ if(await Pick(false) is string file) await OpenAsync(file); }
        catch(Exception x){Warn(x.Message);}
    }
    async void ChooseReference(object sender,RoutedEventArgs e)
    {
        if(original==null)return;
        try{ if(await Pick(true) is string file) await ReferenceAsync(file); }
        catch(Exception x){Warn(x.Message);}
    }
    void FilesOver(object sender,DragEventArgs e)
    {
        if(e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            e.AcceptedOperation=Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
    }
    async void FilesDrop(object sender,DragEventArgs e)
    {
        try
        {
            var tab=workspace;
            var items=await e.DataView.GetStorageItemsAsync();
            if(closed||tab!=workspace||projectCommand||librarySending)return;
            if(inLibrary){await ImportLibrary(items.Select(i=>i.Path).Where(p=>!string.IsNullOrWhiteSpace(p)).ToArray());return;}
            if(inEdit){
                if(items.Count==1&&items[0] is StorageFile project&&project.Path.EndsWith(".tcedit",StringComparison.OrdinalIgnoreCase))
                    await OpenEditProject(project.Path);
                else EditMessage("请拖入 .tcedit 工程。原始序列请先在延时摄影中打开，再点「加入剪辑」。");
                return;
            }
            if(inTime){
                if(items.Count==1&&items[0] is StorageFolder folder)await OpenTimeFolder(folder.Path);
                else if(items.Count>0&&items.All(item=>item is StorageFile))await OpenTime("",0,items.Select(item=>item.Path).ToArray());
                else TimeMessage("请拖入一个文件夹或一组连续风光原片");
                return;
            }
            var f=items.OfType<StorageFile>().FirstOrDefault(a=>Reader.Supports(a.Path));
            if(stacking)
            {
                if(batchMode){await SelectBatch(items.OfType<StorageFile>().Select(a=>a.Path).ToArray());return;}
                var center=items.OfType<StorageFile>().FirstOrDefault(a=>Reader.IsRaw(a.Path));
                if(center!=null)await SelectCenter(center.Path);
                else StackMessage("请拖入中心 NEF 文件");
                return;
            }
            if(f!=null)await OpenAsync(f.Path);
            else Warn("仅支持 NEF、TIF 和 TIFF 文件");
        }
        catch(Exception x){if(inLibrary)LibraryMessage(x.Message);else if(inEdit)EditMessage(x.Message);else if(inTime)TimeMessage(x.Message);else if(stacking)StackMessage(x.Message);else Warn(x.Message);}
    }
    void Warn(string message="")
    {
        NoticeText.Text=message;
        ToolTipService.SetToolTip(Notice,message);
        Notice.Visibility=string.IsNullOrEmpty(message)?Visibility.Collapsed:Visibility.Visible;
    }
    void Status(string message,bool active=false)
    {
        State.Text=message;
        ToolTipService.SetToolTip(State,message);
        Lamp.Fill=active?Gold:original!=null?Brush(103,198,180):Muted;
        RefreshPhotoProgress(active);
    }
    static CancellationToken Renew(ref CancellationTokenSource cancel)
    {
        cancel.Cancel();
        cancel.Dispose();
        cancel=new();
        return cancel.Token;
    }
    void FinishLive(bool hide=true)
    {
        settle.Stop();
        live=false;
        if(hide)GpuPanel.Opacity=0;
        HistogramInfo.Text="R   G   B";
    }
    void GpuFallback(string reason)
    {
        FinishLive();
        gpu?.Dispose();gpu=null;gpuFailed=true;
        Backend.Text="CPU 预览";
        ToolTipService.SetToolTip(Backend,reason);
    }
    void StartGpu()
    {
        if(gpuFailed||gpu!=null)return;
        if(GpuPreview.Disabled){GpuFallback("已手动关闭 GPU 加速");return;}
        try{gpu=new GpuPreview(GpuPanel);}
        catch(Exception e){GpuFallback(e.Message);}
    }
    void SetBase(byte[]? data,int edge)
    {
        if(gpu==null || gpu.Edge==edge)return;
        if(data==null)
        {
            gpu.Clear();
            rejectedEdge=edge;
            Backend.Text="CPU 预览";
            ToolTipService.SetToolTip(Backend,"当前尺寸或处理器不支持半精度预览");
            return;
        }
        try
        {
            gpu.Upload(data,edge);
            rejectedEdge=-1;
            Backend.Text="GPU 实时调色";
            ToolTipService.SetToolTip(Backend,gpu.Adapter+"  ·  Direct3D 11  ·  FP16");
        }
        catch(Exception e) when(e is OutOfMemoryException or ArgumentException)
        {
            gpu.Clear();rejectedEdge=edge;
            Backend.Text="CPU 预览";
            ToolTipService.SetToolTip(Backend,"显卡无法载入当前尺寸，可切换尺寸重试。"+e.Message);
        }
        catch(Exception e){GpuFallback(e.Message);}
    }
    void AcceptExact(RenderResult result,int edge)
    {
        if(gpu==null)return;
        try { gpu.Accept(result); }
        catch(Exception e) when(e is OutOfMemoryException or ArgumentException)
        {
            // Preserve the CPU bitmap if the display texture will not fit.
            gpu.Clear();
            rejectedEdge=edge;
            Backend.Text="CPU 预览";
            ToolTipService.SetToolTip(Backend,"当前尺寸无法创建显示纹理。"+e.Message);
        }
        catch(Exception e){GpuFallback(e.Message);}
    }
    void ReleaseEngine(bool keepExact=false)
    {
        FinishLive(!keepExact);gpu?.Clear(keepExact);
        rejectedEdge=-1;
        if(!gpuFailed)Backend.Text="实时调色";
        engine?.Dispose();
        engine=null;
        pending=false;
        refining=false;sliderPointer=null;
        if(keepExact && !closed)Draw();
    }
    string[]? libraryStrip;
    internal sealed record PhotoPrefetch(StackInput File,Frame Preview,Develop Worker,RenderResult Render);
    internal async Task OpenAsync(string file,Recipe initial=default,int resolution=0,string[]? strip=null,PhotoPrefetch? prepared=null)
    {
        file=Path.GetFullPath(file);
        if(!Reader.Supports(file) || !File.Exists(file)){Warn("找不到文件，或格式不是 NEF / TIFF");return;}
        if(prepared!=null&&(initial!=default||resolution!=0||prepared.File!=StackInput.Read(file)))
            throw new IOException("交接前成片已改变，请重新打开");
        if(libraryStrip!=null&&strip==null)sequence=[];
        libraryStrip=strip;
        if(strip!=null)sequence=strip;
        var token=Renew(ref load);
        rendering.Cancel();refLoad.Cancel();thumbnails.Cancel();
        ReleaseEngine();report=default;
        committedEdge=-1;
        busy=false;developedNative=false;viewRevision++;
        updating=true;Resolution.SelectedIndex=resolution;updating=false;
        index=-1;Strip.Children.Clear();Previous.IsEnabled=Next.IsEnabled=false;Count.Text="—";
        original=developed=reference=null;
        ResetPhotoGrade(true);
        source=file; referencePath=null;changed=true;photoGeneration++;
        NameLabel.Text=Path.GetFileName(file); ToolTipService.SetToolTip(NameLabel,file);
        Title="TimeCraft   ·   "+NameLabel.Text;
        Navigator.Source=null;
        SourceText.Text=Path.GetExtension(file).TrimStart('.').ToUpperInvariant();
        PickReference.IsEnabled=SettingsPanel.IsEnabled=false;
        PreviewMs.Text=RenderMs.Text=Peak.Text=FirstMs.Text="—";
        timings="";ToolTipService.SetToolTip(RenderMs,null);
        layer=Layer.Original;
        updating=true;
        SetPhotoColor(initial.Color);
        Exposure.Value=initial.Exposure;
        White.SelectedIndex=initial.Kelvin==0?0:1;
        Temperature.Value=initial.Kelvin==0?5200:initial.Kelvin;
        Contrast.Value=initial.Contrast;
        updating=false;
        Labels();
        ClearRefUi();
        FitView();
        Warn();
        Status("读取原片…",true);
        stillPhotoLoads++;
        try
        {
            photoOpened=prepared?.File??StackInput.Read(file);
            var frame=prepared?.Preview??await Task.Run(()=>Reader.Preview(file,2560,token),token);
            token.ThrowIfCancellationRequested();
            original=Display.From(frame);
            PreviewMs.Text=Duration(frame.Millis);
            Navigator.Source=original.Bitmap;
            SourceText.Text+=$"  ·  {frame.OriginalWidth} × {frame.OriginalHeight}";
            SettingsPanel.IsEnabled=PickReference.IsEnabled=true;
            DisplayView();
            StartGpu();
            stripTask=LoadStripAsync(file,token);
            if(prepared!=null)engine=prepared.Worker;
            await RenderAsync(initialRender:prepared?.Render);
        }
        catch(OperationCanceledException){}
        catch(Exception x) when(!token.IsCancellationRequested)
        {
            Status("原片读取失败"); Warn(x.Message);App.Diagnostic(x);
            if(verifying)throw;
        }
        catch(Exception) when(token.IsCancellationRequested){}
        finally{stillPhotoLoads--;}
    }
    async Task ReferenceAsync(string path)
    {
        if(original==null || Reader.IsRaw(path))return;
        var token=Renew(ref refLoad);
        PickReference.IsEnabled=false;PickReference.Content="加载中…";
        stillPhotoLoads++;
        try
        {
            var frame=await Task.Run(()=>Reader.Preview(path,2560,token),token);
            token.ThrowIfCancellationRequested();
            reference=Display.From(frame); referencePath=path;photoGeneration++;
            ReferenceText.Text=Path.GetFileName(path);
            ReferenceThumb.Source=reference.Bitmap;
            RemoveRef.Visibility=ReferenceThumb.Visibility=Proof60Button.Visibility=Visibility.Visible;
            ToolTipService.SetToolTip(ReferenceText,path);
            Warn();
            Switch(developed!=null&&ProportionsAgree?Layer.Split:Layer.Reference);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ if(!token.IsCancellationRequested)Warn(ex.Message); }
        finally
        {
            stillPhotoLoads--;
            if(!token.IsCancellationRequested)
            {
                PickReference.IsEnabled=true;
                PickReference.Content=reference==null?"载入参考 TIFF":"更换参考 TIFF";
            }
        }
    }
    void ClearRefUi()
    {
        ReferenceThumb.Source=null;
        RemoveRef.Visibility=ReferenceThumb.Visibility=Proof60Button.Visibility=Visibility.Collapsed;
        ReferenceText.Text="可载入 Lightroom 导出的 TIFF";
        ToolTipService.SetToolTip(ReferenceText,null);
        PickReference.Content="载入参考 TIFF";
    }
    void ClearReference(object sender,RoutedEventArgs e)
    {
        refLoad.Cancel();
        reference=null;referencePath=null;
        ClearRefUi(); PickReference.IsEnabled=original!=null;
        Switch(developed!=null?Layer.Developed:Layer.Original);
    }

    void Labels()
    {
        EvValue.Text=$"{Exposure.Value:+0.00;-0.00;0.00} EV";
        RefreshWhiteReading();
        ContrastValue.Text=$"{Contrast.Value:+0;-0;0}";
        ResetButton.IsEnabled=original!=null && (CurrentRecipe!=default || HasPhotoEdits);
    }
    void SliderDown(object sender, PointerRoutedEventArgs e)
    {
        if(e.Pointer.IsInContact)sliderPointer=e.Pointer.PointerId;
    }
    void SliderUp(object sender, PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId==sliderPointer)EndInteraction();
    }
    void EndInteraction()
    {
        sliderPointer=null;
        settle.Stop();
        if(refining && !closed){refining=false;Schedule(false);}
    }
    void Tune(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!ready||updating)return;
        if(ReferenceEquals(sender,Temperature)&&photoColor?.Balance!=null)return;
        RememberBasic(sender,e.OldValue);
        if(ReferenceEquals(sender,Temperature))
        {
            updating=true;White.SelectedIndex=1;updating=false;
        }
        Schedule();
    }
    void BalanceChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||updating||White.SelectedIndex<0)return;
        RememberBasic(sender,1-White.SelectedIndex);
        Schedule();
    }
    void ResolutionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || updating)return;
        FinishLive();refining=false;Schedule(false);
    }
    void ResetControls()
    {
        updating=true;
        SetPhotoColor(null);
        Temperature.Value=5200;White.SelectedIndex=0;Exposure.Value=0;Contrast.Value=0;
        updating=false; Labels();
    }
    void ResetClick(object sender,RoutedEventArgs e)
    {
        if(original!=null&&(CurrentRecipe!=default||HasPhotoEdits))RememberMask("重置照片调整");
        bool resetBasic=CurrentRecipe!=default || changed;
        ResetControls();
        ResetPhotoGrade(false);
        if(resetBasic)Schedule();
    }
    async void Schedule(bool interactive=true)
    {
        Labels(); if(original==null||closed)return;
        detail.Cancel();
        changed=true;
        if(interactive && !HasPhotoGrade && PhotoGradeOverlayIndex<0 && developed!=null && committedEdge==Edge && gpu?.Edge==Edge && gpu.Reference==report && View.ActualWidth>0 && View.ActualHeight>0)
        {
            // A drag supersedes any queued CPU pass. Hold its latest GPU frame
            // until an exact result for the same recipe and scale arrives.
            live=true;refining=true;
            if(layer is Layer.Original or Layer.Reference)Switch(Layer.Developed);
            else Draw();
            if(live)
            {
                pending=false;
                HistogramInfo.Text="松手后更新";
                Status("GPU 实时预览");
                settle.Stop();
                if(sliderPointer==null)settle.Start();
            }
            // A failed Present already handed the current recipe to the CPU.
            return;
        }
        if(RequestEdge==1024)refining=true;
        // Keep the in-flight update. A single replaceable pending recipe
        // lets long drags display fresh samples without building up a queue.
        if(busy){pending=true;pendingRevision=viewRevision;return;}
        await RenderAsync();
    }
    async void RenderClick(object sender,RoutedEventArgs e)
    {
        if(original==null||photoSaving)return;
        if(busy)
        {
            Renew(ref rendering);ReleaseEngine(true);
            CancelPhotoGrade();
            busy=false;changed=true;
            Status(developed==null?"已取消 · 保留原片":"已取消 · 保留上次结果");
            return;
        }
        if(photoGradePending || (!changed && photoGradeDirty))
        {
            if(photoGradePending)CancelPhotoGrade();
            else QueuePhotoGrade();
            RefreshPhotoProgress(false);
            return;
        }
        settle.Stop();refining=false;
        await RenderAsync();
    }
    async Task RenderAsync(int? requestedView=null,RenderResult? initialRender=null)
    {
        if(source==null||original==null||closed)return;
        settle.Stop();
        var token=Renew(ref rendering);
        var path=source;
        if(engine!=null&&engine.Color!=photoColor)ReleaseEngine(true);
        var worker=engine??=new Develop(path,photoColor);
        int revision=requestedView??viewRevision;
        busy=true;changed=true;Warn();
        Status(live?"GPU 预览 · 精确显影中…":Edge==0?"原尺寸显影中…":developed==null?"预览显影中…":"调整中…",true);
        try
        {
            do
            {
                pending=false;
                var recipe=CurrentRecipe;
                int edge=RequestEdge;
                if(edge==1024)refining=true;
                bool wantPreview=recipe.Color==null && gpu!=null && gpu.Edge!=edge && edge!=1024 && edge!=rejectedEdge;
                var matte=photoMatte;
                string identity=photoIdentity;
                var neutralGuide=photoNeutral;
                var fullGuide=developedNative&&photoGuide?.Precise==true?photoGuide:null;
                bool needGuide=NeedsPhotoGuide;
                PhotoGuide? acceptedGuide=null;
                var (result,sourceMask)=await Task.Run(async ()=>
                {
                    await using var guideWorker=recipe.Color==null?null:new Develop(path);
                    using var stopGuide=guideWorker==null?default:token.Register(guideWorker.Dispose);
                    var guideSource=guideWorker??worker;
                    if(matte==null && (edge!=2560||recipe!=default))
                    {
                        var neutral=await guideSource.RunAsync(default,2560,false,token).ConfigureAwait(false);
                        neutralGuide=new(neutral.Image.Bgra,neutral.Image.Width,neutral.Image.Height);
                        matte=SkyMask.ForPhoto(neutral.Image,token);
                        identity=PhotoBoundary.Identify(neutral.Image);
                    }
                    if(edge==0&&needGuide&&recipe!=default&&fullGuide==null)
                    {
                        var rawGuide=await guideSource.RunAsync(default,0,false,token,true).ConfigureAwait(false);
                        fullGuide=new(rawGuide.Rgba16!,rawGuide.Image.Width,rawGuide.Image.Height);
                    }
                    RenderResult rendered;
                    if(initialRender!=null&&edge==2560&&recipe==default)rendered=initialRender;
                    else if(edge==0 && wantPreview)
                    {
                        // Capture the GPU adjustment base only on a resolution switch.
                        // The second request reads the same finished Lab buffer at 16 bits.
                        var pass=await worker.RunAsync(recipe,0,true,token).ConfigureAwait(false);
                        rendered=await worker.RunAsync(recipe,0,false,token,true).ConfigureAwait(false);
                        var m=rendered.Report;
                        rendered=rendered with{Preview=pass.Preview,Report=m with{
                            Stage=pass.Report.Stage,Elapsed=m.Elapsed+pass.Report.Elapsed,
                            CoreMs=m.CoreMs+pass.Report.CoreMs,CopyMs=m.CopyMs+pass.Report.CopyMs}};
                    }
                    else rendered=await worker.RunAsync(recipe,edge,wantPreview,token,edge==0).ConfigureAwait(false);
                    if(matte==null)identity=PhotoBoundary.Identify(rendered.Image);
                    int w=rendered.Image.Width,h=rendered.Image.Height;
                    neutralGuide??=new(rendered.Image.Bgra,w,h);
                    acceptedGuide=edge==0
                        ?fullGuide??(recipe==default?new PhotoGuide(rendered.Rgba16!,w,h):neutralGuide)
                        :neutralGuide.Fit(w,h);
                    return (rendered,matte??SkyMask.ForPhoto(rendered.Image,token));
                },token);
                initialRender=null;
                token.ThrowIfCancellationRequested();
                if(live && refining && !pending)
                {
                    busy=false;Status("GPU 实时预览");
                    return;
                }
                // Keep progressive 1024 CPU fallback, but never commit a
                // superseded full-quality recipe or a mismatched image grid.
                if(pending && (live || edge!=RequestEdge || edge!=1024))
                {
                    revision=pendingRevision;
                    continue;
                }
                {
                    var newDisplay=Display.From(result.Image);
                    if(wantPreview)SetBase(result.Preview,edge);
                    AcceptExact(result,edge);
                    FinishLive(false);
                    var previous=ZoomMaster;
                    developed=newDisplay;
                    if(photoMatte==null)photoIdentity=identity;
                    photoNeutral=neutralGuide;photoGuide=acceptedGuide;
                    SetPhotoGradeSource(result.Image,result.Rgba16,photoMatte??sourceMask);
                    committedEdge=edge;
                    developedNative=edge==0;
                    if(layer!=Layer.Split && revision==viewRevision)layer=Layer.Developed;
                    MatchZoom(previous);
                    report=result.Report;
                    RefreshWhiteReading();
                    if(report.Sequence==1)FirstMs.Text=Duration(report.Elapsed);
                    RenderMs.Text=Duration(report.Elapsed);
                    timings=$"{report.Operation} · 打开 {report.OpenMs} ms · 核心 {report.CoreMs} ms · 内存读取 {report.CopyMs} ms · 载入 {report.Loads} 次 · 去马赛克 {report.Demosaics} 次";
                    ToolTipService.SetToolTip(RenderMs,timings);
                    Peak.Text=report.EnginePeak>0?Size(report.EnginePeak):"—";
                    DisplayView();
                }
                if(pending)revision=pendingRevision;
            }while(pending);
            busy=false;changed=false;
            DisplayView();
            Status(refining?"拖动预览 · 1024 px":report.Operation+(developedNative?" · 原始分辨率":" · 预览分辨率"));
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            if(!closed && token==rendering.Token && source==path)
            {
                busy=false;
                Status(developed==null?"已取消 · 保留原片":"已取消 · 保留上次结果");
            }
        }
        catch(Exception x)
        {
            if(closed || token!=rendering.Token || source!=path)return;
            ReleaseEngine(true);busy=false;Status("显影失败 · 可重试");Warn(x.Message);App.Diagnostic(x);
            if(verifying)throw;
        }
    }
    async Task LoadStripAsync(string file,CancellationToken token)
    {
        try
        {
            var dir=Path.GetDirectoryName(file)!;
            if(libraryStrip==null&&(sequence.Length==0||!string.Equals(Path.GetDirectoryName(sequence[0]),dir,StringComparison.OrdinalIgnoreCase) ||
                !sequence.Contains(file,StringComparer.OrdinalIgnoreCase)))
            {
                sequence=[];Strip.Children.Clear();Count.Text="读取同目录照片…";Previous.IsEnabled=Next.IsEnabled=false;
                var files=await Task.Run(()=>Directory.EnumerateFiles(dir).Where(Reader.Supports)
                    .OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray(),token);
                token.ThrowIfCancellationRequested();
                sequence=files;
            }
            index=Array.FindIndex(sequence,s=>string.Equals(file,s,StringComparison.OrdinalIgnoreCase));
            await DrawStripAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception x){if(!token.IsCancellationRequested)Count.Text="目录不可用 · "+x.Message;}
    }
    async Task DrawStripAsync()
    {
        var token=Renew(ref thumbnails);
        Strip.Children.Clear();
        if(index<0||index>=sequence.Length)return;
        Count.Text=$"{index+1:N0} / {sequence.Length:N0}";
        Previous.IsEnabled=index>0;Next.IsEnabled=index+1<sequence.Length;
        int n=Math.Max(1,Math.Min(sequence.Length,(int)((Root.ActualWidth-116)/119)));
        int first=Math.Clamp(index-n/2,0,sequence.Length-n);
        var queue=new List<(Image,string)>();
        for(int j=first;j<first+n;j++)
        {
            string f=sequence[j];bool current=j==index;
            var im=new Image{Width=106,Height=64,Stretch=Stretch.UniformToFill};
            var grid=new Grid();
            grid.Children.Add(im);
            grid.Children.Add(new Border{VerticalAlignment=VerticalAlignment.Bottom,Background=new SolidColorBrush(Color.FromArgb(174,10,13,17)),
                Child=new TextBlock{Text=Path.GetFileNameWithoutExtension(f),Margin=new Thickness(5,1,4,2),FontSize=11,
                    TextTrimming=TextTrimming.CharacterEllipsis,Foreground=current?Gold:WhiteText}});
            var button=new Button{Padding=new Thickness(1),BorderThickness=new Thickness(2),Content=grid,
                Background=Brush(23,25,28),BorderBrush=current?Gold:Brush(46,50,55)};
            button.Click+=async (_,_)=>{ if(source!=f) await OpenLibraryPhoto62(f,libraryStrip); };
            ToolTipService.SetToolTip(button,Path.GetFileName(f));
            Strip.Children.Add(button);
            if(current&&original!=null) im.Source=original.Bitmap;
            else queue.Add((im,f));
        }
        foreach(var (im,file) in queue)
        {
            try
            {
                var image=await Task.Run(()=>Reader.Preview(file,256,token),token);
                if(token.IsCancellationRequested)return;
                im.Source=image.ToImage();
            }
            catch(OperationCanceledException){return;}
            catch(Exception){if(token.IsCancellationRequested)return;}
        }
    }
    async void Step(object sender,RoutedEventArgs e)
    {
        int i=index+(ReferenceEquals(sender,Next)?1:-1);
        if(i>=0&&i<sequence.Length)await OpenLibraryPhoto62(sequence[i],libraryStrip);
    }

    bool ProportionsAgree => developed==null || (reference??original) is not Display d ||
        Math.Abs((double)d.Width/d.Height/((double)developed.Width/developed.Height)-1)<.015;
    void ChangeLayer(object sender,RoutedEventArgs e)
    {
        Switch(ReferenceEquals(sender,ShowSource)?Layer.Original:ReferenceEquals(sender,ShowRender)?Layer.Developed:ReferenceEquals(sender,ShowReference)?Layer.Reference:Layer.Split);
    }
    void Switch(Layer next)
    {
        CancelPhotoGesture();
        if(next==Layer.Split&&photoCrop!=null&&!PhotoSourceSpace)UsePhotoSource();
        viewRevision++;detail.Cancel();
        var old=ZoomMaster;
        layer=next;
        MatchZoom(old);
        DisplayView();
    }
    void MatchZoom(Display? old)
    {
        if(ZoomMaster is Display d && old!=null && zoom>0)zoom*=old.Width/(double)d.Width;
    }
    static void Highlight(Button button,bool active)
    {
        button.Background=active?Brush(72,59,45):new SolidColorBrush(Colors.Transparent);
        button.Foreground=active?Gold:WhiteText;
    }
    void DisplayView()
    {
        if(!ready)return;
        bool split=layer==Layer.Split && developed!=null && ProportionsAgree;
        if(layer==Layer.Split&&!split)layer=Layer.Developed;
        ShowSource.IsEnabled=original!=null;
        ShowReference.IsEnabled=reference!=null;
        ShowRender.IsEnabled=developed!=null;
        ShowSplit.IsEnabled=developed!=null && ProportionsAgree;
        ToolTipService.SetToolTip(ShowSplit,ProportionsAgree?"拖动中线对照调色效果":"两幅图的宽高比不同，请单独查看");
        Highlight(ShowSource,layer==Layer.Original);Highlight(ShowRender,layer==Layer.Developed);
        Highlight(ShowReference,layer==Layer.Reference);Highlight(ShowSplit,split);
        ResetButton.IsEnabled=original!=null && (CurrentRecipe!=default || HasPhotoEdits);
        RefreshPhotoActions();
        if(HasPhotoGrade)
        {
            Backend.Text="高级调色 · CPU 预览";
            ToolTipService.SetToolTip(Backend,"原始分辨率下使用 16 位分层调色，包含曲线、HSL、细节和局部蒙版");
        }
        else if(Backend.Text=="高级调色 · CPU 预览")
        {
            bool realtime=gpu!=null&&gpu.Edge==Edge&&gpu.Reference==report;
            Backend.Text=realtime?"GPU 实时调色":"CPU 预览";
            ToolTipService.SetToolTip(Backend,realtime?gpu!.Adapter+"  ·  Direct3D 11  ·  FP16":null);
        }
        Welcome.Visibility=original==null?Visibility.Visible:Visibility.Collapsed;
        EmptyNavigator.Visibility=Welcome.Visibility;
        Seam.Visibility=Grip.Visibility=SplitTitles.Visibility=split?Visibility.Visible:Visibility.Collapsed;
        LeftTag.Text=(reference!=null?"参考 TIFF":"原片预览")+"  ·  按画幅对照";
        ImageA.Source=layer==Layer.Developed?PhotoDevelopedBitmap:Primary?.Bitmap;
        ImageB.Source=split?PhotoDevelopedBitmap:null;
        var d=split?PhotoDeveloped:Primary;
        Fit.IsEnabled=d!=null;
        ToolTipService.SetToolTip(One,"按原尺寸查看。显影和分屏将自动精算，双击可定位细节 (Ctrl+1)");
        if(d!=null)
        {
            string label=layer==Layer.Reference?"参考 TIFF":(split?"右侧 · ":"")+d.Caption;
            ImageLabel.Text=$"{label}   ·   {d.Width} × {d.Height}";
            var max=d.Bins.Max(b=>b.Max());
            var graphs=new[]{HistR,HistG,HistB};
            for(int i=0;i<3;i++)
            {
                var points=new PointCollection{new Point(0,94)};
                for(int x=0;x<256;x++)points.Add(new Point(x,94-92*Math.Sqrt(d.Bins[i][x]/(double)Math.Max(max,1))));
                points.Add(new Point(256,94));graphs[i].Points=points;
            }
        }
        else
        {
            ImageLabel.Text="滚轮缩放 · 拖动平移";ZoomLabel.Text="—";
            HistR.Points=new();HistG.Points=new();HistB.Points=new();
        }
        Draw();
    }
    Display? ZoomMaster => layer==Layer.Split?PhotoDeveloped:Primary;
    double Dpi => GpuPanel.CompositionScaleX>0?GpuPanel.CompositionScaleX:Root.XamlRoot?.RasterizationScale??1;
    double FitScale => ZoomMaster is Display d ? Math.Max(.001,Math.Min((View.ActualWidth-18)/d.Width,(View.ActualHeight-18)/d.Height)):1;
    double Scale => zoom==0?FitScale:zoom;
    void FitView(){detail.Cancel();zoom=offsetX=offsetY=0; DisplayView();}
    void FitClick(object sender,RoutedEventArgs e)=>FitView();
    async void OneClick(object sender,RoutedEventArgs e) =>
        await NativeZoomAsync(new Point(View.ActualWidth/2,View.ActualHeight/2));
    static bool FullPreview(Display d) =>
        Math.Max(d.Width,d.Height)>=Math.Max(d.OriginWidth,d.OriginHeight) &&
        Math.Min(d.Width,d.Height)>=Math.Min(d.OriginWidth,d.OriginHeight);
    bool NativeScale => layer is Layer.Developed or Layer.Split
        ? developedNative && (!changed||live) && !photoGradeDirty && (!HasPhotoGrade||photoMaster!=null)
        : Primary is Display d && FullPreview(d);
    async Task NativeZoomAsync(Point position)
    {
        if(ZoomMaster==null||photoSaving||(busy && layer is Layer.Developed or Layer.Split))return;
        var token=Renew(ref detail);
        int revision=++viewRevision;
        try
        {
            if(layer is Layer.Developed or Layer.Split)
            {
                await EnsurePhotoPrecision(revision,token);
            }
            if(layer!=Layer.Developed && Primary is Display current && !FullPreview(current))
            {
                bool isRef=layer==Layer.Reference || (layer==Layer.Split && reference!=null);
                string path=(isRef?referencePath:source)!;
                ZoomLabel.Text="读取细节…";
                var frame=await Task.Run(()=>Reader.Preview(path,0,token),token);
                token.ThrowIfCancellationRequested();
                var before=ZoomMaster;
                var upgraded=Display.From(frame);
                if(isRef)reference=upgraded;else original=upgraded;
                MatchZoom(before); DisplayView();
                if(!FullPreview(upgraded)) Warn("内嵌图小于照片尺寸。请切换到显影查看原尺寸细节。");
            }
            if(!token.IsCancellationRequested && NativeScale)ZoomAt(1/Dpi,position);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!token.IsCancellationRequested){Draw();Warn(ex.Message);}}
    }
    void ViewSized(object sender,SizeChangedEventArgs e){if(ready)Draw();}
    void MatchDpi(double dpi)
    {
        if(lastDpi>0 && dpi!=lastDpi && zoom>0)
        {
            double ratio=lastDpi/dpi;
            zoom*=ratio;offsetX*=ratio;offsetY*=ratio;
        }
        lastDpi=dpi;
    }
    void Draw()
    {
        if(closed)return;
        MatchDpi(Dpi);
        var vw=View.ActualWidth;var vh=View.ActualHeight;
        if(vw<=0 || vh<=0)return;
        View.Clip=new RectangleGeometry{Rect=new Rect(0,0,vw,vh)};
        GpuPanel.Width=vw;GpuPanel.Height=vh;
        if(ZoomMaster is not Display d){ClearClips();NavRect.Visibility=Visibility.Collapsed;GpuPanel.Opacity=0;PhotoGuides.Visibility=Visibility.Collapsed;photoSurface?.Clear();return;}
        double w=d.Width*Scale,h=d.Height*Scale;
        double xmax=Math.Max(0,(w-vw)*.5),ymax=Math.Max(0,(h-vh)*.5);
        offsetX=Math.Clamp(offsetX,-xmax,xmax);offsetY=Math.Clamp(offsetY,-ymax,ymax);
        double x=(vw-w)/2+offsetX,y=(vh-h)/2+offsetY;
        if(NativeScale && zoom>0 && Math.Abs(zoom*Dpi-1)<.001)
        {
            // At 100%, put pixel centres on physical pixel centres even
            // when the panel has an odd extent or the pan was fractional.
            x=Math.Round(x*Dpi)/Dpi;y=Math.Round(y*Dpi)/Dpi;
        }
        // Keep each aspect ratio intact. For similar but different crops,
        // align the frame centres and cover the shared viewport on the left.
        double aw=w,ah=h;
        if(layer==Layer.Split && Primary is Display left)
        {
            double cover=Math.Max(w/left.Width,h/left.Height);
            aw=left.Width*cover;ah=left.Height*cover;
        }
        ImageA.Width=aw;ImageA.Height=ah; ImageB.Width=w;ImageB.Height=h;
        Canvas.SetLeft(ImageA,x-(aw-w)/2);Canvas.SetLeft(ImageB,x);
        Canvas.SetTop(ImageA,y-(ah-h)/2);Canvas.SetTop(ImageB,y);
        ImageA.Clip=layer==Layer.Split?new RectangleGeometry{Rect=new Rect((aw-w)/2,(ah-h)/2,w,h)}:null;
        var seam=seamRatio*vw;
        var cut=Math.Clamp(seam-x,0,w);
        ImageB.Clip=new RectangleGeometry{Rect=new Rect(cut,0,w-cut,h)};
        if(gpu!=null && photoCrop==null && !PhotoGradeShowing && (live || gpu.Reference==report) && layer is Layer.Developed or Layer.Split)
        {
            try
            {
                gpu.Present(GpuPanel,!live,CurrentRecipe,x,y,w,h,layer==Layer.Split?seam:0);
                GpuPanel.Opacity=1;
            }
            catch(Exception e)
            {
                // A resize or DPI change may trigger this after a keyboard
                // adjustment, without another slider event to commit it.
                bool needsCommit=live && refining;
                if(live && e is OutOfMemoryException)
                {
                    // A native 45 MP intermediate may fail on the first
                    // actual draw, long after the FP16 upload succeeded.
                    FinishLive();
                    gpu.Clear(keepExact:true);rejectedEdge=committedEdge;
                    Backend.Text="CPU 预览";
                    ToolTipService.SetToolTip(Backend,"显存不足，切换尺寸或换片后可重试。");
                }
                else GpuFallback(e.Message);
                refining=false;
                if(needsCommit)Schedule(false);
            }
        }
        else GpuPanel.Opacity=0;
        DrawNavigator(d,new Rect(x,y,w,h));DisplayClips(d,new Rect(x,y,w,h));
        DrawPhotoTools(new Rect(x,y,w,h),layer==Layer.Split?seam:0);
        Seam.Height=vh;Canvas.SetLeft(Seam,seam-1);
        Canvas.SetLeft(Grip,seam-15);Canvas.SetTop(Grip,vh/2-15);
        ZoomLabel.Text=(NativeScale?"":PhotoGradeShowing?"调色预览 ":"预览 ")+$"{100*Scale*Dpi:0.#}%";
        Highlight(Fit,zoom==0);Highlight(One,NativeScale && zoom>0&&Math.Abs(zoom*Dpi-1)<.001);
    }
    void ZoomAt(double value,Point pos)
    {
        var ratio=value/Scale;
        offsetX=offsetX*ratio+(pos.X-View.ActualWidth/2)*(1-ratio);
        offsetY=offsetY*ratio+(pos.Y-View.ActualHeight/2)*(1-ratio);
        zoom=value;Draw();
    }
    void Wheel(object sender,PointerRoutedEventArgs e)
    {
        if(ZoomMaster==null)return;
        if(photoPointer!=null){e.Handled=true;return;}
        if(PhotoToolWheel(e))return;
        detail.Cancel();
        var p=e.GetCurrentPoint(Stage);double scale=Scale*Math.Pow(1.18,p.Properties.MouseWheelDelta/120.0);
        ZoomAt(Math.Clamp(scale,Math.Min(FitScale,.05),Math.Max(8/Dpi,FitScale)),p.Position);
        e.Handled=true;
    }
    void BeginDrag(object sender,PointerRoutedEventArgs e)
    {
        if(ZoomMaster==null)return;
        pointer=e.GetCurrentPoint(Stage).Position;
        dragLine=layer==Layer.Split&&Math.Abs(pointer.X-View.ActualWidth*seamRatio)<20;
        if(!dragLine&&BeginPhotoPointer(e,pointer))return;
        dragging=Stage.CapturePointer(e.Pointer);
    }
    void MoveDrag(object sender,PointerRoutedEventArgs e)
    {
        if(!dragging){ReadPixel66(e.GetCurrentPoint(Stage).Position);MovePhotoPointer(e);return;}
        var pt=e.GetCurrentPoint(Stage).Position;
        if(dragLine)seamRatio=Math.Clamp(pt.X/Math.Max(1,View.ActualWidth),.03,.97);
        else{offsetX+=pt.X-pointer.X;offsetY+=pt.Y-pointer.Y;}
        pointer=pt; Draw();
    }
    void EndDrag(object sender,PointerRoutedEventArgs e)
    {
        if(photoPointer==e.Pointer.PointerId)EndPhotoPointer(e);
        dragging=false;Stage.ReleasePointerCapture(e.Pointer);
    }
    void LostDrag(object sender,PointerRoutedEventArgs e)
    {
        if(photoPointer==e.Pointer.PointerId)CancelPhotoGesture();
        dragging=false;
    }
    async void DoubleZoom(object sender,DoubleTappedRoutedEventArgs e)
    {
        if(ZoomMaster==null)return;
        if(PhotoEditing&&(photoTool!=0||photoHandles.Hit(e.GetPosition(Stage))>=0))return;
        if(zoom==0)await NativeZoomAsync(e.GetPosition(Stage));else FitView();
    }
}
