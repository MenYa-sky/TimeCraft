using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckMappedPixels(Action<bool,string> check)
    {
        const int w=32,h=16;
        var gray=Enumerable.Repeat((byte)90,w*h*4).ToArray();
        var source=new Frame(gray,w,h,w,h,"",0);
        var rgba=Enumerable.Repeat((byte)90,w*h*8).ToArray();
        var matte=new SkyMask(2,2,[255,255,0,0],false,false,false);
        var guide=new byte[gray.Length];
        for(int y=0;y<h;y++)guide.AsSpan((y*w+4)*4,3).Fill(255);
        var reference=new PhotoReference(new PhotoGuide(guide,w,h),false);
        foreach(int kind in new[]{4,5})
        {
            var selection=new PhotoSelection(.9f,1,0,new(1,1,1),.01f);
            var part=new PhotoPart(1,kind,PhotoNeutral,0,[],selection);
            var baseMask=new PhotoAdjustment(1,3,PhotoNeutral with{Ev=1},Parts:[part]);
            var mapped=new MaskTransform(.5,.5,.25,0,1,0).Photo(baseMask,w,h);
            PhotoAdjustment[] items=[..PhotoBases(),mapped];
            var proxy=PhotoPixels.Preview(source,items,matte,default,reference);
            var overlay=PhotoPixels.Overlay(source,items,matte,3,default,reference,2);
            var master=PhotoPixels.Grade(rgba,w,h,items,matte,default,reference);
            int from=w*3+4,to=from+8,land=w*13+12;
            check(overlay.Bgra[4*to]==255&&overlay.Bgra[4*from]==0&&overlay.Bgra[4*land]==0&&
                proxy.Bgra[4*to]>90&&proxy.Bgra[4*from]==90&&proxy.Bgra[4*land]==90&&
                master.Rgb16[6*to+1]>90&&master.Rgb16[6*from+1]==90&&master.Rgb16[6*land+1]==90,
                $"mapped range {kind} neutral sample, parent clipping, preview and RGB16");
        }
    }

    async Task CheckCanvas32(string[] args,StreamWriter log,Action<bool,string> check)
    {
        MaskTransformCheck.Check(check);
        CheckMappedPixels(check);
        MaskEngineCheck.Check(check);
        var rect=new Rect(0,0,800,400);
        var center=new Point(.5,.5);
        var move=MaskSurface.Delta(rect,center,0,new(400,200),new(480,204),true);
        var rotate=MaskSurface.Delta(rect,center,2,new(400,100),new(490,198),true);
        var zoom=MaskSurface.Delta(rect,center,1,new(460,200),new(490,200),false);
        check(Math.Abs(move.Dx-.1)<1e-6&&move.Dy==0&&zoom.Scale==1.5&&rotate.Degrees==90,
            "canvas handles: axis lock, zoom and angle snapping");
        await CheckGroups32(check,args[1]);
        var e=new RoutedEventArgs();
        MovePhotoMaskToGroup(4,"天地交界");
        TogglePhotoMaskGroup("天地交界");
        PhotoWarp.IsChecked=true;CanvasToolClick(PhotoWarp,e);
        PhotoLook.SelectedIndex=1;
        await photoGradeTask;
        var start=maskUndo.Count;
        var item=PhotoItem;
        await TransformPhoto(new(.5,.76,.06,-.05,.85,15));await photoGradeTask;
        check(PhotoItem.Group==item.Group&&PhotoItem.Point.X>.55&&PhotoItem.Point.Angle==15&&maskUndo.Count==start+1,
            "photo transform is one undoable group member edit");
        MaskHistory(false);check(PhotoItem==item,"photo undo restores shape");
        MaskHistory(true);await photoGradeTask;
        photoSurface.Hover(3);await photoSurface.Sampling;
        check(photoSurface.Highlighted&&photoSurface.PinCount==2&&photoGradeSelected==4,"photo hover over hidden sibling does not select");
        photoSurface.Hover(-1);
        check(!photoSurface.Highlighted&&maskUndo.Count==start+1,"photo hover leaves no overlay or history");
        PhotoGradePanel.StartBringIntoView();await Task.Delay(360);
        await Snapshot("canvas32-photo.png");
        check(photoSurface.HandlesReachable(),"photo center, scale and rotation hit testing");
        ExitWarp(true);
        AddPhotoRange(1,4,true);
        await TransformPhoto(new(.5,.5,.02,-.02,.97,7));
        PhotoLook.SelectedIndex=2;await photoGradeTask;
        var stored=CapturePhoto().Validate();
        check(stored.Version==5&&stored.Items[^1].Parts![0].Mapping!=null&&photoGradeMaskDisplay!=null,
            "mapped range preview and v5 photo recipe");
        if(args.Length>3)
        {
            var path=Path.Combine(args[3],"Canvas-"+NewTimeName()+".tcphoto");
            stored.Save(path);log.WriteLine(path);
            var back=PhotoRecipe.Read(path);
            check(back.Items[^1].Parts![0].Mapping==stored.Items[^1].Parts![0].Mapping&&back.Items[3].Group=="天地交界",
                "range and group survive photo reload");
        }
        PhotoGradeOverlay.IsChecked=false;await photoGradeTask;
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[2]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int mid=cut.Start+cut.Count/2;
        await ReturnToTime(cut.Source,mid);await timeStripTask;await timeSeekTask;
        GradeTabClick(GradeLocal,e);SelectTimeLayer(0);await timeSeekTask;
        check(LocalGrade==null&&timeSurface.PinCount>0,"pins from other layers on empty global scope");
        timeSurface.Hover(Array.FindIndex(AllGrades,t=>t.Kind!=0));await timeSurface.Sampling;
        check(timeSurface.Highlighted&&LocalGrade==null,"hover before selecting a mask");
        timeSurface.Hover(-1);
        await CheckTimeMaskGroups(check);
        int last=AllGrades.Length-1;
        MoveTimeMaskToGroup(last,"天地交界");ToggleTimeMaskGroup("天地交界");await timeSeekTask;
        TimeWarp.IsChecked=true;CanvasToolClick(TimeWarp,e);
        TimeLook.SelectedIndex=3;await timeSeekTask;
        var track=LocalGrade!;
        int step=earlierMasks.Count;
        await TransformTime(new(.5,.78,.05,-.06,1.15,-15));await timeSeekTask;
        check(LocalGrade!.Keys.Values.All(p=>p.Angle==-15)&&LocalGrade.Id==track.Id&&earlierMasks.Count==step+1,
            "time warp changes all animated shape keys in one edit "+TimeNotice.Text);
        timeSurface.Hover(last-1);await timeSurface.Sampling;
        check(timeSurface.Highlighted&&timeSurface.PinCount==AllGrades.Count(t=>t.Kind!=0)&&LocalGrade.Id==track.Id,
            "time hover keeps active track and frame");
        timeSurface.Hover(-1);
        GradeMasks.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=0});
        await Task.Delay(420);await Snapshot("canvas32-time.png");
        check(timeSurface.HandlesReachable(),"time center, scale and rotation hit testing");
        ExitWarp(false);await Task.Delay(120);
        check(timeHandleLayer.Children.Count>0&&GradeCanvas.Visibility==Visibility.Visible,"independent per-key gradient handles");
        TimeWarp.IsChecked=true;CanvasToolClick(TimeWarp,e);await timeSeekTask;
        int precise=Array.FindIndex(AllGrades,t=>t.Kind>=3&&t.Parent==1);
        SelectMaskRow(precise);await timeSeekTask;
        TimeLook.SelectedIndex=2;await timeSeekTask;
        var old=LocalGrade!;
        step=earlierMasks.Count;
        await TransformTime(new(.5,.5,.005,.005,.99,1));await timeSeekTask;
        var updated=LocalGrade!;
        check(old.Masks!.Keys.SequenceEqual(updated.Masks!.Keys)&&updated.Masks.Values.All(m=>m.Detail!=null)&&
            updated.Masks.Values[0].Detail!.Digest!=old.Masks.Values[0].Detail!.Digest,"transform precise key planes "+TimeNotice.Text);
        await Snapshot("canvas32-coverage.png");
        JumpToMask(step);check(LocalGrade==old,"restore original detail");
        JumpToMask(step+1);await timeSeekTask;
        check(LocalGrade==updated,"restore transformed detail");
        var current=clip!;var raw=timeBase!;
        var clean=current.Apply(raw,keys,mid);
        foreach(int mode in new[]{1,2,3})
        {
            var inspect=InspectTime(current,raw,keys,mid,100*mode+5+precise);
            check(!inspect.Bgra.SequenceEqual(clean.Bgra)&&inspect.Bgra.Length==clean.Bgra.Length,"independent inspection "+mode);
        }
        check(clean.Bgra.SequenceEqual(current.Apply(raw,keys,mid).Bgra),"inspection leaves graded image unchanged");
        if(args.Length>3)
        {
            var ct=CancellationToken.None;
            var source=cut.Source with{Keys=keys.Snapshot()};
            var path=await Task.Run(()=>new EditProject([source],[new(source,cut.Start,cut.End)],new(true,false)).Save(args[3],ct));
            log.WriteLine(path);
            var read=(await Task.Run(()=>EditProject.Load(path,_=>{},ct))).Sources.Single();
            check(read.Keys.Grades![last].Group=="天地交界"&&read.Keys.Grades[last-1].IsHidden&&
                clean.Bgra.SequenceEqual((await new EditProxy().Read(read,mid,ct)).Bgra),"v14 editor group and transformed proxy exact");
            await Task.Run(()=>new MasterRender(current,read.Keys,mid,mid+1).Render(null,
                (_,image)=>VerifyPrecisionMaster(clean,image,true,check),log.WriteLine,ct));
        }
    }
}
