using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static readonly string[] CornerTitles=["左上","右上","左下","右下"];
    const int InspectCaption=28,InspectGap=6;
    uint? inspectPointer;
    Point inspectStart;
    ProofArea inspectDrag;
    bool inspectMoved;
    int inspectDragIndex;
    readonly List<(Rect Bounds,int Index,bool Native)> inspectHits=[];

    (int W,int H) InspectCell()
    {
        int n=inspectCorners?2:1;
        double w=(InspectView.ActualWidth-(2*n-1)*InspectGap)/(2*n);
        double h=(InspectView.ActualHeight-(n-1)*InspectGap)/n-InspectCaption;
        return ((int)Math.Floor(w*ProofDpi),(int)Math.Floor(h*ProofDpi));
    }
    static void PutInspect(Canvas canvas,FrameworkElement item,double x,double y)
    {
        item.IsHitTestVisible=false;
        Canvas.SetLeft(item,x);Canvas.SetTop(item,y);canvas.Children.Add(item);
    }
    void DrawInspection()
    {
        if(!inspecting||inspection is not {} data||data.Tiles.Length!=(inspectCorners?4:1))return;
        var (w,h)=InspectCell();
        if(w<=0||h<=0)return;
        inspectSelected=Math.Clamp(inspectSelected,0,data.Tiles.Length-1);
        InspectView.Children.Clear();inspectHits.Clear();
        double dpi=ProofDpi;
        int n=inspectCorners?2:1;
        bool native=InspectMode.SelectedIndex==(int)LensComparison.Original;
        var panel=Brush(27,30,34);
        var dim=Brush(12,14,16);
        var border=Brush(131,110,80);
        for(int i=0;i<data.Tiles.Length;i++)
        {
            var tile=data.Tiles[i];var quality=tile.Quality;
            var stars=quality.Stars;
            bool active=i==inspectSelected;
            string name=inspectCorners?CornerTitles[i]:"局部";
            string shift=stars.Length==0?"未检出星点":$"{stars.Length} 颗  ·  {quality.Med(s=>s.Offset0):0.00} → {quality.Med(s=>s.Offset1):0.00} px";
            for(int pane=0;pane<2;pane++)
            {
                var frame=pane==0?tile.Left:tile.Right;
                double left=(pane*n+i%n)*(w/dpi+InspectGap),top=(i/n)*(h/dpi+InspectCaption+InspectGap);
                double x=Math.Round(left*dpi+(w-frame.Width)*.5)/dpi;
                double y=Math.Round((top+InspectCaption)*dpi+(h-frame.Height)*.5)/dpi;
                var box=new Rect(x,y,frame.Width/dpi,frame.Height/dpi);
                bool raw=pane==0&&native;
                inspectHits.Add((new Rect(left,top,w/dpi,InspectCaption+h/dpi),i,raw));
                PutInspect(InspectView,new Border{Width=w/dpi,Height=h/dpi+InspectCaption,Background=dim},left,top);
                PutInspect(InspectView,new Border{Width=w/dpi,Height=InspectCaption,Background=panel},left,top);
                string label=pane==0?$"{name}    {shift}":$"{name}    背景波动  {quality.Background.Ratio}";
                PutInspect(InspectView,new TextBlock{Text=label,FontSize=12,Foreground=active?Gold:Muted,
                    Width=Math.Max(1,w/dpi-16),TextTrimming=TextTrimming.CharacterEllipsis},left+8,top+5);
                PutInspect(InspectView,new Image{Width=box.Width,Height=box.Height,Stretch=Stretch.Fill,Source=frame.ToImage()},x,y);
                if(active&&inspectCorners)
                    PutInspect(InspectView,new Border{Width=w/dpi,Height=h/dpi+InspectCaption,BorderThickness=new(1),BorderBrush=border},left,top);
                if(raw||InspectMarks.IsChecked!=true)continue;
                double z=tile.Area.Zoom/dpi;
                for(int j=0;j<stars.Length;j++)
                {
                    var s=stars[j];bool selected=active&&j==inspectStar;
                    double r=Math.Clamp(z*10,7,32);
                    double sx=x+(s.X+.5)*z,sy=y+(s.Y+.5)*z;
                    PutInspect(InspectView,new Ellipse{Width=r*2,Height=r*2,Stroke=dim,
                        StrokeThickness=3,Opacity=.74},sx-r,sy-r);
                    PutInspect(InspectView,new Ellipse{Width=r*2,Height=r*2,Stroke=selected?Gold:WhiteText,
                        StrokeThickness=selected?2:1.25,Opacity=.94},sx-r,sy-r);
                }
            }
        }
        InspectReadings(data.Tiles[inspectSelected].Quality);
        InspectBoxes();
    }

    void InspectReadings(StarQuality q)
    {
        var stars=q.Stars;
        bool single=(uint)inspectStar<(uint)stars.Length;
        string where=inspectCorners?CornerTitles[inspectSelected]:"当前区域";
        InspectSample.Text=where+"   ·   "+(single?$"星点 {inspectStar+1}":stars.Length==0?"无有效星点":
            stars.Length==1?"仅 1 颗":$"{stars.Length} 颗中位数");
        ToolTipService.SetToolTip(InspectSample,$"有效 {stars.Length} 颗，通道未配对或超出范围 {q.Unpaired} 个候选点");
        if(stars.Length>0)
        {
            double Read(Func<StarReading,double> f)=>single?f(stars[inspectStar]):q.Med(f);
            string Pair(Func<StarReading,double> f,Func<StarReading,double> g)=>$"{Read(f):0.00}  →  {Read(g):0.00}";
            InspectRed.Text="红–绿   "+Pair(s=>s.Red0,s=>s.Red1)+" px";
            InspectBlue.Text="蓝–绿   "+Pair(s=>s.Blue0,s=>s.Blue1)+" px";
            InspectRadius.Text=Pair(s=>s.Radius0,s=>s.Radius1);
            InspectOffset.Text="平均色偏   "+Pair(s=>s.Offset0,s=>s.Offset1)+" px";
        }
        else
        {
            InspectRed.Text="红–绿   —";InspectBlue.Text="蓝–绿   —";
            InspectRadius.Text="—";InspectOffset.Text="试试其他区域或降低倍率";
        }
        var b=q.Background;
        InspectNoise.Text=b.Measured?$"{b.Ratio}     {b.Ev:+0.00;-0.00;0.00} EV":"暗部样本不足";
        InspectGain.Text=b.Measured?$"MAD  {b.Before*10000:0.00} → {b.After*10000:0.00}  ×10⁻⁴":"请选择有暗部细节的区域";
        ToolTipService.SetToolTip(InspectGain,b.Measured?$"同一组 {b.Samples} 个背景样本，按线性亮度计算。":"缺少可比较的暗部背景");
    }

    Rect InspectMapRect(Frame frame)
    {
        double scale=Math.Min(InspectMap.ActualWidth/frame.Width,InspectMap.ActualHeight/frame.Height);
        double w=scale*frame.Width,h=scale*frame.Height;
        return new((InspectMap.ActualWidth-w)/2,(InspectMap.ActualHeight-h)/2,w,h);
    }
    void InspectMapResize(object sender,SizeChangedEventArgs e)=>InspectBoxes();
    void InspectBoxes()
    {
        if(!inspecting||inspection is not {} d)return;
        InspectRegions.Children.Clear();
        var r=InspectMapRect(d.Navigator);
        for(int i=0;i<d.Tiles.Length;i++)
        {
            var t=d.Tiles[i].Area;
            PutInspect(InspectRegions,new Border{Width=Math.Max(2,r.Width*t.Width/d.Width),Height=Math.Max(2,r.Height*t.Height/d.Height),
                BorderBrush=i==inspectSelected?Gold:WhiteText,BorderThickness=new(1)},
                r.X+r.Width*t.X/d.Width,r.Y+r.Height*t.Y/d.Height);
        }
    }
    void InspectLocate(object sender,PointerRoutedEventArgs e)
    {
        if(inspection is not {} d)return;
        var r=InspectMapRect(d.Navigator);var p=e.GetCurrentPoint(InspectMap).Position;
        if(r.Width<=0||r.Height<=0||!r.Contains(p))return;
        inspectCorners=false;inspectSelected=0;
        inspectX=(p.X-r.X)/r.Width;inspectY=(p.Y-r.Y)/r.Height;
        QueueInspection();e.Handled=true;
    }

    void InspectDown(object sender,PointerRoutedEventArgs e)
    {
        if(inspection is not {} d||inspectPointer!=null||!inspectPaintTask.IsCompleted)return;
        var p=e.GetCurrentPoint(InspectView);
        if(!p.Properties.IsLeftButtonPressed)return;
        var hit=inspectHits.FirstOrDefault(t=>t.Bounds.Contains(p.Position));
        if(hit.Bounds.Width<=0||!InspectView.CapturePointer(e.Pointer))return;
        inspectSelected=inspectDragIndex=hit.Index;
        inspectStart=p.Position;inspectPointer=e.Pointer.PointerId;inspectMoved=false;
        inspectDrag=d.Tiles[hit.Index].Area;e.Handled=true;
    }
    void StopInspectDrag()
    {
        if(inspectPointer==null)return;
        inspectPointer=null;InspectView.ReleasePointerCaptures();
    }
    void InspectMove(object sender,PointerRoutedEventArgs e)
    {
        if(inspectPointer!=e.Pointer.PointerId||inspection is not {} d)return;
        var p=e.GetCurrentPoint(InspectView).Position;
        double dx=inspectStart.X-p.X,dy=inspectStart.Y-p.Y;
        if(!inspectMoved&&dx*dx+dy*dy<9)return;
        inspectMoved=true;
        PanInspect(d,inspectDrag,inspectDragIndex,dx*ProofDpi/inspectDrag.Zoom,dy*ProofDpi/inspectDrag.Zoom);
        if(inspectPaintTask.IsCompleted)QueueInspection();
        e.Handled=true;
    }
    void PanInspect(LensInspection d,ProofArea a,int index,double dx,double dy)
    {
        if(d.Width<a.Width||d.Height<a.Height){StopInspectDrag();return;}
        double x=Math.Clamp(a.X+dx,0,d.Width-a.Width),y=Math.Clamp(a.Y+dy,0,d.Height-a.Height);
        if(inspectCorners)
        {
            inspectX=Math.Clamp(index%2==1?d.Width-x-a.Width:x,0,Math.Max(0,d.Width/2-a.Width))/d.Width;
            inspectY=Math.Clamp(index>=2?d.Height-y-a.Height:y,0,Math.Max(0,d.Height/2-a.Height))/d.Height;
        }
        else {inspectX=(x+a.Width*.5)/d.Width;inspectY=(y+a.Height*.5)/d.Height;}
    }
    void InspectUp(object sender,PointerRoutedEventArgs e)
    {
        if(inspectPointer!=e.Pointer.PointerId)return;
        InspectMove(sender,e);
        inspectPointer=null;InspectView.ReleasePointerCapture(e.Pointer);e.Handled=true;
        if(inspectMoved){QueueInspection();return;}
        if(inspection is not {} d)return;
        inspectStar=-1;
        var hit=inspectHits.FirstOrDefault(t=>t.Bounds.Contains(inspectStart));
        if(!hit.Native&&InspectMarks.IsChecked==true)
        {
            var tile=d.Tiles[inspectSelected];var stars=tile.Quality.Stars;
            double x=hit.Bounds.Left+(hit.Bounds.Width-tile.Left.Width/ProofDpi)*.5;
            double y=hit.Bounds.Top+InspectCaption+(hit.Bounds.Height-InspectCaption-tile.Left.Height/ProofDpi)*.5;
            double z=tile.Area.Zoom/ProofDpi,limit=Math.Max(12,z*8);
            for(int i=0;i<stars.Length;i++)
            {
                double dx=inspectStart.X-x-(stars[i].X+.5)*z,dy=inspectStart.Y-y-(stars[i].Y+.5)*z;
                double distance=Math.Sqrt(dx*dx+dy*dy);
                if(distance<limit){inspectStar=i;limit=distance;}
            }
        }
        DrawInspection();
    }
    void InspectLost(object sender,PointerRoutedEventArgs e)
    {
        if(inspectPointer==e.Pointer.PointerId){inspectPointer=null;if(inspectMoved)QueueInspection();}
    }
    void InspectWheel(object sender,PointerRoutedEventArgs e)
    {
        if(inspection==null||inspectPointer!=null)return;
        int step=e.GetCurrentPoint(InspectView).Properties.MouseWheelDelta;
        if(step!=0)
        {
            int z=Math.Clamp(step>0?inspectZoom*2:inspectZoom/2,1,4);
            if(z!=inspectZoom){inspectZoom=z;QueueInspection();}
        }
        e.Handled=true;
    }
}
