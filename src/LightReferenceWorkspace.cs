using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    TimeClip? lightDraftClip;
    LightAnalysisOptions? lightDraft;
    int lightReferenceLayer;
    uint? lightReferencePointer;
    Point lightReferenceStart;
    LightReference? lightReferenceDrag;

    LightAnalysisOptions LightOptions=>lightDraft??keys.Light?.Layers?.Options??new();

    void LightReferenceControls(bool enabled,LayerLight? pair)
    {
        if(!ReferenceEquals(lightDraftClip,clip))
        {
            lightDraftClip=clip;lightDraft=null;
            EndLightReference();
        }
        if(!enabled||brushLayer!=0)EndLightReference();
        var options=LightOptions;
        LightReferenceOptions.Visibility=clip!=null?Visibility.Visible:Visibility.Collapsed;
        LightSkyBox.IsEnabled=LightGroundBox.IsEnabled=LightSkyRounds.IsEnabled=LightGroundRounds.IsEnabled=enabled;
        LightSkyReset.IsEnabled=enabled&&options.Sky!=null;
        LightGroundReset.IsEnabled=enabled&&options.Ground!=null;
        LightSkyBox.Content=lightReferenceLayer==1?"完成框选":options.Sky!=null?"天空已框选":"天空框选";
        LightGroundBox.Content=lightReferenceLayer==2?"完成框选":options.Ground!=null?"地景已框选":"地景框选";
        DayNightOption.IsEnabled=enabled;
        DayNightOption.IsChecked=options.DayNight;
        var band=SelectedBand;
        NextExposure.Visibility=band?.DayNight==true?Visibility.Visible:Visibility.Collapsed;
        if(band?.DayNight==true)
        {
            int changes=band.ExposureMarkers.Count(v=>v);
            NextExposure.IsEnabled=enabled&&changes>0&&pair is {Stale:false};
            NextExposure.Content=changes>0?$"下一处曝光变化  ·  共 {changes} 处":"未发现调档或曝光阶跃";
        }
        LightSkyRounds.SelectedIndex=options.SkyRounds-1;
        LightGroundRounds.SelectedIndex=options.GroundRounds-1;
        if(lightReferenceLayer!=0)
            LightReferenceStatus.Text=lightReferenceLayer==1?"在画面拖出天空参考区。":"在画面拖出地景参考区。";
        else if(lightDraft!=null&&lightDraft!=(pair?.Options??new LightAnalysisOptions()))
            LightReferenceStatus.Text="分析后应用新的曝光过渡、参考区和轮数。";
        else if(pair is {Stale:false}&&(pair.Sky is {Rounds:>1,Rendered:null}||pair.Ground is {Rounds:>1,Rendered:null}))
            LightReferenceStatus.Text="当前应用首轮补偿，重新分析可更新渲染残差。";
        else if(band?.DayNight==true)LightReferenceStatus.Text=band.ExposureHints!.Any(v=>v>0)?
            "灰线标记相机调档，青线标记需要过渡的亮度阶跃。":"按画面估算曝光过渡，请复查照明变化。";
        else LightReferenceStatus.Text=options.Sky==null&&options.Ground==null?"各层默认使用本层有效区域。":"参考框仅在相应天地蒙版内测光。";
        DrawLightReferences();
    }

    void ChooseLightReference(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null||!inTime)return;
        UseTimeSource();
        StopTimePlay();
        EndBrush();
        int next=ReferenceEquals(sender,LightSkyBox)?1:2;
        if(lightReferenceLayer==next)EndLightReference();
        else
        {
            EndLightReference();
            lightReferenceLayer=next;
            LightReferenceCanvas.Visibility=Visibility.Visible;
            if(overlayTime||compareLight){compareLight=overlayTime=false;TimeControls();SeekTime(frameIndex);}
        }
        LightControls();
    }

    void ResetLightReference(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null)return;
        var options=LightOptions;
        if((ReferenceEquals(sender,LightSkyReset)?options.Sky:options.Ground)==null)return;
        RememberTimeMask("重置测光参考区");
        lightDraft=ReferenceEquals(sender,LightSkyReset)?options with{Sky=null}:options with{Ground=null};
        LightControls();
    }

    void DayNightChanged(object sender,RoutedEventArgs e)
    {
        if(!ready||lightUpdating||timeBusy||clip==null)return;
        var options=LightOptions;
        bool on=DayNightOption.IsChecked==true;
        if(options.DayNight==on)return;
        RememberTimeMask("日夜曝光过渡");
        lightDraft=options with{DayNight=on};
        LightControls();
    }
    void JumpExposure(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null||SelectedBand is not {DayNight:true} band||keys.Light?.Layers?.Stale!=false)return;
        var steps=band.ExposureMarkers;
        for(int j=1;j<=steps.Length;j++)
        {
            int candidate=(frameIndex+j)%steps.Length;
            if(steps[candidate]){SeekTime(candidate);return;}
        }
    }

    void LightRoundsChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||lightUpdating||timeBusy||clip==null||sender is not ComboBox {SelectedIndex:>=0} combo)return;
        int rounds=combo.SelectedIndex+1;
        var options=LightOptions;
        if(rounds==(ReferenceEquals(sender,LightSkyRounds)?options.SkyRounds:options.GroundRounds))return;
        RememberTimeMask("调整去闪轮数");
        lightDraft=ReferenceEquals(sender,LightSkyRounds)?options with{SkyRounds=rounds}:options with{GroundRounds=rounds};
        LightControls();
    }

    void EndLightReference()
    {
        lightReferenceLayer=0;lightReferencePointer=null;lightReferenceDrag=null;
        LightReferenceCanvas.ReleasePointerCaptures();
        LightReferenceCanvas.Visibility=Visibility.Collapsed;
    }

    Rect LightImageArea()
    {
        if(timeBase is not {} frame||TimeImage.Source==null)return default;
        double w=LightReferenceCanvas.ActualWidth,h=LightReferenceCanvas.ActualHeight;
        double scale=Math.Min(w/frame.Width,h/frame.Height);
        return new((w-frame.Width*scale)/2,(h-frame.Height*scale)/2,frame.Width*scale,frame.Height*scale);
    }

    static Point LightPosition(Point p,Rect image)=>
        new(Math.Clamp((p.X-image.X)/image.Width,0,1),Math.Clamp((p.Y-image.Y)/image.Height,0,1));

    void LightReferenceDown(object sender,PointerRoutedEventArgs e)
    {
        if(lightReferenceLayer==0||lightReferencePointer!=null||timePlaying||timeBusy||timeLoaded!=frameIndex)return;
        var point=e.GetCurrentPoint(LightReferenceCanvas);
        var area=LightImageArea();
        if(area.Width<=0||area.Height<=0||point.Properties.IsRightButtonPressed||!area.Contains(point.Position)||
           !LightReferenceCanvas.CapturePointer(e.Pointer))return;
        lightReferenceStart=LightPosition(point.Position,area);
        lightReferencePointer=e.Pointer.PointerId;
        e.Handled=true;
    }

    void LightReferenceMove(object sender,PointerRoutedEventArgs e)
    {
        if(lightReferencePointer!=e.Pointer.PointerId)return;
        var area=LightImageArea();
        if(area.Width<=0||area.Height<=0)return;
        var end=LightPosition(e.GetCurrentPoint(LightReferenceCanvas).Position,area);
        lightReferenceDrag=new(Math.Min(end.X,lightReferenceStart.X),Math.Min(end.Y,lightReferenceStart.Y),
            Math.Max(end.X,lightReferenceStart.X),Math.Max(end.Y,lightReferenceStart.Y));
        DrawLightReferences();
        e.Handled=true;
    }

    void LightReferenceUp(object sender,PointerRoutedEventArgs e)
    {
        if(lightReferencePointer!=e.Pointer.PointerId)return;
        LightReferenceMove(sender,e);
        var box=lightReferenceDrag;
        lightReferencePointer=null;lightReferenceDrag=null;
        LightReferenceCanvas.ReleasePointerCapture(e.Pointer);
        if(box?.Valid==true)
        {
            var options=LightOptions;
            var next=lightReferenceLayer==1?options with{Sky=box}:options with{Ground=box};
            if(next!=options){RememberTimeMask("框选测光参考区");lightDraft=next;}
            EndLightReference();TimeMessage();
        }
        else TimeMessage("请在画面内拖出更大的参考框");
        LightControls();
        e.Handled=true;
    }

    void LightReferenceLost(object sender,PointerRoutedEventArgs e)
    {
        if(lightReferencePointer!=e.Pointer.PointerId)return;
        lightReferencePointer=null;lightReferenceDrag=null;
        DrawLightReferences();
    }

    void LightReferenceResize(object sender,SizeChangedEventArgs e)=>DrawLightReferences();

    void DrawLightReferences()
    {
        if(lightReferenceLayer==0)return;
        var area=LightImageArea();
        var options=LightOptions;
        void Draw(Rectangle view,LightReference? box)
        {
            view.Visibility=box!=null&&area.Width>0&&area.Height>0?Visibility.Visible:Visibility.Collapsed;
            if(view.Visibility==Visibility.Collapsed)return;
            Canvas.SetLeft(view,area.X+area.Width*box!.Left);
            Canvas.SetTop(view,area.Y+area.Height*box.Top);
            view.Width=area.Width*(box.Right-box.Left);
            view.Height=area.Height*(box.Bottom-box.Top);
        }
        Draw(LightSkyRectangle,lightReferenceLayer==1?lightReferenceDrag??options.Sky:options.Sky);
        Draw(LightGroundRectangle,lightReferenceLayer==2?lightReferenceDrag??options.Ground:options.Ground);
    }
}
