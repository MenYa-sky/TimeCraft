using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace TimeCraft;

public sealed partial class MainWindow
{
    Framing? photoCrop,photoRenderedCrop,timeRenderedCrop;
    bool photoSourceView,timeSourceView;
    bool PhotoSourceSpace=>photoCrop==null||photoSourceView;
    bool TimeSourceSpace=>keys.Crop==null||timeSourceView;

    void UsePhotoSource()
    {
        if(PhotoSourceSpace)return;
        photoSourceView=true;
        RefreshPhotoSpace();
    }
    void RefreshPhotoSpace()
    {
        detail.Cancel();viewRevision++;
        layer=Layer.Developed;zoom=offsetX=offsetY=0;
        ChangePhotoGrade();RefreshPhotoActions();
    }
    void UseTimeSource()
    {
        if(TimeSourceSpace&&timeRenderedCrop==null)return;
        StopTimePlay();timeSourceView=keys.Crop!=null;
        // Show a registered frame even while a new graded proxy is pending.
        if(timeRenderedCrop!=null&&timeBase!=null)TimeImage.Source=timeBase.ToImage();
        timeRenderedCrop=null;
        TimeControls();SeekTime(frameIndex);
    }
    void ToggleCoordinates(object sender,RoutedEventArgs e)
    {
        if(ReferenceEquals(sender,TimeCoordinates))
        {
            if(!TimeSourceSpace){UseTimeSource();return;}
            EndLightReference();EndBrush();CancelGradeMaskGesture();CancelMotionDrag();
            TimeWarp.IsChecked=false;timeSourceView=false;gradePicking=false;
            TimeControls();SeekTime(frameIndex);
        }
        else
        {
            CancelPhotoGesture();SetPhotoTool(0);photoPicking=false;PhotoWarp.IsChecked=false;
            photoSourceView=!photoSourceView;
            RefreshPhotoSpace();
        }
    }

    void ApplyFraming(bool time,Framing crop)
    {
        if(!crop.Valid)throw new InvalidDataException("取景参数无效");
        var value=crop.Neutral?null:crop;
        string label=value==null?"重置取景和镜头校正":"裁剪、旋转与镜头校正";
        if(time)
        {
            if(clip==null||timeBusy||keys.Crop==value)return;
            RememberTimeMask("全序列 · "+label);
            keys=keys with{Crop=value};
            timeSourceView=false;TimeWarp.IsChecked=false;
            overlayTime=compareLight=false;gradePicking=false;
            TimeEdited();
            TimeMessage($"已应用到全部 {clip.Count} 帧 · 蒙版和跟踪沿用原图坐标");
        }
        else
        {
            if(photoGradeSource==null||photoSaving||photoCrop==value)return;
            RememberMask(label);
            PhotoGradeOverlay.IsChecked=false;SetPhotoTool(0);photoPicking=false;PhotoWarp.IsChecked=false;
            photoCrop=value;photoSourceView=false;
            RefreshPhotoSpace();
            Status(value==null?"已恢复全部原图范围":"取景已应用 · 可切换到原图定位编辑蒙版");
        }
    }

