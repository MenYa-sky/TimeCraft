using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static bool SameRaster(GradeTrack a,GradeTrack b)=>a.Masks!.Keys.SequenceEqual(b.Masks!.Keys)&&
        a.Masks.All(pair=>pair.Value.Packed.AsSpan().SequenceEqual(b.Masks[pair.Key].Packed)&&
            pair.Value.Detail?.Digest==b.Masks[pair.Key].Detail?.Digest&&pair.Value.Inverted==b.Masks[pair.Key].Inverted);

    async Task CheckGroups33(string[] args,StreamWriter log,Action<bool,string> check)
    {
        const string name="天地交界";
        RasterPoseCheck.Check(check);
        MaskTransformCheck.Check(check);
        await CheckGroups32(check,args[1]);
        MovePhotoMaskToGroup(4,name);
        await CheckPhotoGroupCopy(check);
        TogglePhotoMaskGroup(name);
        BeginPhotoGroup(name);
        await photoGradeTask;
        PhotoGradePanel.StartBringIntoView();await Task.Delay(380);
        var original=photoGradeItems.ToArray();
        int step=maskUndo.Count;
        check(photoSurface.HandlesReachable()&&photoWarpGroup==name&&photoSurface.PinCount==3,"photo shared pivot with two selectable members");
        var change=new MaskTransform(.5,.5,.03,-.02,.91,12);
        await TransformPhoto(change);await photoGradeTask;
        check(maskUndo.Count==step+1&&photoGradeItems[3] is {Hidden:true,Parent:1}&&photoGradeItems[4].Parent==2&&
            photoGradeItems.Skip(3).All(t=>t.Point.Angle==12)&&photoGradeItems.Take(3).SequenceEqual(original.Take(3)),
            "photo group moves both parents and hidden member once");
        photoSurface.Hover(GroupPin);await photoSurface.Sampling;
        check(photoSurface.Highlighted,"photo combined group coverage");
        await Snapshot("groups33-photo.png");photoSurface.Hover(-1);
        MaskHistory(false);
        check(original.SequenceEqual(photoGradeItems),"one undo returns photo components");
        MaskHistory(true);await photoGradeTask;
        var moved=photoGradeItems.ToArray();
        DuplicatePhotoClick(this,new());
        check(photoWarpGroup!=null&&photoWarpGroup==PhotoItem.Group&&photoWarpGroup!=name,
            "copy tool targets the whole active photo group");
        await TransformPhoto(new(.5,.5,-.01,.01,1,-3));await photoGradeTask;
        check(photoGradeItems.Take(moved.Length).SequenceEqual(moved)&&photoGradeItems.Skip(moved.Length).All(t=>t.Point.Angle==9),
            "moving copied group leaves original photo members intact");
        if(args.Length>3)
        {
            var path=Path.Combine(args[3],"Group-"+NewTimeName()+".tcphoto");
            CapturePhoto().Validate().Save(path);log.WriteLine(path);
            check(SameCopyData(PhotoRecipe.Read(path).Items,photoGradeItems.ToArray()),"both photo groups survive save and reopen");
        }
        ExitWarp(true);PhotoGradeOverlay.IsChecked=false;await photoGradeTask;
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[2]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int mid=cut.Start+cut.Count/2;
        await ReturnToTime(cut.Source,mid);await timeStripTask;await timeSeekTask;
        await CheckTimeMaskGroups(check);
        int last=AllGrades.Length-1;
        MoveTimeMaskToGroup(last,name);await timeSeekTask;
        await CheckTimeGroupCopy(check);
        ToggleTimeMaskGroup(name);
        int precise=Array.FindIndex(AllGrades,t=>t.Kind>=3&&t.Parent==1);
        MoveTimeMaskToGroup(precise,name);await timeSeekTask;
        BeginTimeGroup(name);await timeSeekTask;
        GradeMasks.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=0});
        await Task.Delay(400);
        check(timeSurface.HandlesReachable()&&timeWarpGroup==name,"time shared pivot, scale and rotation accessible");
        var initial=keys;
        var start=AllGrades;
        step=earlierMasks.Count;
        await TransformTime(new(.5,.5,-.9,0,1,0));await timeSeekTask;
        check(ReferenceEquals(keys,initial)&&earlierMasks.Count==step,"invalid group transform cannot commit partial changes");
        var turn=new MaskTransform(.5,.5,0,0,.96,3);
        await TransformTime(turn);await timeSeekTask;
        check(earlierMasks.Count==step+1&&AllGrades[last].Keys.Values.All(p=>p.Angle==3)&&
            AllGrades[last-1].Hidden&&AllGrades[last-1].Keys.Values.All(p=>p.Angle==3)&&
            AllGrades[precise].Masks!.Values.All(m=>m.Pose!=null&&m.Basis!=null&&m.Detail!=null),
            "time group transforms hidden gradients and master selections "+TimeNotice.Text);
        timeSurface.Hover(GroupPin);await timeSurface.Sampling;
        check(timeSurface.Highlighted,"time combined group coverage");
        await Snapshot("groups33-time.png");timeSurface.Hover(-1);
        JumpToMask(step);await timeSeekTask;
        check(start.SequenceEqual(AllGrades),"undo restores every original track");
        JumpToMask(step+1);await timeSeekTask;
        BeginTimeGroup(name);await timeSeekTask;
        await TransformTime(turn);await timeSeekTask;
        var current=clip!;var raw=timeBase!;
        var once=await Task.Run(()=>(turn with{Scale=.96*.96,Degrees=6}).Time(start[precise],initial,raw.Width,raw.Height,default));
        check(earlierMasks.Count==step+2&&SameRaster(once,AllGrades[precise])&&
            start.Where(t=>t.Group!=name).SequenceEqual(AllGrades.Where(t=>t.Group!=name)),
            "two real group transforms match one equivalent transform in every proxy and full-resolution byte");
        var saved=keys.ForStorage();
        check(saved.Version==TimeKeys.MaskPoseVersion&&SameRaster(saved.Grades![precise],start[precise])&&
            saved.Grades[precise].Masks!.Values.All(m=>m.Mapping!=null),"v14 stores the original planes exactly once");
        bool rejected=false;
        try{TimeKeys.ValidateStored(saved with{Version=TimeKeys.MaskGroupVersion},current);}
        catch(InvalidDataException){rejected=true;}
        check(rejected,"old recipe cannot silently ignore raster mappings");
        var beforeCopy=AllGrades;
        await CopyTimeGroup(name);await timeSeekTask;
        var copied=AllGrades.Skip(beforeCopy.Length).FirstOrDefault(t=>t.Kind>=3);
        check(copied?.Masks!=null&&timeWarpGroup==copied.Group&&copied.Group!=name&&SameRaster(copied,once)&&
            copied.Masks.Values.All(m=>m.Pose!=null&&m.Basis!=null),"real group copy retains every raster source and pose "+TimeNotice.Text);
        JumpToMask(step+2);await timeSeekTask;
        ExitWarp(false);
        if(args.Length<=3)return;
        var ct=CancellationToken.None;
        var clean=current.Apply(raw,keys,mid);
        var source=cut.Source with{Keys=keys.Snapshot()};
        var json=Path.Combine(args[3],"Group-"+NewTimeName()+".json");
        var back=await Task.Run(()=>{source.Keys.Write(json);return TimeKeys.Read(json,current);});
        log.WriteLine(json);
        check(SameRaster(once,back.Grades![precise]),"reopened key file regenerates identical proxy and original coverage");
        var project=await Task.Run(()=>new EditProject([source],[new(source,cut.Start,cut.End)],new(true,false)).Save(args[3],ct));
        log.WriteLine(project);
        var read=(await Task.Run(()=>EditProject.Load(project,_=>{},ct))).Sources.Single();
        check(read.Keys.Grades![last].Group==name&&read.Keys.Grades[last-1].Hidden&&
            clean.Bgra.SequenceEqual((await new EditProxy().Read(read,mid,ct)).Bgra),"v14 editor group and transformed proxy exact");
        var inverse=turn with{Scale=1/(.96*.96),Degrees=-6};
        var restored=await Task.Run(()=>inverse.Time(read.Keys.Grades[precise].Duplicate("副本"),read.Keys,raw.Width,raw.Height,ct));
        check(SameRaster(restored,start[precise])&&restored.Masks!.Values.All(m=>m.Pose==null)&&
            SameRaster(read.Keys.Grades[precise],once),"inverse after reload and copy restores original pixels and leaves source intact");
        await Task.Run(()=>new MasterRender(current,read.Keys,mid,mid+1).Render(null,
            (_,image)=>VerifyPrecisionMaster(clean,image,true,check),log.WriteLine,ct));
    }
}
