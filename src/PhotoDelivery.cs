using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

internal sealed record PhotoDelivery(PhotoOutputOptions Settings,int Space)
{
    internal bool Jpeg=>Settings.Format==PhotoOutputFormat.Jpeg;
    internal string Extension=>Jpeg?".jpg":".tif";
    internal string Label=>(Jpeg?"JPEG":"16 位 TIFF")+"  ·  "+PhotoSpace.Names[Space];
}

internal sealed class OutputPanel63
{
    internal readonly StackPanel Host=new(){MinWidth=304,Spacing=10};
    internal readonly ComboBox Format=new(){Header="文件类型",HorizontalAlignment=HorizontalAlignment.Stretch,
        ItemsSource=new[]{"16 位 TIFF","JPEG  ·  8 位 4:4:4"}};
    internal readonly ComboBox Space=new(){Header="输出色彩空间",HorizontalAlignment=HorizontalAlignment.Stretch,ItemsSource=PhotoSpace.Names};
    internal readonly NumberBox Quality=new(){Header="JPEG 质量",Minimum=1,Maximum=100,SmallChange=1,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline};
    internal readonly NumberBox Edge=new(){Header="长边像素  ·  0 保持原尺寸",Minimum=0,Maximum=65535,SmallChange=100,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline};
    internal readonly CheckBox Sharpen=new(){Content="缩放后轻度锐化",MinHeight=28};
    internal readonly CheckBox Exif=new(){Content="保留相机、镜头、拍摄时间及曝光参数",MinHeight=28};
    internal readonly TextBlock Summary=new(){TextWrapping=TextWrapping.Wrap,Opacity=.86};
    internal bool Valid {get;private set;}
    internal event Action<bool>? CanExport;

    internal OutputPanel63(PhotoDelivery last,int w,int h)
    {
        Format.SelectedIndex=last.Jpeg?1:0;Space.SelectedIndex=last.Space;
        Quality.Value=last.Settings.JpegQuality;Edge.Value=last.Settings.LongEdge;
        Sharpen.IsChecked=last.Settings.Sharpen;Exif.IsChecked=last.Settings.PreserveExif;
        foreach(var c in new FrameworkElement[]{Format,Space,Quality,Edge,Sharpen,Exif,Summary})
            Host.Children.Add(c);
        Host.Children.Add(new TextBlock{Text="嵌入 ICC。始终排除 GPS、机身和镜头序列号、私有备注与编辑历史。",
            Opacity=.7,TextWrapping=TextWrapping.Wrap,FontSize=12});
        void Refresh()
        {
            bool jpg=Format.SelectedIndex==1;
            Quality.Visibility=jpg?Visibility.Visible:Visibility.Collapsed;
            Valid=double.IsFinite(Edge.Value)&&Edge.Value==Math.Truncate(Edge.Value)&&
                (!jpg||double.IsFinite(Quality.Value)&&Quality.Value==Math.Truncate(Quality.Value));
            if(Valid)
            {
                var size=PhotoOutput.Dimensions(w,h,(int)Edge.Value);
                Valid=(long)size.Width*size.Height<=105_000_000;
                Summary.Text=Valid?$"{size.Width:N0} × {size.Height:N0} 像素"+
                    (Edge.Value>Math.Max(w,h)?"  ·  放大输出":"")+
                    (Space.SelectedIndex==0?"  ·  使用精算成片":"  ·  从原片重新显影")+
                    (jpg&&Space.SelectedIndex==2?"\n大色域渐变建议使用 16 位 TIFF。":""):
                    "画幅超过 1.05 亿像素，请减小长边尺寸。";
            }
            else Summary.Text="请输入有效的整数。";
            CanExport?.Invoke(Valid);
        }
        Format.SelectionChanged+=(_,_)=>Refresh();Space.SelectionChanged+=(_,_)=>Refresh();
        Quality.ValueChanged+=(_,_)=>Refresh();Edge.ValueChanged+=(_,_)=>Refresh();
        Refresh();
    }

    internal PhotoDelivery Read()
    {
        if(!Valid||Format.SelectedIndex<0||Space.SelectedIndex<0)throw new InvalidDataException("请检查输出参数");
        return new(new(Format.SelectedIndex==1?PhotoOutputFormat.Jpeg:PhotoOutputFormat.Tiff16,
            double.IsFinite(Quality.Value)?(int)Quality.Value:92,(int)Edge.Value,Sharpen.IsChecked==true,Exif.IsChecked==true),
            Space.SelectedIndex);
    }
}

public sealed partial class MainWindow
{
    PhotoDelivery lastOutput=new(new(PhotoOutputFormat.Tiff16),0);
    StackInput? photoOpened;
    CancellationTokenSource? outputStop;

    async Task<PhotoDelivery?> PickPhotoOutput()
    {
        if(photoGradeSource is not {} frame||photoSaving||busy)return null;
        int w=developedNative?frame.Width:original?.OriginWidth??frame.OriginalWidth;
        int h=developedNative?frame.Height:original?.OriginHeight??frame.OriginalHeight;
        if(photoCrop!=null)(w,h)=photoCrop.Size(w,h);
        var panel=new OutputPanel63(lastOutput,w,h);
        if(!developedNative)panel.Host.Children.Add(new TextBlock{Text="当前尺寸按原片信息估算，以精算裁切区域为准。",Opacity=.7,FontSize=12,TextWrapping=TextWrapping.Wrap});
        var dialog=new ContentDialog{Title="导出照片",XamlRoot=Root.XamlRoot,Content=new ScrollViewer{
            MaxHeight=Math.Clamp(Root.ActualHeight-230,160,620),Content=panel.Host},
            IsPrimaryButtonEnabled=panel.Valid,PrimaryButtonText="选择文件夹…",CloseButtonText="取消"};
        panel.CanExport+=ok=>dialog.IsPrimaryButtonEnabled=ok;
        return await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed?panel.Read():null;
    }

    void StopPhotoOutput()
    {
        if(outputStop==null||outputStop.IsCancellationRequested)return;
        outputStop.Cancel();
        // A queued render is excluded at ExportPhoto entry. Cancel only
        // the precision render owned by this export, never a later photo.
        if(busy){rendering.Cancel();ReleaseEngine(true);}
        if(photoGradePending)CancelPhotoGrade();
        RefreshPhotoActions();
    }

    static async Task<MasterImage> WideMaster63(string path,Recipe basic,int space,byte[] icc,byte[] neutral,
        int w,int h,PhotoAdjustment[] items,SkyMask mask,PhotoReference? reference,CancellationToken token,Framing? project=null)
    {
        // Ask RT for the selected profile directly from the Lab buffer. A
        // conversion of the displayed 8-bit image would lose saturated colors.
        RenderResult color;
        await using(var worker=new Develop(path,basic.Color,space))
        using(token.Register(worker.Dispose))
            color=await worker.RunAsync(basic,0,false,token,true);
        if(color.Image.Width!=w||color.Image.Height!=h||color.Rgba16==null)
            throw new IOException("原片色彩空间转换尺寸不匹配");
        token.ThrowIfCancellationRequested();
        return PhotoPixels.Grade(color.Rgba16,w,h,items,mask,token,reference,new(space,icc,neutral,project));
    }
}
