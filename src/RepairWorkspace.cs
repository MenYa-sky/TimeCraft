using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    ProofSource? proofSource;
    RepairDraft? repairDraft,repairBasis;
    readonly List<RepairStroke> pendingRedo=[];
    byte[]? repairOriginal;
    int repairStyle;
    bool repairing=>repairDraft!=null;
    readonly List<RepairStroke> repairStrokes=[];
    readonly List<Point> repairPath=[];
    uint? repairPointer;
    ProofArea repairArea;

    void RepairControls()
    {
        bool readyToEdit=proofSource!=null&&!proofBusy;
        ProofCoordinates.Visibility=proofRecipe?.Crop!=null&&!repairing?Visibility.Visible:Visibility.Collapsed;
        RepairOpen.Visibility=repairing||proofCrop!=null?Visibility.Collapsed:Visibility.Visible;
        RepairOpen.IsEnabled=readyToEdit;
        RepairHistory.Visibility=proofCrop==null&&!repairing&&(CanReplayProof(false)||CanReplayProof(true))?Visibility.Visible:Visibility.Collapsed;
        RepairRevert.IsEnabled=readyToEdit&&CanReplayProof(false);
        RepairRedo.IsEnabled=readyToEdit&&CanReplayProof(true);
        RepairStrokeRedo.IsEnabled=!proofBusy&&pendingRedo.Count>0;
        ProofChooser.Visibility=repairing?Visibility.Collapsed:Visibility.Visible;
        ProofRun.Visibility=repairing?Visibility.Collapsed:Visibility.Visible;
        RepairPanel.Visibility=RepairCanvas.Visibility=repairing?Visibility.Visible:Visibility.Collapsed;
        if(!repairing)return;
        ProofClose.IsEnabled=ProofLayer.IsEnabled=false;
        ProofProxyOnly.Visibility=Visibility.Collapsed;
        RepairUndo.IsEnabled=!proofBusy&&repairStrokes.Count!=0;
        RepairApply.IsEnabled=proofBusy||repairStrokes.Count!=0;
        RepairLeave.IsEnabled=RepairMode.IsEnabled=RepairRadius.IsEnabled=RepairFeather.IsEnabled=!proofBusy;
        RepairApply.Content=proofBusy?"取消计算":$"应用到整段   ·   {repairStrokes.Count} 笔";
        RepairModeHint();
    }

    void RepairSizeChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(ready&&repairing)RepairModeHint();
    }
    void RepairModeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||!repairing)return;
        if(ReferenceEquals(sender,RepairGuide)&&RepairGuide.SelectedIndex==(int)BrushGuide.Windows)
            RepairMode.SelectedIndex=proofOverlay==1?1:0;
        RepairModeHint();
    }

    BrushGuide ActiveGuide=>RepairMode.SelectedIndex is 0 or 1&&RepairGuide.SelectedIndex>0?
        (BrushGuide)RepairGuide.SelectedIndex:BrushGuide.Off;

    void RepairModeHint()
    {
        RepairRadiusText.Text=$"半径   {RepairRadius.Value:0} 原片像素";
        RepairFeatherText.Text=$"羽化   {RepairFeather.Value:0}%";
        var guide=ActiveGuide;
        RepairMode.IsEnabled=!proofBusy&&guide!=BrushGuide.Windows;
        RepairGuide.IsEnabled=!proofBusy&&RepairMode.SelectedIndex is 0 or 1;
        GuideOptions.Visibility=guide==BrushGuide.Off?Visibility.Collapsed:Visibility.Visible;
        GuideStrength.IsEnabled=!proofBusy;
        GuideStrengthText.Text=$"边缘保护   {GuideStrength.Value:0}   ·   越高越严格";
        RepairHint.Text=guide switch{
            BrushGuide.Windows=>"刷过楼体内成排亮窗或反光，自动补地景。仅填有周围结构支持的区域。",
            BrushGuide.Ridge=>"沿分界涂抹，保护山脊另一侧。天空在上、地景在下时使用。",
            BrushGuide.Building=>"从要修正的一侧落笔，沿楼体边缘涂抹。遇到连续轮廓自动收边。",
            BrushGuide.Luminance=>"以落笔处亮度取样。只修正与起点亮度相近且连通的区域。",
            BrushGuide.Color=>"以落笔处颜色取样。只修正与起点色彩相近且连通的区域。",
            BrushGuide.Combined=>"从目标区域内部落笔，按原片亮度和颜色限制笔画。左图可平移。",
            _=>RepairMode.SelectedIndex switch{
            2=>"在右图刷过山脊细线与噪点。避开细枝等需要保留的细节。",
            3=>"刷过孤立的小亮窗。大面积反光请直接补地景或擦除。",
            _=>repairDraft?.Motion!=null?"右图涂抹，左图平移。修正随蒙版组运动，并受父层裁切。":
                "右图涂抹，左图平移。整段使用相同位置，局部蒙版受父层裁切。"}};
    }

    void RepairEnter(object sender,RoutedEventArgs e)=>proofTask=BeginRepair();
    async Task BeginRepair()
    {
        if(repairing||proofBusy||proofRecipe is not {} recipe||clip is not {} current||
            proofCurrent is not {} full||proofSource==null||ProofLayer.SelectedIndex<0)return;
        int overlay=proofLayers[ProofLayer.SelectedIndex],index=proofIndex;
        int w=full.Width,h=full.Height;
        repairStyle=ProofStyle.SelectedIndex;
        var old=overlay==proofOverlay?proofAlpha:null;
        var ct=Renew(ref proofJob);
        proofBusy=true;ProofControls();ProofStatus.Text="正在载入原片修正区域…";
        try
        {
            var pair=await Task.Run(()=>{
                var visible=old??ProofMask.Render(current,recipe,index,overlay,w,h,ct);
                return (visible,draft:RepairDraft.Begin(current,recipe,index,overlay,w,h,visible,ct));
            },ct);
            ct.ThrowIfCancellationRequested();
            if(closed)return;
            repairOriginal=proofAlpha=pair.visible;proofOverlay=overlay;
            repairBasis=repairDraft=pair.draft;
            ProofStyle.SelectedIndex=Math.Max(1,repairStyle);
            var modes=new List<string>{
                overlay==1?"补天空":overlay==3?"补地景":"添加选区",
                overlay==1?"补地景":overlay==3?"补天空":"擦除选区"};
            if(!repairDraft.Gradient)modes.AddRange(["去杂点与细线","填补小孔"]);
            var guides=new List<string>{"普通画笔","亮度引导","颜色引导","亮度与颜色引导","建筑轮廓吸附"};
            if(overlay is 1 or 3)guides.AddRange(["山脊保护","连续亮窗 · 补地景"]);
            RepairGuide.ItemsSource=guides;
            RepairGuide.SelectedIndex=0;
            RepairMode.ItemsSource=modes;
            RepairMode.SelectedIndex=0;
            ProofStatus.Text=$"修正「{ProofLayer.SelectedItem}」   ·   在右侧原片上绘制，应用后同步到 {current.Count} 帧";
        }
        catch(Exception ex){if(!closed)ProofStatus.Text=ct.IsCancellationRequested?"已取消修正准备":ex.Message;}
        finally{FinishProof();}
    }

    void ResetRepair()
    {
        AbortRepairPath();repairDraft=repairBasis=null;repairOriginal=null;
        repairStrokes.Clear();pendingRedo.Clear();
    }
    void RepairLeaveClick(object sender,RoutedEventArgs e)
    {
        if(!repairing||proofBusy)return;
        proofAlpha=repairOriginal;ResetRepair();
        proofSync=true;ProofStyle.SelectedIndex=repairStyle;proofSync=false;
        ProofStatus.Text="草稿已取消，原有蒙版未更改。";ProofControls();PaintProof();
    }
    void RepairUndoClick(object sender,RoutedEventArgs e)
    {
        if(repairStrokes.Count!=0&&!proofBusy)proofTask=ShowRepair(null);
    }

    void RepairStrokeRedoClick(object sender,RoutedEventArgs e)
    {
        if(pendingRedo.Count!=0&&!proofBusy)proofTask=ShowRepair(pendingRedo[^1],redo:true);
    }

    async Task ShowRepair(RepairStroke? stroke,BrushGuide guide=BrushGuide.Off,bool redo=false)
    {
        if(stroke==null&&repairStrokes.Count==0||redo&&pendingRedo.Count==0)return;
        if(proofBusy||repairDraft is not {} draft||proofCurrent is not {} full)return;
        if(stroke!=null&&repairStrokes.Count>=128){ProofStatus.Text="每次最多 128 笔，请先应用到整段";return;}
        int strength=(int)GuideStrength.Value;
        var source=proofSource;
        var visible=proofAlpha;
        int overlay=proofOverlay;
        int left=GuideStamp.DraftLimit-repairStrokes.Sum(s=>s.Stamp?.Weights.Length??0);
        var ct=Renew(ref proofJob);
        proofBusy=true;ProofControls();
        try
        {
            if(stroke!=null&&guide!=BrushGuide.Off)
            {
                var input=stroke;
                stroke=await Task.Run(()=>GuideStamp.Prepare(source!,full.Width,full.Height,overlay,visible!,
                    input,guide,strength,left,ct),ct);
                ct.ThrowIfCancellationRequested();
                if(closed)return;
            }
            var next=stroke==null?repairStrokes.SkipLast(1).ToArray():repairStrokes.Append(stroke).ToArray();
            // Append to the last accepted endpoints. Only an undo replays earlier strokes.
            var (updated,alpha)=next.Length==0?(repairBasis!,repairOriginal!):
                await Task.Run(()=>stroke==null?repairBasis!.Preview(full.Width,full.Height,next,ct):
                    draft.Preview(full.Width,full.Height,[stroke],ct),ct);
            ct.ThrowIfCancellationRequested();
            if(closed)return;
            if(stroke?.Stamp!=null&&overlay is 1 or 3&&visible!.AsSpan().SequenceEqual(alpha))
            {
                ProofStatus.Text="此笔没有改变蒙版。请检查所选方向，或降低边缘保护后重试。";
                return;
            }
            repairDraft=updated;proofAlpha=alpha;
            if(stroke==null)pendingRedo.Add(repairStrokes[^1]);
            else if(redo)pendingRedo.RemoveAt(pendingRedo.Count-1);
            else pendingRedo.Clear();
            repairStrokes.Clear();repairStrokes.AddRange(next);
            ProofStatus.Text=next.Length==0?"已撤销全部笔画":$"草稿   ·   {next.Length} 笔   ·   应用后同步整段并刷新原片调色";
        }
        catch(Exception ex){if(!closed)ProofStatus.Text=ct.IsCancellationRequested?"已取消本次笔画":ex.Message;}
        finally{FinishProof();}
    }

    void RepairApplyClick(object sender,RoutedEventArgs e)
    {
        if(proofBusy){RepairApply.IsEnabled=false;CancelProof();}
        else proofTask=CommitRepair(false);
    }
    void RepairRevertClick(object sender,RoutedEventArgs e)=>proofTask=CommitRepair(true);

    void RepairRedoClick(object sender,RoutedEventArgs e)=>proofTask=CommitRepair(true,true);

    async Task CommitRepair(bool undo,bool forward=false)
    {
        if(proofBusy||proofSource is not {} source||proofRecipe is not {} recipe||clip is not {} current||
           proofCurrent is not {} full||ProofLayer.SelectedIndex<0||
           (undo?!CanReplayProof(forward)||repairing:!repairing||repairStrokes.Count==0))return;
        int overlay=proofLayers[ProofLayer.SelectedIndex],index=proofIndex,mode=proofMode;
        var strokes=repairStrokes.ToArray();
        var state=undo?ProofStep(forward):null;
        var prior=state?.Keys;
        var ct=Renew(ref proofJob);
        proofBusy=true;ProofControls();
        ProofStatus.Text=undo?(forward?"正在重做整段修正…":"正在撤回整段修正…"):"正在应用原片笔画…";
        IProgress<string> progress=new Progress<string>(s=>{
            if(!closed&&proofBusy&&!ct.IsCancellationRequested&&proofJob.Token==ct)ProofStatus.Text=s;
        });
        try
        {
            var output=await Task.Run(async ()=>{
                var next=undo?prior!:MaskRepair.Apply(current,recipe,index,overlay,full.Width,full.Height,
                    strokes,progress.Report,ct);
                ct.ThrowIfCancellationRequested();
                progress.Report("正在用已载入的原始像素刷新调色…");
                var pair=source.Regrade(next,mode,ct);
                var alpha=ProofMask.Render(current,next,index,overlay,full.Width,full.Height,ct);
                var proxy=current.Apply(await current.Read(index,1280,ct),next,index);
                return (next,pair,alpha,proxy,snapshot:next.Snapshot());
            },ct);
            ct.ThrowIfCancellationRequested();
            if(closed||!ReferenceEquals(proofRecipe,recipe)||proofSource!=source||clip!=current)return;
            var overview=output.proxy.ToImage();
            if(undo)
            {
                TransferStep(forward);timeChanged=state!.Changed;timeTransferred=state.Transferred;
            }
            else
            {
                RememberTimeMask("原片修正 · "+ProofLayer.SelectedItem);
                timeDirty=true;originalTime=compareLight=false;
            }
            keys=output.snapshot;proofRecipe=output.next;undoSky=null;
            proofCurrent=output.pair.Current;proofBefore=output.pair.Before;
            proofOverlay=overlay;proofAlpha=output.alpha;
            proofProxy=output.proxy;ProofOverview.Source=overview;
            ResetRepair();
            ProofEdgeHint.Text=keys.Edge is {} edge?$"原片参考帧 {edge.Reference+1}  ·  仅右侧显示":"沿用基础边缘  ·  仅右侧显示";
            TimeBackend.Text=timeDirty?"延时编辑未保存":"30 fps  ·  预览";
            ProofStatus.Text=(undo?(forward?"已重做整段修正":"已撤回上次整段修正"):$"已同步 {current.Count} 帧并刷新当前原片")+
                (timeDirty?"   ·   返回后请保存关键帧或更新剪辑":"");
            TimeMessage(ProofStatus.Text);
        }
        catch(Exception ex)
        {
            if(!closed)ProofStatus.Text=(ct.IsCancellationRequested?"已取消修正":ex.Message)+"   ·   原有配方未改变";
        }
        finally{FinishProof();}
    }

    static Point RepairPosition(Point p,ProofArea area,double dpi)=>
        new(area.X+p.X*dpi/area.Zoom,area.Y+p.Y*dpi/area.Zoom);

    bool InRepairImage(Point p)=>p.X>=0&&p.Y>=0&&p.X<ProofRight.ActualWidth&&p.Y<ProofRight.ActualHeight;
    void RepairCursorAt(Point p)
    {
        double radius=RepairRadius.Value*proofZoom/ProofDpi;
        RepairCursor.Width=RepairCursor.Height=2*radius;
        Canvas.SetLeft(RepairCursor,p.X-radius);Canvas.SetTop(RepairCursor,p.Y-radius);
        RepairCursor.Visibility=Visibility.Visible;
    }
    void RepairPointerExit(object sender,PointerRoutedEventArgs e)=>RepairCursor.Visibility=Visibility.Collapsed;
    void AbortRepairPath()
    {
        repairPointer=null;repairPath.Clear();
        RepairTrail.Points=new PointCollection();RepairCursor.Visibility=Visibility.Collapsed;
    }
    bool RepairDown(PointerRoutedEventArgs e)
    {
        if(!repairing)return false;
        var pt=e.GetCurrentPoint(ProofRight);
        if(!InRepairImage(pt.Position))return false;
        if(proofBusy||repairPointer!=null||proofPointer!=null||!pt.Properties.IsLeftButtonPressed)return true;
        if(ProofStyle.SelectedIndex==0){ProofStatus.Text="请先切换到红色叠加或黑白覆盖图";return true;}
        if(!ProofView.CapturePointer(e.Pointer))return true;
        repairPointer=e.Pointer.PointerId;repairArea=proofArea;
        repairPath.Clear();repairPath.Add(RepairPosition(pt.Position,repairArea,ProofDpi));
        RepairTrail.StrokeThickness=2*RepairRadius.Value*proofZoom/ProofDpi;
        RepairTrail.Points=new PointCollection{pt.Position};
        RepairCursorAt(pt.Position);e.Handled=true;return true;
    }
    bool RepairMove(PointerRoutedEventArgs e)
    {
        if(!repairing||proofPointer!=null)return false;
        var p=e.GetCurrentPoint(ProofRight).Position;
        if(InRepairImage(p))RepairCursorAt(p);else RepairCursor.Visibility=Visibility.Collapsed;
        if(repairPointer!=e.Pointer.PointerId)return false;
        if(!InRepairImage(p)||repairPath.Count==4096)return RepairUp(e);
        repairPath.Add(RepairPosition(p,repairArea,ProofDpi));
        RepairTrail.Points.Add(p);
        e.Handled=true;return true;
    }
    bool RepairUp(PointerRoutedEventArgs e)
    {
        if(repairPointer!=e.Pointer.PointerId)return false;
        var p=e.GetCurrentPoint(ProofRight).Position;
        if(InRepairImage(p)&&repairPath.Count<4096)repairPath.Add(RepairPosition(p,repairArea,ProofDpi));
        var stroke=new RepairStroke(RepairMode.SelectedIndex+1,(int)RepairRadius.Value,(int)RepairFeather.Value,repairPath.ToArray());
        AbortRepairPath();ProofView.ReleasePointerCapture(e.Pointer);e.Handled=true;
        proofTask=ShowRepair(stroke,ActiveGuide);return true;
    }
}
