using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record MotionPathView(GroupMotion Motion,bool Smooth,Rect Area,Canvas Drawing);
    MotionPathView? motionPathView;

    bool MotionLane=>timeWarpGroup!=null&&LocalGrade?.Group==timeWarpGroup&&TimeWarp.IsChecked==true;
    bool HasDisplacement(GradeTrack? track)=>track?.Motion is {} m&&!m.Map(frameIndex,keys.Smooth).IsIdentity;

    static string FormatPose(GroupPose p)=>$"X {p.X*100:0.#}%   Y {p.Y*100:0.#}%   {p.Scale*100:0.#}%   {p.Degrees:0.#}°";

    void SyncMotionTools()
    {
        MotionTools.Visibility=MotionLane?Visibility.Visible:Visibility.Collapsed;
        if(!MotionLane)
        {
            SyncMotionLaneEditing(null,false,false);
            motionPathView=null;
            return;
        }
        var motion=LocalGrade!.Motion;
        bool editable=CanEditGradeMask&&!timeMaskNaming;
        MotionKey.IsEnabled=editable;
        MotionPrevious.IsEnabled=editable&&motion!=null&&motion.Frames[0]<frameIndex;
        MotionNext.IsEnabled=editable&&motion!=null&&motion.Frames[^1]>frameIndex;
        bool keyed=motion?.Frames.Contains(frameIndex)==true;
        SyncMotionLaneEditing(motion,editable,keyed);
        MotionKey.Content=keyed?"移除组关键帧":"添加组关键帧";
        MotionStatus.Text=motion==null?"静态组  ·  添加起点，再换帧拖动":FormatPose(motion.At(frameIndex,keys.Smooth));
        MotionReset.Visibility=motion==null?Visibility.Collapsed:Visibility.Visible;
        MotionReset.IsEnabled=editable&&HasDisplacement(LocalGrade);
    }

    void MotionStep(object sender,RoutedEventArgs e)
    {
        if(timeBusy||!MotionLane||LocalGrade?.Motion is not {} motion)return;
        var frames=motion.Frames;
        SeekTime(ReferenceEquals(sender,MotionPrevious)?frames.LastOrDefault(i=>i<frameIndex,frameIndex):
            frames.FirstOrDefault(i=>i>frameIndex,frameIndex));
    }

    void MotionKeyClick(object sender,RoutedEventArgs e)
    {
        if(!CanEditGradeMask||!MotionLane||timeMaskNaming||clip==null)return;
        var group=timeWarpGroup!;
        var motion=LocalGrade!.Motion;
        if(motion==null)
        {
            // Freeze the initial pin once. Local key animation and changes in
            // the visible coverage must never cause the rotation pivot to drift.
            var members=AllGrades.Where(t=>t.Group==group).Select(BaseCenterOf).ToArray();
            var (w,h)=EdgeSet.Grid(clip);
            motion=new(members.Average(p=>p.X),members.Average(p=>p.Y),w,h,new());
        }
        if(ReferenceEquals(sender,MotionReset))
            SetMotion(group,motion.Set(frameIndex,new(motion.PivotX,motion.PivotY,1,0)),"组键回到原位");
        else if(motion.Frames.Contains(frameIndex))
            SetMotion(group,motion.Remove(frameIndex),"移除组关键帧");
        else
            SetMotion(group,motion.Set(frameIndex,motion.At(frameIndex,keys.Smooth)),"添加组关键帧");
    }

    bool SetMotion(string group,GroupMotion? motion,string action,int? destination=null)
    {
        if(clip==null||!MotionLane||LocalGrade?.Group!=group||timeBusy||
            ReferenceEquals(LocalGrade.Motion,motion))return false;
        var grades=AllGrades.Select(t=>t.Group==group?t with{Motion=motion}:t).ToArray();
        if(!GradeTrack.Valid(grades,clip.Count)){TimeMessage("组动画无效，保留原有关键帧");return false;}
        RememberTimeMask(action+" · "+group);
        keys=keys.WithGrades(grades);
        if(destination.HasValue)frameIndex=destination.Value;
        compareLight=false;
        TimeEdited();
        TimeMessage(motion==null?"已移除最后一个组键，恢复原位":$"{action}   ·   第 {frameIndex+1} 帧   ·   共 {motion.Frames.Count} 个组键");
        return true;
    }

    void DrawMotionLane()
    {
        var motion=LocalGrade?.Motion;
        gradeLabel.Content=$"组动画 · {timeWarpGroup}  ◆ {motion?.Frames.Count??0}";
        if(motion==null)return;
        double y=gradeLane.ActualHeight/2;
        gradeLane.Children.Add(new Line{X1=TimeX(motion.Frames[0]),X2=TimeX(motion.Frames[^1]),
            Y1=y,Y2=y,Stroke=Gold,StrokeThickness=1.5,IsHitTestVisible=false});
        double last=-10;
        foreach(int frame in motion.Frames)
        {
            double x=TimeX(frame);
            if(x-last<3)continue;
            last=x;
            var mark=new Border{Tag=frame,Background=Gold,Width=8,Height=8,RenderTransformOrigin=new(.5,.5),
                RenderTransform=new RotateTransform{Angle=45}};
            Canvas.SetLeft(mark,x-4);Canvas.SetTop(mark,y-4);gradeLane.Children.Add(mark);
            ToolTipService.SetToolTip(mark,$"第 {frame+1} 帧   ·   "+FormatPose(motion.At(frame,keys.Smooth))+
                "  ·  拖动移动，Ctrl 拖动复制");
        }
        DrawMotionDrop();
    }

    void DrawMotionPath(Rect area)
    {
        if(!MotionLane||MotionPathToggle.IsChecked!=true||LocalGrade?.Motion is not {} motion)
            return;
        var path=motionPathView;
        if(path==null||!ReferenceEquals(path.Motion,motion)||path.Smooth!=keys.Smooth||!path.Area.Equals(area))
        {
            path=new(motion,keys.Smooth,area,BuildMotionPath(motion,keys.Smooth,area));
            motionPathView=path;
            MotionPathLayer.Clip=new RectangleGeometry{Rect=area};
        }
        MotionPathLayer.Children.Add(path.Drawing);
    }

    Canvas BuildMotionPath(GroupMotion motion,bool smooth,Rect area)
    {
        Point Position(GroupPose pose)=>new(area.X+pose.X*area.Width,area.Y+pose.Y*area.Height);
        var line=new Polyline{Points=new PointCollection(),Stroke=Gold,StrokeThickness=1.5};
        var nodes=new GeometryGroup{FillRule=FillRule.Nonzero};
        foreach(var pose in motion.Keys.Values)
        {
            var point=Position(pose);
            line.Points.Add(point);
            nodes.Children.Add(new EllipseGeometry{Center=point,RadiusX=4,RadiusY=4});
        }
        var frames=motion.Frames;
        int first=frames[0],span=frames[^1]-first;
        int steps=Math.Min(span,24);
        var samples=new GeometryGroup{FillRule=FillRule.Nonzero};
        for(int i=1;i<steps;i++)
        {
            int frame=first+(int)Math.Round((double)i*span/steps);
            if(frames.Contains(frame))continue;
            samples.Children.Add(new EllipseGeometry{Center=Position(motion.At(frame,smooth)),RadiusX=1.8,RadiusY=1.8});
        }
        var drawing=new Canvas{IsHitTestVisible=false};
        drawing.Children.Add(line);
        drawing.Children.Add(new Microsoft.UI.Xaml.Shapes.Path{Data=samples,Fill=Gold,Opacity=.7});
        drawing.Children.Add(new Microsoft.UI.Xaml.Shapes.Path{Data=nodes,Fill=Gold,Stroke=Brush(35,29,24),StrokeThickness=1});
        return drawing;
    }
}
