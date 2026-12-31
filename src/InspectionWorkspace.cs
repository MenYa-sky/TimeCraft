using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool inspecting,inspectCorners=true,inspectLoading;
    int inspectIndex,inspectZoom=1,inspectSelected,inspectStar=-1;
    double inspectX,inspectY;
    MasterImage? inspectSource;
    LensInspection? inspection;
    Framing? inspectedDraft;
    CancellationTokenSource inspectRead=new(),inspectDraw=new();
    readonly SemaphoreSlim inspectGate=new(1,1),inspectPaintGate=new(1,1);
    Task inspectLoadTask=Task.CompletedTask,inspectPaintTask=Task.CompletedTask;

    async Task DrainInspection()
    {
        await Task.WhenAll(inspectLoadTask,inspectPaintTask);
        // Superseded tasks can still be finishing a native call while the
        // newest, queued request has already observed cancellation.
        foreach(var gate in new[]{inspectGate,inspectPaintGate})
        {
            await gate.WaitAsync();
            gate.Release();
        }
    }

    void InspectToggleClick(object sender,RoutedEventArgs e)
    {
        if(inspecting){LeaveInspection();return;}
        if(!framingOpen||frameSource==null||lensBusy||!FramingApply.IsEnabled)
        {InspectToggle.IsChecked=false;return;}
        BeginInspection();
    }
    void BeginInspection()
    {
        inspectCorners=true;inspectZoom=1;inspectX=inspectY=0;
        inspectSelected=0;inspectStar=-1;
        InspectMode.SelectedIndex=0;InspectLift.IsChecked=false;InspectMarks.IsChecked=true;
        InspectToggle.IsChecked=true;InspectToggle.Content="返回取景";
        FramingPreview.Visibility=CropViewport.Visibility=CropOptions.Visibility=Visibility.Collapsed;
        InspectionPanel.Visibility=InspectNavigator.Visibility=Visibility.Visible;
        InspectSeek.Visibility=framingTime?Visibility.Visible:Visibility.Collapsed;
        InspectFrame.Maximum=framingClip?.Count??1;
        inspecting=true;Root.XamlRoot.Changed+=InspectDpiChanged;
        FramingScroll.ChangeView(null,0,null,true);
        RequestInspection(framingTime?frameIndex:0);
    }
    void LeaveInspection(bool closing=false)
    {
        if(!inspecting)return;
        inspecting=false;Root.XamlRoot.Changed-=InspectDpiChanged;
        inspectRead.Cancel();inspectDraw.Cancel();inspectLoading=false;
        InspectProgress.IsActive=false;
        inspectPointer=null;InspectView.ReleasePointerCaptures();
        ClearInspection();
        InspectToggle.IsChecked=false;InspectToggle.Content="原片分屏检查";
        FramingPreview.Visibility=CropViewport.Visibility=CropOptions.Visibility=Visibility.Visible;
        InspectionPanel.Visibility=InspectNavigator.Visibility=Visibility.Collapsed;
        FramingScroll.ChangeView(null,0,null,true);
        if(!closing)UpdateFraming();
    }
    void ClearInspection()
    {
        StopInspectDrag();inspectHits.Clear();
        inspectSource=null;inspection=null;inspectedDraft=null;inspectStar=-1;
        InspectView.Children.Clear();InspectRegions.Children.Clear();InspectOverview.Source=null;
        InspectSample.Text=InspectRadius.Text=InspectRed.Text=InspectBlue.Text=InspectOffset.Text=
            InspectGain.Text=InspectNoise.Text=InspectSize.Text="";
        FramingApply.IsEnabled=false;
    }

    // A private development request leaves the selected preview resolution,
    // grade cache, editor identity and history untouched. Reuse a precise
    // RGBA base when present, never an already warped master image.
    static async Task<MasterImage> InspectPhoto(string path,StackInput? input,Recipe basic,PhotoAdjustment[] items,
        SkyMask matte,bool guideNeeded,bool refine,PhotoGuide? guide,byte[]? rgba,int w,int h,CancellationToken ct)
    {
        if(rgba==null||guideNeeded&&guide==null&&basic!=default)
        {
            using var hold=Landscape.Lock(input??StackInput.Read(path));
            await using var worker=new Develop(path,basic.Color);
            using var cancel=ct.Register(worker.Dispose);
            if(guideNeeded&&guide==null&&basic!=default)
            {
                await using var neutralWorker=basic.Color==null?null:new Develop(path);
                var neutral=await (neutralWorker??worker).RunAsync(default,0,false,ct,true);
                guide=new(neutral.Rgba16!,neutral.Image.Width,neutral.Image.Height);
            }
            if(rgba==null)
            {
                var native=await worker.RunAsync(basic,0,false,ct,true);
                rgba=native.Rgba16!;w=native.Image.Width;h=native.Image.Height;
            }
        }
        ct.ThrowIfCancellationRequested();
        var reference=guideNeeded?new PhotoReference(guide??new PhotoGuide(rgba,w,h),refine):null;
        return PhotoPixels.Grade(rgba,w,h,items,matte,ct,reference);
    }

    void InspectSeekClick(object sender,RoutedEventArgs e)
    {
        if(!inspecting||framingClip==null)return;
        int index=ReferenceEquals(sender,InspectHome)?frameIndex:double.IsFinite(InspectFrame.Value)?
            (int)Math.Round(InspectFrame.Value)-1:inspectIndex;
        RequestInspection(Math.Clamp(index,0,framingClip.Count-1));
    }
    void InspectRetryClick(object sender,RoutedEventArgs e)
    {
        if(inspectLoading)
        {
            inspectRead.Cancel();inspectDraw.Cancel();inspectLoading=false;
            ClearInspection();InspectStatus("已取消原片回算。",false);return;
        }
        RequestInspection(inspectIndex);
    }
    void InspectStatus(string message,bool busy)
    {
        InspectWait.Visibility=InspectRetry.Visibility=Visibility.Visible;
        InspectProgress.IsActive=busy;
        InspectMessage.Text=message;
        InspectRetry.Content=busy?"取消试算":"重新读取原片";
    }
    void RequestInspection(int index)
    {
        if(!inspecting)return;
        var token=Renew(ref inspectRead);
        inspectDraw.Cancel();ClearInspection();
        inspectIndex=index;InspectFrame.Value=index+1;
        InspectFile.Text=framingClip is {} clip0?$"第 {index+1} / {clip0.Count} 帧   ·   {clip0.Centers[index]}":Path.GetFileName(source);
        FramingSize.Text="原片检查";
        InspectLabels((LensComparison)InspectMode.SelectedIndex);
        inspectLoading=true;InspectStatus(framingTime?"正在从原始素材回算当前帧…":"正在准备 16 位原片…",true);
        inspectLoadTask=LoadInspection(index,token);
    }
    bool SameInspectionInput()=>framingOpen&&inspecting&&!closed&&(framingTime?
        inTime&&ReferenceEquals(framingClip,clip)&&ReferenceEquals(framingRecipe,keys)&&ReferenceEquals(timeBase,framingInput):
        ReferenceEquals(framingInput,photoGradeSource));

    async Task LoadInspection(int index,CancellationToken ct)
    {
        try
        {
            await inspectGate.WaitAsync(ct);
            MasterImage image;
            try
            {
                if(!SameInspectionInput())throw new InvalidOperationException("素材已更改，请重新进入裁剪与镜头");
                if(framingClip is {} current)
                {
                    var recipe=framingRecipe!.Snapshot();
                    var originals=lensOriginals;
                    if(current is {Source:null,Scale:4}&&originals==null)
                        throw new InvalidDataException("请在右侧选择堆栈原片目录，检查需要从原始 NEF 重新计算。");
                    IProgress<string> report=new Progress<string>(s=>{
                        if(!ct.IsCancellationRequested&&inspectLoading&&!closed)
                            InspectMessage.Text=$"第 {index+1} 帧   ·   {s}";
                    });
                    image=(await Task.Run(()=>ProofRender.Run(current,recipe,index,originals,0,report.Report,ct),ct)).Current;
                }
                else
                {
                    var basic=CurrentRecipe;var items=photoGradeItems.ToArray();
                    var matte=photoMatte!;bool need=NeedsGradeGuide,refine=RefinesPhotoBoundary;
                    var guide=photoGuide?.Precise==true?photoGuide:null;
                    var path=source!;var rgba=photoFullBase;var input=photoGradeSource!;
                    var file=lensFiles.FirstOrDefault();long revision=photoGradeVersion;
                    image=await Task.Run(()=>InspectPhoto(path,file,basic,items,matte,need,refine,guide,
                        rgba,input.Width,input.Height,ct),ct);
                    if(!ct.IsCancellationRequested&&!closed&&(revision!=photoGradeVersion||source!=path||basic!=CurrentRecipe))
                        throw new InvalidOperationException("照片调色已更改，请重新读取原片");
                }
            }
            finally{inspectGate.Release();}
            if(ct.IsCancellationRequested||closed)return;
            if(!SameInspectionInput()||index!=inspectIndex)throw new InvalidOperationException("检查来源已更改，请重新进入取景");
            inspectSource=image;inspectLoading=false;
            InspectProgress.IsActive=false;InspectMessage.Text="正在测量星点与背景…";InspectRetry.Visibility=Visibility.Collapsed;
            QueueInspection();
        }
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested||closed)return;
            inspectLoading=false;InspectStatus(ex.Message,false);
        }
    }

    void InspectDpiChanged(XamlRoot sender,XamlRootChangedEventArgs e)=>QueueInspection();
    void InspectResize(object sender,SizeChangedEventArgs e)=>QueueInspection();
    void InspectModeChanged(object sender,SelectionChangedEventArgs e)=>QueueInspection();
    void InspectLiftClick(object sender,RoutedEventArgs e)=>QueueInspection();
    void InspectMarksClick(object sender,RoutedEventArgs e)
    {
        inspectStar=-1;
        if(inspectPaintTask.IsCompleted)DrawInspection();
    }
    void InspectLayout(object sender,RoutedEventArgs e)
    {
        StopInspectDrag();
        bool corners=ReferenceEquals(sender,InspectCorners);
        if(corners==inspectCorners)return;
        if(corners){inspectX=inspectY=0;}
        else if(inspection is {} result)
        {
            var area=result.Tiles[Math.Min(inspectSelected,result.Tiles.Length-1)].Area;
            inspectX=(area.X+area.Width*.5)/result.Width;inspectY=(area.Y+area.Height*.5)/result.Height;
        }
        else inspectX=inspectY=.5;
        inspectCorners=corners;inspectSelected=0;QueueInspection();
    }
    void InspectZoomClick(object sender,RoutedEventArgs e)
    {
        inspectZoom=ReferenceEquals(sender,Inspect4)?4:ReferenceEquals(sender,Inspect2)?2:1;QueueInspection();
    }
    void InspectResetClick(object sender,RoutedEventArgs e)
    {
        inspectX=inspectY=inspectCorners?0:.5;inspectSelected=0;QueueInspection();
    }
    void InspectLabels(LensComparison mode)
    {
        Highlight(InspectCorners,inspectCorners);Highlight(InspectPair,!inspectCorners);
        Highlight(Inspect1,inspectZoom==1);Highlight(Inspect2,inspectZoom==2);Highlight(Inspect4,inspectZoom==4);
        (InspectLeft.Text,InspectRight.Text)=mode switch{
            LensComparison.Color=>("校正前   /   无色差校正","校正后   /   仅横向色差"),
            LensComparison.Shading=>("校正前   /   无暗角补偿","校正后   /   暗角补偿"),
            LensComparison.Original=>("未校正原片   /   原生像素","校正后   /   当前取景"),
            _=>("校正前   /   同位置 · 关闭色差和暗角","校正后   /   当前取景")};
        InspectHelp.Text=mode==LensComparison.Original?"左侧按中心定位，保留原始畸变和倾斜。测量使用右侧对齐区域。":
            "点击缩略图定位。星点测量只切换色差，背景波动只切换暗角。";
        if(frameDraft.Optics?.Separate!=true&&frameDraft.Optics?.Shading is not >0&&frameDraft.Vignette==0)
            InspectHelp.Text+=" 当前未启用色差或暗角补偿。";
        FramingHint.Text=inspectCorners?"拖动四角同步向内查看，滚轮缩放。点选区域或星点查看读数。":"拖动画面平移，滚轮缩放。点击星点查看读数，点空白处恢复统计。";
    }
    void QueueInspection()
    {
        if(!inspecting||closed)return;
        if(inspection==null)InspectLabels((LensComparison)InspectMode.SelectedIndex);
        if(inspectSource is not {} source)return;
        var ct=Renew(ref inspectDraw);
        FramingApply.IsEnabled=false;inspectStar=-1;
        var size=InspectCell();
        if(size.W<2||size.H<2)return;
        inspectPaintTask=PaintInspection(source,frameDraft,size.W,size.H,ct);
    }
    async Task PaintInspection(MasterImage input,Framing settings,int w,int h,CancellationToken ct)
    {
        int zoom=inspectZoom;double x=inspectX,y=inspectY;
        var mode=(LensComparison)InspectMode.SelectedIndex;
        bool corners=inspectCorners,lift=InspectLift.IsChecked==true;
        try
        {
            await Task.Delay(24,ct);
            await inspectPaintGate.WaitAsync(ct);
            LensInspection result;
            try{result=await Task.Run(()=>LensInspection.Inspect(input,settings,w,h,zoom,corners,x,y,mode,lift,ct),ct);}
            finally{inspectPaintGate.Release();}
            if(closed||ct.IsCancellationRequested)return;
            if(!SameInspectionInput()||input!=inspectSource||settings!=frameDraft)
                throw new InvalidOperationException("检查来源已更改，请重新进入取景");
            if(inspection==null||inspection.Width!=result.Width||inspection.Height!=result.Height||
                inspection.Tiles[0].Area.Zoom!=zoom||inspection.Tiles.Length!=result.Tiles.Length)StopInspectDrag();
            inspection=result;inspectedDraft=settings;
            InspectLabels(mode);
            InspectWait.Visibility=Visibility.Collapsed;
            InspectOverview.Source=result.Navigator.ToImage();
            InspectSize.Text=$"{result.Width} × {result.Height}";
            FramingSize.Text="RGB16    ·    "+InspectSize.Text;
            DrawInspection();
            FramingApply.IsEnabled=!lensBusy;
        }
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested||closed)return;
            ClearInspection();InspectStatus(ex.Message,false);
        }
    }
}
