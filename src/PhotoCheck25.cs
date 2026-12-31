using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static async Task CheckWidePen(Action<bool,string> check)
    {
        var result=await Task.Run(()=>
        {
            const int w=8280,h=5512,x=w/2,y=h/2,wall=x+1972;
            var probe=new Frame(new byte[w*h*4],w,h,w,h,"",0);
            var guide=new PhotoGuide(new byte[w*h*8],w,h);
            Array.Fill(guide.Pixels,(byte)128);
            for(int row=0;row<h;row++)guide.Pixels.AsSpan((row*w+wall)*8,6).Clear();
            var sky=new SkyMask(2,2,[255,255,255,255],true,false,false);
            var brush=new PhotoPart(1,6,PhotoNeutral,.5f,[.5f,.5f],new(Color:guide.Pick(.5,.5)));
            PhotoAdjustment[] items=[..PhotoBases(),new(1,3,PhotoNeutral,Parts:[brush])];
            var wide=brush with{Path=[0,0,1,1]};
            var excess=items.ToArray();
            excess[3]=items[3] with{Parts=Enumerable.Repeat(wide,512).ToArray()};
            bool rejected=false;
            try{PhotoPart.Pack(excess,w,h);}catch(InvalidDataException){rejected=true;}
            if(!rejected)throw new InvalidDataException("Missing edge brush memory check");
            var timer=System.Diagnostics.Stopwatch.StartNew();
            var tint=GradeRender.PhotoOverlay(probe,items,sky,3,default,new(guide,false));
            int Red(int col)=>tint.Bgra[(y*w+col)*4+2];
            return (ok:Red(wall-1)>0&&Red(wall)==0&&Red(wall+1)==0,ms:timer.ElapsedMilliseconds);
        });
        check(result.ok,$"8280 x 5512 brush memory limit, 2756 px radius, one-pixel barrier, {result.ms} ms");
    }

    async Task CheckPhotoManagement(Action<bool,string> check)
    {
        int duplicate=photoGradeSelected;
        int previous=maskUndo.Count;
        var before=PhotoItem;
        SelectPhotoMask(4);
        check(photoGradeSelected==4&&PhotoParent==2&&PhotoGradeList.SelectedIndex==1,
            "mask shelf selects a mask in another parent layer");
        TogglePhotoMask(duplicate);
        check(photoGradeSelected==4&&photoGradeItems[duplicate].Hidden&&photoGradeItems[3].Hidden==false,
            "toggle another mask without changing selection");
        SelectPhotoMask(duplicate);
        PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;
        check(PhotoItem.Hidden&&PhotoItem.Point==before.Point&&PhotoItem.Parts==before.Parts&&
            photoGradeRenderedOverlay==duplicate&&photoGradeMaskDisplay!=null,"hidden mask keeps geometry and remains inspectable");
        TogglePhotoMask(duplicate);
        int latest=maskUndo.Count;
        var labels=PhotoHistoryLabels();
        check(latest==previous+2&&labels[latest-1]=="隐藏 · 天空副本"&&labels[latest]=="显示 · 天空副本",
            "list records the names of visibility edits");
        JumpPhotoHistory(previous);
        check(!photoGradeItems[duplicate].Hidden&&maskRedo.Count==2,"jump over two edits in one action");
        JumpPhotoHistory(previous+1);
        check(photoGradeItems[duplicate].Hidden&&maskRedo.Count==1,"jump forward to hidden state");
        SetPhotoGradePoint(PhotoPoint with{Ev=before.Point.Ev+.03f});
        check(photoGradeItems[duplicate].Hidden&&maskRedo.Count==0&&photoGradeItems[duplicate].Point.Ev==before.Point.Ev+.03f,
            "editing a hidden mask preserves visibility and discards future history");
        await photoGradeTask;

        const int w=32,h=24;
        var frame=new Frame(Enumerable.Repeat((byte)100,w*h*4).ToArray(),w,h,w,h,"",0);
        var rgba=Enumerable.Repeat((byte)100,w*h*8).ToArray();
        var sky=new SkyMask(2,2,[255,255,255,255],true,false,false);
        var linear=new PhotoAdjustment(1,1,PhotoNeutral with{Ev=.5f},
            Parts:[new(2,2,PhotoNeutral with{RadiusX=.05f,RadiusY=.05f},0,[])]);
        var extra=new PhotoAdjustment(1,2,PhotoNeutral with{Ev=-1});
        PhotoAdjustment[] visible=[..PhotoBases(),linear];
        PhotoAdjustment[] both=[..PhotoBases(),extra,linear];
        PhotoAdjustment[] mixed=[..PhotoBases(),extra with{Hidden=true},linear];
        var expected=PhotoPixels.Preview(frame,visible,sky,default);
        var hidden=PhotoPixels.Preview(frame,mixed,sky,default);
        var shown=PhotoPixels.Preview(frame,both,sky,default);
        check(expected.Bgra.SequenceEqual(hidden.Bgra)&&!shown.Bgra.SequenceEqual(hidden.Bgra),
            "quick preview applies exactly the visible adjustments");
        var expectedMaster=PhotoPixels.Grade(rgba,w,h,visible,sky,default);
        var hiddenMaster=PhotoPixels.Grade(rgba,w,h,mixed,sky,default);
        check(expectedMaster.Rgb16.SequenceEqual(hiddenMaster.Rgb16)&&
            !PhotoPixels.Grade(rgba,w,h,both,sky,default).Rgb16.SequenceEqual(hiddenMaster.Rgb16),
            "16-bit output applies exactly the visible adjustments");
        var tint=PhotoPixels.Overlay(frame,mixed,sky,3,default);
        check(tint.Bgra.SequenceEqual(PhotoPixels.Overlay(frame,both,sky,3,default).Bgra)&&
            !tint.Bgra.SequenceEqual(frame.Bgra),"hiding an adjustment preserves its coverage");
        bool rejected=false;
        try{new PhotoRecipe(3,default,mixed).Validate();}catch(InvalidDataException){rejected=true;}
        check(rejected&&CapturePhoto().Version==PhotoRecipe.VisibilityVersion,"hidden masks require a version that supports visibility");
    }

    async Task CheckPreciseMasks(string name,Action<bool,string> check)
    {
        var e=new RoutedEventArgs();
        Point At(double x,double y)=>new(photoRect.Left+x*photoRect.Width,photoRect.Top+y*photoRect.Height);
        PhotoScopeClick(PhotoSky,e);
        PhotoRefineEdge.IsChecked=true;
        RefinePhotoClick(this,e);
        MaskHistory(false);
        check(!photoRefine,"undo edge refinement");
        MaskHistory(true);
        check(photoRefine&&PhotoRefineEdge.IsChecked==true,"redo edge refinement");
        AddPhotoRange(1,4,true);
        Draw();
        PickPhotoClick(this,e);PickPhotoColor(At(.47,.28));
        var probe=photoGuide!.Pick(.47,.28);
        var luma=PhotoComponent!.Selection!;
        check(!photoPicking&&luma.Low<=probe.Light&&luma.High>=probe.Light,"pick neutral luminance on canvas");
        PhotoRangeHigh.Value=12;PhotoRangeLow.Value=18;
        check(PhotoComponent.Selection!.Low==PhotoComponent.Selection.High,"crossed endpoints remain ordered");
        PhotoRangeLow.Value=0;PhotoRangeHigh.Value=84;PhotoRangeSoft.Value=3;
        ComposePhoto(3,5);
        PickPhotoColor(At(.47,.28));
        PhotoTolerance.Value=8.5;
        check(!photoPicking&&PhotoComponent is {Op:3,Kind:5,Selection:{Tolerance:.085f}}&&
            PhotoComponent.Selection.Color==probe,"sample neutral RGB and intersect color with luminance");
        RenamePhotoMask("天空取色");
        SetPhotoGradePoint(PhotoPoint with{Ev=.36f});
        PhotoEdgePen.IsChecked=true;EdgePenClick(this,e);
        SetPhotoTool(2);
        photoPointer=500;BeginPhotoGesture(At(.43,.29),-1,false);
        UpdatePhotoGesture(At(.57,.3),false);CommitPhotoGesture();
        check(PhotoComponent is {Kind:6,Op:2,Path.Length:4}&&PhotoComponent.Selection!.Color==photoGuide.Pick(.43,.29),
            "edge brush subtracts with first-point sample");
        SetPhotoTool(0);SetPhotoPart(1);
        var source=PhotoItem;
        DuplicatePhotoClick(this,e);
        RenamePhotoMask("天空副本");InvertPhotoClick(this,e);
        PhotoTolerance.Value=11;
        check(PhotoItem.Inverted&&PhotoItem.Name=="天空副本"&&!source.Inverted&&source.Name=="天空取色"&&
            source.Parts![1].Selection!.Tolerance==.085f&&source.Parts[2].Path!=PhotoComponents[2].Path&&
            PhotoComponent!.Selection!.Tolerance==.11f,"rename, invert and change duplicate independently");
        MaskHistory(false);MaskHistory(false);
        check(!PhotoItem.Inverted&&PhotoComponent!.Selection!.Tolerance==.085f,"undo duplicate edits");
        MaskHistory(true);MaskHistory(true);
        check(PhotoItem.Inverted&&PhotoComponent!.Selection!.Tolerance==.11f,"redo duplicate edits");
        var bad=PhotoComponent! with{Selection=new(Low:.8f,High:.3f)};
        check(!bad.Valid&&!(bad with{Selection=new(Tolerance:float.NaN)}).Valid,"invalid ranges rejected");
        SetPhotoGradePoint(PhotoPoint with{Ev=-.1f});
        await photoGradeTask;
        check(photoGradeMaskDisplay!=null&&photoGradeRenderedOverlay==photoGradeSelected,"combined precision overlay");
        PhotoGradePanel.StartBringIntoView();
        await Task.Delay(360);
        await Snapshot("range-"+name+".png");
        await CheckPhotoManagement(check);
        PhotoGradeOverlay.IsChecked=false;
        await photoGradeTask;
        PhotoGradePanel.StartBringIntoView();
        await Task.Delay(360);
        await Snapshot("masks31-photo.png");
    }
}
