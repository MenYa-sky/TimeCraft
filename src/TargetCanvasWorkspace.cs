using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    Rect TargetArea(TrackingSession s)
    {
        double w=TargetCanvas.ActualWidth,h=TargetCanvas.ActualHeight;
        double zoom=Math.Min(w/s.Reference.Width,h/s.Reference.Height);
        double a=zoom*s.Reference.Width,b=zoom*s.Reference.Height;
        return new((w-a)/2,(h-b)/2,a,b);
    }

    Point TargetPosition(TrackingSession s,Point p)
    {
        var area=TargetArea(s);
        double scale=area.Width/s.Reference.Width;
        return new(Math.Clamp((p.X-area.X)/scale,0,s.Reference.Width),
            Math.Clamp((p.Y-area.Y)/scale,0,s.Reference.Height));
    }

    static TargetBox DragBox(TrackingSession s)
    {
        int x=(int)Math.Round(Math.Min(s.Start.X,s.End.X)),y=(int)Math.Round(Math.Min(s.Start.Y,s.End.Y));
        return new(x,y,(int)Math.Round(Math.Max(s.Start.X,s.End.X))-x,(int)Math.Round(Math.Max(s.Start.Y,s.End.Y))-y);
    }

    void TargetResized(object sender,SizeChangedEventArgs e)=>DrawTarget();
    void DrawTarget()
    {
        RefreshHistory();
        if(tracking is not {} s)return;
        TargetCanvas.Children.Clear();
        var area=TargetArea(s);
        if(area.Width<=0)return;
        TargetCanvas.Clip=new RectangleGeometry{Rect=area};
        double scale=area.Width/s.Reference.Width;
        bool drag=s.Pointer!=null;
        if(s.Result is {} path)
        {
            TargetPrev.IsEnabled=s.Job==null&&s.Showing>path.First;TargetNext.IsEnabled=s.Job==null&&s.Showing>=0&&s.Showing<path.Last;
            UpdateQuality(s);
            TargetUndoFix.IsEnabled=s.Job==null&&s.Review.Position>0&&s.Showing>=0;
            TargetFixCount.Text=$"人工锚点 {s.Fixes.Count} 个   ·   参考帧 {s.Anchor+1}";
        }
        var selected=drag&&s.Result==null?DragBox(s):s.Box;
        if(selected is not {} box||s.Showing<0)return;
        if(s.Motion!=null)
        {
            var points=new PointCollection();
            foreach(int f in s.Motion.Frames)
            {
                if(f<s.Result!.First||f>s.Result.Last)continue;
                var p=s.Result.Project(s.Motion.At(f,s.Recipe.Smooth));
                points.Add(new(area.X+p.X*scale,area.Y+p.Y*scale));
            }
            TargetCanvas.Children.Add(new Polyline{Points=points,Stroke=Gold,StrokeThickness=1.6,IsHitTestVisible=false});
        }
        var (x,y,zoom,turn)=s.Motion==null?(box.Cx,box.Cy,1d,0d):s.Result!.Project(s.Motion.At(s.Showing,s.Recipe.Smooth));
        if(drag&&s.Result!=null){x+=s.End.X-s.Start.X;y+=s.End.Y-s.Start.Y;}
        var color=s.Result==null?Gold:Brush(118,208,194);
        double cx=area.X+x*scale,cy=area.Y+y*scale;
        double a=scale*zoom*Math.Cos(turn*Math.PI/180),b=scale*zoom*Math.Sin(turn*Math.PI/180);
        var wide=s.Result?.Mode==TargetMode.Wide?s.Result.FrameWarp(s.Motion!.At(s.Showing,s.Recipe.Smooth)):null;
        Point Map(double u,double v)
        {
            if(wide==null)return new(cx+a*u-b*v,cy+b*u+a*v);
            var p=wide.Project((box.Cx+u)/s.Reference.Width,(box.Cy+v)/s.Reference.Height);
            return new(area.X+p.X*area.Width+(drag?s.End.X-s.Start.X:0)*scale,
                area.Y+p.Y*area.Height+(drag?s.End.Y-s.Start.Y:0)*scale);
        }
        bool Visible(Point p)=>double.IsFinite(p.X)&&double.IsFinite(p.Y);
        double w=box.Width*.5,h=box.Height*.5;
        var corners=new PointCollection();
        int steps=wide==null?1:24;
        for(int side=0;side<4;side++)
            for(int j=0;j<steps;j++)
            {
                double t=2d*j/steps-1;
                var p=side switch{0=>Map(t*w,-h),1=>Map(w,t*h),2=>Map(-t*w,h),_=>Map(-w,-t*h)};
                if(Visible(p))corners.Add(p);
            }
        if(corners.Count<3)return;
        TargetCanvas.Children.Add(new Polygon{Points=corners,Stroke=color,StrokeThickness=2,IsHitTestVisible=false});
        if(wide!=null||s.Result==null&&SelectedTargetMode==TargetMode.Wide)
        {
            int cols=w>=2*h?5:4;
            void GridLine(bool vertical,double pos)
            {
                var line=new PointCollection();
                for(int i=0;i<=20;i++)
                {
                    double t=i*.1-1;
                    var p=vertical?Map(pos*w,t*h):Map(t*w,pos*h);
                    if(Visible(p))line.Add(p);
                }
                if(line.Count>1)TargetCanvas.Children.Add(new Polyline{Points=line,Stroke=color,Opacity=.45,IsHitTestVisible=false});
            }
            for(int i=1;i<cols;i++)GridLine(true,2d*i/cols-1);
            for(int i=1;i<3;i++)GridLine(false,2d*i/3-1);
        }
        double left=corners.Min(p=>p.X),top=corners.Min(p=>p.Y);
        if(s.Result is {Mode:not TargetMode.Translation} result)
        {
            foreach(var star in result.Points.Where((_,i)=>i%Math.Max(1,(result.Points.Length+119)/120)==0))
            {
                var p=Map(star.X-box.Cx,star.Y-box.Cy);
                if(!Visible(p))continue;
                var dot=new Ellipse{Width=5,Height=5,Stroke=color,StrokeThickness=1,IsHitTestVisible=false};
                Canvas.SetLeft(dot,p.X-2.5);Canvas.SetTop(dot,p.Y-2.5);TargetCanvas.Children.Add(dot);
            }
            TargetFixCount.Text+=$"\n相对缩放 {zoom:P2}   ·   旋转 {turn:0.00}°\n"+
                (s.Showing==s.Anchor?"圆圈标出参考点":result.Fits.TryGetValue(s.Showing,out var fit)?
                    $"{fit.Regions} 区 · {fit.Inliers} 点 · 投影残差 {fit.Rms:0.00} px":wide!=null?"遮挡区间 · 插补定位":result.Matches.TryGetValue(s.Showing,out var hit)?
                    $"匹配 {hit.Inliers} 点   ·   拟合残差 {hit.Rms:0.00} px":"短缺口插补")+
                "\n圆圈显示参考点随蒙版移动的位置";
        }
        TargetCanvas.Children.Add(new Line{X1=cx-6,Y1=cy,X2=cx+6,Y2=cy,Stroke=color,StrokeThickness=1.5,IsHitTestVisible=false});
        TargetCanvas.Children.Add(new Line{X1=cx,Y1=cy-6,X2=cx,Y2=cy+6,Stroke=color,StrokeThickness=1.5,IsHitTestVisible=false});
        string text=s.Result==null?$"{box.Width} × {box.Height}":$"ΔX {x-box.Cx:0.00}   ΔY {y-box.Cy:0.00} px";
        var label=new Border{Background=Brush(28,31,34),CornerRadius=new(3),Padding=new(6,2,6,2),IsHitTestVisible=false,
            Child=new TextBlock{Text=text,Foreground=color,FontSize=12}};
        Canvas.SetLeft(label,Math.Max(area.X,Math.Min(left,area.Right-184)));
        Canvas.SetTop(label,top>=area.Top+24?top-23:top+2);
        TargetCanvas.Children.Add(label);
    }

    void TargetDown(object sender,PointerRoutedEventArgs e)
    {
        if(tracking is not {Job:null,Pointer:null} s||s.Showing<0)return;
        var p=e.GetCurrentPoint(TargetCanvas);
        var area=TargetArea(s);
        if(!p.Properties.IsLeftButtonPressed||area.Width<=0||!area.Contains(p.Position))return;
        var pos=TargetPosition(s,p.Position);
        if(s.Result is {} path)
        {
            if(s.Showing==s.Anchor){TargetWarning.Text="起始帧固定，请切换到其他帧进行修正";return;}
            if(path.Mode==TargetMode.Wide)
            {
                var local=path.FrameWarp(s.Motion!.At(s.Showing,s.Recipe.Smooth)).Inverse().Project(pos.X/path.Width,pos.Y/path.Height);
                if(!(Math.Abs(local.X*path.Width-path.Box.Cx)<=path.Box.Width*.5+4&&
                    Math.Abs(local.Y*path.Height-path.Box.Cy)<=path.Box.Height*.5+4))return;
            }
            else
            {
            var (x,y,zoom,turn)=path.Project(s.Motion!.At(s.Showing,s.Recipe.Smooth));
            double a=Math.Cos(turn*Math.PI/180),b=Math.Sin(turn*Math.PI/180);
            if(Math.Abs((pos.X-x)*a+(pos.Y-y)*b)>path.Box.Width*.5*zoom+4||
                Math.Abs((pos.Y-y)*a-(pos.X-x)*b)>path.Box.Height*.5*zoom+4)return;
            }
        }
        if(!TargetCanvas.CapturePointer(e.Pointer))return;
        s.Pointer=e.Pointer.PointerId;s.Start=s.End=pos;
        TargetWarning.Text="";e.Handled=true;
    }
    void TargetMove(object sender,PointerRoutedEventArgs e)
    {
        if(tracking is not {} s||s.Pointer!=e.Pointer.PointerId||TargetArea(s).Width<=0)return;
        s.End=TargetPosition(s,e.GetCurrentPoint(TargetCanvas).Position);
        DrawTarget();e.Handled=true;
    }
    void TargetUp(object sender,PointerRoutedEventArgs e)
    {
        if(tracking is not {} s||s.Pointer!=e.Pointer.PointerId)return;
        TargetMove(sender,e);
        s.Pointer=null;TargetCanvas.ReleasePointerCapture(e.Pointer);
        if(s.Result==null)
        {
            var box=DragBox(s);
            s.Box=box.Allowed(SelectedTargetMode)?box:null;
            if(s.Box==null)TargetWarning.Text="选框尺寸超出范围，请按上方提示重新框选";
            SyncTargetOptions();
        }
        else if(s.Start!=s.End)FixTarget(s,s.End.X-s.Start.X,s.End.Y-s.Start.Y);
        DrawTarget();e.Handled=true;
    }
    void TargetLost(object sender,PointerRoutedEventArgs e)
    {
        if(tracking is not {} s||s.Pointer!=e.Pointer.PointerId)return;
        s.Pointer=null;DrawTarget();
    }

    void FixTarget(TrackingSession s,double dx,double dy)
    {
        if(s.Result is not {} path||s.Showing==s.Anchor||s.Showing<0)return;
        var next=new Dictionary<int,(double X,double Y)>(s.Fixes);
        // At a new pin the displayed position can already include the
        // falloff of a nearby correction. Start from that displayed position.
        var p=path.Automatic().At(s.Showing,path.Smooth);
        var current=s.Motion!.At(s.Showing,path.Smooth);
        next[s.Showing]=((current.X-p.X)*path.Width+dx,(current.Y-p.Y)*path.Height+dy);
        UpdateReview(s,path,next);
    }
    void TargetUndoClick(object sender,RoutedEventArgs e)
    {
        if(tracking is {Result:not null,Job:null} s&&s.Review.Position>0)ReplayReview(s,s.Review.Position-1);
    }
    void ReplayReview(TrackingSession s,int index)
    {
        var prior=s.Review.MoveTo(index,ReviewSnapshot(s));
        s.First=prior.First;s.Last=prior.Last;
        s.Fixes=prior.Fixes;s.Motion=prior.Motion;s.Result=prior.Track;
        TargetWarning.Text="";RefreshQuality(s);DrawTarget();
    }
}
