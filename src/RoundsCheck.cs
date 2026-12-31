using Microsoft.UI.Xaml;
using System.Diagnostics;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckMeteorReview(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Stack);
        SkyRadius.Value=GroundRadius.Value=1;
        await SelectCenter(args[1]);await inputTask;
        check(stackFiles.Length==3&&FindTrails.IsEnabled,"single stack ready "+stackError);
        await ScanStackTrails();
        check(candidates.Any(t=>t.Index==1)&&ChosenTrails().Length==0,"center candidate pending review");
        trailIndex=Array.FindIndex(candidates,t=>t.Index==1);
        ReviewTrail();
        TrailWidth.Value=6;
        SelectSingles(this,new RoutedEventArgs());
        check(ChosenTrails().Any(t=>t.Index==1&&Math.Abs(t.Radius*1080-6)<.001),"confirm and adjust");
        RejectAllTrails(this,new RoutedEventArgs());
        check(ChosenTrails().Length==0,"clear selection");
        UseTrail.IsChecked=true;AcceptTrail(this,new RoutedEventArgs());
        for(int tries=0;tries<100&&TrailImage.Source==null;tries++)await Task.Delay(100);
        check(TrailImage.Source!=null&&ChosenTrails().Single().Index==1,"candidate crop and selection");
        await Snapshot("meteor-review.png");
        await ProcessStack();
        log.WriteLine(stackLog);
        check(afterStack!=null&&stackRgb!=null&&stackLog.Contains("TS5 QUALITY")&&
            (GpuPreview.Disabled||stackLog.Contains("TS5 DIFF")),"single protected stack "+stackError);
        var track=ChosenTrails().Single();
        await ScanStackTrails();
        check(ChosenTrails().Single()==track&&afterStack!=null&&ExportStack.IsEnabled,"rescan preserves confirmation and result");
        int width=beforeStack!.PixelWidth,height=beforeStack.PixelHeight;
        using var source=System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(beforeStack.PixelBuffer);
        using var dest=System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(afterStack!.PixelBuffer);
        for(int i=0;i<=50;i++)
        {
            int x=(int)((track.X1+(track.X2-track.X1)*i/50)*width);
            int y=(int)((track.Y1+(track.Y2-track.Y1)*i/50)*height);
            source.Position=dest.Position=(y*width+x)*4;
            for(int c=0;c<3;c++)if(source.ReadByte()!=dest.ReadByte())throw new IOException("center color mismatch");
        }
        check(true,"51 samples identical to center exposure");
    }

    async Task CheckRounds(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var clock=Stopwatch.StartNew();
        var ct=CancellationToken.None;
        bool quick=args[0]=="--meter-check";
        SetWorkspace(Workbench.Time);
        await OpenTime(args[1]);await timeStripTask;await timeSeekTask;
        check(clip!=null&&timeLoaded==0,"open "+TimeNotice.Text);
        var current=clip!;
        if(quick)
        {
            var legacy=TimeKeys.Read(args[2],current);
            check(legacy.Version==4&&legacy.Light!.Layers!.Sky.Rendered==null,"v4 recipe");
            // Limit the smoke check to 12 frames. Never save this synthetic subset.
            clip=current=current with{Files=current.Files[..12],Centers=current.Centers[..12]};
            keys=TimeKeys.Create(current.Id);TimeControls();
        }
        else
        {
            var plan=await Task.Run(()=>current.Origin!.Bind(current,args[2],ct));
            check(plan.Inputs.Length==1200&&current.Count==1170&&plan.Recipe.Active.Length>0,"bind 1200 inputs and verify v8");
            var different=plan with{Recipe=plan.Recipe with{Trails=[]}};
            check(!different.Matches(BatchJournal.Read(current.Folder).Plan),"cannot resume with different protection");
        }
        lightDraft=new(new(.12,.11,.86,.57),new(.08,.79,.91,.98),3,2);
        LightControls();
        check(LightSkyRounds.SelectedIndex==2&&LightGroundRounds.SelectedIndex==1,"independent passes");
        if(quick)
        {
            var baseline=keys;
            var analysis=AnalyzeTime();CancelLight(this,new RoutedEventArgs());await analysis;await timeSeekTask;
            check(ReferenceEquals(keys,baseline)&&!timeBusy,"cancel preserves settings");
            bool rejected=false;
            try{_=new LightReferenceMeter(new(.1,.1,.9,.4),32,32,new byte[1024],true);}
            catch(IOException){rejected=true;}
            check(rejected,"empty intersection rejected");
        }
        log.WriteLine($"begin analysis ms={clock.ElapsedMilliseconds}");
        await AnalyzeTime();await timeSeekTask;
        log.WriteLine($"analyzed ms={clock.ElapsedMilliseconds}");
        check(keys.Version==5&&keys.Light!.Matches(current.Count)&&keys.Light.Layers is
            {Sky.Rendered.Length:3,Ground.Rendered.Length:2,Sky.Reference:not null,Ground.Reference:not null},"independent residuals "+TimeNotice.Text);
        var pair=keys.Light!.Layers!;
        void Report(LightBand band,string label)
        {
            var indices=Enumerable.Range(0,current.Count).Where(i=>!band.Locked(i)).ToArray();
            var free=indices.Where(i=>i>0&&i<current.Count-1&&!band.Locked(i-1)&&!band.Locked(i+1)).ToArray();
            check(Enumerable.Range(0,current.Count).All(i=>!band.Locked(i)||band.Ev(i)==0),label+" protected");
            if(free.Length==0)return;
            double Rms(float[] a)=>Math.Sqrt(free.Average(i=>Math.Pow(a[i-1]-2*a[i]+a[i+1],2)));
            var target=band.Fit().Correction;
            double Residual(float[] a)=>Math.Sqrt(indices.Average(i=>Math.Pow(a[i]-band.Levels[i]-target[i],2)));
            log.WriteLine($"{label} protected={current.Count-indices.Length} triples={free.Length} input={Rms(band.Levels):F9}");
            foreach(var pass in band.Rendered!)log.WriteLine($"{label} RMS={Rms(pass):F9} targetError={Residual(pass):F9}");
            if(!quick)check(free.Length>current.Count/2&&Rms(band.Rendered[^1])<Rms(band.Levels),label+" less flicker");
        }
        Report(pair.Sky,"sky");Report(pair.Ground,"ground");
        int at=quick?0:486;
        SeekTime(at);await timeSeekTask;
        ChooseLightReference(LightSkyBox,new RoutedEventArgs());
        await Task.Delay(180);
        check(LightSkyRectangle.ActualWidth>0&&LightGroundRectangle.ActualHeight>0,"draw both boxes");
        await Snapshot("meter-boxes.png");
        TimeCompare(CompareLight,new RoutedEventArgs());await timeSeekTask;
        check(compareLight&&lightReferenceLayer==0&&TimeImage.Source is Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap bitmap&&
            bitmap.PixelWidth==timeBase!.Width*2,"paired comparison");
        var frame=timeBase!;
        var graded=keys.Snapshot();
        graded.Tracks[0].Add(at,new(.8f,.5f,.6f));
        var both=LightComparison(current,frame,graded,at);
        var left=current.Apply(frame,graded with{Light=null},at);
        var right=current.Apply(frame,graded,at);
        int stride=frame.Width*4;
        for(int y=0;y<frame.Height;y++)
            if(!both.Bgra.AsSpan(2*y*stride,stride).SequenceEqual(left.Bgra.AsSpan(y*stride,stride))||
               !both.Bgra.AsSpan((2*y+1)*stride,stride).SequenceEqual(right.Bgra.AsSpan(y*stride,stride)))
                throw new IOException("comparison differs");
        check(!left.Bgra.SequenceEqual(frame.Bgra),"same graded frame, only compensation differs");
        await Snapshot("meter-compare.png");
        SeekTime(current.Count-3);await timeSeekTask;await PlayTime();
        check(frameIndex==current.Count-1&&compareLight,"synchronized to end");
        TimeCompare(CompareLight,new RoutedEventArgs());await timeSeekTask;
        if(quick)
        {
            var original=keys;
            SelectMeter(MeterSky,new RoutedEventArgs());
            LightStrength.Value=55;await timeSeekTask;
            check(keys.Light!.Layers is {Sky.Rendered:null,Ground.Rendered:null}&&
                original.Light!.Layers!.Sky.Rendered!.Length==3,"edit invalidates residual, snapshot unchanged");
            return;
        }
        var tracks=current.Origin!.Trails!;
        int first=Math.Max(current.Sky,current.Land)/2;
        var centers=tracks.Select(t=>t.Index-first).Where(i=>i>=0&&i<current.Count).ToArray();
        check(centers.All(i=>pair.Sky.Locked(i)&&current.MeteorProtected(i)),"confirmed sky protection");
        check(Enumerable.Range(352,11).All(pair.Sky.Locked)&&Enumerable.Range(201,31).All(pair.Ground.Locked)&&
            Enumerable.Range(459,31).All(pair.Ground.Locked),"short light events");
        var source=new EditSource(current,keys.Snapshot(),Path.GetFullPath(args[2]));
        var saved=new EditProject([source],[new(source,0,current.Count)],new(true,false)).Save(args[3],ct);
        log.WriteLine(saved);
        var loaded=await EditProject.Load(saved,_=>{},ct);
        var other=loaded.Sources[0].Keys.Light!.Layers!;
        check(pair.Options==other.Options&&pair.Ground.Correction.SequenceEqual(other.Ground.Correction)&&
            pair.Sky.Correction.SequenceEqual(other.Sky.Correction),"v5 edit round trip");
        byte[]? matte=null;
        LightReferenceMeter? sky=null,ground=null;
        var folder=await ExportTime(args[3],(i,raw,image)=>{
            matte??=LayerLight.Matte(current,null,raw.Width,raw.Height);
            sky??=new(pair.Sky.Reference!,raw.Width,raw.Height,matte,true);
            ground??=new(pair.Ground.Reference!,raw.Width,raw.Height,matte,false);
            if(sky.Measure(image)!=pair.Sky.Visual(i)||ground.Measure(image)!=pair.Ground.Visual(i))
                throw new IOException($"residual prediction mismatch {i+1}");
            if(pair.Sky.Locked(i)||pair.Ground.Locked(i))
                for(int j=0;j<matte.Length;j++)
                    if((matte[j]==255?pair.Sky:pair.Ground).Locked(i)&&
                        !raw.Bgra.AsSpan(4*j,4).SequenceEqual(image.Bgra.AsSpan(4*j,4)))
                        throw new IOException($"event changed {i+1}");
        });
        check(folder!=null,"rendered levels match remeasurement and protected pixels identical "+TimeNotice.Text);
        check(TimeKeys.Read(Path.Combine(folder!,"keyframes.json"),current).Light!.Layers!.Options==pair.Options,"recipe round trip");
        log.WriteLine($"end ms={clock.ElapsedMilliseconds}");
        log.WriteLine(folder);
    }
}
