using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckGroups32(Action<bool,string> check,string? photoPath=null,string? editPath=null)
    {
        CheckMaskGroupRendering(check);
        if(photoPath!=null)
        {
            SetWorkspace(Workbench.Photo);
            await OpenAsync(photoPath);
            await CheckPhotoMaskGroups(check);
        }
        if(editPath!=null)
        {
            SetWorkspace(Workbench.Edit);
            await OpenEditProject(editPath);await editSeekTask;await editThumbTask;
            var cut=film.Cuts.Single();
            await ReturnToTime(cut.Source,cut.Start+cut.Count/2);await timeStripTask;await timeSeekTask;
            await CheckTimeMaskGroups(check);
        }
    }

    static void CheckMaskGroupRendering(Action<bool,string> check)
    {
        const int w=32,h=24;
        const string group="晨光";
        var frame=new Frame(Enumerable.Repeat((byte)100,w*h*4).ToArray(),w,h,w,h,"",0);
        var rgba=Enumerable.Repeat((byte)100,w*h*8).ToArray();
        var matte=new SkyMask(2,2,[255,255,0,0],false,false,false);
        var point=GradePoint.Neutral with{X=.4f,Y=.4f,Ev=.65f,RadiusX=.6f,RadiusY=.6f};
        var photoSky=new PhotoAdjustment(1,2,point,Group:group);
        var photoGround=new PhotoAdjustment(2,1,point with{Y=.65f,Angle=180},Hidden:true,Group:group);
        var separate=new PhotoAdjustment(0,1,point with{Ev=-.2f});
        PhotoAdjustment[] shown=[..PhotoBases(),photoSky,separate,photoGround];
        PhotoAdjustment[] muted=[..PhotoBases(),photoSky with{GroupHidden=true},separate,photoGround with{GroupHidden=true}];
        PhotoAdjustment[] without=[..PhotoBases(),separate];
        var preview=PhotoPixels.Preview(frame,muted,matte,default);
        var master=PhotoPixels.Grade(rgba,w,h,muted,matte,default);
        check(preview.Bgra.SequenceEqual(PhotoPixels.Preview(frame,without,matte,default).Bgra)&&
            !preview.Bgra.SequenceEqual(PhotoPixels.Preview(frame,shown,matte,default).Bgra)&&
            master.Rgb16.SequenceEqual(PhotoPixels.Grade(rgba,w,h,without,matte,default).Rgb16)&&
            !master.Rgb16.SequenceEqual(PhotoPixels.Grade(rgba,w,h,shown,matte,default).Rgb16),
            "photo group visibility controls proxy and RGB16 grading");
        check(PhotoPixels.Overlay(frame,muted,matte,3,default).Bgra.SequenceEqual(
            PhotoPixels.Overlay(frame,shown,matte,3,default).Bgra),"photo group-hidden selection remains inspectable");

        var groupedPhoto=new PhotoRecipe(PhotoRecipe.GroupVersion,default,muted);
        var photoBack=JsonSerializer.Deserialize<PhotoRecipe>(JsonSerializer.Serialize(groupedPhoto))!.Validate();
        check(photoBack.Items[3] is {Group:group,GroupHidden:true,Hidden:false}&&
            photoBack.Items[5] is {Group:group,GroupHidden:true,Hidden:true}&&
            photoBack.Items[3].Copy().Group==group&&
            new PhotoRecipe(3,default,without).Validate().Items.All(t=>!t.IsHidden),
            "photo group metadata round-trips and legacy photo masks remain visible");
        check(Reject(()=> (groupedPhoto with{Version=PhotoRecipe.VisibilityVersion}).Validate())&&
            Reject(()=> (groupedPhoto with{Items=[..muted[..5],photoGround]}).Validate())&&
            Reject(()=> (groupedPhoto with{Items=[..muted[..5],photoGround with{Group=null,GroupHidden=true}]}).Validate()),
            "photo recipe rejects old-version groups, conflicting visibility and orphaned group state");

        var origin=new StackOrigin([],[],Enumerable.Repeat(h/2,w).ToArray(),0,[],[]);
        var current=new TimeClip("","mask-groups",w,h,1,0,1,1,origin.Boundary,["a","b","c"],new StackInput[3],null,origin);
        var empty=TimeKeys.Create(current.Id);
        var sky=GradeTrack.Create(1,2,0,point,0).Set(2,point with{Ev=.1f}) with{Group=group};
        var ground=GradeTrack.Create(2,1,0,photoGround.Point,0) with{Group=group,Hidden=true};
        var independent=GradeTrack.Create(0,1,0,separate.Point,0);
        var visible=empty.WithGrades([sky,independent,ground]);
        var hidden=empty.WithGrades([sky with{GroupHidden=true},independent,ground with{GroupHidden=true}]);
        var reduced=empty.WithGrades([independent]);
        const int mid=1;
        var expected=current.Apply(frame,reduced,mid);
        var timeHidden=current.Apply(frame,hidden,mid);
        var rgb16=new MasterRender(current,hidden,0,3).Grade(mid,w,h,0,rgba);
        check(timeHidden.Bgra.SequenceEqual(expected.Bgra)&&!timeHidden.Bgra.SequenceEqual(current.Apply(frame,visible,mid).Bgra)&&
            rgb16.Rgb16.SequenceEqual(new MasterRender(current,reduced,0,3).Grade(mid,w,h,0,rgba).Rgb16)&&
            !rgb16.Rgb16.SequenceEqual(new MasterRender(current,visible,0,3).Grade(mid,w,h,0,rgba).Rgb16),
            "time group visibility controls proxy and RGB16 grading");
        check(ProofMask.Render(current,visible,mid,5,w,h,default).SequenceEqual(
            ProofMask.Render(current,hidden,mid,5,w,h,default))&&
            !current.Apply(frame,hidden,mid,5).Bgra.SequenceEqual(timeHidden.Bgra),
            "time group-hidden selection remains inspectable");
        var stored=hidden.ForStorage();
        var loaded=TimeKeys.ValidateStored(JsonSerializer.Deserialize<TimeKeys>(JsonSerializer.Serialize(stored)),current);
        var restored=loaded.Grades!;
        check(stored.Version==TimeKeys.MaskGroupVersion&&loaded.Version==6&&
            restored.Select(t=>t.Id).SequenceEqual(new[]{sky.Id,independent.Id,ground.Id})&&
            restored[0] is {Group:group,GroupHidden:true,Hidden:false}&&
            restored[2] is {Group:group,GroupHidden:true,Hidden:true}&&
            restored[0].Duplicate("副本").GroupHidden&&
            current.Apply(frame,loaded,mid).Bgra.SequenceEqual(timeHidden.Bgra),
            "time groups and individual visibility round-trip with stable renderer order");
        check(Reject(()=>TimeKeys.ValidateStored(stored with{Version=TimeKeys.MaskMetadataVersion},current))&&
            Reject(()=>TimeKeys.Validate(hidden.WithGrades([sky,ground with{GroupHidden=true}]),current))&&
            Reject(()=>TimeKeys.Validate(hidden.WithGrades([sky with{Group=" 无效 "}]),current)),
            "time recipe rejects old-version groups, conflicting visibility and invalid group names");

        static bool Reject(Action load)
        {
            try{load();return false;}
            catch(InvalidDataException){return true;}
        }
    }

    async Task CheckPhotoMaskGroups(Action<bool,string> check)
    {
        var e=new RoutedEventArgs();
        PhotoGradePanel.IsExpanded=true;
        PhotoScopeClick(PhotoSky,e);
        AddPhotoMask(1);
        int sky=photoGradeSelected;
        PhotoScopeClick(PhotoGround,e);
        AddPhotoMask(2);
        int ground=photoGradeSelected;
        const string group="天地交界";
        MovePhotoMaskToGroup(sky,group,create:true);
        MovePhotoMaskToGroup(ground,group);
        TogglePhotoMask(sky);
        int step=maskUndo.Count;
        PhotoGradeOverlay.IsChecked=true;
        TogglePhotoMaskGroup(group);
        await photoGradeTask;
        check(photoGradeSelected==ground&&photoGradeItems[sky] is {Hidden:true,GroupHidden:true}&&
            photoGradeItems[ground] is {Hidden:false,GroupHidden:true}&&
            photoGradeRenderedOverlay==ground&&photoGradeMaskDisplay!=null,
            "photo shelf hides a cross-layer group in one edit and keeps coverage and selection");
        JumpPhotoHistory(step);
        check(photoGradeItems[sky].IsHidden&&!photoGradeItems[ground].IsHidden,"photo group undo preserves the individual eye");
        JumpPhotoHistory(step+1);
        MovePhotoMaskToGroup(ground,null);
        check(photoGradeItems[ground] is {Group:null,IsHidden:false}&&photoGradeItems[sky].IsHidden&&
            CapturePhoto().Version==PhotoRecipe.GroupVersion,"photo mask leaving a hidden group restores its individual state");
        await photoGradeTask;
    }

    async Task CheckTimeMaskGroups(Action<bool,string> check)
    {
        var e=new RoutedEventArgs();
        GradeTabClick(GradeLocal,e);
        SelectTimeLayer(1);
        GradeAdd(GradeLinear,e);
        int sky=AllGrades.Length-1;
        SelectTimeLayer(3);
        GradeAdd(GradeRadial,e);
        int ground=AllGrades.Length-1;
        await timeSeekTask;
        var order=AllGrades.Select(t=>t.Id).ToArray();
        const string group="天地交界";
        MoveTimeMaskToGroup(sky,group,create:true);
        MoveTimeMaskToGroup(ground,group);
        ToggleMaskRow(sky);
        int step=earlierMasks.Count;
        overlayTime=true;
        ToggleTimeMaskGroup(group);
        await timeSeekTask;
        check(LocalGrade?.Id==order[ground]&&overlayTime&&AllGrades[sky] is {Hidden:true,GroupHidden:true}&&
            AllGrades[ground] is {Hidden:false,GroupHidden:true}&&AllGrades.Select(t=>t.Id).SequenceEqual(order),
            "time shelf hides a cross-layer group in one edit with stable selection and renderer order");
        JumpToMask(step);
        check(AllGrades[sky].IsHidden&&!AllGrades[ground].IsHidden,"time group undo preserves the individual eye");
        JumpToMask(step+1);
        MoveTimeMaskToGroup(ground,null);
        check(AllGrades[ground] is {Group:null,IsHidden:false}&&AllGrades[sky].IsHidden&&
            keys.ForStorage().Version==TimeKeys.MaskGroupVersion,"time mask leaving a hidden group restores its individual state");
        await timeSeekTask;
    }
}
