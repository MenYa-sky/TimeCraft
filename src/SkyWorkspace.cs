using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record SkyUndoState(SkyMask Mask,EdgeSet? Edge);
    SkyUndoState? undoSky;
    int brushLayer;
    uint? strokeId;
    Rect strokeArea;
    void PlaceSkyPanel(bool narrow)
    {
        if(narrow&&TimeSources.Children.Contains(SkyPanel))
        {
            TimeSources.Children.Remove(SkyPanel);
            TimeInspector.Children.Insert(0,SkyPanel);
        }
        else if(!narrow&&TimeInspector.Children.Contains(SkyPanel))
        {
            TimeInspector.Children.Remove(SkyPanel);
            TimeSources.Children.Insert(TimeSources.Children.IndexOf(TimeMaskHint),SkyPanel);
        }
    }
    void SkyControls(bool enabled)
    {
        var m=keys.Mask;
        TimePosterBox.Visibility=TimeTake.Visibility=TakeHeading.Visibility=m==null?Visibility.Visible:Visibility.Collapsed;
        SkyPanel.Visibility=m==null?Visibility.Collapsed:Visibility.Visible;
        TimeMaskHint.Text=m==null?"沿用整段固定分界。渐变只影响所属图层。":
            "蒙版锁定整段。渐变只影响所属图层。修改蒙版后请重新分析分层去闪。";
        TimeWarm.IsEnabled=TimeSat.IsEnabled=enabled;
        if(!enabled||m==null)EndBrush();
        if(m==null)return;
        SkyStatus.Text=m.Corrected?"手动修正  ·  整段锁定":m.Uncertain?"轮廓较弱，请检查":"自动分割  ·  整段锁定";
        SkyStatus.Foreground=m.Uncertain&&!m.Corrected?Gold:Brush(118,208,194);
        SkyAdd.IsEnabled=GroundAdd.IsEnabled=SkySoft.IsEnabled=enabled;
        SkyUndo.IsEnabled=enabled&&undoSky!=null;
        SkyRestore.IsEnabled=enabled&&m.Corrected;
        SkySoft.IsChecked=m.Soft;
        Highlight(SkyAdd,brushLayer==1);Highlight(GroundAdd,brushLayer==3);
    }
    void BrushSizeChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(ready)BrushLabel.Text=$"画笔半径    {e.NewValue:0} px";
    }
    void ChooseSkyBrush(object sender,RoutedEventArgs e)
    {
        if(timeBusy||keys.Mask==null)return;
        UseTimeSource();
        int layer=ReferenceEquals(sender,SkyAdd)?1:3;
        if(layer==brushLayer){EndBrush();return;}
        gradeTab=0;SelectTimeLayer(layer);
        brushLayer=layer;
        originalTime=false;overlayTime=true;
        SkyCanvas.Visibility=BrushOptions.Visibility=Visibility.Visible;
        BrushLabel.Text=$"画笔半径    {BrushSize.Value:0} px";
        TimeControls();SeekTime(frameIndex);
    }
    void EndBrush()
    {
        if(strokeId!=null)SkyCanvas.ReleasePointerCaptures();
        brushLayer=0;strokeId=null;
        SkyCanvas.Visibility=BrushOptions.Visibility=Visibility.Collapsed;
        SkyStroke.Points=new PointCollection();
        Highlight(SkyAdd,false);Highlight(GroundAdd,false);
    }
    void DoneSkyBrush(object sender,RoutedEventArgs e)
    {
        EndBrush();overlayTime=false;TimeControls();SeekTime(frameIndex);
    }
    void UpdateLightMask(SkyMask next,EdgeSet? edge)
    {
        keys=keys with{Mask=next,Edge=edge};
        if(keys.Light is {Layers:{} pair} curve)
        {
            bool stale=pair.MaskId!=LayerLight.Identity(clip!,next);
            keys=keys.WithLight(curve with{Layers=pair with{Stale=stale}});
        }
    }
    Task skyEditTask=Task.CompletedTask;
    void ReplaceSky(SkyMask next)
    {
        if(keys.Mask==null||timeBusy)return;
        skyEditTask=ChangeSky(next);
    }
    async Task ChangeSky(SkyMask next)
    {
        var prior=keys;
        var edge=prior.Edge;
        if(edge!=null)
        {
            StopTimePlay();timeBusy=true;TimeControls();TimeMessage("正在修正原片天地边缘…");
            try
            {
                var snapshot=edge;
                edge=await Task.Run(()=>snapshot.Correct(prior.Mask!,next));
                if(closed||!ReferenceEquals(keys,prior))return;
            }
            catch(Exception ex){if(!closed)TimeMessage(ex.Message);return;}
            finally{timeBusy=false;if(!closed)TimeControls();}
            TimeMessage("天地已修正，局部选区保留");
        }
        RememberTimeMask("修正天地分界");
        undoSky=new(prior.Mask!,prior.Edge);
        UpdateLightMask(next,edge);
        TimeEdited();
    }
    void UndoSky(object sender,RoutedEventArgs e)
    {
        if(undoSky==null||timeBusy)return;
        RememberTimeMask("撤回天地修正");
        UpdateLightMask(undoSky.Mask,undoSky.Edge);undoSky=null;TimeEdited();
    }
    async void RestoreSky(object sender,RoutedEventArgs e)
    {
        if(keys.Edge?.Sky.Retouched==true&&!await ConfirmEdgeChange("恢复自动天地","将覆盖整段的原片天地修正。"))return;
        if(clip?.Source is {} source&&keys.Mask is {} m)ReplaceSky(source.AutoMask.Edit(softEdge:m.Soft));
    }
    async void SkySoftClick(object sender,RoutedEventArgs e)
    {
        if(keys.Edge?.Sky.Retouched==true&&!await ConfirmEdgeChange("切换柔边","将重建天地边缘并覆盖原片天地修正。"))
        {
            SkySoft.IsChecked=keys.Mask?.Soft==true;return;
        }
        if(keys.Mask is {} m)ReplaceSky(m.Edit(softEdge:SkySoft.IsChecked==true));
    }
    void SkyDown(object sender,PointerRoutedEventArgs e)
    {
        var pt=e.GetCurrentPoint(SkyCanvas);
        if(brushLayer==0||strokeId!=null||timeBusy||timePlaying||timeLoaded!=frameIndex||
            !pt.Properties.IsLeftButtonPressed||keys.Mask is not {} m)return;
        double w=SkyCanvas.ActualWidth,h=SkyCanvas.ActualHeight;
        double scale=Math.Min(w/m.Width,h/m.Height);
        strokeArea=new((w-scale*m.Width)/2,(h-scale*m.Height)/2,scale*m.Width,scale*m.Height);
        if(scale<=0||!strokeArea.Contains(pt.Position)||!SkyCanvas.CapturePointer(e.Pointer))return;
        strokeId=e.Pointer.PointerId;
        SkyStroke.Stroke=brushLayer==1?Gold:Brush(98,198,220);
        SkyStroke.StrokeThickness=2*BrushSize.Value*scale;
        SkyStroke.Points=new PointCollection{pt.Position};
        e.Handled=true;
    }
    void SkyMove(object sender,PointerRoutedEventArgs e)
    {
        if(strokeId==e.Pointer.PointerId)SkyStroke.Points.Add(e.GetCurrentPoint(SkyCanvas).Position);
    }
    void SkyLost(object sender,PointerRoutedEventArgs e)
    {
        if(strokeId!=e.Pointer.PointerId)return;
        strokeId=null;SkyStroke.Points=new PointCollection();
    }
    void SkyUp(object sender,PointerRoutedEventArgs e)
    {
        if(strokeId!=e.Pointer.PointerId||keys.Mask is not {} m||brushLayer==0)return;
        SkyMove(sender,e);
        strokeId=null;SkyCanvas.ReleasePointerCapture(e.Pointer);
        var points=SkyStroke.Points.ToArray();
        SkyStroke.Points=new PointCollection();
        ReplaceSky(PaintSky(m,points,strokeArea,(int)BrushSize.Value,brushLayer==1));
    }
    static SkyMask PaintSky(SkyMask m,Point[] points,Rect area,int radius,bool addSky)
    {
        var sky=(byte[])m.Sky.Clone();
        int w=m.Width,h=m.Height;
        void Dab(int x,int y)
        {
            for(int j=Math.Max(0,y-radius);j<=Math.Min(h-1,y+radius);j++)
            for(int i=Math.Max(0,x-radius);i<=Math.Min(w-1,x+radius);i++)
                if((i-x)*(i-x)+(j-y)*(j-y)<=radius*radius)sky[j*w+i]=addSky?(byte)255:(byte)0;
        }
        int px=0,py=0;
        bool connected=false;
        foreach(var p in points)
        {
            if(!area.Contains(p)){connected=false;continue;}
            int x=Math.Min(w-1,(int)((p.X-area.X)*w/area.Width));
            int y=Math.Min(h-1,(int)((p.Y-area.Y)*h/area.Height));
            int steps=connected?Math.Max(Math.Abs(x-px),Math.Abs(y-py)):0;
            for(int t=1;t<steps;t++)Dab(px+(x-px)*t/steps,py+(y-py)*t/steps);
            Dab(x,y);px=x;py=y;connected=true;
        }
        return m.Edit(sky);
    }
}
