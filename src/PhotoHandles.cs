using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TimeCraft;

internal sealed class PhotoHandles
{
    internal const int Center = 0, Rotation = 1, LinearNegative = 2, LinearPositive = 3, Feather = 4;
    internal const int RadialRight = 5, RadialBottom = 6, RadialLeft = 7, RadialTop = 8;

    const double PointTolerance = 9;
    const double LineTolerance = 5;
    static readonly SolidColorBrush Shadow = new(Color.FromArgb(224, 22, 20, 16));
    static readonly SolidColorBrush Light = new(Color.FromArgb(242, 249, 247, 239));
    static readonly SolidColorBrush Gold = new(Color.FromArgb(255, 244, 193, 99));

    readonly Canvas layer = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    readonly LineGeometry middle = new(), negative = new(), positive = new();
    readonly LineGeometry arrowLeft = new(), arrowRight = new(), rotationStem = new();
    readonly Dictionary<LineGeometry, LineGeometry> outlines = new();
    readonly Path[] linearPaths, radialPaths, arrowPaths;
    readonly Ellipse[] innerRing, outerRing;
    readonly Ellipse?[] dots = new Ellipse?[9];
    Canvas? host;
    GeometryState state;
    bool visible;
    readonly Canvas projectedLines=new(){IsHitTestVisible=false};
    Rect viewport;
    RasterPose? projection;

