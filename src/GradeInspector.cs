using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace TimeCraft;

internal sealed partial class GradeInspector : UserControl
{
    const int CurvePointCount = 5;
    const double PlotInset = 9;

    static readonly string[] ChannelNames = ["RGB", "红", "绿", "蓝"];
    static readonly string[] BandNames = ["红", "橙", "黄", "绿", "青", "蓝", "紫", "洋红"];
    static readonly string[] HslNames = ["色相", "饱和度", "明度"];
    static readonly SolidColorBrush Gold = Brush(243, 185, 111);
    static readonly SolidColorBrush Muted = Brush(175, 184, 196);
    static readonly SolidColorBrush Edge = Brush(56, 61, 67);
    static readonly SolidColorBrush Plot = Brush(23, 26, 30);
    static readonly SolidColorBrush NeutralLine = Brush(87, 94, 103);
    static readonly SolidColorBrush[] ChannelBrushes =
        [Gold, Brush(245, 124, 129), Brush(120, 214, 170), Brush(122, 175, 247)];
    static readonly SolidColorBrush[] BandBrushes =
        [Brush(242, 111, 122), Brush(241, 159, 102), Brush(238, 212, 113), Brush(127, 202, 133),
         Brush(103, 205, 197), Brush(117, 164, 241), Brush(179, 140, 238), Brush(231, 133, 193)];

    enum Section { Curve, Hsl, Local, Tone, ColorGrade, WhiteBalance, Detail }

    readonly Grid tabs = Columns(5, 4);
    readonly ToggleButton[] sections = new ToggleButton[7];
    readonly ToggleButton[] channels = new ToggleButton[4];
    readonly ToggleButton[] points = new ToggleButton[CurvePointCount];
    readonly ToggleButton[] bands = new ToggleButton[8];
    readonly StackPanel curvePanel = new() { Spacing = 6 };
    readonly StackPanel hslPanel = new() { Spacing = 3 };
    readonly StackPanel localPanel = new() { Spacing = 1 };
    readonly Canvas curveGraph = new() { Height = 126, Background = Plot };
    readonly Line[] verticalGrid = new Line[CurvePointCount];
    readonly Line[] horizontalGrid = new Line[CurvePointCount];
    readonly Line identity = new() { Stroke = NeutralLine, StrokeThickness = 1 };
    readonly Polyline curve = new() { StrokeThickness = 1.8 };
    readonly Ellipse[] handles = new Ellipse[CurvePointCount];
    readonly ParameterRow curveOutput;
    readonly ParameterRow[] hslRows = new ParameterRow[3];
    readonly List<(ParameterRow Row, Func<GradePoint, float> Read)> localRows = [];
    readonly ParameterRow linearWidth;
    readonly ParameterRow radialX;
    readonly ParameterRow radialY;

    GradePoint current = GradePoint.Neutral;
    Section section;
    Section legacySection;
    int kind;
    int channel;
    int selectedPoint = 2;
    int band;
    bool refreshing;
    uint? dragPointer;
    double dragStartY;
    float dragStartValue;

    public event Action<GradePoint>? Changed;
    internal event Action<GradePoint,GradePoint>? Adjusted;
    internal event Action? ParameterSelected;
    int hslAxis,localAxis;
    internal int ParameterIndex=>section switch
    {
        Section.Curve=>GradeTrack.Curve+channel*CurvePointCount+selectedPoint,
        Section.Hsl=>GradeTrack.Color+band*3+hslAxis,
        Section.Local=>kind>=3&&localAxis is GradeTrack.Geometry or GradeTrack.Feather?GradeTrack.Opacity:localAxis,
        _=>GradeTrack.Tone+ToneIndex
    };
    internal void SelectLocalField(int id)
    {
        localAxis=id;
        Show(Section.Local);
    }
    internal void SelectCurvePoint(int index)
    {
        channel=index/CurvePointCount;selectedPoint=index%CurvePointCount;
        Show(Section.Curve);
    }

