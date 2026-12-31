using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace TimeCraft;

internal sealed partial class GradeInspector
{
    const int BasicToneCount = 7;
    const int ColorGradeComponents = 3;
    const int TemperatureIndex = 16;
    const int TintIndex = 17;
    const int TextureIndex = 18;
    const int SharpenIndex = 19;
    const int LumaNoiseIndex = 20;
    const int ColorNoiseIndex = 21;
    const int ToneCount = 22;
    const double HueMarkerSize = 10;

    static readonly string[] BasicToneNames = ["高光", "阴影", "白色色阶", "黑色色阶", "自然饱和度", "清晰度", "去朦胧"];
    static readonly string[] ColorGradeRanges = ["阴影", "中间调", "高光"];
    static readonly string[] ColorGradeNames = ["色相", "饱和度", "明度"];

    readonly StackPanel basicTonePanel = new() { Spacing = 1 };
    readonly StackPanel colorGradePanel = new() { Spacing = 5 };
    readonly StackPanel whiteBalancePanel = new() { Spacing = 3 };
    readonly StackPanel detailPanel = new() { Spacing = 1 };
    readonly StackPanel[] colorGradeGroups = new StackPanel[3];
    readonly ToggleButton[] colorGradeButtons = new ToggleButton[3];
    readonly ParameterRow[] toneRows = new ParameterRow[ToneCount];
    readonly Canvas hueMarkerHost = new() { Height = 14, IsHitTestVisible = false };
    readonly Ellipse hueMarker = new()
    {
        Width = HueMarkerSize, Height = HueMarkerSize, Fill = Plot, Stroke = Brush(246, 239, 228), StrokeThickness = 1.5
    };

    int basicToneIndex;
    int colorGradeIndex = BasicToneCount;
    int whiteBalanceIndex = TemperatureIndex;
    int detailIndex = TextureIndex;
    bool syncingTone;
    readonly CheckBox stellarMode=new(){Content="星空细节保护",MinHeight=30,FontSize=13};
    public event Action<bool>? StellarChanged;

    public event Action<int, float>? ToneChanged;
    public event Action<int>? ToneSelected;

    public int ToneIndex => section switch
    {
        Section.Tone => basicToneIndex,
        Section.ColorGrade => colorGradeIndex,
        Section.WhiteBalance => whiteBalanceIndex,
        Section.Detail => detailIndex,
        _ => -1
    };

    public void SyncTone(float[] values,bool stellar=false)
    {
        syncingTone = true;
        try
        {
            stellarMode.IsChecked=stellar;
            for (int i = 0; i < toneRows.Length; i++)
            {
                var row = toneRows[i];
                float value = i < values.Length && float.IsFinite(values[i]) ? values[i] : 0;
                row.Set(Math.Clamp(value, (float)row.Slider.Minimum, (float)row.Slider.Maximum));
            }
            DrawHuePreview();
        }
        finally
        {
            syncingTone = false;
        }
    }

    internal void SelectTone(int index)
    {
        if (index == -1)
            Show(legacySection);
        else if (index >= 0 && index < ToneCount)
        {
            var panel = index switch
            {
                < BasicToneCount => Section.Tone,
                < TemperatureIndex => Section.ColorGrade,
                < TextureIndex => Section.WhiteBalance,
                _ => Section.Detail
            };
            Show(panel, index);
        }
    }