    internal PhotoHandles()
    {
        layer.Children.Add(projectedLines);
        linearPaths = [.. Outline(negative), .. Outline(positive), .. Outline(middle)];
        arrowPaths = [.. Outline(arrowLeft), .. Outline(arrowRight)];
        innerRing = Ring();
        outerRing = Ring();
        radialPaths = Outline(rotationStem);
        foreach (int id in new[] { Rotation, LinearNegative, LinearPositive, Feather, RadialRight, RadialBottom, Center })
        {
            double size = id == Center ? 13 : 9;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = id is Center or Rotation ? Gold : Light,
                Stroke = Shadow,
                StrokeThickness = 1.7,
                IsHitTestVisible = false
            };
            dots[id] = dot;
            layer.Children.Add(dot);
        }
    }

    internal void Draw(Canvas canvas, Rect image, int kind, GradePoint p,RasterPose? placement=null)
    {
        if (kind is not (1 or 2) || !HasArea(image))
        {
            Hide();
            return;
        }
        if (host != canvas)
        {
            host?.Children.Remove(layer);
            canvas.Children.Add(layer);
            host = canvas;
        }

        if (state.Kind != kind)
            foreach (var dot in dots)
                if (dot != null) dot.Visibility = Visibility.Collapsed;

        projection=placement;viewport=image;projectedLines.Children.Clear();
        state = new(image, kind, p);
        bool linear = kind == 1;
        Show(linearPaths, linear);
        Show(arrowPaths, linear && state.HalfWidth >= 13);
        Show(radialPaths, !linear);
        Show(innerRing, !linear && p.Feather < 1);
        Show(outerRing, !linear);

        if(projection!=null)
        {
            Show(linearPaths,false);Show(arrowPaths,false);Show(radialPaths,false);
            Show(innerRing,false);Show(outerRing,false);
        }
        Place(Center, state.Center);
        if (linear) DrawLinear(image);
        else DrawRadial();

        layer.Visibility = Visibility.Visible;
        visible = true;
    }

    internal void Hide()
    {
        visible = false;
        layer.Visibility = Visibility.Collapsed;
    }

    void DrawLinear(Rect image)
    {
        double span = state.LinearSpan;
        double arm = Math.Clamp(Math.Min(image.Width, image.Height) * .15, 28, 64);
        double y = state.HalfWidth;
        Segment(middle, -span, 0, span, 0);
        Segment(negative, -span, -y, span, -y);
        Segment(positive, -span, y, span, y);
        Place(Rotation, state.ToScreen(arm, 0));
        Place(LinearNegative, state.ToScreen(arm * 1.65, -y));
        Place(LinearPositive, state.ToScreen(-arm * .6, y));
        Place(Feather, state.ToScreen(-arm * 1.3, y));

        double arrowX = arm * .48;
        Segment(arrowLeft, arrowX - 4, -3, arrowX, -8);
        Segment(arrowRight, arrowX + 4, -3, arrowX, -8);
    }

    void DrawRadial()
    {
        double rx = state.Rx, ry = state.Ry;
        double inside = 1 - state.Feather;
        void Position(Ellipse[] ring, double factor)
        {
            foreach (var ellipse in ring)
            {
                // Keep both strokes centred on the same mathematical contour.
                ellipse.Width = rx * 2 * factor + ellipse.StrokeThickness;
                ellipse.Height = ry * 2 * factor + ellipse.StrokeThickness;
                Canvas.SetLeft(ellipse, state.Center.X - ellipse.Width / 2);
                Canvas.SetTop(ellipse, state.Center.Y - ellipse.Height / 2);
                ((RotateTransform)ellipse.RenderTransform).Angle = state.Angle;
            }
        }
        if(projection==null)
        {
            Position(outerRing,1);Position(innerRing,inside);
        }
        else
        {
            void Contour(double factor)=>Curve(t=>state.ToScreen(factor*rx*Math.Cos(t*Math.Tau),factor*ry*Math.Sin(t*Math.Tau)),128);
            Contour(1);if(inside>0)Contour(inside);
        }

        double rotationY = -Math.Max(24, ry + 20);
        Segment(rotationStem, 0, -ry, 0, rotationY);
        Place(Rotation, state.ToScreen(0, rotationY));
        Place(RadialRight, state.ToScreen(Math.Max(16, rx), 0));
        Place(RadialBottom, state.ToScreen(0, Math.Max(16, ry)));

        // Keep the inner control reachable even when the full-weight contour contracts to a point.
        double diagonal = Math.Sqrt(rx * rx + ry * ry);
        double scale = Math.Max(inside / Math.Sqrt(2), 17 / diagonal);
        Place(Feather, state.ToScreen(-rx * scale, -ry * scale));
    }

    internal int Hit(Point pos)
    {
        if (!visible) return -1;
        int hit = -1;
        double best = PointTolerance * PointTolerance;
        for (int i = 0; i < dots.Length; i++)
        {
            if (dots[i] is not { Visibility: Visibility.Visible } dot) continue;
            double x = pos.X - Canvas.GetLeft(dot) - dot.Width / 2;
            double y = pos.Y - Canvas.GetTop(dot) - dot.Height / 2;
            double distance = x * x + y * y;
            if (distance > best) continue;
            best = distance;
            hit = i;
        }
        if (hit >= 0) return hit;

        if(projection!=null)
        {
            pos=Projected(pos,projection.Inverse());
            if(!Finite(pos))return -1;
        }
        Point local = state.ToLocal(pos);
        if (state.Kind == 1)
        {
            if (Math.Abs(local.X) > state.LinearSpan + LineTolerance) return -1;
            double center = Math.Abs(local.Y);
            double upper = Math.Abs(local.Y + state.HalfWidth);
            double lower = Math.Abs(local.Y - state.HalfWidth);
            double nearest = Math.Min(center, Math.Min(upper, lower));
            if (nearest > LineTolerance) return -1;
            if (nearest == center) return Rotation;
            return nearest == upper ? LinearNegative : LinearPositive;
        }

        double outside = EllipseGap(local, state.Rx, state.Ry);
        double inside = 1 - state.Feather;
        if (inside > 0)
        {
            double gap = EllipseGap(local, state.Rx * inside, state.Ry * inside);
            if (gap <= LineTolerance && gap < outside) return Feather;
        }
        if (outside > LineTolerance) return -1;
        if (Math.Abs(local.X / state.Rx) >= Math.Abs(local.Y / state.Ry))
            return local.X >= 0 ? RadialRight : RadialLeft;
        return local.Y >= 0 ? RadialBottom : RadialTop;
    }

    internal static GradePoint Drag(Rect image, int kind, GradePoint start, int handle,
        Point down, Point now, bool shift)
    {
        if (kind is not (1 or 2) || !HasArea(image) || down.Equals(now)) return start;
        var g = new GeometryState(image, kind, start);
        if (handle == Center)
        {
            double dx = now.X - down.X, dy = now.Y - down.Y;
            if (shift)
            {
                if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0;
                else dx = 0;
            }
            return start with
            {
                X = (float)Math.Clamp(start.X + dx / image.Width, 0, 1),
                Y = (float)Math.Clamp(start.Y + dy / image.Height, 0, 1)
            };
        }

        Point from = g.ToLocal(down), to = g.ToLocal(now);
        if (handle == Rotation)
        {
            if ((from.X == 0 && from.Y == 0) || (to.X == 0 && to.Y == 0)) return start;
            double delta = Math.Atan2(from.X * to.Y - from.Y * to.X, from.X * to.X + from.Y * to.Y);
            double angle = start.Angle + delta * 180 / Math.PI;
            if (shift) angle = Math.Round(angle / 15, MidpointRounding.AwayFromZero) * 15;
            return start with { Angle = (float)Math.IEEERemainder(angle, 360) };
        }

        double dxLocal = to.X - from.X, dyLocal = to.Y - from.Y;
        if (kind == 1)
        {
            if (handle == Feather)
            {
                double feather = start.Feather + dyLocal / g.Ry;
                return start with { Feather = (float)Math.Clamp(feather, .01, 1) };
            }
            if (handle is not (LinearNegative or LinearPositive)) return start;
            double sign = handle == LinearNegative ? -1 : 1;
            double radius = start.RadiusY + sign * dyLocal / (image.Height * start.Feather);
            return start with { RadiusY = Radius(radius) };
        }

        if (handle == Feather)
        {
            double x = from.X / g.Rx, y = from.Y / g.Ry;
            double length = Math.Sqrt(x * x + y * y);
            if (length == 0) return start;
            double delta = (x * dxLocal / g.Rx + y * dyLocal / g.Ry) / length;
            return start with { Feather = (float)Math.Clamp(start.Feather - delta, .01, 1) };
        }

        bool xAxis = handle is RadialRight or RadialLeft;
        if (!xAxis && handle is not (RadialBottom or RadialTop)) return start;
        double side = handle is RadialLeft or RadialTop ? -1 : 1;
        double radialDelta = xAxis ? side * dxLocal / image.Width : side * dyLocal / image.Height;
        if (!shift)
            return xAxis ? start with { RadiusX = Radius(start.RadiusX + radialDelta) }
                         : start with { RadiusY = Radius(start.RadiusY + radialDelta) };

        double factor = 1 + radialDelta / (xAxis ? start.RadiusX : start.RadiusY);
        factor = Math.Clamp(factor, .01f / (double)Math.Min(start.RadiusX, start.RadiusY),
            2 / Math.Max(start.RadiusX, start.RadiusY));
        return start with { RadiusX = Radius(start.RadiusX * factor), RadiusY = Radius(start.RadiusY * factor) };
    }

    void Segment(LineGeometry line, double x1, double y1, double x2, double y2)
    {
        if(projection!=null)
        {
            Curve(t=>state.ToScreen(x1+(x2-x1)*t,y1+(y2-y1)*t),Math.Abs(x2-x1)>100?144:8);
            return;
        }
        var shadow = outlines[line];
        shadow.StartPoint = line.StartPoint = state.ToScreen(x1, y1);
        shadow.EndPoint = line.EndPoint = state.ToScreen(x2, y2);
    }

    Ellipse[] Ring()
    {
        var ring = new[] { new Ellipse { Stroke = Shadow, StrokeThickness = 3 },
                           new Ellipse { Stroke = Light, StrokeThickness = 1 } };
        foreach (var ellipse in ring)
        {
            ellipse.IsHitTestVisible = false;
            ellipse.RenderTransformOrigin = new Point(.5, .5);
            ellipse.RenderTransform = new RotateTransform();
            layer.Children.Add(ellipse);
        }
        return ring;
    }

    Path[] Outline(LineGeometry geometry)
    {
        // Each WinUI path must own its geometry.
        var outline = new LineGeometry();
        outlines.Add(geometry, outline);
        var shadow = new Path { Data = outline, Stroke = Shadow, StrokeThickness = 3, IsHitTestVisible = false };
        var light = new Path { Data = geometry, Stroke = Light, StrokeThickness = 1, IsHitTestVisible = false };
        layer.Children.Add(shadow);
        layer.Children.Add(light);
        return [shadow, light];
    }

    static void Show(Shape[] paths, bool show)
    {
        foreach (var path in paths) path.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    Point Projected(Point p,RasterPose transform)
    {
        var q=transform.Project((p.X-viewport.X)/viewport.Width,(p.Y-viewport.Y)/viewport.Height);
        return new(viewport.X+q.X*viewport.Width,viewport.Y+q.Y*viewport.Height);
    }
    static bool Finite(Point p)=>Math.Abs(p.X)<1e6&&Math.Abs(p.Y)<1e6;

    void Curve(Func<double,Point> sample,int count)
    {
        var points=new List<Point>();
        void Flush()
        {
            if(points.Count>1)
                foreach(var color in new[]{Shadow,Light})
                {
                    var line=new Polyline{Stroke=color,StrokeThickness=color==Shadow?3:1,Points=new PointCollection()};
                    foreach(var p in points)line.Points.Add(p);
                    projectedLines.Children.Add(line);
                }
            points.Clear();
        }
        for(int i=0;i<=count;i++)
        {
            var p=Projected(sample((double)i/count),projection!);
            if(Finite(p))points.Add(p);else Flush();
        }
        Flush();
    }

    void Place(int id, Point point)
    {
        var dot = dots[id]!;
        if(projection!=null)point=Projected(point,projection);
        if(!Finite(point)){dot.Visibility=Visibility.Collapsed;return;}
        Canvas.SetLeft(dot, point.X - dot.Width / 2);
        Canvas.SetTop(dot, point.Y - dot.Height / 2);
        dot.Visibility = Visibility.Visible;
    }

    static bool HasArea(Rect a) => a.Width > 0 && a.Height > 0 &&
        double.IsFinite(a.X) && double.IsFinite(a.Y) && double.IsFinite(a.Width) && double.IsFinite(a.Height);

    static float Radius(double value) => (float)Math.Clamp(value, .01, 2);

    static double EllipseGap(Point point, double rx, double ry)
    {
        // Radial and axis-aligned projections give a screen-space hit tolerance even on thin ellipses.
        double x = Math.Abs(point.X), y = Math.Abs(point.Y);
        double u = Math.Min(1, x / rx), v = Math.Min(1, y / ry);
        double gx = x - rx * Math.Sqrt(1 - v * v), gy = y - ry * Math.Sqrt(1 - u * u);
        double ex = Math.Max(0, x - rx), ey = Math.Max(0, y - ry);
        double squared = Math.Min(gx * gx + ey * ey, gy * gy + ex * ex);
        double radius = Math.Sqrt(x * x / (rx * rx) + y * y / (ry * ry));
        if (radius > 0)
        {
            double delta = 1 - 1 / radius;
            squared = Math.Min(squared, delta * delta * (x * x + y * y));
        }
        return Math.Sqrt(squared);
    }

    readonly struct GeometryState(Rect image, int kind, GradePoint point)
    {
        public readonly int Kind = kind;
        public readonly double LinearSpan = image.Width + image.Height;
        public readonly Point Center = new(image.X + image.Width * point.X, image.Y + image.Height * point.Y);
        public readonly double Rx = image.Width * point.RadiusX;
        public readonly double Ry = image.Height * point.RadiusY;
        public readonly double Angle = point.Angle;
        public readonly double Feather = point.Feather;
        readonly double cos = Math.Cos(point.Angle * Math.PI / 180);
        readonly double sin = Math.Sin(point.Angle * Math.PI / 180);

        // Shape in grade20.rs uses +N = (-sin, cos), with weight falling in +N.
        public double HalfWidth => Ry * Feather;
        public Point ToScreen(double x, double y) => new(Center.X + x * cos - y * sin, Center.Y + x * sin + y * cos);

        public Point ToLocal(Point screen)
        {
            double x = screen.X - Center.X, y = screen.Y - Center.Y;
            return new(x * cos + y * sin, -x * sin + y * cos);
        }
    }
}
