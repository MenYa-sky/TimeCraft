using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

internal sealed record CanvasPin(int Key,string Name,Point Position,bool Hidden,bool Member=false);

// Coordinates are normalised against the complete photograph, even in split
// view. The drag feedback is transient and never replaces the working recipe.
internal sealed class MaskSurface
{
    readonly Canvas canvas;
    readonly Image tint=new(){Stretch=Stretch.Fill,IsHitTestVisible=false};
    readonly Canvas handles=new();
    readonly List<(Point Position,int Key,int Tool)> hits=[];
    readonly Action<int> select;
    readonly Func<MaskTransform,Task> commit;
    readonly Func<int,CancellationToken,Task<Frame>> sample;
    readonly Brush gold=(Brush)Application.Current.Resources["Accent"];
    readonly Brush ink=new SolidColorBrush(Microsoft.UI.Colors.Black);
    readonly Brush white=new SolidColorBrush(Microsoft.UI.Colors.White);
    CancellationTokenSource? job;
    CanvasPin[] pins=[];
    int current=-1,hover=-1;
    Rect area,clip;
    bool warp;
    object? version;
    sealed record Drag(uint Id,int Tool,Point Start,Point Pivot);
    Drag? drag;
    internal Task Sampling {get;private set;}=Task.CompletedTask;
    internal bool Highlighted=>tint.Source!=null;
    internal int PinCount=>pins.Length;

    internal MaskSurface(Canvas layer,Action<int> select,Func<MaskTransform,Task> commit,
        Func<int,CancellationToken,Task<Frame>> sample)
    {
        canvas=layer;this.select=select;this.commit=commit;this.sample=sample;
        canvas.Children.Add(tint);canvas.Children.Add(handles);
        canvas.PointerPressed+=Down;
        canvas.PointerMoved+=Move;
        canvas.PointerReleased+=Up;
        canvas.PointerCanceled+=Lost;canvas.PointerCaptureLost+=Lost;
    }

    internal void Clear()
    {
        Cancel();pins=[];handles.Children.Clear();hits.Clear();version=null;hover=current=-1;
        ClearTint();
    }
    internal void Sync(Rect rect,Rect visible,CanvasPin[] rows,int selected,bool transform,object identity)
    {
        if(!ReferenceEquals(version,identity)||!rect.Equals(area)||!visible.Equals(clip)||current!=selected||warp!=transform||!pins.SequenceEqual(rows))
        {
            Cancel();ClearTint();hover=-1;
        }
        if(drag!=null)return;
        version=identity;area=rect;clip=visible;pins=rows;current=selected;warp=transform;
        handles.Width=canvas.ActualWidth;handles.Height=canvas.ActualHeight;
        canvas.Clip=new RectangleGeometry{Rect=clip};
        Canvas.SetLeft(tint,area.X);Canvas.SetTop(tint,area.Y);tint.Width=area.Width;tint.Height=area.Height;
        Draw();
    }
    void ClearTint()
    {
        job?.Cancel();job?.Dispose();job=null;
        tint.Source=null;tint.RenderTransform=null;
    }
    internal void Hover(int key)
    {
        if(drag!=null)return;
        ClearTint();hover=key;
        if(key>=0&&version!=null)StartTint(key,true);
        Draw();
    }
    void StartTint(int key,bool delay)
    {
        job=new();
        Sampling=LoadTint(key,delay,job.Token);
    }
    async Task LoadTint(int key,bool delay,CancellationToken ct)
    {
        try
        {
            if(delay)await Task.Delay(145,ct);
            var result=await sample(key,ct);
            ct.ThrowIfCancellationRequested();
            tint.Source=result.ToImage();
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex){if(!ct.IsCancellationRequested)App.Diagnostic(ex);}
    }

