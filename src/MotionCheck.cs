using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckLongMotion(Action<bool,string> check,MotionEase? ease=null)
    {
        const int w=64,h=24,end=1199;
        var line=new byte[w*h];
        for(int y=3;y<h-3;y++)line[y*w+13]=255;
        var selection=new TimeSelection(w,h,new()){Packed=TimeSelection.Compress(line)};
        var motion=new GroupMotion(.25,.5,w,h,new(){[0]=new(.25,.5,1,0),[end]=new(.75,.5,1,0)});
        motion=motion.WithEase(0,ease);
        var track=GradeTrack.Create(0,3,0,GradePoint.Neutral,0) with{
            Masks=new(){{0,selection}},Group="细线",Motion=motion};
        var recipe=TimeKeys.Create("thin").WithGrades([track]);
        int previous=0,maxError=0;
        bool stable=true;
        for(int f=0;f<=end;f++)
        {
            using var data=TimeCoverage.At(recipe,f);
            int sum=0,center=0;
            for(int x=0;x<w;x++){int v=data.Planes[8*w+x];sum+=v;center+=v*x;}
            maxError=Math.Max(maxError,Math.Abs(sum-255));
            stable&=center>=previous&&Math.Abs(center-255*(13+(motion.At(f,true).X-.25)*w))<=.51;
            previous=center;
        }
        check(stable&&maxError==0,"1200 synthetic frames keep single-pixel line coverage exactly 255 with monotone subpixel motion");
    }

    static void CheckMotionGradients(Action<bool,string> check)
    {
        const int w=64,h=32;
        var origin=new StackOrigin([],[],Enumerable.Repeat(h/2,w).ToArray(),0,[],[]);
        var clip=new TimeClip("","gradient-animation",w,h,1,0,1,1,origin.Boundary,["a","b","c"],new StackInput[3],null,origin);
        var initial=GradePoint.Neutral with{X=.375f,Y=.25f,Ev=.8f};
        var motion=new GroupMotion(.5,.5,w,h,new(){[0]=new(.5,.5,1,0),[2]=new(.625,.5,1,90)});
        var gradient=GradeTrack.Create(1,2,0,initial,0).Set(2,initial with{X=.625f}) with{Group="渐变",Motion=motion};
        var recipe=TimeKeys.Create(clip.Id).WithGrades([gradient]);
        var stored=recipe.ForStorage();
        var back=TimeKeys.ValidateStored(JsonSerializer.Deserialize<TimeKeys>(JsonSerializer.Serialize(stored)),clip);
        var values=GradeRender.Pack(back,1);
        double offset=.25*Math.Sqrt(.5);
        check(stored.Version==15&&back.Version==6&&motion.Same(back.Grades![0].Motion)&&
            Math.Abs(values[2]-(.5625+offset/2))<1e-6&&Math.Abs(values[3]-(.5-offset))<1e-6&&values[6]==45,
            "gradient-only v15 applies interpolated local shape before group rotation");
        var equivalent=recipe.WithGrades([gradient with{Motion=null,Keys=new(){{1,initial with{
            X=values[2],Y=values[3],Angle=45}}}}]);
        var raw=new Frame(Enumerable.Repeat((byte)92,w*h*4).ToArray(),w,h,w,h,"",0);
        var rgba=Enumerable.Repeat((byte)80,w*h*8).ToArray();
        var animated=clip.Apply(raw,back,1);
        check(animated.Bgra.SequenceEqual(clip.Apply(raw,equivalent,1).Bgra)&&
            !animated.Bgra.SequenceEqual(clip.Apply(raw,back,0).Bgra)&&
            new MasterRender(clip,back,0,3).Grade(1,w,h,0,rgba).Rgb16.SequenceEqual(
                new MasterRender(clip,equivalent,0,3).Grade(1,w,h,0,rgba).Rgb16),
            "animated and equivalent sky gradients match in preview and RGB16 master");
        var proof=ProofMask.Render(clip,back,1,5,w,h,default);
        check(proof.Take(w*h/2).Any(v=>v!=0)&&proof.Skip(w*h/2).All(v=>v==0),
            "animated gradient clips against stationary sky after moving");
    }

    async Task CheckMotion34(string[] args,StreamWriter log,Action<bool,string> check)
    {
        GroupMotionCheck.Check(check);
        MotionCoverageCheck.Check(check);
        CheckMotionGradients(check);
        await Task.Run(()=>CheckLongMotion(check));
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int first=cut.Start,last=cut.Start+cut.Count-1,mid=(first+last)/2;
        await ReturnToTime(cut.Source,first);await timeStripTask;await timeSeekTask;
        GradeTabClick(GradeLocal,new());await timeSeekTask;
        const string name="天地交界";
        var current=clip!;
        int precise=Array.FindIndex(AllGrades,t=>t.Group==name&&t.Masks!=null);
        int gradient=Array.FindIndex(AllGrades,t=>t.Group==name&&t.Kind==2);
        var before=AllGrades;
        check(precise>=0&&gradient>=0&&cut.Count==7&&keys.ForStorage().Version==14,"load existing v14 cross-parent group with static raster pose");
        BeginTimeGroup(name);await timeSeekTask;
        int step=earlierMasks.Count;
        MotionKeyClick(MotionKey,new());await timeSeekTask;
        var start=LocalGrade!.Motion!;
        check(MotionLane&&start!=null&&start.Frames.SequenceEqual([first])&&start.Map(first,true).IsIdentity&&
            earlierMasks.Count==step+1,"create first independent group key at rest "+TimeNotice.Text);
        SeekTime(last);await timeSeekTask;
        await TransformTime(new(start!.PivotX,start.PivotY,.04,-.03,1.21,30));await timeSeekTask;
        var motion=LocalGrade!.Motion!;
        check(motion.Frames.SequenceEqual([first,last])&&motion.At(last,true).Degrees==30&&
            AllGrades.Where(t=>t.Group==name).All(t=>ReferenceEquals(t.Motion,motion))&&
            AllGrades.Zip(before).All(p=>p.First.Id==p.Second.Id&&ReferenceEquals(p.First.Masks,p.Second.Masks)&&
                ReferenceEquals(p.First.Keys,p.Second.Keys)&&ReferenceEquals(p.First.Tones,p.Second.Tones)),
            "drag writes one group key, covering hidden members without changing any member key");
        JumpToMask(step+1);await timeSeekTask;
        check(LocalGrade!.Motion!.Frames.Count==1,"undo only the group movement");
        JumpToMask(step+2);await timeSeekTask;
        check(motion.Same(LocalGrade!.Motion),"redo the same movement");
        MotionStep(MotionPrevious,new());await timeSeekTask;
        check(frameIndex==first&&MotionNext.IsEnabled,"previous group key");
        MotionStep(MotionNext,new());await timeSeekTask;
        check(frameIndex==last&&MotionPrevious.IsEnabled,"next group key");
        SeekTime(mid);await timeSeekTask;
        var pose=motion.At(mid,keys.Smooth);
        check(Math.Abs(pose.Scale-1.1)<1e-12&&Math.Abs(pose.X-start.PivotX-.02)<1e-12&&pose.Degrees==15&&
            MotionReset.IsEnabled&&gradeLane.Children.Count==3,"interpolated translation, log scale, rotation and timeline diamonds");
        MotionKeyClick(MotionKey,new());await timeSeekTask;
        check(LocalGrade!.Motion!.At(mid,false)==pose&&LocalGrade.Motion.Frames.Count==3,"insert evaluated middle pose");
        MotionKeyClick(MotionKey,new());await timeSeekTask;
        check(motion.Same(LocalGrade!.Motion),"remove middle key without changing endpoints");
        MotionKeyClick(MotionReset,new());await timeSeekTask;
        check(LocalGrade!.Motion!.Map(mid,true).IsIdentity,"return to original group space at current frame");
        JumpToMask(earlierMasks.Count-1);await timeSeekTask;
        BeginTimeGroup(name);await timeSeekTask;
        GradeMasks.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=0});await Task.Delay(400);
        timeSurface.Hover(GroupPin);await timeSurface.Sampling;
        check(timeSurface.Highlighted&&timeSurface.HandlesReachable(),"animated group pivot and masked inspection");
        await Snapshot("motion34.png");timeSurface.Hover(-1);
        step=earlierMasks.Count;
        await CopyTimeGroup(name);await timeSeekTask;
        string? duplicate=timeWarpGroup;
        check(duplicate!=null&&duplicate!=name&&motion.Same(LocalGrade!.Motion),"duplicate group retains motion "+TimeNotice.Text);
        await TransformTime(new(pose.X,pose.Y,.01,0,1,0));await timeSeekTask;
        check(LocalGrade!.Motion!.Frames.Count==3&&AllGrades[precise].Motion!.Frames.Count==2,"editing a duplicate is isolated");
        JumpToMask(step);await timeSeekTask;
        MoveTimeMaskToGroup(gradient,null);await timeSeekTask;
        check(AllGrades[gradient].Motion==null&&AllGrades[precise].Motion!=null,"leaving a group drops only inherited motion");
        MoveTimeMaskToGroup(gradient,name);await timeSeekTask;
        check(motion.Same(AllGrades[gradient].Motion),"joining a group inherits the shared animation");
        var stored=keys.ForStorage();
        check(stored.Version==15&&stored.GroupAnimations?.Count==1&&SameRaster(before[precise],AllGrades[precise]),
            "v15 stores one motion per group, retaining static raster sources");
        bool Reject(TimeKeys data)
        {
            try{TimeKeys.ValidateStored(data,current);return false;}
            catch(InvalidDataException){return true;}
        }
        check(Reject(stored with{Version=14})&&Reject(stored with{GroupAnimations=null})&&
            Reject(stored with{GroupAnimations=new(){{"orphan",motion}}})&&
            Reject(stored with{GroupAnimations=new(){{name,motion.Set(current.Count,pose)}}}),
            "reject downgraded, missing, orphaned and out-of-range animation keys");
        await VerifyMotionPlayback(args,log,check,cut.Source,first,last,precise,motion,before[precise]);
    }

    async Task VerifyMotionPlayback(string[] args,StreamWriter log,Action<bool,string> check,EditSource original,
        int first,int last,int precise,GroupMotion motion,GradeTrack reference,int? proofFrame=null)
    {
        int mid=(first+last)/2;
        var current=clip!;
        var ct=CancellationToken.None;
        SeekTime(first);await timeSeekTask;await PlayTime();
        check(frameIndex==last&&timeLoaded==last&&!timePlaying,"play through real sequence");
        var snapshot=keys.Snapshot();
        var images=new Dictionary<int,Frame>();
        foreach(int i in Enumerable.Range(first,last-first+1))
        {
            var raw=await current.Read(i,1280,ct);
            images[i]=await Task.Run(()=>current.Apply(raw,snapshot,i));
        }
        foreach(int i in new[]{last,first,mid,last-1,first+1,mid+1,mid-1,mid})
        {
            SeekTime(i);await timeSeekTask;
            var raw=timeBase!;
            var repeated=await Task.Run(()=>current.Apply(raw,keys,i));
            check(timeLoaded==i&&images[i].Bgra.SequenceEqual(repeated.Bgra),"sequential and random preview bytes match frame "+(i+1));
        }
        var json=Path.Combine(args[2],"Motion-"+NewTimeName()+".json");
        var back=await Task.Run(()=>{snapshot.Write(json);return TimeKeys.Read(json,current);});
        log.WriteLine(json);
        check(motion.Same(back.Grades![precise].Motion)&&SameRaster(reference,back.Grades[precise]),"reload group key file with original source planes");
        var source=original with{Keys=snapshot};
        var project=await Task.Run(()=>new EditProject([source],[new(source,first,last+1)],new(true,false)).Save(args[2],ct));
        log.WriteLine(project);
        var read=(await Task.Run(()=>EditProject.Load(project,_=>{},ct))).Sources.Single();
        var proxy=new EditProxy();
        foreach(int i in Enumerable.Range(first,last-first+1).Reverse())
            check((await proxy.Read(read,i,ct)).Bgra.SequenceEqual(images[i].Bgra),"editor reopened in reverse, frame "+(i+1));
        await Task.Run(()=>{
            var edge=read.Keys.Edge!;
            int frame=proofFrame??mid;
            var a=ProofMask.Render(current,snapshot,frame,precise+5,edge.Width,edge.Height,ct);
            var b=ProofMask.Render(current,read.Keys,frame,precise+5,edge.Width,edge.Height,ct);
            check(a.SequenceEqual(b)&&a.Any(x=>x!=0),"original-resolution motion proof identical after reload");
            return new MasterRender(current,read.Keys,frame,frame+1).Render(null,
                (_,image)=>VerifyPrecisionMaster(images[frame],image,true,check),log.WriteLine,ct);
        });
    }
}
