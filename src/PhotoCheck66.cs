using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckPhoto66(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Photo);await OpenAsync(args[1],strip:[args[1]]);await photoGradeTask;
        Switch(Layer.Developed);Root.UpdateLayout();Draw();
        var d=ZoomMaster??throw new IOException("照片未显影");
        string recipe=JsonSerializer.Serialize(CapturePhoto());
        check(ClipToggle.IsEnabled&&LayerJump.IsEnabled&&navImage.Width>0&&NavRect.Visibility==Visibility.Collapsed,
            $"适合窗口导航图 {navImage.Width:F0} × {navImage.Height:F0}");
        var area=new ClipArea(d,0,0,2,2,1,2);
        using var buf=new MemoryStream([255,13,21,255, 1,0,1,255, 2,0,1,255, 88,89,94,255]);
        var mark=ClipPixels(buf,area,default);
        check(mark.Bgra[2]==196&&mark.Bgra[4]==196&&mark.Bgra[7]==196&&mark.Bgra[11]==0&&mark.Bgra[15]==0,"端点图严格按实际显示值标红与标蓝");
        var reduced=ClipPixels(buf,area with{Step=2},default);
        check(reduced.Width==1&&reduced.Bgra[2]==196,"缩小时同格保留高光");
        check(ClipPixels(buf,area with{X=1,Width=1},default).Bgra[0]==196,"非原点矩形按源图行宽读取");
        PhotoSection(LayerJump,new());await Task.Delay(430);
        double p1=PhotoSettingsScroll.VerticalOffset;
        PhotoSection(LocalJump,new());await Task.Delay(250);
        double p2=PhotoSettingsScroll.VerticalOffset;
        PhotoSection(ColorJump,new());await Task.Delay(250);
        double p3=PhotoSettingsScroll.VerticalOffset;
        check(PhotoGradePanel.IsExpanded&&p1>0&&p2>p1&&p3>p2,$"图层、蒙版、调色快捷定位 {p1:F0}/{p2:F0}/{p3:F0}");
        PhotoSection(BasicJump,new());await Task.Delay(180);
        check(PhotoSettingsScroll.VerticalOffset<1,"返回基本面板");
        ClipClick(ClipToggle,new());
        for(int i=0;i<22;i++)CenterAtNavigation(new(navImage.X+navImage.Width*(.40+.01*i),navImage.Y+navImage.Height*.42));
        await clipReadTask;
        check(NavRect.Visibility==Visibility.Visible&&NavRect.Width<navImage.Width&&
            Math.Abs(Canvas.GetLeft(NavRect)+NavRect.Width*.5-navImage.X-.61*navImage.Width)<2,"导航器连续拖动保留目标");
        check(ClipLayer.Source!=null&&warningArea?.X>0&&ClipLayer.Visibility==Visibility.Visible,"仅显示最终视窗端点图");
        ReadPixel66(new Point(View.ActualWidth*.5,View.ActualHeight*.5));
        check(HistogramInfo.Text.StartsWith("R ")&&HistogramInfo.Text.Any(char.IsDigit),"指针读数 "+HistogramInfo.Text);
        await Snapshot("photo66.png");
        Switch(Layer.Split);await clipReadTask;
        check(layer==Layer.Split&&Canvas.GetLeft(ClipLayer)>=seamRatio*View.ActualWidth-2,"分屏检查右图");
        Switch(Layer.Developed);PhotoScopeClick(PhotoSky,new());PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;Draw();await clipReadTask;
        check(photoGradeMaskDisplay!=null&&ClipLayer.Source==null,"隐藏端点图以免覆盖天空蒙版");
        PhotoGradeOverlay.IsChecked=false;await photoGradeTask;Draw();await clipReadTask;
        check(ClipLayer.Source!=null,"退出蒙版检查恢复提示");
        SetWorkspace(Workbench.Stack);check(ClipLayer.Source==null,"离开照片工作台释放叠加层");
        SetWorkspace(Workbench.Photo);Root.UpdateLayout();Draw();
        if(showClip)ClipClick(ClipToggle,new());
        await clipReadTask;
        check(ClipLayer.Source==null&&recipe==JsonSerializer.Serialize(CapturePhoto()),"取消异步显示不写入配方");
        SetBasicNumber(Exposure,.569);SetBasicNumber(Contrast,119);SetBasicNumber(Temperature,5444);
        check(Math.Abs(Exposure.Value-.55)<.001&&Contrast.Value==100&&Temperature.Value==5450&&White.SelectedIndex==1,
            "输入值吸附步长、限幅并切换手动色温");
        SetBasicNumber(Exposure,null);SetBasicNumber(Contrast,null);SetBasicNumber(Temperature,null);
        EndInteraction();
        for(int i=0;i<3500&&(busy||pending||refining);i++)await Task.Delay(20);
        await photoGradeTask;
        check(!busy&&!changed&&Exposure.Value==0&&Contrast.Value==0&&White.SelectedIndex==0,"还原各项并完成精算");
    }
}
