using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

internal sealed partial class MotionEaseEditor : UserControl
{
    const double PlotWidth = 248, PlotHeight = 143, Inset = 17, HandleSize = 16;
    readonly Canvas graph = new() { Width = PlotWidth + Inset * 2, Height = PlotHeight + Inset * 2 + 2 };
    readonly Polyline curve = new() { StrokeThickness = 2, IsHitTestVisible = false };
    readonly Line[] arms = [new(), new()];
    readonly Button[] handles = [new(), new()];
    readonly MotionEase fallback;
    MotionEase? preview;
    uint? dragPointer;
    int dragHandle, lastHandle = 1;
    Point dragStart, dragOrigin;

    internal MotionEaseEditor(MotionEase? initial, bool smooth, Action<MotionEase?> apply)
    {
        fallback = smooth ? MotionEase.Smooth : MotionEase.Linear;
        preview = initial;
        graph.Background = Ink("Top");
        curve.Stroke = Ink("Accent");
        var gridBrush = Ink("Edge");
        for (int i = 0; i <= 4; i++)
        {
            double f = i / 4d;
            DrawLine(graph, gridBrush, Screen(f, 0), Screen(f, 1));
            DrawLine(graph, gridBrush, Screen(0, f), Screen(1, f));
        }

        DrawLine(graph, Ink("Muted"), Screen(0, 0), Screen(1, 1)).Opacity = .45;
        foreach (var arm in arms)
        {
            arm.Stroke = Ink("Muted");
            arm.StrokeThickness = 1;
            arm.IsHitTestVisible = false;
            graph.Children.Add(arm);
        }
        graph.Children.Add(curve);
        for (int i = 0; i < handles.Length; i++)
        {
            int index = i;
            Button handle = handles[i];
            handle.Width = handle.Height = HandleSize;
            handle.MinWidth = handle.MinHeight = 0;
            handle.Padding = new Thickness(0);
            handle.CornerRadius = new CornerRadius(HandleSize / 2);
            handle.Background = Ink(i == 0 ? "Accent" : "Muted");
            handle.BorderBrush = Ink("Top");
            handle.BorderThickness = new Thickness(1);
            AutomationProperties.SetHelpText(handle, "使用方向键调整控制点");
            handle.KeyDown += (_, e) => AdjustByKey(index, e);
            graph.Children.Add(handle);
        }
        AxisLabel("进度", Inset, 0);
        AxisLabel("时间", Inset + PlotWidth - 22, Inset + PlotHeight + 2);

        // Buttons remain keyboard-focusable. The transparent surface keeps
        // ButtonBase from taking pointer capture before the graph can drag.
        graph.Children.Add(new Border { Width = graph.Width, Height = graph.Height,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) });
        graph.PointerPressed += Pressed;
        graph.PointerMoved += Moved;
        graph.PointerReleased += Released;
        graph.PointerCanceled += CaptureLost;
        graph.PointerCaptureLost += CaptureLost;
        Unloaded += (_, _) =>
        {
            dragPointer = null;
            graph.ReleasePointerCaptures();
        };

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        presets.Children.Add(ActionButton("线性", () => SetCurve(MotionEase.Linear)));
        presets.Children.Add(ActionButton("平滑", () => SetCurve(MotionEase.Smooth)));
        presets.Children.Add(ActionButton("缓入", () => SetCurve(MotionEase.SlowStart)));
        presets.Children.Add(ActionButton("缓出", () => SetCurve(MotionEase.SlowEnd)));
        var actions = new Grid();
        actions.Children.Add(ActionButton(smooth ? "恢复默认（平滑）" : "恢复默认（线性）", () => SetCurve(null)));
        var save = ActionButton("应用", () => apply(preview));
        save.Style = (Style)Application.Current.Resources["Gold"];
        save.HorizontalAlignment = HorizontalAlignment.Right;
        actions.Children.Add(save);