    public GradeInspector()
    {
        // Match the selected workbench tabs even with a dark Windows accent color.
        Resources["ToggleButtonBackgroundChecked"] = Brush(73, 59, 44);
        Resources["ToggleButtonBackgroundCheckedPointerOver"] = Brush(88, 70, 51);
        Resources["ToggleButtonBackgroundCheckedPressed"] = Brush(61, 50, 40);
        Resources["ToggleButtonForegroundChecked"] = Gold;
        Resources["ToggleButtonForegroundCheckedPointerOver"] = Gold;
        Resources["ToggleButtonForegroundCheckedPressed"] = Gold;
        var root = new StackPanel { Spacing = 8 };
        string[] tabNames = ["曲线", "HSL", "局部", "色调", "颜色分级", "白平衡", "细节"];
        var detailTabs = Columns(2, 4);
        tabs.ColumnDefinitions[(int)Section.ColorGrade].Width = new GridLength(1.85, GridUnitType.Star);
        for (int i = 0; i < sections.Length; i++)
        {
            var tab = (Section)i;
            sections[i] = Choice(tabNames[i], tabNames[i], () => Show(tab));
            if (i < (int)Section.WhiteBalance)
                Place(tabs, sections[i], i);
            else
                Place(detailTabs, sections[i], i - (int)Section.WhiteBalance);
        }

        var curveTools = Columns(4, 3);
        curveTools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < channels.Length; i++)
        {
            int index = i;
            channels[i] = Choice(ChannelNames[i], ChannelNames[i] + "曲线", () =>
            {
                StopDragging();
                channel = index;
                Refresh();ParameterSelected?.Invoke();
            });
            Place(curveTools, channels[i], i);
        }
        var reset = new Button
        {
            Content = "重置", MinWidth = 0, MinHeight = 28, FontSize = 12, Padding = new Thickness(5, 2, 5, 2)
        };
        AutomationProperties.SetName(reset, "重置当前通道曲线");
        ToolTipService.SetToolTip(reset, "重置当前通道曲线");
        reset.Click += (_, _) => ResetCurve();
        Place(curveTools, reset, 4);
        curvePanel.Children.Add(curveTools);

        BuildCurveGraph();
        curvePanel.Children.Add(new Border
        {
            Background = Plot, BorderBrush = Edge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Child = curveGraph
        });

        var pointStrip = Columns(CurvePointCount, 3);
        for (int i = 0; i < points.Length; i++)
        {
            int index = i;
            string input = $"{25 * i}%";
            points[i] = Choice(input, "输入 " + input, () =>
            {
                StopDragging();
                selectedPoint = index;
                Refresh();ParameterSelected?.Invoke();
            });
            Place(pointStrip, points[i], i);
        }
        curvePanel.Children.Add(pointStrip);
        curveOutput = new ParameterRow("输出", 0, 1, .005f, Percent, SetCurvePoint);
        curvePanel.Children.Add(curveOutput.View);

        for (int row = 0; row < 2; row++)
        {
            var bandStrip = Columns(4, 3);
            for (int column = 0; column < 4; column++)
            {
                int index = row * 4 + column;
                bands[index] = Choice(BandChip(index), BandNames[index], () =>
                {
                    band = index;
                    Refresh();ParameterSelected?.Invoke();
                });
                Place(bandStrip, bands[index], column);
            }
            hslPanel.Children.Add(bandStrip);
        }
        for (int i = 0; i < hslRows.Length; i++)
        {
            int component = i;
            bool hue = component == 0;
            hslRows[i] = new ParameterRow(HslNames[i], hue ? -60 : -1, hue ? 60 : 1, hue ? 1 : .01f,
                hue ? SignedDegrees : SignedPercent, value => SetHsl(component, value));
            hslRows[i].Slider.GotFocus+=(_,_)=>{hslAxis=component;ParameterSelected?.Invoke();};
            hslPanel.Children.Add(hslRows[i].View);
        }

