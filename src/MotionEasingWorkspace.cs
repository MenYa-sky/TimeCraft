using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TimeCraft;

public sealed partial class MainWindow
{
    (int Start,int End)? MotionSegment()
    {
        if(!MotionLane||LocalGrade?.Motion?.Frames is not {Count:>=2} frames)return null;
        int lo=0,hi=frames.Count-1;
        while(lo+1<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(frames[mid]<=frameIndex)lo=mid;
            else hi=mid;
        }
        return (frames[lo],frames[lo+1]);
    }

    void SyncMotionEase()
    {
        var segment=MotionSegment();
        MotionEaseButton.IsEnabled=CanEditGradeMask&&!timeMaskNaming&&segment.HasValue;
        MotionEaseButton.Content=segment is {} selected&&LocalGrade!.Motion!.EaseAt(selected.Start)!=null?
            "自定缓动":"缓动曲线";
        ToolTipService.SetToolTip(MotionEaseButton,segment is {} span?
            $"贝塞尔缓动 · 第 {span.Start+1} 至 {span.End+1} 帧":"需要至少两个组关键帧");
    }

    void ShowMotionEase(object sender,RoutedEventArgs e)=>OpenMotionCurve();

    Flyout? OpenMotionCurve()
    {
        if(!MotionEaseButton.IsEnabled||MotionSegment() is not {} span||
            MotionSource(span.Start) is not {} source)return null;
        var popup=new Flyout{Placement=FlyoutPlacementMode.Left};
        var panel=new StackPanel{Spacing=8};
        panel.Children.Add(new TextBlock{Text=$"贝塞尔缓动  ·  第 {span.Start+1} 至 {span.End+1} 帧"});
        panel.Children.Add(new MotionEaseEditor(source.Motion.EaseAt(span.Start),keys.Smooth,ease=>{
            popup.Hide();
            ApplyMotionEase(source,ease);
        }));
        popup.Content=panel;
        popup.ShowAt(MotionEaseButton);
        return popup;
    }

    bool ApplyMotionEase(MotionKeySource source,MotionEase? ease)
    {
        if(!CanEditGradeMask||timeMaskNaming||!MatchesMotion(source)||MotionSegment()?.Start!=source.Frame)return false;
        return SetMotion(source.Group,source.Motion.WithEase(source.Frame,ease),
            ease==null?"恢复默认缓动":"设置贝塞尔缓动");
    }
}