    bool framingOpen,framingTime,framingSync;
    Frame? frameSource,framingInput;
    TimeClip? framingClip;
    TimeKeys? framingRecipe;
    bool framingProxySize;
    Framing frameDraft=Framing.Full(1,1);
    CancellationTokenSource framingRead=new();
    Task framingPaint=Task.CompletedTask;
    Point frameOrigin,frameEnd;
    uint? framePointer;
    Framing frameStart=Framing.Full(1,1);
    int frameHandle;
    double[] FrameRatios=>[0,frameDraft.UprightAspect,3d/2,4d/3,16d/9,1,.8,9d/16,2d/3,.75,1.25];
    bool FramePreviewing=>FramingPreview.IsChecked==true;
    bool FrameLeveling=>FramingLevel.IsChecked==true;
    void LockFraming(bool active)
    {
        framingOpen=active;
        Root.AllowDrop=WorkbenchHeader.IsHitTestVisible=!active;
        foreach(var owner in new UIElement[]{Root,PhotoWorkspace,TimeWorkspace,EditWorkspace})
            foreach(var shortcut in owner.KeyboardAccelerators)shortcut.IsEnabled=!active;
        FramingPanel.Visibility=active?Visibility.Visible:Visibility.Collapsed;
        if(active)FramingCancel.Focus(FocusState.Programmatic);
        else (framingTime?TimeFraming:PhotoFraming).Focus(FocusState.Programmatic);
    }
    async void OpenFraming(object sender,RoutedEventArgs e)=>await StartFraming(ReferenceEquals(sender,TimeFraming));
    async Task StartFraming(bool time)
    {
        if(framingOpen||closed||InProof||!(time?TimeFraming:PhotoFraming).IsEnabled)return;
        if(time)
        {
            StopTimePlay();EndBrush();EndLightReference();CancelGradeMaskGesture();CancelMotionDrag();
            await timeSeekTask;
            if(closed||!inTime||timeBusy||clip==null||timeBase==null||timeLoaded!=frameIndex||framingOpen)return;
        }
        else
        {
            CancelPhotoGesture();EndInteraction();
            if(photoGradeSource==null||photoMatte==null)return;
        }
        var source=framingInput=(time?timeBase:photoGradeSource)!;
        framingClip=time?clip:null;framingRecipe=time?keys:null;
        var current=clip;var recipe=keys;int index=frameIndex;
        var items=photoGradeItems.ToArray();var matte=photoMatte;
        bool refine=RefinesPhotoBoundary;
        var guide=!time&&NeedsGradeGuide?photoGuide:null;
        var ct=Renew(ref framingRead);
        framingTime=time;LockFraming(true);
        InspectToggle.IsEnabled=false;
        var lensToken=Renew(ref lensRead);
        FramingTools.IsEnabled=FramingApply.IsEnabled=FramingPreview.IsEnabled=false;
        FramingPreview.IsChecked=FramingLevel.IsChecked=false;
        FramingContext.Text=time?$"延时摄影    /    第 {index+1} 帧 · 全序列统一取景":"单张照片    /    无损取景";
        FramingApply.Content=time?$"应用到全部 {current!.Count} 帧":"应用到照片";
        FramingHint.Text="正在准备调色预览…";FramingSize.Text="";
        try
        {
            framingProxySize=time?current!.Source?.Raw==true&&recipe.Edge==null:!developedNative;
            var (w,h)=time&&recipe.Edge is {} edge?(edge.Width,edge.Height):
                time&&!framingProxySize?(current!.Width,current.Height):(source.OriginalWidth,source.OriginalHeight);
            var full=Framing.Full(w,h);
            var input=await Task.Run(()=>
            {
                if(time)return current!.Apply(source,recipe,index,ct:ct);
                var small=full.Preview(source,ct,edge:1600);
                var reference=guide==null?null:new PhotoReference(guide.Fit(small.Width,small.Height),refine);
                return PhotoPixels.Preview(small,items,matte!,ct,reference);
            },ct);
            if(ct.IsCancellationRequested||closed)return;
            frameSource=input with{OriginalWidth=w,OriginalHeight=h};frameDraft=(time?recipe.Crop:photoCrop)??full;
            await PrepareLens(time?TimeOriginals:null,lensToken);
            if(lensToken.IsCancellationRequested||closed)return;
            FramingTools.IsEnabled=FramingPreview.IsEnabled=true;
            SetFramingControls();
            await framingPaint;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex){if(!ct.IsCancellationRequested)FramingHint.Text=ex.Message;}
    }
    void CloseFraming(object sender,RoutedEventArgs e)
    {
        if(!framingOpen||ReferenceEquals(sender,FramingApply)&&!FramingApply.IsEnabled)return;
        LeaveInspection(true);
        lensRead.Cancel();ClearLensSession();
        framingRead.Cancel();framePointer=null;FramingCanvas.ReleasePointerCaptures();
        FramingImage.Source=null;frameSource=null;FramingCanvas.Children.Clear();
        bool same=framingTime?inTime&&ReferenceEquals(framingClip,clip)&&ReferenceEquals(framingRecipe,keys)&&ReferenceEquals(framingInput,timeBase):
            ReferenceEquals(framingInput,photoGradeSource);
        framingInput=null;framingClip=null;framingRecipe=null;
        LockFraming(false);
        if(!ReferenceEquals(sender,FramingApply))return;
        if(same)ApplyFraming(framingTime,frameDraft);
        else if(framingTime)TimeMessage("序列或配方已更改，未应用取景");
        else Status("照片已更改，未应用取景");
    }
    void FramingKey(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key!=VirtualKey.Escape||FramingRatio.IsDropDownOpen)return;
        if(inspecting){e.Handled=true;LeaveInspection();return;}
        e.Handled=true;CloseFraming(FramingCancel,new());
    }

    void SetFramingControls()
    {
        framingSync=true;
        int index=Array.FindIndex(FrameRatios,r=>Math.Abs(r-frameDraft.LockedRatio)<1e-8);
        FramingRatio.SelectedIndex=Math.Max(index,0);
        FramingAngle.Value=frameDraft.Angle;
        FramingDistortion.Value=frameDraft.Distortion;
        FramingVignette.Value=frameDraft.Vignette;
        framingSync=false;
        UpdateFraming();
    }
    void ResetFraming(object sender,RoutedEventArgs e)
    {
        if(frameSource==null)return;
        frameDraft=Framing.Full(frameSource.OriginalWidth,frameSource.OriginalHeight);
        SyncLensControls();
        FramingLevel.IsChecked=FramingPreview.IsChecked=false;
        SetFramingControls();
    }
    void RotateFraming(object sender,RoutedEventArgs e)
    {
        frameDraft=frameDraft.Rotate(ReferenceEquals(sender,FramingClockwise));
        SetFramingControls();
    }
    void RatioChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!framingOpen||framingSync||frameSource==null)return;
        if(FramingRatio.SelectedIndex<0)return;
        frameDraft=frameDraft.FitRatio(FrameRatios[FramingRatio.SelectedIndex]);
        SetFramingControls();
    }
    void LensChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!framingOpen||framingSync||frameSource==null)return;
        frameDraft=frameDraft with{Angle=Math.Round(FramingAngle.Value,1),Distortion=FramingDistortion.Value,Vignette=FramingVignette.Value};
        UpdateFraming();
    }
    void LevelFraming(object sender,RoutedEventArgs e)
    {
        if(FrameLeveling)FramingPreview.IsChecked=false;
        UpdateFraming();
    }
    void PreviewFraming(object sender,RoutedEventArgs e)
    {
        FramingLevel.IsChecked=false;
        UpdateFraming();
    }
    void UpdateFraming()
    {
        if(frameSource==null)return;
        FramingDegrees.Text=$"{frameDraft.Angle:+0.0;-0.0;0.0}°";
        FramingK.Text=$"{frameDraft.Distortion:+0;-0;0}";
        FramingFalloff.Text=$"{frameDraft.Vignette:+0;-0;0}";
        if(inspecting){QueueInspection();return;}
        FramingHint.Text=FrameLeveling?"沿水平参照物拖一条线，松开后自动拉直。":
            FramePreviewing?"正在预览成片，再次点击可调整取景框。":frameDraft is {Left:0,Top:0,Right:1,Bottom:1}?"在画面上拖出取景框，或从边角向内收。":"拖动边角调整范围，框内拖动可移动取景。";
        var plan=FramePreviewing?frameDraft:frameDraft.Uncropped();
        FramingApply.IsEnabled=InspectToggle.IsEnabled=false;
        framingPaint=PaintFraming(plan,frameSource,Renew(ref framingRead));
    }
    async Task PaintFraming(Framing plan,Frame source,CancellationToken ct)
    {
        try
        {
            await Task.Delay(28,ct);
            var image=await Task.Run(()=>plan.Preview(source,ct),ct);
            if(closed||ct.IsCancellationRequested)return;
            FramingImage.Source=image.ToImage();
            FramingApply.IsEnabled=InspectToggle.IsEnabled=!lensBusy;
            DrawFraming();
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested)return;
            FramingImage.Source=null;FramingApply.IsEnabled=false;FramingHint.Text=ex.Message;
        }
    }

    Rect FrameArea()
    {
        if(frameSource==null)return default;
        var (w,h)=frameDraft.Uncropped().Size(frameSource.Width,frameSource.Height);
        double a=FramingCanvas.ActualWidth,b=FramingCanvas.ActualHeight,s=Math.Min(a/w,b/h);
        return new((a-s*w)/2,(b-s*h)/2,w*s,h*s);
    }
    static Rect SelectionRect(Rect area,Framing f)=>new(area.X+area.Width*f.Left,area.Y+area.Height*f.Top,
        area.Width*(f.Right-f.Left),area.Height*(f.Bottom-f.Top));
    void FramingResize(object sender,SizeChangedEventArgs e)=>DrawFraming();
    void DrawFraming()
    {
        if(!framingOpen||inspecting||!FramingApply.IsEnabled||frameSource==null)return;
        var canvas=FramingCanvas.Children;canvas.Clear();
        var size=frameDraft.Size(frameSource.OriginalWidth,frameSource.OriginalHeight);
        double rotation=Math.IEEERemainder(frameDraft.Turns*90+frameDraft.Angle,360);
        FramingSize.Text=(framingProxySize?framingTime?"代理  ":"预览  ":"")+$"{size.W} × {size.H}   ·   {rotation:+0.0;-0.0;0}°";
        var a=FrameArea();
        if(FramePreviewing||a.Width<1||a.Height<1)return;
        void LineAt(double x,double y,double x1,double y1,double width,SolidColorBrush color)=>
            canvas.Add(new Line{X1=x,Y1=y,X2=x1,Y2=y1,StrokeThickness=width,Stroke=color,IsHitTestVisible=false});
        if(FrameLeveling&&framePointer!=null)
        {
            LineAt(frameOrigin.X,frameOrigin.Y,frameEnd.X,frameEnd.Y,3,Brush(20,20,20));
            LineAt(frameOrigin.X,frameOrigin.Y,frameEnd.X,frameEnd.Y,1.5,Gold);return;
        }
        var r=FrameLeveling?a:SelectionRect(a,frameDraft);
        var shade=new SolidColorBrush(Color.FromArgb(166,4,6,9));
        void Shade(double left,double top,double w,double h)
        {
            if(w<=0||h<=0)return;
            var box=new Rectangle{Width=w,Height=h,Fill=shade,IsHitTestVisible=false};
            Canvas.SetLeft(box,left);Canvas.SetTop(box,top);canvas.Add(box);
        }
        Shade(a.Left,a.Top,a.Width,r.Top-a.Top);Shade(a.Left,r.Bottom,a.Width,a.Bottom-r.Bottom);
        Shade(a.Left,r.Top,r.Left-a.Left,r.Height);Shade(r.Right,r.Top,a.Right-r.Right,r.Height);
        var grid=new SolidColorBrush(Color.FromArgb(115,255,255,255));
        int n=FrameLeveling?8:3;
        for(int i=0;i<=n;i++)
        {
            var ink=i==0||i==n?WhiteText:grid;
            double x=r.Left+r.Width*i/n,y=r.Top+r.Height*i/n;
            LineAt(x,r.Top,x,r.Bottom,1,ink);LineAt(r.Left,y,r.Right,y,1,ink);
        }
        if(FrameLeveling)return;
        foreach(int dx in new[]{1,-1})foreach(int dy in new[]{1,-1})
        {
            double x=dx==1?r.Left:r.Right,y=dy==1?r.Top:r.Bottom;
            LineAt(x,y,x+dx*Math.Min(16,r.Width/3),y,3,Gold);
            LineAt(x,y,x,y+dy*Math.Min(16,r.Height/3),3,Gold);
        }
    }
    void FrameDown(object sender,PointerRoutedEventArgs e)
    {
        if(framePointer!=null||frameSource==null||FramePreviewing||!FramingApply.IsEnabled)return;
        var p=e.GetCurrentPoint(FramingCanvas);
        var a=FrameArea();
        if(!a.Contains(p.Position)||!p.Properties.IsLeftButtonPressed||!FramingCanvas.CapturePointer(e.Pointer))return;
        framePointer=e.Pointer.PointerId;frameOrigin=frameEnd=p.Position;frameStart=frameDraft;
        var r=SelectionRect(a,frameDraft);
        double x=frameOrigin.X,y=frameOrigin.Y;
        bool near=x>=r.Left-12&&x<=r.Right+12&&y>=r.Top-12&&y<=r.Bottom+12;
        frameHandle=near?(Math.Abs(x-r.Left)<Math.Min(12,r.Width/3)?1:Math.Abs(x-r.Right)<Math.Min(12,r.Width/3)?2:0)|
            (Math.Abs(y-r.Top)<Math.Min(12,r.Height/3)?4:Math.Abs(y-r.Bottom)<Math.Min(12,r.Height/3)?8:0):0;
        if(frameHandle==0&&(!r.Contains(p.Position)||frameDraft is {Left:0,Top:0,Right:1,Bottom:1}))frameHandle=16;
        DrawFraming();e.Handled=true;
    }
    // In free mode the opposite edge stays fixed. For locked ratios the
    // opposite corner stays fixed and both dimensions respect the same limit.
    internal static Framing DragCrop(Framing start,int handle,double x,double y,double u,double v,double ratio)
    {
        double l=start.Left,t=start.Top,r=start.Right,b=start.Bottom;
        if(handle==0)
        {
            double dx=Math.Clamp(x-u,-l,1-r),dy=Math.Clamp(y-v,-t,1-b);
            return start with{Left=Math.Max(0,l+dx),Top=Math.Max(0,t+dy),Right=Math.Min(1,r+dx),Bottom=Math.Min(1,b+dy)};
        }
        const double min=Framing.Minimum;
        bool create=handle==16,west=create?x<u:(handle&1)!=0,north=create?y<v:(handle&4)!=0;
        bool horizontal=create||(handle&3)!=0,vertical=create||(handle&12)!=0;
        double ax=create?u:west?r:l,ay=create?v:north?b:t;
        double maxW=west?ax:1-ax,maxH=north?ay:1-ay;
        if(maxW<min-1e-9||maxH<min-1e-9)return start;
        double w=horizontal?Math.Clamp(west?ax-x:x-ax,min,Math.Max(min,maxW)):r-l;
        double h=vertical?Math.Clamp(north?ay-y:y-ay,min,Math.Max(min,maxH)):b-t;
        if(ratio>0)
        {
            double k=ratio/start.UprightAspect;
            double low=Math.Max(min,min*k),high=Math.Min(maxW,maxH*k);
            if(low>high)return start;
            double target=horizontal&&vertical?(w+k*h)*.5:horizontal?w:k*h;
            w=Math.Clamp(target,low,high);h=w/k;
        }
        return start with{Left=Math.Max(0,west?ax-w:ax),Top=Math.Max(0,north?ay-h:ay),
            Right=Math.Min(1,west?ax:ax+w),Bottom=Math.Min(1,north?ay:ay+h)};
    }
    void FrameMove(object sender,PointerRoutedEventArgs e)
    {
        if(framePointer!=e.Pointer.PointerId)return;
        var a=FrameArea();
        if(a.Width<=0||a.Height<=0)return;
        var p=e.GetCurrentPoint(FramingCanvas).Position;
        frameEnd=new(Math.Clamp(p.X,a.Left,a.Right),Math.Clamp(p.Y,a.Top,a.Bottom));
        if(!FrameLeveling)
            frameDraft=DragCrop(frameStart,frameHandle,(frameEnd.X-a.Left)/a.Width,(frameEnd.Y-a.Top)/a.Height,
                (frameOrigin.X-a.Left)/a.Width,(frameOrigin.Y-a.Top)/a.Height,frameStart.LockedRatio);
        DrawFraming();e.Handled=true;
    }
    internal static Framing Straighten(Framing draft,double x,double y)
    {
        if(x*x+y*y<100)return draft;
        double slope=Math.Atan2(y,x)*180/Math.PI;
        double angle=Math.Round(draft.Angle-Math.IEEERemainder(slope,180),1);
        if(angle>45){draft=draft.Rotate(true);angle-=90;}
        if(angle< -45){draft=draft.Rotate(false);angle+=90;}
        return draft with{Angle=angle};
    }
    void FrameUp(object sender,PointerRoutedEventArgs e)
    {
        if(framePointer!=e.Pointer.PointerId)return;
        FrameMove(sender,e);
        framePointer=null;FramingCanvas.ReleasePointerCapture(e.Pointer);
        if(FrameLeveling)
        {
            frameDraft=Straighten(frameStart,frameEnd.X-frameOrigin.X,frameEnd.Y-frameOrigin.Y);
            FramingLevel.IsChecked=false;
            SetFramingControls();
        }
        else if(frameHandle==16&&Math.Abs(frameOrigin.X-frameEnd.X)+Math.Abs(frameOrigin.Y-frameEnd.Y)<4)
        {frameDraft=frameStart;DrawFraming();}
    }
    void FrameLost(object sender,PointerRoutedEventArgs e)
    {
        if(framePointer!=e.Pointer.PointerId)return;
        framePointer=null;frameDraft=frameStart;DrawFraming();
    }
}
