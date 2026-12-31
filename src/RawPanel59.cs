using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Windows.Globalization.NumberFormatting;

namespace TimeCraft;

// New RAW sessions read these controls once. The temporal worker then holds
// the measured white point for the whole take, including partial cache hits.
internal sealed class RawPanel59
{
    internal StackPanel Controls {get;}=new(){Spacing=8};
    readonly ComboBox balance=new(){Header="RAW 白平衡",HorizontalAlignment=HorizontalAlignment.Stretch};
    readonly StackPanel manual=new(){Orientation=Orientation.Horizontal,Spacing=8};
    readonly NumberBox kelvin=new(){Header="色温 · K",Minimum=1500,Maximum=60000,SmallChange=50,LargeChange=500,
        SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact,Width=140};
    readonly NumberBox green=new(){Header="绿色系数",Minimum=.02,Maximum=100,SmallChange=.01,LargeChange=.1,
        SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact,Width=156};
    readonly CheckBox recover=new(){Content="高光恢复  ·  混合未剪切通道"};
    readonly Slider shadows=new(){Minimum=0,Maximum=100,StepFrequency=1};
    readonly TextBlock level=new(){FontSize=13};

    internal RawPanel59(RawStyle? current,Develop.WhiteReading? reading,bool photo)
    {
        balance.ItemsSource=new[]{photo?"使用基本面板":"拍摄记录 · 固定参考帧","自动估算 · 固定参考帧","手动设置"};
        balance.SelectedIndex=current?.Balance switch{"auto"=>1,"manual"=>2,_=>0};
        var format=new DecimalFormatter{FractionDigits=4,IntegerDigits=1};
        green.NumberFormatter=format;
        kelvin.Value=current?.Balance=="manual"?current.Temperature:Math.Round(reading?.Kelvin??5200);
        green.Value=current?.Balance=="manual"?current.Green:reading?.Green??1;
        recover.IsChecked=current?.Highlights==true;
        shadows.Value=current?.Shadows??0;
        AutomationProperties.SetName(shadows,"RAW 暗部细节");
        void Update()
        {
            manual.Visibility=balance.SelectedIndex==2?Visibility.Visible:Visibility.Collapsed;
            level.Text=$"暗部细节  ·  {shadows.Value:0}";
        }
        manual.Children.Add(kelvin);manual.Children.Add(green);
        Controls.Children.Add(balance);Controls.Children.Add(manual);
        if(reading!=null)
        {
            var copy=new Button{Content=$"载入当前读数   {reading.Kelvin:F0} K   ·   {reading.Green:F4}",
                HorizontalAlignment=HorizontalAlignment.Stretch,FontSize=13};
            copy.Click+=(_,_)=>{kelvin.Value=Math.Round(reading.Kelvin);green.Value=reading.Green;balance.SelectedIndex=2;};
            Controls.Children.Add(copy);
        }
        Controls.Children.Add(recover);Controls.Children.Add(level);Controls.Children.Add(shadows);
        Controls.Children.Add(new TextBlock{FontSize=12,Opacity=.75,TextWrapping=TextWrapping.Wrap,
            Text="绿色系数为显影引擎的校准值。高光所有通道都过曝时无法恢复原细节。暗部提升保留黑位，可能使噪声更明显。"});
        balance.SelectionChanged+=(_,_)=>Update();
        shadows.ValueChanged+=(_,_)=>Update();
        Update();
    }

    internal RawStyle? Apply(RawStyle? current)
    {
        bool custom=balance.SelectedIndex==2;
        if(custom&&(!double.IsFinite(kelvin.Value)||!double.IsFinite(green.Value)))
            throw new InvalidDataException("请填写色温和绿色系数");
        var value=(current??new RawStyle("auto")) with{
            Balance=balance.SelectedIndex switch{1=>"auto",2=>"manual",_=>null},
            Temperature=custom?(int)Math.Round(kelvin.Value):0,Green=custom?green.Value:1,
            Highlights=recover.IsChecked==true,Shadows=(int)shadows.Value};
        value.Validate();
        return value==new RawStyle("auto")?null:value;
    }
}

public sealed partial class MainWindow
{
    void RefreshWhiteReading()
    {
        var reading=engine?.Balance;
        TempValue.Text=photoColor?.Balance!=null
            ?reading!=null?$"{reading.Kelvin:0} K   G {reading.Green:F3}":"显影中…"
            :White.SelectedIndex==1?$"{Temperature.Value:0} K"
            :reading!=null?$"原片  ·  {reading.Kelvin:0} K":"原片";
    }
}
