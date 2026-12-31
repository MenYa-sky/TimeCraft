using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Diagnostics;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    CancellationTokenSource proofJob=new();
    Task proofTask=Task.CompletedTask;
    TimeKeys? proofRecipe;
    Frame? proofProxy;
    Framing? proofCrop;
    int proofSourceWidth,proofSourceHeight;
    void ProofCoordinateClick(object sender,RoutedEventArgs e)=>proofTask=ChangeProofSpace();
    async Task ChangeProofSpace()
    {
        if(proofRecipe?.Crop is not {} crop||proofBusy||repairing||proofLoading)return;
        bool rerun=proofCurrent!=null;
        proofCrop=proofCrop==null?crop:null;
        proofX=proofY=.5;proofProxy=null;
        int at=proofIndex;
        var session=proofSession;
        await ProofSelect(at);
        if(rerun&&session==proofSession&&at==proofIndex&&!closed&&proofProxy!=null)await RunProof();
    }
    MasterImage? proofCurrent,proofBefore;
    byte[]? proofAlpha;
    string? proofRoot;
    int[] proofKeys=[],proofLayers=[];
    int proofIndex,proofZoom,proofMode,proofOverlay;
    bool proofSync,proofBusy,proofExiting,proofLoading;
    double proofX,proofY;
    uint? proofPointer;
    Point proofStart;
    ProofArea proofArea,proofDrag;
    double ProofDpi=>Root.XamlRoot?.RasterizationScale??1;

    async void ProofEnter(object sender,RoutedEventArgs e)
    {
        if(!inTime||timeBusy||editBusy||clip is not {} current)return;
        StopTimePlay();EndLightReference();EndBrush();CancelGradeMaskGesture();timeRead.Cancel();
        timeBusy=true;
        TimeWorkspace.Visibility=Visibility.Collapsed;
        Root.AllowDrop=LibraryTab.IsEnabled=PhotoTab.IsEnabled=StackTab.IsEnabled=TimeTab.IsEnabled=EditTab.IsEnabled=false;
        ProofPanel.Visibility=Visibility.Visible;
        Root.XamlRoot.Changed+=ProofDpiChanged;
        try
        {
            proofSync=true;
            proofSession=Guid.NewGuid();timeHistory.EndGroup();
            proofRecipe=keys.Snapshot();proofCrop=TimeSourceSpace?null:proofRecipe.Crop;
            proofRoot=TimeOriginals;
            proofKeys=keys.EveryKey().Distinct().Order().ToArray();
            ProofKeys.ItemsSource=proofKeys.Select(i=>$"◆   第 {i+1} 帧    ·    {TimeClip.Code(i)}").ToArray();
            ProofKeys.IsEnabled=proofKeys.Length>0;
            ProofKeys.PlaceholderText=proofKeys.Length==0?"暂无关键帧，可输入帧号":"选择关键帧";
            ProofNumber.Maximum=current.Count;
            var layers=new List<int>{1,3,2,4};
            var labels=layers.Select(k=>TimeNames[k]).ToList();
            int[] local=[0,0,0];
            for(int i=0;i<AllGrades.Length;i++)
            {
                var g=AllGrades[i];
                if(g.Kind==0)continue;
                layers.Add(5+i);
                labels.Add($"{TimeNames[g.Parent==2?3:g.Parent]} · {GradeName(g,++local[g.Parent])}{(g.IsHidden?" · 已隐藏":"")}");
            }
            proofLayers=layers.ToArray();
            ProofLayer.ItemsSource=labels;
            ProofLayer.SelectedIndex=Math.Max(0,layers.IndexOf(LocalGrade is {} selected?5+Array.IndexOf(AllGrades,selected):activeLayer));
            ProofStyle.SelectedIndex=ProofMode.SelectedIndex=0;
            ProofLift.IsChecked=ProofProxyOnly.IsChecked=false;
            ProofLink.Visibility=current is {Source:null,Scale:4}?Visibility.Visible:Visibility.Collapsed;
            ProofEdgeHint.Text=keys.Edge is {} edge?$"原片细化参考帧 {edge.Reference+1}  ·  仅右侧显示":"沿用基础边缘  ·  仅右侧显示";
            proofX=proofY=.5;proofZoom=1;
            proofSync=false;
            await (proofTask=ProofSelect(frameIndex));
        }
        catch(Exception ex){if(!closed){CloseProof();TimeMessage(ex.Message);}}
        finally{proofSync=false;}
    }

    void ProofKeyChanged(object sender,SelectionChangedEventArgs e)
    {
        int n=ProofKeys.SelectedIndex;
        if(!proofSync&&!proofBusy&&proofRecipe!=null&&n>=0)
            proofTask=ProofSelect(proofKeys[n]);
    }
    void ProofNumberChanged(NumberBox sender,NumberBoxValueChangedEventArgs e)
    {
        if(!proofSync&&!proofBusy&&proofRecipe!=null)
            proofTask=ProofSelect(double.IsFinite(e.NewValue)?(int)Math.Round(e.NewValue)-1:proofIndex);
    }
    void ProofHome(object sender,RoutedEventArgs e)=>proofTask=ProofSelect(frameIndex);

    void ClearTrial()
    {
        proofSource=null;proofCurrent=proofBefore=null;proofAlpha=null;proofOverlay=0;
        ProofLeft.Source=ProofRight.Source=null;
        ProofProxyOnly.IsChecked=false;
        ProofBox.Visibility=Visibility.Collapsed;
    }

    async Task ProofSelect(int index)
    {
        if(proofRecipe is not {} recipe||clip is not {} current||proofBusy)return;
        index=Math.Clamp(index,0,current.Count-1);
        proofSync=true;
        ProofNumber.Value=index+1;
        ProofKeys.SelectedIndex=Array.IndexOf(proofKeys,index);
        proofSync=false;
        if(proofIndex==index&&proofProxy!=null)return;
        var ct=Renew(ref proofJob);
        proofIndex=index;ClearTrial();proofProxy=null;ProofOverview.Source=null;
        ProofFile.Text=$"第 {index+1} / {current.Count} 帧   ·   {current.Centers[index]}";
        proofLoading=true;
        ProofStatus.Text="正在读取代理…";
        ProofControls();PaintProof();
        try
        {
            var crop=proofCrop;
            var proxy=await Task.Run(async ()=>{
                await timeGate.WaitAsync(ct);
                try
                {
                    var frame=await current.Read(index,1280,ct);
                    ct.ThrowIfCancellationRequested();
                    return current.Apply(frame,recipe,index,ct:ct).Framed(crop,ct);
                }
                finally{timeGate.Release();}
            },ct);
            if(closed||ct.IsCancellationRequested)return;
            proofLoading=false;proofProxy=proxy;ProofOverview.Source=proxy.ToImage();
            ProofStatus.Text="已载入同帧调色代理。试算仅保留这一帧的原片结果。";
            ProofControls();PaintProof();
        }
        catch(Exception ex)
        {
            if(!closed&&!ct.IsCancellationRequested){proofLoading=false;ProofStatus.Text=ex.Message;ProofControls();}
        }
    }

    void ProofControls()
    {
        RefreshHistory();
        ProofCoordinates.Content=proofCrop==null?"查看成片取景":"切换原图修正蒙版";
        ProofCoordinates.IsEnabled=!proofBusy&&!proofLoading;
        ProofKeys.IsEnabled=!proofBusy&&proofKeys.Length>0;
        ProofMode.IsEnabled=ProofLink.IsEnabled=ProofBack.IsEnabled=ProofNumber.IsEnabled=!proofBusy;
        ProofLink.Content=proofRoot==null?"选择原始 NEF 目录":"更换原始 NEF 目录";
        ToolTipService.SetToolTip(ProofLink,proofRoot);
        ProofRun.Content=proofBusy?"取消计算":proofProxy==null&&!proofLoading?"重新读取代理":"试算此帧";
        ProofRun.IsEnabled=!proofExiting;
        ProofLayer.IsEnabled=ProofStyle.IsEnabled=proofCurrent!=null&&!proofBusy;
        ProofProgress.IsActive=proofBusy;
        ProofTip.Text=proofBusy?"正在从原始素材回算…":"选择帧号后，点击「试算此帧」";
        ProofPending.Visibility=proofCurrent==null?Visibility.Visible:Visibility.Collapsed;
        ProofProxyOnly.Visibility=proofBefore!=null&&proofMode==ProofMode.SelectedIndex?Visibility.Visible:Visibility.Collapsed;
        ProofClose.IsEnabled=!proofExiting;
        RepairControls();
    }

    void ProofModeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(proofSync||proofRecipe==null||proofBusy)return;
        ProofProxyOnly.IsChecked=false;
        if(proofCurrent!=null)ProofStatus.Text=ProofMode.SelectedIndex!=0&&ProofMode.SelectedIndex!=proofMode?
            "当前显示代理与原片，点击「试算此帧」生成所选对照。":"已切换对照显示。";
        ProofControls();PaintProof();
    }

    async void ProofChooseRoot(object sender,RoutedEventArgs e)
    {
        try
        {
            if(await TimeFolder() is not string folder||closed||proofRecipe==null||proofBusy)return;
            proofRoot=folder;ClearTrial();ProofControls();PaintProof();
            ProofStatus.Text="试算时核对原片与堆栈记录。";
        }
        catch(Exception ex){if(!closed)ProofStatus.Text=ex.Message;}
    }

    void ProofRunClick(object sender,RoutedEventArgs e)
    {
        if(proofBusy){CancelProof();return;}
        proofTask=proofLoading?AfterProxy(proofTask,proofJob.Token):proofProxy==null?ProofSelect(proofIndex):RunProof();
    }

    async Task AfterProxy(Task loading,CancellationToken ct)
    {
        ProofRun.IsEnabled=false;
        await loading;
        if(!closed&&!ct.IsCancellationRequested&&proofProxy!=null)await RunProof();
    }

    void CancelProof()
    {
        proofJob.Cancel();ProofStatus.Text="正在取消，等待当前处理步骤结束…";
        ProofRun.IsEnabled=false;
    }

    async Task RunProof()
    {
        if(proofBusy||clip is not {} current||proofRecipe is not {} recipe||proofProxy==null)return;
        int index=proofIndex,mode=ProofMode.SelectedIndex;
        var ct=Renew(ref proofJob);
        proofBusy=true;ClearTrial();ProofControls();PaintProof();
        var clock=Stopwatch.StartNew();
        IProgress<string> progress=new Progress<string>(s=>{
            if(!closed&&proofBusy&&!ct.IsCancellationRequested&&proofJob.Token==ct)
                ProofStatus.Text=$"第 {index+1} 帧   ·   {s}";
        });
        try
        {
            if(current is {Source:null,Scale:4}&&proofRoot==null)
            {
                ProofStatus.Text="请选择对应堆栈任务的原始 NEF 文件夹";
                proofRoot=await TimeFolder();
                if(proofRoot==null){ProofStatus.Text="未选择原片目录";return;}
            }
            ProofStatus.Text=$"核对原始素材   ·   第 {index+1} 帧";
            var root=proofRoot;
            var crop=proofCrop;
            var pair=await Task.Run(async ()=>{
                if(crop==null)
                {
                    var original=await ProofRender.Capture(current,recipe,index,root,mode,progress.Report,ct);
                    return (original.Current,original.Before,Source:(ProofSource?)original.Source,original.Current.Width,original.Current.Height);
                }
                var source=await ProofRender.Run(current,recipe,index,root,mode,progress.Report,ct);
                var result=crop.Master(source.Current,ct);
                var before=source.Before==null?null:ReferenceEquals(source.Current,source.Before)?result:
                    crop.Master(source.Before,ct);
                return (Current:result,Before:before,Source:(ProofSource?)null,source.Current.Width,source.Current.Height);
            },ct);
            ct.ThrowIfCancellationRequested();
            if(closed||!ReferenceEquals(recipe,proofRecipe))return;
            proofSourceWidth=pair.Width;proofSourceHeight=pair.Height;
            proofSource=pair.Source;proofCurrent=pair.Current;proofBefore=pair.Before;proofMode=mode;
            ProofStatus.Text=$"第 {index+1} 帧   ·   原片回算 {clock.Elapsed.TotalSeconds:F1} 秒   ·   "+
                (ReferenceEquals(pair.Before,pair.Current)?"所选调整未生效，两侧结果相同。":"仅供检查，未写入工程。");
        }
        catch(Exception ex)
        {
            if(!closed)ProofStatus.Text=ct.IsCancellationRequested?"已取消原片试算":$"试算失败   ·   {ex.Message}";
        }
        finally{FinishProof();}
        if(!closed&&proofCurrent!=null&&ProofStyle.SelectedIndex>0)await LoadProofMask();
    }

    void ProofMaskChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!proofSync&&!proofBusy&&proofCurrent!=null)proofTask=LoadProofMask();
    }

    async Task LoadProofMask()
    {
        if(ProofLayer.SelectedIndex<0||proofRecipe is not {} recipe||proofCurrent is not {} full||clip is not {} current)return;
        int overlay=proofLayers[ProofLayer.SelectedIndex],index=proofIndex;
        if(ProofStyle.SelectedIndex==0||proofOverlay==overlay){PaintProof();return;}
        var ct=Renew(ref proofJob);
        proofBusy=true;proofAlpha=null;proofOverlay=0;
        ProofControls();PaintProof();
        ProofStatus.Text="正在计算原片蒙版覆盖…";
        try
        {
            var crop=proofCrop;
            int w=crop==null?full.Width:proofSourceWidth,h=crop==null?full.Height:proofSourceHeight;
            var alpha=await Task.Run(()=>{
                var raw=ProofMask.Render(current,recipe,index,overlay,w,h,ct);
                return crop?.Coverage(raw,w,h,ct)??raw;
            },ct);
            ct.ThrowIfCancellationRequested();
            if(closed)return;
            proofAlpha=alpha;proofOverlay=overlay;
            ProofStatus.Text="右侧显示原片蒙版。白色或红色表示选中，黑白图中的灰色表示部分覆盖。";
        }
        catch(Exception ex)
        {
            if(!closed)
            {
                ProofStyle.SelectedIndex=0;
                ProofStatus.Text=ct.IsCancellationRequested?"已取消蒙版计算":ex.Message;
            }
        }
        finally{FinishProof();}
    }

    void FinishProof()
    {
        proofBusy=false;
        if(closed)return;
        if(proofExiting){CloseProof();return;}
        ProofControls();PaintProof();
    }

    void ProofExit(object sender,RoutedEventArgs e)
    {
        if(proofBusy){proofExiting=true;ProofClose.IsEnabled=false;CancelProof();return;}
        CloseProof();
    }

    void CloseProof()
    {
        ResetRepair();proofSession=Guid.Empty;
        proofJob.Cancel();proofExiting=proofLoading=false;proofPointer=null;
        proofTask=Task.CompletedTask;
        proofRecipe=null;proofProxy=null;proofRoot=null;proofCrop=null;
        ProofOverview.Source=null;ClearTrial();
        Root.XamlRoot.Changed-=ProofDpiChanged;
        ProofPanel.Visibility=Visibility.Collapsed;
        TimeWorkspace.Visibility=Visibility.Visible;
        Root.AllowDrop=LibraryTab.IsEnabled=PhotoTab.IsEnabled=StackTab.IsEnabled=TimeTab.IsEnabled=EditTab.IsEnabled=true;
        timeBusy=false;TimeControls();SeekTime(frameIndex);
    }

    void ProofDpiChanged(XamlRoot sender,XamlRootChangedEventArgs e)=>PaintProof();
    void ProofResized(object sender,SizeChangedEventArgs e)=>PaintProof();
    void ProofRepaint(object sender,RoutedEventArgs e)=>PaintProof();
    void ProofScaleClick(object sender,RoutedEventArgs e)
    {
        proofZoom=ReferenceEquals(sender,ProofOne)?1:ReferenceEquals(sender,ProofTwo)?2:4;
        PaintProof();
    }
    void ProofWheel(object sender,PointerRoutedEventArgs e)
    {
        if(repairPointer!=null){e.Handled=true;return;}
        int delta=e.GetCurrentPoint(ProofView).Properties.MouseWheelDelta;
        if(delta==0)return;
        proofZoom=Math.Clamp(delta>0?proofZoom*2:proofZoom/2,1,4);
        e.Handled=true;PaintProof();
    }

    Rect ProofMapRect(Frame proxy)
    {
        double scale=Math.Min(ProofMap.ActualWidth/proxy.Width,ProofMap.ActualHeight/proxy.Height);
        double w=scale*proxy.Width,h=scale*proxy.Height;
        return new((ProofMap.ActualWidth-w)/2,(ProofMap.ActualHeight-h)/2,w,h);
    }
    void ProofLocate(object sender,PointerRoutedEventArgs e)
    {
        if(proofProxy==null)return;
        var rect=ProofMapRect(proofProxy);
        var p=e.GetCurrentPoint(ProofMap).Position;
        if(!rect.Contains(p))return;
        proofX=(p.X-rect.X)/rect.Width;proofY=(p.Y-rect.Y)/rect.Height;
        PaintProof();e.Handled=true;
    }
    void ProofDown(object sender,PointerRoutedEventArgs e)
    {
        if(RepairDown(e))return;
        var p=e.GetCurrentPoint(ProofView);
        if(proofProxy==null||!p.Properties.IsLeftButtonPressed||proofPointer!=null||!ProofView.CapturePointer(e.Pointer))return;
        proofStart=p.Position;proofPointer=e.Pointer.PointerId;proofDrag=proofArea;
        e.Handled=true;
    }
    void ProofMove(object sender,PointerRoutedEventArgs e)
    {
        if(RepairMove(e))return;
        if(proofPointer!=e.Pointer.PointerId||proofProxy==null)return;
        var p=e.GetCurrentPoint(ProofView).Position;
        var (w,h)=ProofSize();
        proofX=Math.Clamp((proofDrag.X+proofDrag.Width*.5+(proofStart.X-p.X)*ProofDpi/proofZoom)/w,0,1);
        proofY=Math.Clamp((proofDrag.Y+proofDrag.Height*.5+(proofStart.Y-p.Y)*ProofDpi/proofZoom)/h,0,1);
        PaintProof();e.Handled=true;
    }
    void ProofLost(object sender,PointerRoutedEventArgs e)
    {
        if(repairPointer==e.Pointer.PointerId)AbortRepairPath();
        if(proofPointer==e.Pointer.PointerId)proofPointer=null;
    }
    void ProofUp(object sender,PointerRoutedEventArgs e)
    {
        if(RepairUp(e))return;
        if(proofPointer!=e.Pointer.PointerId)return;
        proofPointer=null;ProofView.ReleasePointerCapture(e.Pointer);e.Handled=true;
    }

    (int,int) ProofSize()=>proofCurrent is {} full?(full.Width,full.Height):
        proofCrop!=null&&proofProxy is {} f?(f.OriginalWidth,f.OriginalHeight):
        proofRecipe?.Edge is {} edge?(edge.Width,edge.Height):(clip!.Width,clip.Height);

    void PaintProof()
    {
        if(proofRecipe==null||proofSync||closed)return;
        Highlight(ProofOne,proofZoom==1);Highlight(ProofTwo,proofZoom==2);Highlight(ProofFour,proofZoom==4);
        ProofInfo.Text="";
        ProofLeftTitle.Text="调色代理";ProofRightTitle.Text="原片回算";
        if(proofProxy is not {} proxy||ProofCell.ActualWidth<=0||ProofCell.ActualHeight<=0)return;
        try
        {
            var (w,h)=ProofSize();
            double dpi=ProofDpi;
            var area=proofArea=ProofArea.Fit(w,h,proofX,proofY,(int)(Math.Min(ProofCell.ActualWidth,ProofOtherCell.ActualWidth)*dpi),
                (int)(ProofCell.ActualHeight*dpi),proofZoom);
            int step=proofCrop==null&&clip!.Source?.Raw==true?(Math.Max(w,h)+1279)/1280:0;
            bool lift=ProofLift.IsChecked==true;
            var alpha=ProofStyle.SelectedIndex>0?proofAlpha:null;
            var before=repairing?proofCurrent:ProofProxyOnly.IsChecked==true||proofMode!=ProofMode.SelectedIndex?null:proofBefore;
            ProofLeftTitle.Text=repairing?"当前原片   ·   在左侧拖动平移":before==null?$"代理放大   ·   {proxy.Width} × {proxy.Height}":
                proofMode==1?"原片   ·   关闭明度与颜色降噪":"原片   ·   关闭局部调色";
            ProofRightTitle.Text=proofCurrent==null?"原片回算":alpha==null?$"当前原片   ·   {w} × {h}":
                $"{ProofLayer.SelectedItem}   ·   {ProofStyle.SelectedItem}";
            void Show(Image image,Frame frame)
            {
                image.Width=frame.Width/dpi;image.Height=frame.Height/dpi;
                image.Source=frame.ToImage();
            }
            Show(ProofLeft,area.Sample(w,h,before,proxy,step,lift));
            if(proofCurrent is {} full)Show(ProofRight,area.Sample(w,h,full,proxy,step,lift,alpha,ProofStyle.SelectedIndex));
            if(repairing)
            {
                RepairCanvas.Width=ProofRight.Width;RepairCanvas.Height=ProofRight.Height;
                RepairClip.Rect=new Rect(0,0,ProofRight.Width,ProofRight.Height);
                if(repairPointer!=null&&area!=repairArea)AbortRepairPath();
            }
            var map=ProofMapRect(proxy);
            ProofBox.Visibility=Visibility.Visible;
            ProofBox.Width=map.Width*area.Width/w;ProofBox.Height=map.Height*area.Height/h;
            Canvas.SetLeft(ProofBox,map.X+map.Width*area.X/w);
            Canvas.SetTop(ProofBox,map.Y+map.Height*area.Y/h);
            int x=area.X+area.Width/2,y=area.Y+area.Height/2;
            ProofInfo.Text=$"{proofZoom*100}%    ·    中心  X {x}   Y {y}    ·    区域 {area.Width} × {area.Height} px"+
                (alpha==null?"":$"    ·    中心覆盖 {alpha[y*w+x]/2.55:F1}%")+(lift?"    ·    显示 ×4":"");
        }
        catch(Exception ex)
        {
            ProofLeft.Source=ProofRight.Source=null;ProofBox.Visibility=Visibility.Collapsed;
            ProofStatus.Text="无法显示局部画面   ·   "+ex.Message;
        }
    }
}
