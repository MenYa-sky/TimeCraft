using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    CancellationTokenSource surveyRead=new();
    Task surveyRendering=Task.CompletedTask;
    readonly SemaphoreSlim surveyGate=new(1,1);
    Frame? surveyPhoto;
    bool surveyDetail;
    double surveyPhotoX,surveyPhotoY;

    async Task DrainSurvey()
    {
        StopSection();await sectionTask;
        surveyRead.Cancel();
        await surveyRendering;
        await surveyGate.WaitAsync();
        surveyGate.Release();
    }

    void ClearSurveyPhoto()
    {
        EndComparison();
        surveyRead.Cancel();surveyPhoto=null;surveyDetail=false;
        SurveyPhoto.Source=null;SurveyZones.Children.Clear();SurveyZoom.Content="100% 原片";
    }
    void SurveyDetail(object sender,RoutedEventArgs e)
    {
        if(surveySelected is {} p)RequestSurveyPhoto(p,!surveyDetail);
    }
    void SurveyInspectAt(object sender,TappedRoutedEventArgs e)
    {
        if(PlayingSection||surveyDetail||surveyPhoto==null||surveySelected==null)return;
        var box=SurveyBox(surveyPhoto);
        Point pos=e.GetPosition(SurveyViewport);
        if(!box.Contains(pos)||box.Width<=0||box.Height<=0)return;
        RequestSurveyPhoto(surveySelected,true,(pos.X-box.X)/box.Width,(pos.Y-box.Y)/box.Height);
    }
    void RequestSurveyPhoto(SurveyPoint point,bool detail,double? x=null,double? y=null)
    {
        ClearSurveyPhoto();
        surveyPhotoX=x??point.Target?.X??.5;surveyPhotoY=y??point.Target?.Y??.24;
        surveyDetail=detail;
        SurveyZoom.Content=detail?"适合窗口":"100% 原片";
        SurveySource.Text=detail?"100%  ·  原片局部":"全图预览";
        SurveyEmpty.Text=point.Sample.Error??(detail?"正在读取原片…":"正在读取预览…");
        if(point.Sample.Error==null)surveyRendering=ReadSurveyPhoto(point,detail,Renew(ref surveyRead));
    }
    async Task ReadSurveyPhoto(SurveyPoint point,bool detail,CancellationToken ct)
    {
        try
        {
            await Task.Delay(85,ct);
            await surveyGate.WaitAsync(ct);
            try
            {
                var input=point.Record.Input;
                var frame=await Task.Run(async ()=>
                {
                    if(detail)return await ReadSurveyOriginal(input,ct);
                    using var hold=Landscape.Lock(input);
                    return Reader.Preview(input.Path,1600,ct);
                },ct);
                if(ct.IsCancellationRequested||!surveyOpen||closed||point!=surveySelected)return;
                surveyPhoto=frame;SurveyEmpty.Text="";
                ArrangeSurveyPhoto();
            }
            finally{surveyGate.Release();}
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested||closed)return;
            SurveyEmpty.Text=ex.Message;SurveySource.Text="读取失败";surveyPhoto=null;
        }
    }
    Rect SurveyBox(Frame f)
    {
        double w=SurveyViewport.ActualWidth,h=SurveyViewport.ActualHeight;
        double scale=Math.Min(w/f.Width,h/f.Height);
        return new((w-f.Width*scale)/2,(h-f.Height*scale)/2,f.Width*scale,f.Height*scale);
    }
    void ArrangeSurveyPhoto()
    {
        SurveyZones.Children.Clear();
        if(surveyPhoto is not {} f||surveySelected is not {} p||!surveyOpen)return;
        var box=SurveyBox(f);
        if(box.Width<1||box.Height<1)return;
        if(surveyDetail)
        {
            double dpi=Root.XamlRoot.RasterizationScale;
            var area=ProofArea.Fit(f.Width,f.Height,surveyPhotoX,surveyPhotoY,
                (int)(SurveyViewport.ActualWidth*dpi),(int)(SurveyViewport.ActualHeight*dpi),1);
            var crop=area.Sample(f.Width,f.Height,null,f,0,false);
            SurveyPhoto.Width=crop.Width/dpi;SurveyPhoto.Height=crop.Height/dpi;
            SurveyPhoto.Stretch=Stretch.Fill;SurveyPhoto.Source=crop.ToImage();
            SurveySource.Text=$"100%   ·   {f.Kind}   ·   {f.Width} × {f.Height}";
            return;
        }
        SurveyPhoto.Width=SurveyPhoto.Height=double.NaN;
        SurveyPhoto.Stretch=Stretch.Uniform;
        if(SurveyPhoto.Source==null)SurveyPhoto.Source=f.ToImage();
        DrawTrailLocator(box,p);
        if(PlayingSection)return;
        SurveySource.Text=$"{f.Kind}   ·   点击任意位置查看 100%";
        var sample=p.Sample;
        int rows=sample.Source=="NEF 14 位"?SurveyReader.Rows:Math.Min(SurveyReader.Rows,Math.Max(44,sample.Height/6));
        foreach(int percent in new[]{surveyUpper,surveyLower})
        {
            double top=box.Y+SurveyReader.Top(sample.Height,rows,percent)*box.Height/sample.Height;
            double height=rows*box.Height/sample.Height;
            for(int col=0;col<4;col++)
            {
                var band=new Border{Width=box.Width/4,Height=height,BorderBrush=Muted,Opacity=.48,BorderThickness=new Thickness(1)};
                Canvas.SetTop(band,top);Canvas.SetLeft(band,box.X+box.Width*col/4);SurveyZones.Children.Add(band);
            }
        }
        if(p.Target is {Count:>0} target)
        {
            var center=new Border{Width=18,Height=18,BorderBrush=Gold,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(9)};
            Canvas.SetLeft(center,box.X+target.X*box.Width-9);Canvas.SetTop(center,box.Y+target.Y*box.Height-9);
            SurveyZones.Children.Add(center);
        }
    }
}