        var panel = new StackPanel { Width = graph.Width, Spacing = 8 };
        panel.Children.Add(graph);
        panel.Children.Add(presets);
        panel.Children.Add(actions);
        Content = panel;
        Refresh();
    }

    static Brush Ink(string name) => (Brush)Application.Current.Resources[name];

    static Button ActionButton(string text, Action action)
    {
        var button = new Button { Content = text, MinWidth = 0, Padding = new Thickness(8, 4, 8, 4) };
        button.Click += (_, _) => action();
        return button;
    }

    void AxisLabel(string text, double left, double top)
    {
        var label = new TextBlock { Text = text, FontSize = 11, Foreground = Ink("Muted"), IsHitTestVisible = false };
        Canvas.SetLeft(label, left);
        Canvas.SetTop(label, top);
        graph.Children.Add(label);
    }

    static Line DrawLine(Canvas parent, Brush stroke, Point from, Point to)
    {
        var line = new Line { Stroke = stroke, StrokeThickness = 1, IsHitTestVisible = false };
        PlaceLine(line, from, to);
        parent.Children.Add(line);
        return line;
    }

    static void PlaceLine(Line line, Point from, Point to)
    {
        line.X1 = from.X;
        line.Y1 = from.Y;
        line.X2 = to.X;
        line.Y2 = to.Y;
    }

    static Point Screen(double x, double y) => new(Inset + PlotWidth * x, Inset + PlotHeight * (1 - y));

    MotionEase Current => preview ?? fallback;

    Point HandlePoint(int index) => index == 0 ? Screen(Current.X1, Current.Y1) : Screen(Current.X2, Current.Y2);

    void SetCurve(MotionEase? next)
    {
        preview = next;
        Refresh();
    }

    void Refresh()
    {
        MotionEase ease = Current;
        var points = new PointCollection();
        for (int i = 0; i <= 64; i++)
        {
            var (x, y) = ease.PointAt(i / 64d);
            points.Add(Screen(x, y));
        }
        curve.Points = points;
        for (int i = 0; i < handles.Length; i++)
        {
            Point handle = HandlePoint(i);
            PlaceLine(arms[i], Screen(i, i), handle);
            Canvas.SetLeft(handles[i], handle.X - HandleSize / 2);
            Canvas.SetTop(handles[i], handle.Y - HandleSize / 2);
            double x = i == 0 ? ease.X1 : ease.X2;
            double y = i == 0 ? ease.Y1 : ease.Y2;
            AutomationProperties.SetName(handles[i], $"控制点 {i + 1}，时间 {x:0.##}，进度 {y:0.##}");
        }
    }

    void Pressed(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(graph);
        if (dragPointer != null || !pointer.Properties.IsLeftButtonPressed)
            return;
        Point first = HandlePoint(0), second = HandlePoint(1);
        double firstDistance = DistanceSquared(pointer.Position, first);
        double secondDistance = DistanceSquared(pointer.Position, second);
        if (Math.Min(firstDistance, secondDistance) > HandleSize * HandleSize || !graph.CapturePointer(e.Pointer))
            return;

        dragHandle = Math.Abs(firstDistance - secondDistance) <= 1 ? 1 - lastHandle :
            firstDistance < secondDistance ? 0 : 1;
        lastHandle = dragHandle;
        dragStart = pointer.Position;
        var ease = Current;
        dragOrigin = dragHandle == 0 ? new(ease.X1, ease.Y1) : new(ease.X2, ease.Y2);
        dragPointer = e.Pointer.PointerId;
        handles[dragHandle].Focus(FocusState.Pointer);
        e.Handled = true;
    }

    static double DistanceSquared(Point p, Point q)
    {
        double x = p.X - q.X, y = p.Y - q.Y;
        return x * x + y * y;
    }

    void Moved(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer != e.Pointer.PointerId)
            return;
        Point p = e.GetCurrentPoint(graph).Position;
        SetHandle(dragHandle, dragOrigin.X + (p.X - dragStart.X) / PlotWidth,
            dragOrigin.Y - (p.Y - dragStart.Y) / PlotHeight);
        e.Handled = true;
    }

    void Released(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer != e.Pointer.PointerId)
            return;
        Moved(sender, e);
        dragPointer = null;
        graph.ReleasePointerCapture(e.Pointer);
    }

    void CaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer == e.Pointer.PointerId)
            dragPointer = null;
    }

    void AdjustByKey(int index, KeyRoutedEventArgs e)
    {
        const double step = .01;
        var (dx, dy) = e.Key switch
        {
            VirtualKey.Left => (-step, 0d),
            VirtualKey.Right => (step, 0d),
            VirtualKey.Up => (0d, step),
            VirtualKey.Down => (0d, -step),
            _ => (0d, 0d)
        };
        if (dx == 0 && dy == 0)
            return;
        var ease = Current;
        SetHandle(index, (index == 0 ? ease.X1 : ease.X2) + dx, (index == 0 ? ease.Y1 : ease.Y2) + dy);
        e.Handled = true;
    }

    void SetHandle(int index, double x, double y)
    {
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        var ease = Current;
        var next = index == 0 ? ease with { X1 = x, Y1 = y } : ease with { X2 = x, Y2 = y };
        if (next != ease)
            SetCurve(next);
    }
}