    Point Screen(Point p)=>new(area.X+p.X*area.Width,area.Y+p.Y*area.Height);
    static double Distance(Point a,Point b)=>Math.Sqrt(Math.Pow(a.X-b.X,2)+Math.Pow(a.Y-b.Y,2));
    void Line(Point a,Point b)
    {
        handles.Children.Add(new Line{X1=a.X,Y1=a.Y,X2=b.X,Y2=b.Y,Stroke=gold,
            StrokeThickness=1.3,IsHitTestVisible=false});
    }
    void Dot(Point p,int key,int tool,string name,bool active,bool hidden)
    {
        double size=tool==0?16:14;
        var marker=new Border{Width=size,Height=size,Tag=tool,CornerRadius=new CornerRadius(tool==1?2:10),
            BorderBrush=active?gold:white,BorderThickness=new Thickness(2),
            Background=ink,Opacity=hidden?.68:1,IsHitTestVisible=key!=current||warp};
        if(active||tool!=0)marker.Child=new Border{Margin=new Thickness(2),Background=gold,CornerRadius=new CornerRadius(6)};
        Canvas.SetLeft(marker,p.X-size/2);Canvas.SetTop(marker,p.Y-size/2);
        handles.Children.Add(marker);hits.Add((p,key,tool));
        ToolTipService.SetToolTip(marker,name);
    }
    void Draw(MaskTransform? change=null)
    {
        handles.Children.Clear();hits.Clear();
        if(area.Width<1||area.Height<1)return;
        Point? handleCenter=null;
        foreach(var pin in pins.OrderByDescending(p=>p.Key==current))
        {
            bool active=pin.Key==current;
            var p=Screen(pin.Position);
            if(pin.Member&&change is {} motion)
            {
                var pivot=Screen(new(motion.X,motion.Y));
                var (s,c)=Math.SinCos(motion.Degrees*Math.PI/180);
                double x=(p.X-pivot.X)*motion.Scale,y=(p.Y-pivot.Y)*motion.Scale;
                p=new(pivot.X+motion.Dx*area.Width+c*x-s*y,pivot.Y+motion.Dy*area.Height+s*x+c*y);
            }
            if(!clip.Contains(p))continue;
            if(!active)
            {
                if(drag!=null&&!pin.Member)continue;
                if(pin.Member&&handleCenter is {} center)Line(center,p);
                // Keep duplicate and coincident masks independently selectable.
                Point original=p;
                for(int i=0;i<48&&hits.Any(t=>Distance(t.Position,p)<20);i++)
                {
                    double angle=i*2.4,r=23+Math.Floor(i/6d)*19;
                    p=new(Math.Clamp(original.X+r*Math.Cos(angle),clip.Left,clip.Right),
                        Math.Clamp(original.Y+r*Math.Sin(angle),clip.Top,clip.Bottom));
                }
                if(!p.Equals(original))Line(original,p);
            }
            if(active&&warp)
            {
                var delta=change??new MaskTransform(pin.Position.X,pin.Position.Y,0,0,1,0);
                var (sin,cos)=Math.SinCos(delta.Degrees*Math.PI/180);
                var origin=p;
                p=new(origin.X+delta.Dx*area.Width,origin.Y+delta.Dy*area.Height);
                double span=Math.Clamp(Math.Min(clip.Width,clip.Height)*.16,36,92);
                double arm=span*delta.Scale;
                double dx=origin.X+span<clip.Right-10?arm:-arm,dy=origin.Y-span>clip.Top+10?-arm:arm;
                var scale=new Point(p.X+dx*cos,p.Y+dx*sin);
                var rotate=new Point(p.X-dy*sin,p.Y+dy*cos);
                handleCenter=p;
                Line(p,scale);Line(p,rotate);
                Dot(scale,pin.Key,1,"等比缩放",true,false);
                Dot(rotate,pin.Key,2,"旋转 · Shift 吸附 15°",true,false);
                if(change!=null)
                {
                    tint.RenderTransform=new CompositeTransform{CenterX=origin.X-area.X,CenterY=origin.Y-area.Y,
                        TranslateX=p.X-origin.X,TranslateY=p.Y-origin.Y,Rotation=delta.Degrees,ScaleX=delta.Scale,ScaleY=delta.Scale};
                    var label=new TextBlock{Text=$"  {delta.Scale:P0}   {delta.Degrees:F1}°  ",Foreground=white,FontSize=12};
                    var box=new Border{Background=ink,Child=label,CornerRadius=new CornerRadius(3),IsHitTestVisible=false};
                    Canvas.SetLeft(box,p.X+12);Canvas.SetTop(box,p.Y+12);handles.Children.Add(box);
                }
            }
            Dot(p,pin.Key,0,pin.Name+(active&&warp?" · 拖动整体移动":""),active||pin.Key==hover,pin.Hidden);
        }
    }

