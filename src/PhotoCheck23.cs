using Microsoft.UI.Xaml;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckPhoto23(string[] args,StreamWriter log,Action<bool,string> check)
    {
        string name=Path.GetFileNameWithoutExtension(args[1]);
        string prefix=Path.Combine(args[2],name+"_"+NewTimeName());
        var ct=CancellationToken.None;
        if(args.Contains("--wide"))await CheckWidePen(check);
        await OpenAsync(args[1]);
        var matte=photoMatte!;
        check(developed!=null&&photoFullBase==null&&matte!=null&&PhotoExport.IsEnabled,"quick grade and automatic mask");
        PhotoGradePanel.IsExpanded=true;
        PhotoScopeClick(PhotoSky,new RoutedEventArgs());
        PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;
        check(photoGradeRenderedOverlay==1&&photoGradeMaskDisplay!=null&&!HasPhotoGrade,"neutral sky overlay");
        log.WriteLine($"Sky {matte!.Sky.Count(x=>x==255)*100.0/matte.Sky.Length:F2}% {PhotoSkyNote.Text}");
        await Task.Delay(180);
        PhotoGradePanel.StartBringIntoView();
        await Task.Delay(350);
        await Snapshot("sky-"+name+".png");
        PhotoGradeOverlay.IsChecked=false;
        PhotoLayerEv.Value=.35;
        SetPhotoTone(20,.36f);
        AddPhotoMask(1);
        SetPhotoGradePoint(PhotoNeutral with{Ev=.28f,Y=.65f});
        PhotoScopeClick(PhotoGround,new RoutedEventArgs());
        PhotoLayerEv.Value=.55;
        SetPhotoTone(1,.12f);
        AddPhotoMask(2);
        SetPhotoGradePoint(PhotoNeutral with{Ev=-.25f,Y=.8f});
        await photoGradeTask;
        check(photoGradeItems[1].Point.Ev==.35f&&photoGradeItems[2].Point.Ev==.55f&&
            photoGradeItems[3].Parent==1&&photoGradeItems[4].Parent==2,"independent sky and ground masks");
        if(args[0]=="--photo24")
        {
            await CheckMaskEditing(name,check);
            matte=photoMatte!;
            if(args.Length>3&&args[3].EndsWith(".tcphoto"))
                check(PhotoRecipe.Read(args[3]).Version==1,"V23 recipe compatibility");
        }
        if(args[0]=="--photo25")
        {
            await CheckPreciseMasks(name,check);
            if(args.Contains("--masks-only"))return;
            if(args.Length>3&&args[3].EndsWith(".tcphoto"))
                check(PhotoRecipe.Read(args[3]).Version==2,"V24 recipe compatibility");
        }
        updating=true;Exposure.Value=.2;White.SelectedIndex=1;Temperature.Value=4600;Contrast.Value=6;updating=false;
        CopyPhotoRecipe(this,new RoutedEventArgs());
        string file=prefix+".tcphoto";
        copiedPhoto!.Save(file);
        var restored=PhotoRecipe.Read(file);
        bool rejected=false;
        try{(restored with{Version=95}).Validate();}catch(InvalidDataException){rejected=true;}
        check(rejected&&copiedPhoto.Items[1].Tones!=photoGradeItems[1].Tones,"version guard and independent copy");
        ResetControls();ResetPhotoGrade(false);
        if(args[0]=="--photo24")
        {
            await OpenAsync(args[1]);
            check(photoMatte?.Corrected==false&&restored.Boundary?.Identity==photoIdentity,"reopened photo matches original neutral signature");
        }
        if(args[0]=="--photo25")await OpenAsync(args[1]);
        await ApplyPhoto(restored);
        if(args[0]=="--photo25")
            check(photoRefine&&photoGradeItems[^1].Inverted&&photoGradeItems[^1].Hidden&&photoGradeItems[^1].Name=="天空副本"&&
                restored.Version==PhotoRecipe.VisibilityVersion&&photoGuide==photoNeutral&&photoGuide!=null,
                "neutral guide and named hidden inverted mask restored after basic edits");
        check(CurrentRecipe==restored.Basic&&matte.Sky.SequenceEqual(photoMatte!.Sky)&&
            PhotoPart.Pack(photoGradeItems.ToArray()).SequenceEqual(PhotoPart.Pack(copiedPhoto.Items))&&
            GradeRender.PackPhoto(photoGradeItems.ToArray()).SequenceEqual(GradeRender.PackPhoto(copiedPhoto.Items)),
            "recipe roundtrip with unchanged sky boundary");
        matte=photoMatte!;
        string target=prefix+".tif";
        bool direct=args.Contains("--direct");
        var center=new Windows.Foundation.Point(View.ActualWidth/2,View.ActualHeight/2);
        if(direct)await ExportPhoto(target);
        var zoomRequest=NativeZoomAsync(center);
        if(!direct)await NativeZoomAsync(center);
        await zoomRequest;
        var image=photoMaster!;
        check(NativeScale&&Math.Abs(Scale*Dpi-1)<.001&&photoFullBase!=null&&image!=null&&
            photoGradeDisplay?.Width==image.Width&&photoGradeDisplay.Height==image.Height&&
            ReferenceEquals(ImageA.Source,photoGradeDisplay.Bitmap)&&ReferenceEquals(matte,photoMatte),
            $"original grade 1:1 {image?.Width} x {image?.Height}");
        var exact=report;
        await Snapshot("detail-"+name+".png");
        PhotoScopeClick(PhotoSky,new RoutedEventArgs());
        PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;
        check(photoGradeMaskDisplay!=null&&ReferenceEquals(image,photoMaster),"exact overlay preserves master");
        var weights=CurrentPhotoRef?.Weights(matte,image!.Width,image.Height,ct)??matte.PhotoWeights(image!.Width,image.Height,ct);
        if(args[0]=="--photo25")
        {
            var coarse=matte.PhotoWeights(image.Width,image.Height,ct);
            int changedEdge=0;
            for(int i=0;i<weights.Length;i++)if(weights[i]!=coarse[i])changedEdge++;
            check(photoGuide!.Precise&&photoGuide.Pixels!=photoFullBase&&changedEdge>0,
                $"independent 16-bit neutral guide, {changedEdge} refined pixels");
        }
        using(var overlay=photoGradeMaskDisplay!.PixelBuffer.AsStream())
        using(var clean=photoGradeDisplay!.Bitmap.PixelBuffer.AsStream())
        {
            int checkedLand=0,changedLand=0,changedSky=0;
            var tinted=new byte[image.Width*4];
            var originalRow=new byte[tinted.Length];
            for(int y=0;y<image.Height;y++)
            {
                overlay.ReadExactly(tinted);clean.ReadExactly(originalRow);
                for(int x=0;x<image.Width;x++)
                {
                    int j=x*4;
                    bool diff=tinted[j]!=originalRow[j]||tinted[j+1]!=originalRow[j+1]||tinted[j+2]!=originalRow[j+2];
                    if(weights[y*image.Width+x]==0){checkedLand++;if(diff)changedLand++;}
                    else if(diff)changedSky++;
                }
            }
            check(changedLand==0,$"sky overlay leaves {checkedLand} ground pixels unchanged, {changedSky} tinted sky pixels");
        }
        if(!direct)await ExportPhoto(target);
        PhotoGradeOverlay.IsChecked=false;
        await photoGradeTask;
        check(ReferenceEquals(photoMaster,image)&&report==exact,"TIFF uses the accepted master without re-developing");
        log.WriteLine(target);
        await using(var input=File.OpenRead(target))
        {
            var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,input.AsRandomAccessStream());
            check(decoder.PixelWidth==image!.Width&&decoder.PixelHeight==image.Height&&
                decoder.BitmapPixelFormat==BitmapPixelFormat.Rgba16,$"TIFF {decoder.BitmapPixelFormat} {input.Length} bytes");
            var rgba=await TiffPixels.Read(decoder,true,ct);
            using var pixels=photoGradeDisplay!.Bitmap.PixelBuffer.AsStream();
            var row=new byte[image.Width*4];
            long delta=0,displayDelta=0,extra=0,baseExtra=0;
            for(int y=0;y<image.Height;y++)
            {
                pixels.ReadExactly(row);
                for(int x=0;x<image.Width;x++)
                for(int c=0;c<3;c++)
                {
                    int i=y*image.Width+x;
                    int a=i*8+c*2,b=i*6+c*2;
                    int value=rgba[a]+256*rgba[a+1];
                    if(image.Rgb16[b]+256*image.Rgb16[b+1]!=value)delta++;
                    if(row[x*4+2-c]!=(value+128)/257)displayDelta++;
                    if(rgba[a]!=rgba[a+1])extra++;
                    if(photoFullBase![a]!=photoFullBase[a+1])baseExtra++;
                }
            }
            check(delta==0&&displayDelta==0,$"{image.Width*image.Height*3} RGB samples, mismatches master {delta}, preview {displayDelta}");
            check(extra>0&&baseExtra>0,$"sub-8-bit steps preserved, base {baseExtra}, output {extra}");
        }
        SetPhotoTone(21,.2f);
        CancelPhotoGrade();
        await photoGradeTask;
        check(!NativeScale&&photoMaster==null,"cancelled edit cannot reuse old master");
        await OpenAsync(target);
        var next=photoMatte;
        await ApplyPhoto(copiedPhoto);
        check(!ReferenceEquals(next,matte)&&ReferenceEquals(next,photoMatte)&&next!=null&&
            CurrentRecipe==restored.Basic&&photoGradeDisplay!=null&&!photoGradeDirty,"paste uses new TIFF target's mask");
        if(args.Contains("--lazy"))
        {
            ResetPhotoGrade(false);
            await EnsurePhotoPrecision(viewRevision,ct);
            check(photoGuide==photoNeutral&&photoGuide?.Precise==false,"basic-only grade skips native neutral buffer");
            AddPhotoRange(1,4,true);
            await photoGradeTask;
            check(photoGuide?.Precise==true&&photoGradeMaskDisplay!=null&&!photoGradeDirty,"first guided edit at native zoom acquires neutral source");
        }
    }
}
