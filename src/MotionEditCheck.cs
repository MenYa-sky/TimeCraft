using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckMemberGeometry(Action<bool,string> check)
    {
        const int w=80,h=40;
        var motion=new GroupMotion(.5,.5,w,h,new(){[0]=new(.6,.4,1.3,32)});
        var start=GradePoint.Neutral with{X=.5f,Y=.5f};
        var track=GradeTrack.Create(0,2,0,start,0) with{Motion=motion,Group="测试"};
        var area=new Rect(50,100,800,400);
        var down=new Point(530,260);
        var next=MotionMember.Drag(track,0,true,area,start,PhotoHandles.Center,down,new(550,266),true);
        var shown=MotionMember.Display(track.Set(0,next),0,true);
        check(Math.Abs(shown.X-.625)<1e-6&&Math.Abs(shown.Y-.4)<1e-6&&
            Math.Abs(shown.RadiusX-start.RadiusX*1.3)<1e-6,"Shift locks displayed axes under rotation and scale");
        var change=new MaskTransform(.6,.4,.04,-.02,.8,-15);
        var local=MotionMember.LocalChange(motion,0,true,change);
        var a=motion.Map(0,true).Then(change,w,h).Project(.22,.75);
        var b=RasterPose.Identity.Then(local,w,h).Then(motion.TransformAt(0,true),w,h).Project(.22,.75);
        check(Math.Abs(a.X-b.X)+Math.Abs(a.Y-b.Y)<1e-12,"member transform composes precisely on a non-square image");

        var basis=new byte[w*h];
        basis[w*10+2]=255;
        var raw=new TimeSelection(w,h,new()){Packed=TimeSelection.Compress(basis)};
        var shifted=motion.Set(0,new(.75,.5,1,0));
        var mapped=raw.Mapped(shifted.Map(0,true).Inverse());
        var paint=track with{Kind=3,Motion=shifted,Masks=new(){{0,mapped}}};
        using var visible=TimeCoverage.At(TimeKeys.Create("crop").WithGrades([paint]),0);
        var empty=new byte[w*h];mapped.Read(empty);
        check(empty.All(v=>v==0)&&visible.Planes.AsSpan(0,w*h).SequenceEqual(basis),
            "coverage outside the static crop returns without loss in the animated frame");
        var prior=RasterPose.Identity.Then(new(.5,.5,.5/w,0,1,0),w,h);
        var placed=RasterRecipe.Render(raw,prior,null,default);
        paint=paint with{Motion=motion,Masks=new(){{0,placed}}};
        var guide=new Frame(new byte[4*w*h],w,h,w,h,"test",0);
        var tip=new PhotoPart(1,3,start,.12f,[.6f,.4f]);
        var edited=MotionMember.Paint(paint,0,true,guide,tip,null);
        var data=new byte[w*h];edited.Basis!.Read(data);
        check(data[10*w+2]==255&&data[10*w+3]==0&&data[20*w+40]>240&&edited.Pose==prior,
            "painting a rotated member retains a source detail and its half-pixel transform");
        var edge=new EdgeSet(w,h,0,0,EdgePlane.Encode(new byte[w*h],null));
        var full=basis.ToArray();
        full[w*11+2]=247;
        var detailed=RasterRecipe.Render(raw with{Detail=EdgePlane.Encode(full,basis,true)},prior,edge,default);
        var endpoints=paint with{Masks=new(){{0,detailed},{2,detailed.Copy()}}};
        var inserted=MotionMember.Paint(endpoints,1,true,guide,tip,edge);
        var retained=inserted.Basis!.Detail!.Decode(w*h,edge.Project(inserted.Basis,default));
        check(inserted.Pose==prior&&retained[11*w+2]==247&&retained[11*w+3]==0&&retained[20*w+40]>240,
            "painting between two source-mapped keys keeps the original one-pixel detail");
        var inverted=placed with{Inverted=true};
        var erase=MotionMember.Paint(paint with{Masks=new(){{0,inverted}}},0,true,guide,tip with{Op=2},null);
        erase.Basis!.Read(data);
        check(erase.Inverted&&data[20*w+40]<15&&data[10*w+2]==0&&data[10*w+3]==255,
            "erase applies to visible coverage on an inverted animated member");
    }

    async Task CheckMotion35(string[] args,StreamWriter log,Action<bool,string> check)
    {
        MotionEaseCheck.Check(check);
        MotionRepairCheck.Check(check);
        CheckMemberGeometry(check);
        var ease=new MotionEase(.24,.04,.36,.96);
        await Task.Run(()=>CheckLongMotion(check,ease));
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        const int mid=3;
        const string name="天地交界";
        await ReturnToTime(cut.Source,mid);await timeStripTask;await timeSeekTask;
        GradeTabClick(GradeLocal,new());await timeSeekTask;
        BeginTimeGroup(name);await timeSeekTask;
        check(cut.Start==0&&cut.Count==7&&keys.ForStorage().Version==15,"open existing v15 animated group");
        await CheckMotionLane35(check);
        var pose=LocalGrade!.Motion!.At(mid,keys.Smooth);
        await TransformTime(new(pose.X,pose.Y,-.15,-.12,.95,-10));await timeSeekTask;
        check(MotionSegment()==(mid,6)&&MotionEaseButton.IsEnabled,"internal key targets its outgoing segment");
        SeekTime(2);await timeSeekTask;
        int step=earlierMasks.Count;
        var source=MotionSource(0)!;
        check(MotionSegment()==(0,mid)&&ApplyMotionEase(source,ease),"apply curve to first segment");
        await timeSeekTask;
        var motion=LocalGrade!.Motion!;
        check(motion.EaseAt(0)==ease&&motion.EaseAt(mid)==null&&keys.ForStorage().Version==16&&
            !ApplyMotionEase(source,null),"v16 preserves custom curve and guards against stale edits");
        JumpToMask(step);await timeSeekTask;
        check(keys.ForStorage().Version==15,"undo restores legacy file format");
        JumpToMask(step+1);await timeSeekTask;
        check(motion.Same(LocalGrade!.Motion),"redo restores easing and original trajectory");
        BeginTimeGroup(name);await timeSeekTask;
        GradeMasks.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=0});
        await Task.Delay(400);
        TimeMessage();await Snapshot("motion35.png");
        var popup=OpenMotionCurve();
        await Task.Delay(300);
        check(popup?.Content is FrameworkElement {ActualWidth:>240,ActualHeight:>220},"Bezier editor lays out on a real WinUI flyout");
        await Snapshot("curve35.png",popup!.Content);
        popup.Hide();
        await Task.Delay(200);
        SeekTime(mid);await timeSeekTask;
        int radial=Array.FindIndex(AllGrades,t=>t.Group==name&&t.Kind==2);
        int precise=Array.FindIndex(AllGrades,t=>t.Group==name&&t.Kind==4);
        SelectMaskRow(radial);await timeSeekTask;
        var track=LocalGrade!;
        check(!MotionLane&&GradeCanvas.Visibility==Visibility.Visible&&HasDisplacement(track),"edit displaced radial directly");
        var old=track.At(mid,keys.Smooth);
        var moved=MotionMember.Drag(track,mid,keys.Smooth,GradeArea(),old,PhotoHandles.Center,new(350,300),new(358,305),false);
        GradeChange(moved);await timeSeekTask;
        check(moved!=old&&LocalGrade!.Keys[mid].X==moved.X&&motion.Same(LocalGrade.Motion),"member key changes independently");
        SelectMaskRow(precise);await timeSeekTask;
        GradeMaskTabClick(GradeSelectionTab,new());
        var range=new PhotoSelection(.12f,.87f);
        SetGradeRange(LocalGrade!,timeBase!,range);await timeSeekTask;
        var picked=LocalGrade!.Masks![mid];
        check(picked.Pose!.Then(motion.TransformAt(mid,keys.Smooth),motion.Width,motion.Height).IsIdentity&&
            picked.Basis!.Packed.SequenceEqual(TimeSelection.Range(timeBase!,4,range).Packed),
            "luminance pick reproduces exact coverage on visible frame");
        int brush=Array.FindIndex(AllGrades,t=>t.Kind==3);
        MoveTimeMaskToGroup(brush,name);await timeSeekTask;
        SelectMaskRow(brush);await timeSeekTask;
        GradeMaskTabClick(GradeSelectionTab,new());
        var before=LocalGrade!;
        gradePointer=500;
        gradeStroke=new(before.Id,frameIndex,timeBase!,GradeArea(),new(1,3,GradePoint.Neutral,.05f,[],null),[.38f,.34f,.42f,.35f]);
        CommitGradeStroke();await motionPaintTask;await timeSeekTask;
        check(LocalGrade!.Masks!.ContainsKey(mid)&&!ReferenceEquals(before.Masks,LocalGrade.Masks)&&
            motion.Same(LocalGrade.Motion),"add animated brush without moving group "+TimeNotice.Text);
        bool rejected=false;
        try{TimeKeys.ValidateStored(keys.ForStorage() with{Version=15},clip!);}
        catch(InvalidDataException){rejected=true;}
        check(rejected,"reject silent downgrade of v16 curve data");
        await VerifyMotionPlayback(args,log,check,cut.Source,0,6,precise,motion,AllGrades[precise]);
    }
}