        AddLocal("中心 X", 0, 1, .01f, Percent, p => p.X, (p, v) => p with { X = v });
        AddLocal("中心 Y", 0, 1, .01f, Percent, p => p.Y, (p, v) => p with { Y = v });
        linearWidth = AddLocal("渐变宽度", .01f, 2, .005f, v => Percent(2 * v), p => p.RadiusY,
            (p, v) => p with { RadiusY = v }, "总宽以画幅高度为基准，羽化决定其中的过渡范围");
        radialX = AddLocal("横向半径", .01f, 2, .01f, Percent, p => p.RadiusX,
            (p, v) => p with { RadiusX = v }, "横向半径占画幅宽度的比例");
        radialY = AddLocal("纵向半径", .01f, 2, .01f, Percent, p => p.RadiusY,
            (p, v) => p with { RadiusY = v }, "纵向半径占画幅高度的比例");
        AddLocal("角度", -180, 180, 1, SignedDegrees, p => p.Angle, (p, v) => p with { Angle = v },
            "正值顺时针旋转，线性渐变在 0° 时从上向下由强到弱");
        AddLocal("羽化", .01f, 1, .01f, Percent, p => p.Feather, (p, v) => p with { Feather = v });
        AddLocal("不透明度", 0, 1, .01f, Percent, p => p.Opacity, (p, v) => p with { Opacity = v });
        localPanel.Children.Add(new Border { Height = 1, Background = Edge, Margin = new Thickness(0, 4, 0, 4) });
        AddLocal("曝光", -3, 3, .05f, v => $"{v:+0.00;-0.00;0.00} EV", p => p.Ev, (p, v) => p with { Ev = v });
        AddLocal("色温", -1, 1, .01f, SignedPercent, p => p.Warmth, (p, v) => p with { Warmth = v },
            "局部冷暖与「白平衡」的色温独立调整")
            .SetAutomationName("局部色温");
        AddLocal("饱和度", -1, 1, .01f, SignedPercent, p => p.Saturation, (p, v) => p with { Saturation = v });

