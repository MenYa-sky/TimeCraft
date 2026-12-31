using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckProof28(string[] args,StreamWriter log,Action<bool,string> check)
    {
        bool day=args[0]=="--proof28-day";
        string tag=day?"day":"night";
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int target=day?cut.End-1:cut.Start+cut.Count/2;
        await ReturnToTime(cut.Source,cut.Start);await timeStripTask;await timeSeekTask;
        check(ProofOpen.IsEnabled&&clip!=null&&keys.Edge!=null&&timeLoaded==cut.Start,
            $"open v{keys.Version} at {cut.Start+1} "+TimeNotice.Text);
        var current=clip!;
        if(!day)
        {
            // An in-memory test key, leaving the saved project untouched.
            var tracks=AllGrades.Select(g=>g.SetTone(20,target,0).SetTone(21,target,0)).ToList();
            int k=tracks.FindIndex(g=>g.Kind==0&&g.Parent==1);
            if(k<0){k=0;tracks.Insert(0,new(Guid.NewGuid(),1,0,new()));}
            tracks[k]=tracks[k].SetTone(20,target,.60f).SetTone(21,target,.70f);
            keys=keys.WithGrades(tracks.ToArray());
            TimeEdited();await timeSeekTask;
        }
        bool dirty=timeDirty;
        var source=keys;
        ProofEnter(ProofOpen,e);await proofTask;
        check(timeBusy&&proofProxy!=null&&ProofPanel.Visibility==Visibility.Visible&&proofKeys.Contains(target),
            $"proof panel and merged key list. {ProofStatus.Text}");
        ProofKeys.SelectedIndex=Array.IndexOf(proofKeys,target);await proofTask;
        var ct=CancellationToken.None;
        var proxy=current.Apply(await current.Read(target,1280,ct),keys,target);
        check(proofIndex==target&&ProofNumber.Value==target+1&&proofProxy!.Bgra.SequenceEqual(proxy.Bgra)&&proofCurrent==null,
            $"key {target+1} {current.Centers[target]}, proxy exact {proxy.Width}x{proxy.Height}");
        ProofMode.SelectedIndex=day?2:1;
        if(!day)
        {
            if(args.Length>2)proofRoot=args[2];
            check(proofRoot!=null,"linked original NEF directory");
        }
        ProofRunClick(ProofRun,e);CancelProof();await proofTask;
        check(!proofBusy&&proofCurrent==null&&ProofRight.Source==null&&ProofRun.IsEnabled,"cancel without stale master");
        var timer=Stopwatch.StartNew();
        ProofRunClick(ProofRun,e);await proofTask;
        check(proofCurrent!=null&&proofBefore!=null&&ProofRight.Source!=null&&ProofLeft.Source!=null,
            $"paired render {timer.Elapsed.TotalSeconds:F2}s   "+ProofStatus.Text);
        var full=proofCurrent!;var before=proofBefore!;
        int w=full.Width,h=full.Height;
        check(!full.Rgb16.SequenceEqual(before.Rgb16)&&w==keys.Edge!.Width&&h==keys.Edge.Height,
            $"different RGB16 {w}x{h}, comparison mode {proofMode}");
        proofX=day?5580d/w:.5;proofY=day?2080d/h:.25;PaintProof();
        await Task.Delay(150);
        ProofPanel.UpdateLayout();
        var area=proofArea;
        var bitmap=(WriteableBitmap)ProofRight.Source!;
        byte[] crop=new byte[bitmap.PixelBuffer.Length];
        using(var stream=bitmap.PixelBuffer.AsStream())stream.ReadExactly(crop);
        int errors=0;
        for(int y=0;y<area.Height;y++)
        for(int x=0;x<area.Width;x++)
        for(int c=0;c<3;c++)
        {
            int pos=((area.Y+y)*w+area.X+x)*6+(2-c)*2;
            if(crop[(y*area.Width+x)*4+c]!=(BitConverter.ToUInt16(full.Rgb16,pos)+128)/257)errors++;
        }
        check(area.Zoom==1&&bitmap.PixelWidth==area.Width&&bitmap.PixelHeight==area.Height&&errors==0&&
            Math.Abs(ProofRight.ActualWidth*ProofDpi-area.Width)<1.01&&
            Math.Abs(ProofRight.ActualHeight*ProofDpi-area.Height)<1.01,
            $"1:1 pixels {area.Width}x{area.Height}, DPI {ProofDpi}, UI {ProofRight.ActualWidth}x{ProofRight.ActualHeight}, RGB mismatches {errors}");
        var rendered=new RenderTargetBitmap();
        await rendered.RenderAsync(ProofRight);
        var screen=(await rendered.GetPixelsAsync()).ToArray();
        int different=0;
        for(int i=0;i<Math.Min(screen.Length,crop.Length);i++)if(screen[i]!=crop[i])different++;
        log.WriteLine($"pane widths {ProofCell.ActualWidth} / {ProofOtherCell.ActualWidth}");
        if(different>0)
        {
            await SaveSnapshot($"proof-{tag}-actual.png",screen,rendered.PixelWidth,rendered.PixelHeight);
            await SaveSnapshot($"proof-{tag}-expected.png",crop,area.Width,area.Height);
        }
        check(rendered.PixelWidth==area.Width&&rendered.PixelHeight==area.Height&&different==0,
            $"screen {rendered.PixelWidth}x{rendered.PixelHeight}, changed bytes {different}");
        ProofLift.IsChecked=!day;PaintProof();
        await Snapshot($"proof-{tag}-pair.png");
        ProofProxyOnly.IsChecked=true;PaintProof();
        await Snapshot($"proof-{tag}-proxy.png");
        if(!day){proofX=1980d/w;proofY=4640d/h;}
        ProofScaleClick(ProofTwo,e);
        ProofStyle.SelectedIndex=2;await proofTask;
        check(proofOverlay==1&&proofAlpha!=null&&proofAlpha.SequenceEqual(keys.Edge!.Sky.Decode(w*h,null)),
            $"full sky byte exact at 200%   {ProofStatus.Text}");
        await Snapshot($"proof-{tag}-edge.png");
        ProofScaleClick(ProofFour,e);
        ProofStyle.SelectedIndex=1;await proofTask;
        var sky=proofAlpha!;
        int local=Array.FindIndex(AllGrades,t=>t.Parent==1&&t.Masks!=null);
        check(local>=0,"sky local selection present");
        ProofLayer.SelectedIndex=Array.IndexOf(proofLayers,5+local);await proofTask;
        check(proofAlpha!=null&&proofOverlay==5+local&&proofArea.Zoom==4,"local layer 400% "+ProofStatus.Text);
        int spill=0,covered=0;
        for(int i=0;i<w*h;i+=7)
        {
            if(proofAlpha![i]>sky[i])spill++;
            if(proofAlpha[i]>0)covered++;
        }
        check(spill==0&&covered>0,$"sampled local coverage {covered}, parent leaks {spill}");
        await Snapshot($"proof-{tag}-local.png");
        await Task.Run(()=>VerifyPrecisionMaster(proxy,full,day,check));
        if(day)
        {
            await Task.Run(()=>new MasterRender(current,keys,target,target+1).Render(null,
                (i,image)=>check(i==target&&full.Rgb16.SequenceEqual(image.Rgb16),"proof vs independent export RGB16 byte exact"),
                log.WriteLine,ct));
            var old=keys.WithoutEdge();
            await Task.Run(()=>{
                var a=ProofMask.Render(current,old,target,1,w,h,ct);
                var b=ProofMask.Render(current,old,target,3,w,h,ct);
                int bad=0;
                for(int i=0;i<a.Length;i++)if(Math.Abs(a[i]+b[i]-255)>1)bad++;
                check(bad==0,"v9 integer-step NEF ground and sky complementary");
            });
        }
        else
        {
            // Refined sky can cross the coarse ridge. Check clear ground below
            // the edge band and use the same upper-sky samples as detail-raw.
            var ridge=current.Origin!.Boundary.Select(y=>Math.Min(h,y+100)).ToArray();
            await Task.Run(()=>MeasureStars(before,full,ridge,log,check));
        }
        ProofNumber.Value=cut.Start+1;await proofTask;
        check(proofIndex==cut.Start&&proofAlpha==null&&proofCurrent==null&&proofBefore==null&&ProofRight.Source==null,
            "changing frame clears full-size images and coverage");
        ProofExit(ProofClose,e);await timeSeekTask;
        check(!timeBusy&&proofRecipe==null&&proofProxy==null&&timeDirty==dirty&&ReferenceEquals(source,keys)&&
            timeLoaded==cut.Start&&frameIndex==cut.Start&&TimeWorkspace.Visibility==Visibility.Visible,
            "return to previous playhead and edits unchanged");
    }
}