    void BuildTonePanels(StackPanel root)
    {
        for (int i = 0; i < BasicToneCount; i++)
            AddToneRow(basicTonePanel, i, BasicToneNames[i], BasicToneNames[i], -1, 1, .01, SignedPercent);

        var ranges = Columns(ColorGradeRanges.Length, 3);
        for (int group = 0; group < ColorGradeRanges.Length; group++)
        {
            int start = BasicToneCount + group * ColorGradeComponents;
            string range = ColorGradeRanges[group];
            var button = Choice(range, range + "颜色分级", () =>
                SelectTone(start + (colorGradeIndex - BasicToneCount) % ColorGradeComponents));
            Place(ranges, button, group);
            colorGradeButtons[group] = button;

            var rows = new StackPanel { Spacing = 1 };
            AddToneRow(rows, start, ColorGradeNames[0], range + " 色相", 0, 360, 1, v => $"{v:0.#}°");
            AddToneRow(rows, start + 1, ColorGradeNames[1], range + " 饱和度", 0, 1, .01, Percent);
            AddToneRow(rows, start + 2, ColorGradeNames[2], range + " 明度", -1, 1, .01, SignedPercent);
            colorGradeGroups[group] = rows;
        }

        colorGradePanel.Children.Add(ranges);
        colorGradePanel.Children.Add(BuildHuePreview());
        foreach (var group in colorGradeGroups)
            colorGradePanel.Children.Add(group);
        AddWhiteBalanceRow(TemperatureIndex, "色温", "相对色温。向左偏冷，向右偏暖",
            Color.FromArgb(255, 103, 161, 241), Color.FromArgb(255, 241, 168, 90));
        AddWhiteBalanceRow(TintIndex, "色调", "白平衡色调。向左偏绿，向右偏洋红",
            Color.FromArgb(255, 111, 191, 140), Color.FromArgb(255, 213, 112, 184));
        ToolTipService.SetToolTip(stellarMode,"只改变当前图层或蒙版的细节算法，整段固定。下面的四个滑块仍可独立打关键帧。");
        stellarMode.Click+=(_,_)=>{if(!syncingTone)StellarChanged?.Invoke(stellarMode.IsChecked==true);};
        detailPanel.Children.Add(stellarMode);
        AddToneRow(detailPanel, TextureIndex, "纹理", "纹理", -1, 1, .01, SignedPercent);
        AddToneRow(detailPanel, SharpenIndex, "锐化", "锐化", 0, 1, .01, Percent);
        AddToneRow(detailPanel, LumaNoiseIndex, "明度降噪", "明度降噪", 0, 1, .01, Percent);
        AddToneRow(detailPanel, ColorNoiseIndex, "颜色降噪", "颜色降噪", 0, 1, .01, Percent);
        detailPanel.Children.Add(new TextBlock
        {
            Text = "启用后按周边结构保护弱星与银河。请配合降噪、锐化或纹理使用，建议放大检查。",
            Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        root.Children.Add(basicTonePanel);
        root.Children.Add(colorGradePanel);
        root.Children.Add(whiteBalancePanel);
        root.Children.Add(detailPanel);
        SyncTone([]);
    }

    void AddWhiteBalanceRow(int index, string label, string hint, Color low, Color high)
    {
        var row = AddToneRow(whiteBalancePanel, index, label, label, -1, 1, .01, SignedPercent);
        ToolTipService.SetToolTip(row.View, hint);
        var gradient = new LinearGradientBrush { StartPoint = new Point(0, .5), EndPoint = new Point(1, .5) };
        gradient.GradientStops.Add(new GradientStop { Offset = 0, Color = low });
        gradient.GradientStops.Add(new GradientStop { Offset = .5, Color = Color.FromArgb(255, 189, 191, 195) });
        gradient.GradientStops.Add(new GradientStop { Offset = 1, Color = high });
        row.View.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.View.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scale = new Border
        {
            Height = 3, Margin = new Thickness(6, 0, 6, 2), CornerRadius = new CornerRadius(1.5),
            Background = gradient, IsHitTestVisible = false
        };
        Grid.SetRow(scale, 1);
        Place(row.View, scale, 1);
    }

    ParameterRow AddToneRow(StackPanel host, int index, string label, string automationName,
        double min, double max, double step, Func<float, string> format)
    {
        var row = new ParameterRow(label, min, max, step, format, value => EditTone(index, value),
            () => ChooseToneRow(index), automationName);
        toneRows[index] = row;
        host.Children.Add(row.View);
        return row;
    }

    void ChooseToneRow(int index)
    {
        if (!syncingTone && ToneIndex >= 0 && ToneIndex != index)
            SelectTone(index);
    }

    void EditTone(int index, float value)
    {
        if (syncingTone || ToneIndex < 0)
            return;
        toneRows[index].SetReadout(value);
        ChooseToneRow(index);
        if (section == Section.ColorGrade)
            DrawHuePreview();
        ToneChanged?.Invoke(index, value);
    }

    void UpdateToneSection()
    {
        basicTonePanel.Visibility = Visible(section == Section.Tone);
        colorGradePanel.Visibility = Visible(section == Section.ColorGrade);
        whiteBalancePanel.Visibility = Visible(section == Section.WhiteBalance);
        detailPanel.Visibility = Visible(section == Section.Detail);
        int activeGroup = (colorGradeIndex - BasicToneCount) / ColorGradeComponents;
        CheckOnly(colorGradeButtons, activeGroup);
        for (int i = 0; i < colorGradeGroups.Length; i++)
            colorGradeGroups[i].Visibility = Visible(i == activeGroup);
        for (int i = 0; i < toneRows.Length; i++)
            toneRows[i].SetSelected(i == ToneIndex);
        DrawHuePreview();
    }

    Grid BuildHuePreview()
    {
        var spectrum = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        Color[] hues =
        [
            Color.FromArgb(255, 232, 81, 90), Color.FromArgb(255, 229, 204, 99),
            Color.FromArgb(255, 99, 206, 123), Color.FromArgb(255, 99, 198, 207),
            Color.FromArgb(255, 104, 129, 230), Color.FromArgb(255, 211, 116, 209),
            Color.FromArgb(255, 232, 81, 90)
        ];
        for (int i = 0; i < hues.Length; i++)
            spectrum.GradientStops.Add(new GradientStop { Offset = i / (hues.Length - 1d), Color = hues[i] });

        var preview = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        preview.Children.Add(new Border
        {
            Height = 5, Margin = new Thickness(HueMarkerSize / 2, 0, HueMarkerSize / 2, 0),
            VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(2.5), Background = spectrum
        });
        Canvas.SetTop(hueMarker, (hueMarkerHost.Height - HueMarkerSize) / 2);
        hueMarkerHost.Children.Add(hueMarker);
        hueMarkerHost.SizeChanged += (_, _) => DrawHuePreview();
        preview.Children.Add(hueMarkerHost);
        return preview;
    }

    void DrawHuePreview()
    {
        if (section != Section.ColorGrade)
            return;
        int start = colorGradeIndex - (colorGradeIndex - BasicToneCount) % ColorGradeComponents;
        double hue = toneRows[start].Slider.Value;
        double width = Math.Max(0, hueMarkerHost.ActualWidth - HueMarkerSize);
        Canvas.SetLeft(hueMarker, hue / 360 * width);
    }
}
