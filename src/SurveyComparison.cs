using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly Frame?[] reviewFrames=new Frame?[3];
    readonly SurveyPoint?[] reviewAt=new SurveyPoint?[3];
    bool comparingSurvey;
    uint? reviewPointer;
    Point reviewDrag;
    int ReviewZoom=>1<<Math.Max(0,ReviewScale.SelectedIndex);
    Image[] ReviewImages=>[CompareBeforeImage,CompareNowImage,CompareAfterImage];
    TextBlock[] ReviewHeads=>[CompareBeforeText,CompareNowText,CompareAfterText];
    TextBlock[] ReviewHints=>[CompareBeforeState,CompareNowState,CompareAfterState];

    void EndComparison()
    {
        if(!comparingSurvey)return;
        comparingSurvey=false;reviewPointer=null;ReviewTriptych.ReleasePointerCaptures();
        ReviewTriptych.Visibility=ReviewScale.Visibility=Visibility.Collapsed;
        SurveyViewport.Visibility=SurveyZoom.Visibility=Visibility.Visible;
        ReviewCompare.Content="三帧对照";
        foreach(var img in ReviewImages)img.Source=null;
        Array.Clear(reviewAt);Array.Clear(reviewFrames);
    }
    void ReviewCompareClick(object sender,RoutedEventArgs e)
    {
        if(surveySelected is not {} p||surveyReview==null)return;
        if(comparingSurvey){RequestSurveyPhoto(p,false);return;}
        if(!surveyDetail)
        {
            surveyPhotoX=p.Target?.X??.5;surveyPhotoY=p.Target?.Y??.24;
            if(surveyReview.FocusLine(p.Index,FocusKind) is {} t)
            {
                surveyPhotoX=.5*(t.X1+t.X2);surveyPhotoY=.5*(t.Y1+t.Y2);
            }
        }
        StartComparison(p);
    }
    void StartComparison(SurveyPoint p)
    {
        if(surveyReview is not {} review)return;
        var ct=Renew(ref surveyRead);
        var old=reviewAt.Zip(reviewFrames).ToArray();
        var middle=!comparingSurvey&&surveyDetail?surveyPhoto:null;
        surveyPhoto=null;surveyDetail=false;SurveyPhoto.Source=null;SurveyZones.Children.Clear();
        comparingSurvey=true;reviewPointer=null;ReviewTriptych.ReleasePointerCaptures();
        ReviewCompare.Content="返回全图";
        ReviewTriptych.Visibility=ReviewScale.Visibility=Visibility.Visible;
        SurveyViewport.Visibility=SurveyZoom.Visibility=Visibility.Collapsed;
        reviewAt[0]=review.Neighbour(p.Index,-1);reviewAt[1]=p;reviewAt[2]=review.Neighbour(p.Index,1);
        string[] labels=["前正常帧","当前","后正常帧"];
        for(int i=0;i<3;i++)
        {
            var point=reviewAt[i];
            ReviewImages[i].Source=null;
            reviewFrames[i]=point==null?null:old.FirstOrDefault(t=>t.First==point).Second??(i==1?middle:null);
            ReviewHeads[i].Text=labels[i]+(point==null?"":$"   {point.Index+1}   {point.Name}");
            ReviewHints[i].Text=point==null?"没有可用的正常参考帧":reviewFrames[i]!=null?"":"正在读取原片…";
        }
        SurveyStatus.Text="三帧使用相同的原片坐标和倍率。拖动画面同步平移，滚轮同步缩放。左右仅选取受检且未保护的正常帧。";
        DrawComparison();
        surveyRendering=LoadComparison(ct);
    }

    static async Task<Frame> ReadSurveyOriginal(StackInput input,CancellationToken ct)
    {
        using var hold=Landscape.Lock(input);
        if(!Reader.IsRaw(input.Path))return Reader.Preview(input.Path,0,ct,true);
        await using var worker=new Develop(input.Path);
        using var cancel=ct.Register(worker.Dispose);
        return (await worker.RunAsync(default,0,false,ct,true)).Image;
    }
    async Task LoadComparison(CancellationToken ct)
    {
        try
        {
            await Task.Delay(90,ct);
            await surveyGate.WaitAsync(ct);
            try
            {
                // One native full-resolution development at a time. At most
                // three display buffers remain live, including on rapid seeks.
                foreach(int i in new[]{1,0,2})
                {
                    ct.ThrowIfCancellationRequested();
                    if(reviewAt[i] is not {} p||reviewFrames[i]!=null)continue;
                    try
                    {
                        var f=await Task.Run(()=>ReadSurveyOriginal(p.Record.Input,ct),ct);
                        if(ct.IsCancellationRequested||!surveyOpen||closed||!comparingSurvey)return;
                        if(i!=1&&reviewFrames[1] is {} center&&(center.Width!=f.Width||center.Height!=f.Height))
                            throw new InvalidDataException("原片尺寸不同，无法同步对照");
                        reviewFrames[i]=f;ReviewHints[i].Text="";
                        DrawComparison();
                    }
                    catch(Exception ex)when(!ct.IsCancellationRequested)
                    {
                        reviewFrames[i]=null;ReviewHints[i].Text=ex.Message;
                        if(i==1)
                        {
                            foreach(int side in new[]{0,2})
                                if(reviewAt[side]!=null)ReviewHints[side].Text="当前原片不可用，无法同步对照";
                            break;
                        }
                    }
                }
            }
            finally{surveyGate.Release();}
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception)when(ct.IsCancellationRequested){}
    }
    void ReviewResize(object sender,SizeChangedEventArgs e)=>DrawComparison();
    void ReviewScaleChanged(object sender,SelectionChangedEventArgs e)=>DrawComparison();
    void ReviewWheel(object sender,PointerRoutedEventArgs e)
    {
        if(!comparingSurvey)return;
        int delta=e.GetCurrentPoint(ReviewTriptych).Properties.MouseWheelDelta;
        ReviewScale.SelectedIndex=Math.Clamp(ReviewScale.SelectedIndex+Math.Sign(delta),0,2);
        e.Handled=true;
    }
    void ReviewPanStart(object sender,PointerRoutedEventArgs e)
    {
        if(!comparingSurvey||reviewPointer!=null)return;
        var point=e.GetCurrentPoint(ReviewTriptych);
        if(!point.Properties.IsLeftButtonPressed||!ReviewTriptych.CapturePointer(e.Pointer))return;
        reviewPointer=e.Pointer.PointerId;reviewDrag=point.Position;e.Handled=true;
    }
    void ReviewPanMove(object sender,PointerRoutedEventArgs e)
    {
        if(reviewPointer!=e.Pointer.PointerId||reviewFrames[1] is not {} center)return;
        var pos=e.GetCurrentPoint(ReviewTriptych).Position;
        double step=Root.XamlRoot.RasterizationScale/ReviewZoom;
        surveyPhotoX=Math.Clamp(surveyPhotoX+(reviewDrag.X-pos.X)*step/center.Width,0,1);
        surveyPhotoY=Math.Clamp(surveyPhotoY+(reviewDrag.Y-pos.Y)*step/center.Height,0,1);
        reviewDrag=pos;DrawComparison();e.Handled=true;
    }
    void ReviewPanEnd(object sender,PointerRoutedEventArgs e)
    {
        if(reviewPointer!=e.Pointer.PointerId)return;
        reviewPointer=null;ReviewTriptych.ReleasePointerCapture(e.Pointer);
    }
    void DrawComparison()
    {
        if(!comparingSurvey||Root.XamlRoot==null||reviewFrames[1] is not {} center)return;
        double dpi=Root.XamlRoot.RasterizationScale;
        int width=(int)(Math.Min(CompareBefore.ActualWidth,Math.Min(CompareNow.ActualWidth,CompareAfter.ActualWidth))*dpi);
        int height=(int)(ReviewTriptych.ActualHeight*dpi);
        if(width<8||height<8)return;
        var images=ReviewImages;
        var area=ProofArea.Fit(center.Width,center.Height,surveyPhotoX,surveyPhotoY,width,height,ReviewZoom);
        for(int i=0;i<3;i++)
        {
            if(reviewFrames[i] is not {} f)continue;
            if(f.Width!=center.Width||f.Height!=center.Height)
            {
                images[i].Source=null;ReviewHints[i].Text="原片尺寸不同，无法同步对照";continue;
            }
            var crop=area.Sample(f.Width,f.Height,null,f,0,false);
            images[i].Width=crop.Width/dpi;images[i].Height=crop.Height/dpi;
            images[i].Source=crop.ToImage();
        }
    }
}