        var tabRows = new StackPanel { Spacing = 4 };
        tabRows.Children.Add(tabs);
        tabRows.Children.Add(detailTabs);
        root.Children.Add(tabRows);
        root.Children.Add(curvePanel);
        root.Children.Add(hslPanel);
        root.Children.Add(localPanel);
        BuildTonePanels(root);
        Content = root;
        Unloaded += (_, _) => StopDragging();
        UpdateSection();
        Refresh();
    }

    public void Sync(GradePoint point, int kind)
    {
        if (this.kind != kind)
        {
            StopDragging();
            if (kind == 0 && legacySection == Section.Local)
                legacySection = Section.Curve;
            else if (this.kind == 0 && kind != 0)
                legacySection = Section.Local;
            if (ToneIndex < 0)
                section = legacySection;
            this.kind = kind;
            UpdateSection();
        }
        current = point;
        Refresh();
    }

    void Show(Section next, int? parameter = null)
    {
        int previous = ToneIndex;
        StopDragging();
        section = next;
        switch (next)
        {
            case Section.Tone:
                basicToneIndex = parameter ?? basicToneIndex;
                break;
            case Section.ColorGrade:
                colorGradeIndex = parameter ?? colorGradeIndex;
                break;
            case Section.WhiteBalance:
                whiteBalanceIndex = parameter ?? whiteBalanceIndex;
                break;
            case Section.Detail:
                detailIndex = parameter ?? detailIndex;
                break;
            default:
                legacySection = next;
                break;
        }
        UpdateSection();
        Refresh();
        if (ToneIndex != previous)
            ToneSelected?.Invoke(ToneIndex);
        if(ToneIndex<0)ParameterSelected?.Invoke();
    }

    void UpdateSection()
    {
        tabs.ColumnDefinitions[(int)Section.Local].Width = new GridLength(kind == 0 ? 0 : 1, GridUnitType.Star);
        sections[(int)Section.Local].Visibility = Visible(kind != 0);
        CheckOnly(sections, (int)section);
        curvePanel.Visibility = Visible(section == Section.Curve);
        hslPanel.Visibility = Visible(section == Section.Hsl);
        localPanel.Visibility = Visible(section == Section.Local);
        foreach (int i in new[]{0,1,5,6}) localRows[i].Row.View.Visibility = Visible(kind != 3);
        linearWidth.View.Visibility = Visible(kind == 1);
        radialX.View.Visibility = radialY.View.Visibility = Visible(kind == 2);
        UpdateToneSection();
    }

    void Refresh()
    {
        refreshing = true;
        try
        {
            switch (section)
            {
                case Section.Curve:
                    CheckOnly(channels, channel);
                    CheckOnly(points, selectedPoint);
                    curveOutput.Set(CurveValue(selectedPoint));
                    DrawCurve();
                    break;
                case Section.Hsl:
                    CheckOnly(bands, band);
                    for (int i = 0; i < hslRows.Length; i++)
                    {
                        string name = BandNames[band] + "色 " + HslNames[i];
                        if (AutomationProperties.GetName(hslRows[i].Slider) != name)
                            AutomationProperties.SetName(hslRows[i].Slider, name);
                        hslRows[i].Set(current.Hsl[band * 3 + i]);
                    }
                    break;
                case Section.Local:
                    foreach (var entry in localRows)
                        entry.Row.Set(entry.Read(current));
                    break;
            }
        }
        finally
        {
            refreshing = false;
        }
    }

    ParameterRow AddLocal(string label, float min, float max, float step, Func<float, string> format,
        Func<GradePoint, float> read, Func<GradePoint, float, GradePoint> write, string? note = null)
    {
        var row = new ParameterRow(label, min, max, step, format, value =>
        {
            if (!refreshing && read(current) != value)
                Apply(write(current, value));
        });
        if (note != null)
            ToolTipService.SetToolTip(row.View, note);
        int field=label switch
        {
            "不透明度"=>GradeTrack.Opacity,"羽化"=>GradeTrack.Feather,"曝光"=>GradeTrack.Exposure,
            "色温"=>GradeTrack.Warmth,"饱和度"=>GradeTrack.Saturation,_=>GradeTrack.Geometry
        };
        row.Slider.GotFocus+=(_,_)=>{localAxis=field;ParameterSelected?.Invoke();};
        localRows.Add((row, read));
        localPanel.Children.Add(row.View);
        return row;
    }

    void Apply(GradePoint point)
    {
        var previous=current;
        if(Adjusted!=null)
        {
            int id=GradeTrack.Differences(previous,point).FirstOrDefault(-1);
            if(section==Section.Local&&id>=0)localAxis=id;
            if(section==Section.Hsl&&id>=GradeTrack.Color)hslAxis=(id-GradeTrack.Color)%3;
        }
        // Each emitted point owns its arrays, even for edits to scalar properties.
        current = point with
        {
            Curves = ReferenceEquals(point.Curves, current.Curves) ? (float[])point.Curves.Clone() : point.Curves,
            Hsl = ReferenceEquals(point.Hsl, current.Hsl) ? (float[])point.Hsl.Clone() : point.Hsl
        };
        Refresh();
        Changed?.Invoke(current);
        Adjusted?.Invoke(previous,current);
    }

    float CurveValue(int index) => current.Curves[channel * CurvePointCount + index];

    internal void SetCurvePoint(float value)
    {
        if (refreshing || CurveValue(selectedPoint) == value)
            return;
        var values = (float[])current.Curves.Clone();
        values[channel * CurvePointCount + selectedPoint] = value;
        Apply(current with { Curves = values });
    }

    void ResetCurve()
    {
        StopDragging();
        var values = (float[])current.Curves.Clone();
        int offset = channel * CurvePointCount;
        bool changed = false;
        for (int i = 0; i < CurvePointCount; i++)
        {
            float neutral = i / (CurvePointCount - 1f);
            changed |= values[offset + i] != neutral;
            values[offset + i] = neutral;
        }
        if (changed)
            Apply(current with { Curves = values });
    }

    void SetHsl(int component, float value)
    {
        int index = band * 3 + component;
        if (refreshing || current.Hsl[index] == value)
            return;
        var values = (float[])current.Hsl.Clone();
        values[index] = value;
        Apply(current with { Hsl = values });
    }

    void BuildCurveGraph()
    {
        for (int i = 0; i < CurvePointCount; i++)
        {
            verticalGrid[i] = new Line { Stroke = Edge, StrokeThickness = 1 };
            horizontalGrid[i] = new Line { Stroke = Edge, StrokeThickness = 1 };
            curveGraph.Children.Add(verticalGrid[i]);
            curveGraph.Children.Add(horizontalGrid[i]);
        }
        curveGraph.Children.Add(identity);
        curveGraph.Children.Add(curve);
        for (int i = 0; i < handles.Length; i++)
        {
            handles[i] = new Ellipse { StrokeThickness = 1.5 };
            curveGraph.Children.Add(handles[i]);
        }

        ToolTipService.SetToolTip(curveGraph, "上下拖动控制点，也可在下方选择输入位置并用滑杆调整输出。");
        curveGraph.SizeChanged += (_, _) => DrawCurve();
        curveGraph.PointerPressed += CurvePressed;
        curveGraph.PointerMoved += CurveMoved;
        curveGraph.PointerReleased += CurveReleased;
        curveGraph.PointerCanceled += CurveCaptureLost;
        curveGraph.PointerCaptureLost += CurveCaptureLost;
    }

    double PlotWidth => curveGraph.ActualWidth - 2 * PlotInset;
    double PlotHeight => curveGraph.ActualHeight - 2 * PlotInset;

    void DrawCurve()
    {
        double width = PlotWidth, height = PlotHeight;
        if (width <= 0 || height <= 0)
            return;

        var stroke = ChannelBrushes[channel];
        curve.Stroke = stroke;
        curve.Points = SampleCurve(width, height);
        for (int i = 0; i < CurvePointCount; i++)
        {
            double unit = i / (CurvePointCount - 1d);
            double x = PlotInset + width * unit;
            double y = PlotInset + height * (1 - CurveValue(i));
            PositionLine(verticalGrid[i], x, PlotInset, x, PlotInset + height);
            double gridY = PlotInset + height * unit;
            PositionLine(horizontalGrid[i], PlotInset, gridY, PlotInset + width, gridY);

            var handle = handles[i];
            bool selected = i == selectedPoint;
            double size = selected ? 12 : 8;
            handle.Width = handle.Height = size;
            handle.Stroke = stroke;
            handle.Fill = selected ? stroke : Plot;
            Canvas.SetLeft(handle, x - size / 2);
            Canvas.SetTop(handle, y - size / 2);
        }
        PositionLine(identity, PlotInset, PlotInset + height, PlotInset + width, PlotInset);
    }

    PointCollection SampleCurve(double width, double height)
    {
        // Match the renderer's shape-preserving cubic interpolation between the five fixed inputs.
        const int segments = CurvePointCount - 1;
        const int samplesPerSegment = 8;
        Span<float> slopes = stackalloc float[segments];
        Span<float> tangents = stackalloc float[CurvePointCount];
        for (int i = 0; i < segments; i++)
            slopes[i] = CurveValue(i + 1) - CurveValue(i);
        tangents[0] = slopes[0];
        tangents[segments] = slopes[segments - 1];
        for (int i = 1; i < segments; i++)
        {
            float left = slopes[i - 1], right = slopes[i];
            tangents[i] = left * right <= 0 ? 0 : 2 * left * right / (left + right);
        }

        var samples = new PointCollection();
        for (int i = 0; i < segments; i++)
        {
            float a = CurveValue(i), b = CurveValue(i + 1);
            float delta = slopes[i], m = tangents[i], n = tangents[i + 1];
            float low = Math.Min(a, b), high = Math.Max(a, b);
            for (int j = 0; j < samplesPerSegment; j++)
            {
                float t = j / (float)samplesPerSegment;
                float y = a + t * (m + t * (3 * delta - 2 * m - n + t * (m + n - 2 * delta)));
                samples.Add(new Point(PlotInset + width * (i + t) / segments,
                    PlotInset + height * (1 - Math.Clamp(y, low, high))));
            }
        }
        samples.Add(new Point(PlotInset + width, PlotInset + height * (1 - CurveValue(segments))));
        return samples;
    }

    void CurvePressed(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(curveGraph);
        if (dragPointer != null || PlotWidth <= 0 || PlotHeight <= 0 ||
            !pointer.Properties.IsLeftButtonPressed || !curveGraph.CapturePointer(e.Pointer))
            return;

        double x = Math.Clamp((pointer.Position.X - PlotInset) / PlotWidth, 0, 1);
        selectedPoint = (int)Math.Round(x * (CurvePointCount - 1));
        dragPointer = e.Pointer.PointerId;
        dragStartY = pointer.Position.Y;
        dragStartValue = CurveValue(selectedPoint);
        ParameterSelected?.Invoke();
        Refresh();
        e.Handled = true;
    }

    void CurveMoved(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer != e.Pointer.PointerId || PlotHeight <= 0)
            return;
        double y = e.GetCurrentPoint(curveGraph).Position.Y;
        float value = (float)Math.Clamp(dragStartValue + (dragStartY - y) / PlotHeight, 0, 1);
        SetCurvePoint(value);
        e.Handled = true;
    }

    void CurveReleased(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer != e.Pointer.PointerId)
            return;
        CurveMoved(sender, e);
        StopDragging();
        e.Handled = true;
    }

    void CurveCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (dragPointer == e.Pointer.PointerId)
            StopDragging();
    }

    void StopDragging()
    {
        if (dragPointer == null)
            return;
        dragPointer = null;
        curveGraph.ReleasePointerCaptures();
    }

    static SolidColorBrush Brush(byte r, byte g, byte b) => new(Color.FromArgb(255, r, g, b));

    static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    static string Percent(float value) => $"{100 * value:0.#}%";

    static string SignedPercent(float value) => $"{100 * value:+0.#;-0.#;0}%";

    static string SignedDegrees(float value) => $"{value:+0;-0;0}°";

    static Grid Columns(int count, double spacing)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        for (int i = 0; i < count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    static void Place(Grid grid, FrameworkElement element, int column)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    static ToggleButton Choice(object content, string name, Action choose)
    {
        var button = new ToggleButton
        {
            Content = content, MinWidth = 0, MinHeight = 28, FontSize = 12, Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => choose();
        return button;
    }

    static void CheckOnly(ToggleButton[] buttons, int index)
    {
        for (int i = 0; i < buttons.Length; i++)
        {
            if (buttons[i].IsChecked != (i == index))
                buttons[i].IsChecked = i == index;
            buttons[i].Foreground = i == index ? Gold : Muted;
        }
    }

    static StackPanel BandChip(int index)
    {
        var chip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        chip.Children.Add(new Ellipse
        {
            Width = 7, Height = 7, Fill = BandBrushes[index], VerticalAlignment = VerticalAlignment.Center
        });
        chip.Children.Add(new TextBlock { Text = BandNames[index], FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        return chip;
    }

    static void PositionLine(Line line, double x1, double y1, double x2, double y2)
    {
        line.X1 = x1;
        line.Y1 = y1;
        line.X2 = x2;
        line.Y2 = y2;
    }

    sealed class ParameterRow
    {
        readonly TextBlock labelText;
        readonly TextBlock readout;
        readonly Func<float, string> format;
        public Grid View { get; } = new() { ColumnSpacing = 5 };
        public Slider Slider { get; }

        public ParameterRow(string label, double min, double max, double step, Func<float, string> format, Action<float> changed,
            Action? select = null, string? automationName = null)
        {
            this.format = format;
            View.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(select == null ? 48 : 64) });
            View.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            View.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(select == null ? 56 : 48) });

            labelText = new TextBlock
            {
                Text = label, Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center
            };
            Place(View, labelText, 0);
            Slider = new Slider
            {
                Minimum = min, Maximum = max, StepFrequency = step, SmallChange = step, LargeChange = 5 * step,
                MinWidth = 0, Height = 32, IsThumbToolTipEnabled = false, Foreground = Gold,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(Slider, automationName ?? label);
            if (select != null)
            {
                View.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => select()), true);
                Slider.GotFocus += (_, _) => select();
            }
            Slider.ValueChanged += (_, e) => changed((float)e.NewValue);
            Place(View, Slider, 1);
            readout = new TextBlock
            {
                Foreground = Gold, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Place(View, readout, 2);
        }

        public void Set(float value)
        {
            if (Math.Abs(Slider.Value - value) > .000001)
                Slider.Value = value;
            SetReadout(value);
        }

        public void SetAutomationName(string name) => AutomationProperties.SetName(Slider, name);

        public void SetSelected(bool selected)
        {
            labelText.Foreground = selected ? Gold : Muted;
            labelText.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }

        public void SetReadout(float value)
        {
            string display = format(value);
            if (readout.Text != display)
                readout.Text = display;
        }
    }
}
