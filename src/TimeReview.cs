using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // These are review settings. No edits to the clip's fps, timing or source keys.
    TimeClip? reviewSequence;
    int previewIn,previewOut;
    bool previewLoop,previewBack,curveEdit;
    double previewRate=1;
    long reviewTick;
    int reviewPass;
    void InitializeReview()
    {
        bool Allowed()=>inTime&&clip!=null&&!timeBusy&&!proofBusy&&proofRecipe==null&&!framingOpen&&!surveyOpen&&gradePointer==null&&
            TargetPanel.Visibility!=Visibility.Visible&&curveDrag==null;
        RegisterAction(new("time.play","播放或暂停","延时摄影","\uE768","空格",()=>TimePlayClick(TimeTransport,new()),Allowed),
            VirtualKey.Space,VirtualKeyModifiers.None);
        RegisterAction(new("time.in","设置预览入点","延时摄影","\uE7B5","Shift+I",()=>ReviewBound(true),Allowed),VirtualKey.I,VirtualKeyModifiers.Shift);
        RegisterAction(new("time.out","设置预览出点","延时摄影","\uE7B5","Shift+O",()=>ReviewBound(false),Allowed),VirtualKey.O,VirtualKeyModifiers.Shift);
        RegisterAction(new("time.loop","区间循环","延时摄影","\uE8EE","L",()=>ReviewCommand(LoopPreview,new()),Allowed),
            VirtualKey.L,VirtualKeyModifiers.None);
        RegisterAction(new("time.curve","展开曝光曲线","延时摄影","\uE9D9","Shift+C",()=>ToggleExposureCurve(TimeCurveButton,new()),Allowed),
            VirtualKey.C,VirtualKeyModifiers.Shift);
        RegisterAction(new("time.key","切换关键帧","延时摄影","\uE734","K",()=>
        {
            if(gradeTab==0)TimeKeyClick(TimeKey,new());
            else if(!MotionLane&&GradeKey.IsEnabled)GradeKeyClick(GradeKey,new());
        },()=>Allowed()&&!MotionLane),VirtualKey.K,VirtualKeyModifiers.None);
        CurvePlot.PointerCaptureLost+=(_,_)=>CancelCurve();
        CurvePlot.PointerCanceled+=(_,_)=>CancelCurve();
        CurvePlot.SizeChanged+=(_,_)=>{if(ready&&curveEdit)DrawExposureCurve();};
        Root.PreviewKeyDown+=(_,e)=>{
            if(!inTime||e.Handled)return;
            if(curveDrag!=null&&e.Key==VirtualKey.Escape){CancelCurve();e.Handled=true;return;}
            if(!Allowed()||commandOpen||projectCommand||closePrompt||projectFault||!WorkbenchHeader.IsHitTestVisible||
               KeyHeld(VirtualKey.Menu)||KeyHeld(VirtualKey.Control)||KeyHeld(VirtualKey.LeftWindows)||KeyHeld(VirtualKey.RightWindows)||
               PickTyping(e.OriginalSource as DependencyObject)||e.Key is not (VirtualKey.Left or VirtualKey.Right))return;
            int sign=e.Key==VirtualKey.Left?-1:1;
            if(KeyHeld(VirtualKey.Shift))
            {
                if(gradeTab==0)TimeJump(sign<0?TimePrevKey:TimeNextKey,new());
                else if(!MotionLane)GradeJump(sign<0?GradePrev:GradeNext,new());
                else return;
            }
            else SeekTime(frameIndex+sign);
            e.Handled=true;
        };
    }
    void RefreshReview()
    {
        if(!ReferenceEquals(reviewSequence,clip))
        {
            reviewSequence=clip;previewIn=0;previewOut=Math.Max(0,(clip?.Count??1)-1);
            previewLoop=previewBack=curveEdit=false;previewRate=1;CancelCurve();
        }
        TimeCurveButton.IsEnabled=TimeRangeButton.IsEnabled=clip!=null&&!timeBusy;
        if(gradeTab!=0||clip==null)curveEdit=false;
        if(!curveEdit||timeBusy||curveDrag!=null&&(!ReferenceEquals(curveDrag.Source,keys)||curveDrag.Layer!=activeLayer))CancelCurve();
        Highlight(TimeCurveButton,curveEdit);
        CurvePlot.Visibility=CurveReadings.Visibility=curveEdit?Visibility.Visible:Visibility.Collapsed;
        TimePaths.IsHitTestVisible=TimeLabels.IsHitTestVisible=!curveEdit;
        TimePaths.Opacity=TimeLabels.Opacity=curveEdit?0:1;
        if(clip==null){TimeRangeButton.Content="回放设置";TimeBand.Visibility=Visibility.Collapsed;return;}
        ReviewLabels();
    }
    void ReviewLabels()
    {
        if(clip==null)return;
        bool range=previewIn!=0||previewOut!=clip.Count-1;
        TimeRangeButton.Content=$"{(previewBack?"倒放":"回放")} {previewRate:0.##}×"+(previewLoop?" ↻":"");
        ToolTipService.SetToolTip(TimeRangeButton,$"预览 {previewIn+1} – {previewOut+1} 帧  ·  设置入点、出点、循环或速度");
        PreviewSpan.Text=$"预览 {previewIn+1} – {previewOut+1} 帧   ·   {previewOut-previewIn+1} 帧";
        Highlight(ReversePreview,previewBack);Highlight(LoopPreview,previewLoop);
        foreach(var b in SpeedButtons.Children.OfType<Button>())Highlight(b,ReadSpeed(b)==previewRate);
        Highlight(TimeRangeButton,range||previewLoop||previewBack||previewRate!=1);
        PositionReviewBand();
    }
    static double ReadSpeed(Button b)=>double.Parse((string)b.Tag,System.Globalization.CultureInfo.InvariantCulture);
    void PositionReviewBand()
    {
        if(clip==null)return;
        bool range=previewIn!=0||previewOut!=clip.Count-1;
        TimeBand.Visibility=range?Visibility.Visible:Visibility.Collapsed;
        if(!range)return;
        Canvas.SetLeft(TimeBand,TimeX(previewIn)-2);
        TimeBand.Width=Math.Max(4,TimeX(previewOut)-TimeX(previewIn)+4);
    }
    void ReviewBound(bool first)
    {
        if(clip==null||timeBusy)return;
        StopTimePlay();
        if(first){previewIn=frameIndex;if(previewOut<previewIn)previewOut=clip.Count-1;}
        else{previewOut=frameIndex;if(previewIn>previewOut)previewIn=0;}
        ReviewLabels();
    }
    void ReviewCommand(object sender,RoutedEventArgs args)
    {
        if(clip==null||timeBusy)return;
        StopTimePlay();
        if(ReferenceEquals(sender,SetPreviewIn))ReviewBound(true);
        else if(ReferenceEquals(sender,SetPreviewOut))ReviewBound(false);
        else if(ReferenceEquals(sender,ClearPreview)){previewIn=0;previewOut=clip.Count-1;}
        else if(ReferenceEquals(sender,ReversePreview))previewBack=!previewBack;
        else if(ReferenceEquals(sender,LoopPreview))previewLoop=!previewLoop;
        else if(sender is Button{Tag:string} speed)previewRate=ReadSpeed(speed);
        ReviewLabels();
    }

    async Task PlayTime()
    {
        if(clip==null||timePlaying||timeBusy||curveDrag!=null)return;
        EndLightReference();EndBrush();
        if(timeSourceView){timeSourceView=false;TimeControls();}
        var ct=Renew(ref timePlayback);
        timePlaying=true;DrawGradeGuide();TimePlayIcon.Glyph="\uE769";
        var clock=Stopwatch.StartNew();
        int start=previewBack?previewOut:previewIn,end=previewBack?previewIn:previewOut,step=previewBack?-1:1;
        int i=frameIndex<previewIn||frameIndex>previewOut||frameIndex==end?start:frameIndex;
        double interval=1000/(30*previewRate),due=0;
        reviewPass=0;reviewTick=0;
        try
        {
            do
            {
                // Never skip a source frame just to catch up after a slow decode.
                var delay=due-clock.Elapsed.TotalMilliseconds;
                if(delay>0)await Task.Delay(TimeSpan.FromMilliseconds(delay),ct);
                ct.ThrowIfCancellationRequested();
                due=Math.Max(due,clock.Elapsed.TotalMilliseconds)+interval;
                await (timeSeekTask=ShowTimeFrame(i));
                ct.ThrowIfCancellationRequested();
                reviewTick++;
                if(i!=end){i+=step;continue;}
                reviewPass++;
                if(!previewLoop||start==end)break;
                i=start;
            }while(!ct.IsCancellationRequested);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        finally{if(!ct.IsCancellationRequested)StopTimePlay();}
    }

    sealed record ExposureDrag(uint Id,TimeKeys Source,int Layer,int From,TimeGrade Old,
        Point Origin,bool Copy,bool KeepEv,int To,TimeGrade Value,bool Moved=false,bool Collision=false);
    ExposureDrag? curveDrag;
    readonly Border curveFocus=new(){Width=14,Height=14,CornerRadius=new CornerRadius(7),
        BorderBrush=Brush(255,249,237),BorderThickness=new Thickness(1.5),IsHitTestVisible=false};
    void MoveCurveFocus()
    {
        if(!curveEdit||clip==null||curveDrag!=null)return;
        var current=keys.At(activeLayer,frameIndex);
        Canvas.SetLeft(curveFocus,TimeX(frameIndex)-7);
        Canvas.SetTop(curveFocus,ReviewY(current.Ev)-7);
        curveFocus.Opacity=keys.Tracks[activeLayer].ContainsKey(frameIndex)?1:.56;
        CurveLabel(frameIndex,current);
    }
    void ToggleExposureCurve(object sender,RoutedEventArgs args)
    {
        if(!inTime||timeBusy||clip==null)return;
        StopTimePlay();
        if(gradeTab!=0)GradeTabClick(GradeBasic,new());
        if(!curveEdit)SelectBasic(0);
        curveEdit=!curveEdit;RefreshReview();
        if(curveEdit)DrawExposureCurve();
    }
    int ReviewFrame(double x)=>Math.Clamp((int)Math.Round((x-10)*Math.Max(0,clip!.Count-1)/
        Math.Max(1,CurvePlot.ActualWidth-20)),0,clip.Count-1);
    double ReviewY(double ev)=>10+(3-ev)*Math.Max(1,CurvePlot.ActualHeight-20)/6;
    float ReviewEv(double y)=>(float)Math.Clamp(Math.Round(3-6*(y-10)/Math.Max(1,CurvePlot.ActualHeight-20),2),-3,3);
    int CurveHit(Point p)
    {
        if(clip==null)return -1;
        double distance=12*12;int hit=-1;
        foreach(var (frame,g) in keys.Tracks[activeLayer])
        {
            double x=TimeX(frame)-p.X,y=ReviewY(g.Ev)-p.Y;
            double d=x*x+y*y;
            if(d<=distance){distance=d;hit=frame;}
        }
        return hit;
    }
    void CurveLabel(int frame,TimeGrade grade,string action="")
    {
        CurveTitle.Text=TimeNames[activeLayer];
        CurveReadout.Text=$"{frame+1} 帧   {grade.Ev:+0.00;-0.00;0.00} EV";
        int left=KeyChannels.EditSegment(keys.Tracks[activeLayer].Keys,frame);
        var rule=keys.Parameters?.Easing.GetValueOrDefault(TimeKeys.Lane(activeLayer,0))?.GetValueOrDefault(left);
        CurveAction.Text=action.Length>0?action:rule!=null?EaseLabel(rule):keys.Smooth?"平滑过渡":"线性过渡";
    }
    void DrawExposureCurve()
    {
        if(!curveEdit||clip==null||CurvePlot.ActualHeight<25||CurvePlot.ActualWidth<22)return;
        CurvePlot.Children.Clear();
        var shown=keys;
        var drag=curveDrag;
        if(drag is {Moved:true,Collision:false}&&ReferenceEquals(drag.Source,keys)&&drag.Layer==activeLayer)
            shown=PreviewCurve(drag);
        var tint=timeColors[activeLayer];
        double width=CurvePlot.ActualWidth;
        for(int value=-3;value<=3;value++)
        {
            var rule=new Border{Width=width,Height=1,Background=Brush(101,110,120),Opacity=value==0?.64:.22};
            Canvas.SetTop(rule,ReviewY(value));CurvePlot.Children.Add(rule);
        }
        var path=new Microsoft.UI.Xaml.Shapes.Polyline{Stroke=tint,StrokeThickness=1.75,Points=new PointCollection(),IsHitTestVisible=false};
        int n=Math.Min(clip.Count,Math.Max(2,(int)width));
        for(int k=0;k<n;k++)
        {
            int i=(int)Math.Round(k*(clip.Count-1.0)/Math.Max(1,n-1));
            path.Points.Add(new Point(TimeX(i),ReviewY(shown.At(activeLayer,i).Ev)));
        }
        CurvePlot.Children.Add(path);
        double prev=-20;
        foreach(var (frame,grade) in shown.Tracks[activeLayer])
        {
            double x=TimeX(frame);bool current=drag!=null&&frame==drag.To;
            if(!current&&x-prev<4)continue;
            prev=x;
            double size=current?12:9;
            var dot=new Border{CornerRadius=new CornerRadius(7),Width=size,Height=size,Background=tint,
                BorderBrush=Brush(255,249,237),BorderThickness=new Thickness(current?2:0),IsHitTestVisible=false};
            Canvas.SetTop(dot,ReviewY(grade.Ev)-size*.5);Canvas.SetLeft(dot,x-size*.5);
            CurvePlot.Children.Add(dot);
        }
        if(drag!=null)CurveLabel(drag.To,drag.Value,drag.Collision?"此帧已有键":drag.Copy?"复制关键帧":"移动关键帧");
        else{CurvePlot.Children.Add(curveFocus);MoveCurveFocus();}
    }
    static TimeKeys PreviewCurve(ExposureDrag drag)=>
        drag.Source.ChangeBasic(drag.Layer,0,drag.To,drag.Value.Ev,drag.From,drag.Copy);
    static ExposureDrag PlaceKey(ExposureDrag d,int frame,float ev)
    {
        bool collision=(frame!=d.From||d.Copy)&&d.Source.Tracks[d.Layer].ContainsKey(frame);
        return d with{To=frame,Value=d.KeepEv?d.Old:d.Old with{Ev=Math.Clamp(ev,-3,3)},Moved=true,Collision=collision};
    }
    bool CommitCurve(ExposureDrag drag)
    {
        if(clip==null||timeBusy||!inTime||drag.Layer!=activeLayer||!ReferenceEquals(keys,drag.Source)||!drag.Moved||
            drag.To<0||drag.To>=clip.Count||!drag.Value.Valid||drag.Collision||!drag.Source.Tracks[drag.Layer].ContainsKey(drag.From)||
            (drag.Copy||drag.To!=drag.From)&&drag.Source.Tracks[drag.Layer].ContainsKey(drag.To)||
            drag.From==drag.To&&drag.Value==drag.Old)return false;
        var next=PreviewCurve(drag);
        RememberTimeMask($"{TimeNames[activeLayer]} · {(drag.Copy?"复制":"调整")}第 {drag.From+1} 帧关键帧");
        keys=next;frameIndex=drag.To;
        TimeEdited();
        return true;
    }
    void CurveDown(object sender,PointerRoutedEventArgs e)
    {
        if(clip==null||timeBusy||curveDrag!=null||!curveEdit)return;
        var point=e.GetCurrentPoint(CurvePlot);
        if(!point.Properties.IsLeftButtonPressed)return;
        StopTimePlay();
        SelectBasic(0);
        int at=CurveHit(point.Position);
        if(at<0){SeekTime(ReviewFrame(point.Position.X));return;}
        if(!CurvePlot.CapturePointer(e.Pointer))return;
        var start=keys.Tracks[activeLayer][at];
        curveDrag=new(e.Pointer.PointerId,keys,activeLayer,at,start,point.Position,
            KeyHeld(VirtualKey.Control),KeyHeld(VirtualKey.Shift),at,start);
        e.Handled=true;
    }
    void CurveMove(object sender,PointerRoutedEventArgs e)
    {
        if(!curveEdit||timeBusy||clip==null)return;
        var p=e.GetCurrentPoint(CurvePlot).Position;
        if(curveDrag is not {} drag)
        {
            int f=ReviewFrame(p.X);CurveLabel(f,keys.At(activeLayer,f),"指向的画面");return;
        }
        if(e.Pointer.PointerId!=drag.Id)return;
        if(!drag.Moved&&Math.Abs(p.X-drag.Origin.X)+Math.Abs(p.Y-drag.Origin.Y)<3)return;
        int to=ReviewFrame(TimeX(drag.From)+p.X-drag.Origin.X);
        curveDrag=PlaceKey(drag,to,ReviewEv(ReviewY(drag.Old.Ev)+p.Y-drag.Origin.Y));
        DrawExposureCurve();e.Handled=true;
    }
    void CurveRelease(object sender,PointerRoutedEventArgs e)
    {
        if(curveDrag is not {} drag||e.Pointer.PointerId!=drag.Id)return;
        curveDrag=null;CurvePlot.ReleasePointerCapture(e.Pointer);
        if(!drag.Moved)SeekTime(drag.From);
        else if(!CommitCurve(drag)&&drag.Collision)TimeMessage($"第 {drag.To+1} 帧已设关键帧，没有覆盖");
        DrawExposureCurve();e.Handled=true;
    }
    void CurveDouble(object sender,DoubleTappedRoutedEventArgs e)
    {
        if(clip==null||timeBusy||!curveEdit)return;
        var p=e.GetPosition(CurvePlot);
        int f=ReviewFrame(p.X);
        if(CurveHit(p)>=0||keys.Tracks[activeLayer].ContainsKey(f))return;
        SeekTime(f);
        basicField=0;
        ApplyBasic(0,ReviewEv(p.Y),"曲线添加关键帧");
        e.Handled=true;
    }
    void CancelCurve()
    {
        if(curveDrag==null)return;
        curveDrag=null;CurvePlot.ReleasePointerCaptures();DrawExposureCurve();
    }
    void CurveExit(object sender,PointerRoutedEventArgs e)
    {
        if(curveDrag==null&&clip!=null)CurveLabel(frameIndex,keys.At(activeLayer,frameIndex));
    }
}