    internal bool HandlesReachable()
    {
        var active=hits.Where(h=>h.Key==current).ToArray();
        var root=canvas.XamlRoot.Content;
        return active.Length==3&&active.All(h=>VisualTreeHelper.FindElementsInHostCoordinates(
            canvas.TransformToVisual(root).TransformPoint(h.Position),root)
            .Any(control=>control is Border {Tag:int id} b&&id==h.Tool&&handles.Children.Contains(b)));
    }
    void Down(object sender,PointerRoutedEventArgs e)
    {
        var pt=e.GetCurrentPoint(canvas);
        if(drag!=null||!pt.Properties.IsLeftButtonPressed)return;
        var target=hits.LastOrDefault(h=>Distance(h.Position,pt.Position)<=11,(Position:default(Point),Key:-1,Tool:0));
        if(target.Key<0)return;
        e.Handled=true;
        if(target.Key!=current){select(target.Key);return;}
        if(!warp||!canvas.CapturePointer(e.Pointer))return;
        ClearTint();hover=-1;
        drag=new(e.Pointer.PointerId,target.Tool,pt.Position,pins.First(p=>p.Key==current).Position);
        StartTint(current,false);
    }

    internal static MaskTransform Delta(Rect area,Point pivot,int tool,Point from,Point to,bool shift)
    {
        var origin=new Point(area.X+area.Width*pivot.X,area.Y+area.Height*pivot.Y);
        double dx=0,dy=0,scale=1,degrees=0;
        if(tool==0)
        {
            dx=to.X-from.X;dy=to.Y-from.Y;
            if(shift){if(Math.Abs(dx)>Math.Abs(dy))dy=0;else dx=0;}
            dx=Math.Clamp(dx/area.Width,-pivot.X,1-pivot.X);
            dy=Math.Clamp(dy/area.Height,-pivot.Y,1-pivot.Y);
        }
        else if(tool==1)scale=Math.Clamp(Distance(to,origin)/Math.Max(1,Distance(from,origin)),.1,8);
        else
        {
            double Angle(Point p)=>Math.Atan2(p.Y-origin.Y,p.X-origin.X)*180/Math.PI;
            degrees=Math.IEEERemainder(Angle(to)-Angle(from),360);
            if(shift)degrees=Math.Round(degrees/15)*15;
        }
        return new(pivot.X,pivot.Y,dx,dy,scale,degrees);
    }
    MaskTransform Read(Drag state,PointerRoutedEventArgs e)=>Delta(area,state.Pivot,state.Tool,state.Start,
        e.GetCurrentPoint(canvas).Position,e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift));

    void Move(object sender,PointerRoutedEventArgs e)
    {
        if(drag is not {} state||state.Id!=e.Pointer.PointerId)return;
        e.Handled=true;Draw(Read(state,e));
    }
    async void Up(object sender,PointerRoutedEventArgs e)
    {
        if(drag is not {} state||state.Id!=e.Pointer.PointerId)return;
        e.Handled=true;
        var value=Read(state,e);
        bool moved=Distance(state.Start,e.GetCurrentPoint(canvas).Position)>1;
        Cancel();
        if(moved)await commit(value);
    }
    void Lost(object sender,PointerRoutedEventArgs e)
    {
        if(drag?.Id==e.Pointer.PointerId)Cancel();
    }
    internal void Cancel()
    {
        if(drag==null)return;
        drag=null;canvas.ReleasePointerCaptures();ClearTint();Draw();
    }
}
