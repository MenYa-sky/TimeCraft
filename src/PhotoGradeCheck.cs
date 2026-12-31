using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckPhotoGrade(string path,StreamWriter log,Action<bool,string> check)
    {
        static bool Different(Display a,Display b)=>!a.Bins.SelectMany(row=>row).SequenceEqual(b.Bins.SelectMany(row=>row));
        await OpenAsync(path);
        check(developed!=null && photoGradeSource!=null && PhotoGradePanel.IsEnabled &&
            photoGradeItems.Count==3 && !HasPhotoGrade,"photo opens with neutral advanced grading");
        PhotoGradePanel.IsExpanded=true;
        PhotoScopeClick(PhotoSky,new RoutedEventArgs());
        PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;
        await Task.Delay(160);
        await Snapshot("photo-sky.png");
        PhotoScopeClick(PhotoAll,new RoutedEventArgs());
        await photoGradeTask;
        check(!HasPhotoGrade&&photoGradeDisplay==null,"neutral overlay returns to the basic preview");
        var basic=developed!;
        var first=report;
        SetPhotoTone(7,210);
        check(!HasPhotoGrade&&photoGradeDisplay==null&&photoGradeItems[0].Tones?[7]==210,
            "unsaturated hue is stored without activating proxy");
        SetPhotoTone(7,0);
        photoGradeInspector.SelectTone(1);
        await Task.Delay(200);
        ToneSlider(photoGradeInspector,"阴影").Value=.16;
        await photoGradeTask;
        check(HasPhotoGrade&&photoGradeDisplay is {} tone&&Different(tone,basic)&&
            photoGradeItems[0].Tones?[1]==.16f,"standalone shadows on neutral photo");
        var neutral=GradePoint.Neutral;
        var curves=(float[])neutral.Curves.Clone();
        curves[1]=.52f;
        curves[2]=.70f;
        curves[3]=.88f;
        var bands=(float[])neutral.Hsl.Clone();
        bands[0]=24;
        bands[1]=.35f;
        SetPhotoGradePoint(neutral with{Curves=curves,Hsl=bands});
        await photoGradeTask;
        var global=photoGradeDisplay!;
        check(global!=null && Different(global,basic) && ImageA.Source==global.Bitmap &&
            GpuPanel.Opacity==0 && report==first,"photo curve and HSL reuse the developed frame");
        check(global!.Bins.All(histogram=>histogram.Sum()>0),"photo grade histogram");
        Switch(Layer.Original);
        check(ImageA.Source==original!.Bitmap && report==first,"photo grade original comparison");
        if(ProportionsAgree)
        {
            Switch(Layer.Split);
            check(ImageA.Source==original.Bitmap && ImageB.Source==global.Bitmap &&
                Seam.Visibility==Visibility.Visible,"photo grade split comparison");
        }
        Switch(Layer.Developed);
        check(!NativeScale,"quick grade is identified as a preview");

        check(photoGradeItems[0].Tones?[1]==.16f,"curve edits retain photo tone");
        photoGradeInspector.SelectTone(-1);
        AddPhotoMask(1);
        SetPhotoGradePoint(neutral with{Ev=.8f,Angle=12});
        AddPhotoMask(2);
        SetPhotoGradePoint(neutral with{Ev=-1.25f,X=.4f,Y=.6f});
        photoGradeInspector.SelectTone(16);
        ToneSlider(photoGradeInspector,"色温").Value=-.18;
        ToneSlider(photoGradeInspector,"色调").Value=.12;
        photoGradeInspector.SelectTone(20);
        ToneSlider(photoGradeInspector,"纹理").Value=.1;
        ToneSlider(photoGradeInspector,"锐化").Value=.14;
        ToneSlider(photoGradeInspector,"明度降噪").Value=.51;
        ToneSlider(photoGradeInspector,"颜色降噪").Value=.64;
        await photoGradeTask;
        check(photoGradeItems[4].Tones!.AsSpan(16).SequenceEqual(new float[]{-.18f,.12f,.1f,.14f,.51f,.64f})&&
            photoGradeItems[3].Tones==null&&photoGradeDisplay!=null,"photo WB and detail are independent per mask");
        photoGradeInspector.SelectTone(7);
        SetPhotoTone(7,220);SetPhotoTone(8,.10f);SetPhotoTone(5,.15f);
        check(photoGradeItems[4].Tones?[7]==220&&photoGradeItems[3].Tones==null&&
            photoGradeItems[0].Tones?[1]==.16f,"isolated photo mask color grade and clarity");
        await photoGradeTask;
        RefreshPhotoGradeSelection();
        check(Backend.Text.Contains("CPU"),"advanced preview identifies the CPU renderer");
        await Task.Delay(150);
        PhotoGradePanel.StartBringIntoView();
        await Task.Delay(400);
        await Snapshot("photo-grade.png");
        var locals=photoGradeDisplay!;
        check(locals!=null && Different(locals,global) && report==first &&
            photoGradeItems.Select(item=>item.Kind).SequenceEqual(new[]{0,0,0,1,2}),"linear and radial masks combine");
        PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;
        check(photoGradeMaskDisplay!=null && ImageA.Source==photoGradeMaskDisplay &&
            ReferenceEquals(locals,photoGradeDisplay) && photoGradeRenderedOverlay==4,"overlay preserves the clean grade and histogram");
        PhotoGradeList.SelectedIndex=1;
        await photoGradeTask;
        check(photoGradeRenderedOverlay==3 && report==first&&
            ToneSlider(photoGradeInspector,"阴影 色相").Value==0,"overlay follows the selected mask");
        RemovePhotoMask(this,new RoutedEventArgs());
        await photoGradeTask;
        check(photoGradeItems.Count==4 && photoGradeItems[3].Kind==2 &&
            photoGradeRenderedOverlay==3,"removing a mask updates the overlay index");
        PhotoGradeOverlay.IsChecked=false;
        await photoGradeTask;

        var accepted=photoGradeDisplay;
        SetPhotoGradePoint(neutral with{Ev=1.8f});
        RenderClick(this,new RoutedEventArgs());
        await photoGradeTask;
        check(photoGradeDirty && !photoGradePending && ReferenceEquals(accepted,photoGradeDisplay),
            "cancel keeps the completed grade");
        RenderClick(this,new RoutedEventArgs());
        await photoGradeTask;
        check(!photoGradeDirty && !ReferenceEquals(accepted,photoGradeDisplay) && report==first,
            "retry grades the same base without re-developing");

        var previousInput=photoGradeSource;
        updating=true;
        Exposure.Value=.5;
        updating=false;
        await RenderAsync();
        await photoGradeTask;
        check(report.Sequence==first.Sequence+1 && report.Demosaics==first.Demosaics &&
            !ReferenceEquals(previousInput,photoGradeSource) && photoGradeDisplay!=null,
            "basic adjustment grades the latest developed frame");

        for(int i=photoGradeItems.Count;i<=PhotoMaxMasks+3;i++)AddPhotoMask(2);
        check(photoGradeItems.Count==PhotoMaxMasks+3 && !PhotoAddMask.IsEnabled,"photo local mask limit");
        ResetClick(this,new RoutedEventArgs());
        await photoGradeTask;
        check(!HasPhotoGrade && photoGradeDisplay==null && CurrentRecipe==default &&
            PhotoGradeOverlay.IsChecked==false,"reset clears the masks and all adjustments");

        // Queue a grade for the previous image and immediately reopen the
        // photo through the same entry point the filmstrip uses.
        AddPhotoMask(2);
        await OpenAsync(path);
        await photoGradeTask;
        check(!HasPhotoGrade && photoGradeItems.Count==3 && photoGradeDisplay==null &&
            !photoGradePending && ImageA.Source==developed!.Bitmap,"opening a photo invalidates pending grades");
        if(gpu?.Reference==report)check(GpuPanel.Opacity==1,"neutral photo retains the basic GPU display");

        log.WriteLine($"Photo preview {global.Width} × {global.Height}; base {basic.Width} × {basic.Height}");
    }
}
