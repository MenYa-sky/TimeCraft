using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record MotionKeySource(TimeClip Clip,string Group,GroupMotion Motion,int Frame);
    sealed record MotionDrag(MotionKeySource Source,Pointer Pointer,Point Start,int Playhead)
    {
        internal bool Started;
        internal bool Copy;
        internal int Target=Source.Frame;
    }

    MotionKeySource? motionCopy;
    MotionDrag? motionDrag;
    bool motionTapSuppressed;
    readonly Border motionDrop=new()
    {
        Width=10,Height=10,BorderThickness=new Thickness(2),IsHitTestVisible=false,
        RenderTransformOrigin=new(.5,.5),RenderTransform=new RotateTransform{Angle=45}
    };

    void InitializeMotionEditing()
    {
        MotionPathToggle.Click+=(_,_)=>DrawTimeSurface();
        MotionCopyButton.Click+=(_,_)=>CopyOrPasteMotionKey();
        gradeLane.PointerPressed+=MotionLanePressed;
        gradeLane.PointerMoved+=MotionLaneMoved;
        gradeLane.PointerReleased+=MotionLaneReleased;
        gradeLane.PointerCanceled+=MotionLaneLost;
        gradeLane.PointerCaptureLost+=MotionLaneLost;
    }

    bool SuppressMotionTap()
    {
        bool suppress=motionTapSuppressed;
        motionTapSuppressed=false;
        return suppress;
    }

    MotionKeySource? MotionSource(int frame)
    {
        if(clip is not {} source||!MotionLane||LocalGrade?.Motion is not {} motion||
           !motion.Frames.Contains(frame))return null;
        return new(source,timeWarpGroup!,motion,frame);
    }

    bool MatchesMotion(MotionKeySource source)=>MotionLane&&ReferenceEquals(clip,source.Clip)&&
        timeWarpGroup==source.Group&&ReferenceEquals(LocalGrade?.Motion,source.Motion);

    bool CommitMotionKey(MotionKeySource source,int target,bool copy)
    {
        if(!CanEditGradeMask||timeMaskNaming||!MatchesMotion(source)||target<0||
           target>=source.Clip.Count||target==source.Frame)return false;
        if(source.Motion.Frames.Contains(target))
        {
            TimeMessage($"第 {target+1} 帧已有组关键帧");
            return false;
        }
        try
        {
            var next=source.Motion.Relocate(source.Frame,target,copy);
            return SetMotion(source.Group,next,copy?"复制组关键帧":"移动组关键帧",target);
        }
        catch(InvalidDataException ex)
        {
            TimeMessage(ex.Message);
            return false;
        }
    }

    void CopyOrPasteMotionKey()
    {
        if(!CanEditGradeMask||!MotionLane||timeMaskNaming)return;
        if(motionCopy is {} source&&MatchesMotion(source))
        {
            if(frameIndex==source.Frame)
                motionCopy=null;
            else
            {
                CommitMotionKey(source,frameIndex,true);
                return;
            }
        }
        else if((motionCopy=MotionSource(frameIndex))!=null)
            TimeMessage($"已复制第 {frameIndex+1} 帧组关键帧，切到目标帧粘贴");
        SyncMotionTools();
    }

    void SyncMotionLaneEditing(GroupMotion? motion,bool editable,bool keyed)
    {
        if(motionDrag is {} drag&&(!editable||!MatchesMotion(drag.Source)||drag.Playhead!=frameIndex))
            CancelMotionDrag();
        if(motionCopy is {} source&&!MatchesMotion(source))motionCopy=null;
        bool copying=motionCopy!=null;
        bool atSource=motionCopy?.Frame==frameIndex;
        MotionCopyButton.Content=atSource?"取消复制":copying?"粘贴组键":"复制组键";
        MotionCopyButton.IsEnabled=editable&&(atSource||keyed!=copying);
        MotionPathToggle.IsEnabled=motion!=null;
    }

    void MotionLanePressed(object sender,PointerRoutedEventArgs e)
    {
        if(motionDrag!=null)return;
        motionTapSuppressed=false;
        if(!MotionLane||!CanEditGradeMask||timeMaskNaming)return;
        var point=e.GetCurrentPoint(gradeLane);
        if(!point.Properties.IsLeftButtonPressed||Math.Abs(point.Position.Y-gradeLane.ActualHeight/2)>8)return;
        // Select a displayed diamond, including its edge. At very dense scales
        // keys hidden by the lane's marker spacing cannot steal its hit area.
        var closest=gradeLane.Children.OfType<Border>().Where(mark=>mark.Tag is int)
            .MinBy(mark=>Math.Abs(TimeX((int)mark.Tag)-point.Position.X));
        if(closest?.Tag is not int frame||Math.Abs(TimeX(frame)-point.Position.X)>7||
           MotionSource(frame) is not {} source||!gradeLane.CapturePointer(e.Pointer))return;
        motionDrag=new(source,e.Pointer,point.Position,frameIndex);
    }

    int MotionTarget(double x,int count)
    {
        double width=Math.Max(1,TimePaths.ActualWidth-20);
        return (int)Math.Round(Math.Clamp((x-10)/width,0,1)*(count-1));
    }

    void UpdateMotionDrag(MotionDrag drag,PointerRoutedEventArgs e)
    {
        var p=e.GetCurrentPoint(gradeLane).Position;
        if(!drag.Started&&Math.Abs(p.X-drag.Start.X)<4&&Math.Abs(p.Y-drag.Start.Y)<4)return;
        drag.Started=true;
        drag.Copy=e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
        drag.Target=MotionTarget(p.X,drag.Source.Clip.Count);
    }

    void DrawMotionDrop()
    {
        if(motionDrag is not {Started:true} drag)return;
        bool occupied=drag.Target!=drag.Source.Frame&&drag.Source.Motion.Frames.Contains(drag.Target);
        motionDrop.BorderBrush=occupied?Brush(229,116,105):Gold;
        motionDrop.Background=drag.Copy&&!occupied?Gold:null;
        Canvas.SetLeft(motionDrop,TimeX(drag.Target)-5);
        Canvas.SetTop(motionDrop,gradeLane.ActualHeight/2-5);
        if(!gradeLane.Children.Contains(motionDrop))gradeLane.Children.Add(motionDrop);
        gradeLabel.Content=occupied?$"第 {drag.Target+1} 帧已有组键":
            $"{(drag.Copy?"复制":"移动")}组键到第 {drag.Target+1} 帧";
    }

    void MotionLaneMoved(object sender,PointerRoutedEventArgs e)
    {
        if(motionDrag is not {} drag||drag.Pointer.PointerId!=e.Pointer.PointerId)return;
        UpdateMotionDrag(drag,e);
        if(!drag.Started)return;
        DrawMotionDrop();
        e.Handled=true;
    }

    void MotionLaneReleased(object sender,PointerRoutedEventArgs e)
    {
        if(motionDrag is not {} drag||drag.Pointer.PointerId!=e.Pointer.PointerId)return;
        // Release may be the first event after a fast pointer move.
        UpdateMotionDrag(drag,e);
        EndMotionDrag(drag);
        if(!drag.Started)return;
        e.Handled=true;
        CommitMotionKey(drag.Source,drag.Target,drag.Copy);
    }

    void MotionLaneLost(object sender,PointerRoutedEventArgs e)
    {
        if(motionDrag?.Pointer.PointerId==e.Pointer.PointerId)CancelMotionDrag();
    }

    void EndMotionDrag(MotionDrag drag)
    {
        motionDrag=null;
        motionTapSuppressed=drag.Started;
        gradeLane.ReleasePointerCapture(drag.Pointer);
        if(!drag.Started)return;
        gradeLane.Children.Remove(motionDrop);
        if(MotionLane)gradeLabel.Content=$"组动画 · {timeWarpGroup}  ◆ {LocalGrade?.Motion?.Frames.Count??0}";
    }

    bool CancelMotionDrag()
    {
        if(motionDrag is not {} drag)return false;
        EndMotionDrag(drag);
        motionTapSuppressed=true;
        return true;
    }
}
