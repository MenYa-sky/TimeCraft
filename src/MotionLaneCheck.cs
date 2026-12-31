using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckMotionLane35(Action<bool,string> check)
    {
        const int first=0,last=6,mid=3;
        var initial=LocalGrade?.Motion;
        var firstKey=MotionSource(first);
        check(MotionLane&&firstKey!=null&&initial?.Frames.SequenceEqual([first,last])==true&&frameIndex==mid,
            "motion lane starts with selected group, endpoint keys and middle playhead");
        if(firstKey==null||initial==null)return;

        int step=earlierMasks.Count;
        var redo=laterMasks.ToArray();
        var previousToggle=MotionPathToggle.IsChecked;
        MotionPathToggle.IsChecked=true;
        DrawTimeSurface();
        var area=GradeArea();
        Point Project(GroupPose p)=>new(area.X+p.X*area.Width,area.Y+p.Y*area.Height);
        var path=MotionPathLayer.Children.SingleOrDefault() as Canvas;
        var line=path?.Children.ElementAtOrDefault(0) as Polyline;
        var sampleShape=path?.Children.ElementAtOrDefault(1) as Microsoft.UI.Xaml.Shapes.Path;
        var samplePoints=(sampleShape?.Data as GeometryGroup)?.Children.OfType<EllipseGeometry>().Select(d=>d.Center);
        check(!MotionPathLayer.IsHitTestVisible&&line?.Points.SequenceEqual(
            new[]{Project(initial.At(first,keys.Smooth)),Project(initial.At(last,keys.Smooth))})==true&&
            samplePoints?.SequenceEqual(Enumerable.Range(first+1,last-first-1).Select(f=>Project(initial.At(f,keys.Smooth))))==true,
            "motion path projects key positions and time-spaced samples onto the image");
        DrawTimeSurface();
        check(path!=null&&ReferenceEquals(MotionPathLayer.Children.SingleOrDefault(),path),
            "unchanged motion and viewport reuse the sampled path");
        MotionPathToggle.IsChecked=false;
        DrawTimeSurface();
        check(MotionPathLayer.Children.Count==0,"path visibility toggle hides the overlay");
        MotionPathToggle.IsChecked=previousToggle;
        DrawTimeSurface();

        int count=firstKey.Clip.Count;
        check(MotionTarget(TimeX(first),count)==first&&MotionTarget(TimeX(mid),count)==mid&&
            MotionTarget(TimeX(last),count)==last,"lane drag targets source frames using the ruler coordinates");
        check(!CommitMotionKey(firstKey,last,false)&&!CommitMotionKey(firstKey,last,true)&&
            !CommitMotionKey(firstKey,first,false)&&earlierMasks.Count==step&&initial.Same(LocalGrade?.Motion),
            "occupied and unchanged drops retain keys and history");

        bool moved=CommitMotionKey(firstKey,2,false);
        await timeSeekTask;
        var relocated=LocalGrade?.Motion;
        check(moved&&frameIndex==2&&relocated?.Frames.SequenceEqual([2,last])==true&&
            initial.At(first,keys.Smooth)==relocated.At(2,keys.Smooth)&&earlierMasks.Count==step+1,
            "a move relocates the exact pose and advances the playhead in one history step");
        JumpToMask(step);
        await timeSeekTask;
        check(initial.Same(LocalGrade?.Motion),"undo restores both endpoints after a move");

        bool copied=MotionSource(first) is {} restored&&CommitMotionKey(restored,mid,true);
        await timeSeekTask;
        check(copied&&LocalGrade?.Motion is {} dragCopy&&dragCopy.Frames.SequenceEqual([first,mid,last])&&
            dragCopy.At(mid,keys.Smooth)==initial.At(first,keys.Smooth)&&earlierMasks.Count==step+1,
            "a Ctrl drop copies the exact pose and preserves the source key");
        JumpToMask(step);
        await timeSeekTask;

        SeekTime(last);
        await timeSeekTask;
        CopyOrPasteMotionKey();
        SeekTime(mid);
        await timeSeekTask;
        bool readyToPaste=MotionCopyButton.IsEnabled&&motionCopy?.Frame==last;
        CopyOrPasteMotionKey();
        await timeSeekTask;
        check(readyToPaste&&frameIndex==mid&&LocalGrade?.Motion is {} buttonCopy&&
            buttonCopy.Frames.SequenceEqual([first,mid,last])&&buttonCopy.At(mid,keys.Smooth)==initial.At(last,keys.Smooth)&&
            earlierMasks.Count==step+1,"copy button pastes a key after seeking to an empty frame");
        JumpToMask(step);
        await timeSeekTask;
        laterMasks.Clear();
        laterMasks.AddRange(redo);
        SyncTimeHistory();
        SeekTime(mid);
        await timeSeekTask;
        check(frameIndex==mid&&initial.Same(LocalGrade?.Motion)&&gradeLane.Children.Count==3,
            "undo restores both original diamonds and the middle playhead remains accessible");
    }
}
