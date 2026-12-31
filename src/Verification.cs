using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Diagnostics;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Exercise normal loading (including neighbouring thumbnails) without taking focus.
    internal async Task VerifyAsync(string[] args)
    {
        verifying=true;
        string output=App.Results;
        bool consistency=args.FirstOrDefault()=="--consistency";
        bool stack=args.FirstOrDefault()=="--stack";
        bool batch=args.FirstOrDefault()=="--batch";
        bool sequenceTest=args.FirstOrDefault()=="--sequence";
        bool masterTest=args.FirstOrDefault()=="--master";
        bool timeTest=args.FirstOrDefault()=="--timeline";
        bool lightTest=args.FirstOrDefault()=="--landscape";
        string testName=args.FirstOrDefault() switch
        {
            "--blind-sheets"=>"blind-sheets",
            "--blind54"=>"blind54",
            "--guard55"=>"guard55",
            "--quality56"=>"quality56",
            "--star57"=>"star57",
            "--color58"=>"color58",
            "--raw59"=>"raw59",
            "--proof60"=>"proof60",
            "--stellar61"=>"stellar61",
            "--looks62"=>"looks62",
            "--output63"=>"output63",
            "--studio64"=>"studio64",
            "--pick65"=>"pick65",
            "--photo66"=>"photo66",
            "--stack67"=>"stack67",
            "--review68"=>"review68",
            "--lane69"=>"lane69",
            "--anchor69"=>"anchor69",
            "--desk70"=>"desk70",
            "--twilight71"=>"twilight71",
            "--channels72"=>"channels72",
            "--retime73"=>"retime73",
            "--layers74"=>"layers74",
            "--music75"=>"music75",
            "--titles76"=>"titles76",
            "--inputs78"=>"inputs78","--proxy78"=>"proxy78","--render78"=>"render78","--assess78"=>"assess78",
            "--night77"=>"night77",
            "--transfer77"=>"transfer77","--prepare77"=>"prepare77","--render77"=>"render77","--assess77"=>"assess77",
            "--trails53"=>"trails53","--events52"=>"events52","--review52"=>"review52",
            "--raw51"=>"raw51","--quality51"=>"quality51",
            "--inspect50"=>"inspect50","--lens49"=>"lens49","--framing48"=>"framing48","--history47"=>"history47","--cache46"=>"cache46",
            "--jobs45"=>"jobs45","--stack45"=>"stack45",
            "--library44"=>"library44","--gallery44"=>"gallery44","--transfer44"=>"transfer44",
            "--soak42"=>"soak42","--safety42"=>"safety42","--restore42"=>"restore42",
            "--project41"=>"project41","--recover41"=>"recover41","--basic41"=>"basic41","--recheck41"=>"recheck41",
            "--raw40"=>"raw40","--review40"=>"review40","--reopen40"=>"reopen40",
            "--audit39"=>"audit39","--raw39"=>"raw39","--review39"=>"review39",
            "--raw38"=>"raw38","--wide38"=>"wide38","--raw37"=>"raw37","--stars37"=>"stars37","--tracking36"=>"tracking36","--motion35"=>"motion35","--motion34"=>"motion34","--groups33"=>"groups33","--canvas32"=>"canvas32","--masks31"=>"masks31","--guide30"=>"guide30","--guide30-day"=>"guide30-day",
            "--repair29"=>"repair29","--repair29-day"=>"repair29-day",
            "--proof28"=>"proof28","--proof28-day"=>"proof28-day",
            "--edge27"=>"edge27","--edge27-day"=>"edge27-day",
            "--grade26-raw"=>"grade26-raw","--grade26"=>"grade26","--photo25"=>"photo25","--photo24"=>"photo24","--photo23"=>"photo23","--grade22"=>"grade22","--detail-raw"=>"detail-raw",
            "--grade21"=>"grade21","--grade-demo"=>"grade-demo","--grade20"=>"grade20","--photo-grade"=>"photo-grade",
            "--meteor-scan"=>"meteor-scan","--meteor-stack"=>"meteor-stack","--meter-rounds"=>"meter-rounds",
            "--meteor-review"=>"meteor-review","--meter-check"=>"meter-check",
            "--layer-light"=>"layer-light","--layer-original"=>"layer-original","--layer-day"=>"layer-day",
            "--long-batch"=>"long-batch","--long-retry"=>"long-retry","--long-resume"=>"long-resume","--long-join"=>"long-join",
            "--recovery"=>"recovery-"+NewTimeName(),
            "--workflow"=>"workflow-"+NewTimeName(),"--workflow-export"=>"workflow-export",
            "--studio"=>"studio","--edit"=>"edit","--edit-play"=>"edit-play",
            "--video"=>"video-"+(args.Contains("--stacked")?"stack":args.Any(Reader.IsRaw)?"nef":"tiff")+
                (args.Contains("--h264")?"-h264":"-hevc"),
            "--master" when args.Contains("--stacked")=>args.Length==3?"master-full-stack":"master-stack",
            "--master" when args.Any(Reader.IsRaw)=>args.Contains("--save-frame")?"master-nef":"master-nef-memory",
            "--master"=>"master-tiff",
            "--landscape"=>args.Length>1&&Reader.IsRaw(args[1])?"landscape":"tiff",
            "--timeline"=>"timeline","--sequence"=>"sequence","--batch"=>"batch","--stack"=>"stack",
            "--consistency"=>"consistency",_=>"check"
        };
        var file=System.IO.Path.Combine(output,testName+".txt");
        using var log=new StreamWriter(file,false,new UTF8Encoding(false)){AutoFlush=true};
        void Check(bool ok,string label)
        {
            log.WriteLine($"{(ok?"PASS":"FAIL")}  {label}");
            if(!ok)throw new InvalidDataException(label);
        }
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-25000,-24000,1540,990));
        AppWindow.Show(false);
        await Task.Delay(450);
        Check(Root.ActualHeight>0 && Root.ActualWidth>0,$"layout {Root.ActualWidth} x {Root.ActualHeight}");
        if(args.FirstOrDefault()=="--blind-sheets"){await BlindProof.Run(args,log,Check);return;}
        if(args.FirstOrDefault()=="--blind54"){await CheckBlind54(args,log,Check);return;}
        if(args.FirstOrDefault()=="--guard55"){await CheckProtection55(args,log,Check);return;}
        if(args.FirstOrDefault()=="--quality56"){await CheckQuality56(args,log,Check);return;}
        if(args.FirstOrDefault()=="--star57"){await CheckNight57(args,log,Check);return;}
        if(args.FirstOrDefault()=="--color58"){await CheckColor58(args,log,Check);return;}
        if(args.FirstOrDefault()=="--raw59"){await CheckRaw59(args,log,Check);return;}
        if(args.FirstOrDefault()=="--proof60"){await CheckProof60(args,log,Check);return;}
        if(args.FirstOrDefault()=="--stellar61"){await CheckStellar61(args,log,Check);return;}
        if(args.FirstOrDefault()=="--looks62"){await CheckLooks62(args,log,Check);return;}
        if(args.FirstOrDefault()=="--output63"){await CheckOutput63(args,log,Check);return;}
        if(args.FirstOrDefault()=="--studio64"){await CheckStudio64(args,log,Check);return;}
        if(args.FirstOrDefault()=="--pick65"){await CheckPick65(args,log,Check);return;}
        if(args.FirstOrDefault()=="--photo66"){await CheckPhoto66(args,log,Check);return;}
        if(args.FirstOrDefault()=="--stack67"){await CheckStack67(args,log,Check);return;}
        if(args.FirstOrDefault()=="--review68"){await CheckReview68(args,log,Check);return;}
        if(args.FirstOrDefault()=="--lane69"){await CheckLane69(args,log,Check);return;}
        if(args.FirstOrDefault()=="--anchor69"){await CheckAnchor69(args,log,Check);return;}
        if(args.FirstOrDefault()=="--desk70"){await CheckDesk70(args,log,Check);return;}
        if(args.FirstOrDefault()=="--twilight71"){await CheckTwilight71(args,log,Check);return;}
        if(args.FirstOrDefault()=="--channels72"){await CheckChannels72(args,log,Check);return;}
        if(args.FirstOrDefault()=="--retime73"){await CheckRetime73(args,log,Check);return;}
        if(args.FirstOrDefault()=="--layers74"){await CheckLayers74(args,log,Check);return;}
        if(args.FirstOrDefault()=="--music75"){await CheckMusic75(args,log,Check);return;}
        if(args.FirstOrDefault()=="--titles76"){await CheckTitles76(args,log,Check);return;}
        if(args.FirstOrDefault()=="--inputs78"){await CheckInputs78(args,log,Check);return;}
        if(args.FirstOrDefault()=="--proxy78"){await CheckProxy78(args,log,Check);return;}
        if(args.FirstOrDefault()=="--render78"){await CheckRender78(args,log,Check);return;}
        if(args.FirstOrDefault()=="--assess78"){await CheckAssess78(args,log,Check);return;}
        if(args.FirstOrDefault()=="--night77"){await CheckNight77(args,log,Check);return;}
        if(args.FirstOrDefault()=="--transfer77"){await CheckTransfer77(args,log,Check);return;}
        if(args.FirstOrDefault()=="--prepare77"){await CheckPrepare77(args,log,Check);return;}
        if(args.FirstOrDefault()=="--render77"){await CheckRender77(args,log,Check);return;}
        if(args.FirstOrDefault()=="--assess77"){await CheckAssess77(args,log,Check);return;}
        if(args.FirstOrDefault()=="--trails53"){await CheckTrails53(args,log,Check);return;}
        if(args.FirstOrDefault()=="--events52"){await SurveyEventCheck.Run(args,log,Check);return;}
        if(args.FirstOrDefault()=="--review52"){await CheckReview52(args,log,Check);return;}
        if(args.FirstOrDefault()=="--raw51"){await SurveyCheck.Scan(args,log,Check);return;}
        if(args.FirstOrDefault()=="--quality51"){await CheckSurvey51(args,log,Check);return;}
        if(args.FirstOrDefault()=="--inspect50"){await CheckInspection50(args,log,Check);return;}
        if(args.FirstOrDefault()=="--lens49"){await CheckLens49(args,log,Check);return;}
        if(args.FirstOrDefault()=="--framing48"){await CheckFraming48(args,log,Check);return;}
        if(args.FirstOrDefault()=="--history47"){await CheckHistory47(args,Check);return;}
        if(args.FirstOrDefault()=="--cache46"){await CheckCache46(args,log,Check);return;}
        if(args.FirstOrDefault()=="--jobs45"){await CheckJobs45(log,Check);return;}
        if(args.FirstOrDefault()=="--stack45"){await CheckStack45(args[1],log,Check);return;}
        if(args.FirstOrDefault() is "--library44" or "--gallery44" or "--transfer44"){await CheckLibrary44(args,log,Check);return;}
        if(args.FirstOrDefault() is "--photo23" or "--photo24" or "--photo25"){await CheckPhoto23(args,log,Check);return;}
        if(args.FirstOrDefault() is "--soak42" or "--safety42" or "--restore42"){await CheckSafety42(args,log,Check);return;}
        if(args.FirstOrDefault() is "--project41" or "--recover41" or "--basic41" or "--recheck41"){await CheckProject41(args,log,Check);return;}
        if(args.FirstOrDefault()=="--reopen40"){await CheckReopen40(args,log,Check);return;}
        if(args.FirstOrDefault() is "--raw40" or "--raw37" or "--raw38" or "--audit39" or "--raw39"){await Task.Run(()=>CheckRaw37(args,log,Check));return;}
        if(args.FirstOrDefault() is "--review40" or "--stars37" or "--wide38" or "--review39"){await CheckStars37(args,log,Check);return;}
        if(args.FirstOrDefault()=="--tracking36"){await CheckTracking36(args,log,Check);return;}
        if(args.FirstOrDefault()=="--motion35"){await CheckMotion35(args,log,Check);return;}
        if(args.FirstOrDefault()=="--motion34"){await CheckMotion34(args,log,Check);return;}
        if(args.FirstOrDefault()=="--groups33"){await CheckGroups33(args,log,Check);return;}
        if(args.FirstOrDefault()=="--canvas32"){await CheckCanvas32(args,log,Check);return;}
        if(args.FirstOrDefault()=="--masks31"){await CheckMasks31(args,log,Check);return;}
        if(args.FirstOrDefault() is "--repair29" or "--repair29-day" or "--guide30" or "--guide30-day"){await CheckRepair29(args,log,Check);return;}
        if(args.FirstOrDefault() is "--proof28" or "--proof28-day"){await CheckProof28(args,log,Check);return;}
        if(args.FirstOrDefault() is "--edge27" or "--edge27-day"){await CheckEdge27(args,log,Check);return;}
        if(args.FirstOrDefault()=="--grade26-raw"){await CheckRaw26(args,log,Check);return;}
        if(args.FirstOrDefault()=="--grade26"){await CheckGrade26(args,log,Check);return;}
        if(args.FirstOrDefault()=="--grade22"){await CheckDetail22(args,log,Check);return;}
        if(args.FirstOrDefault()=="--detail-raw"){await CheckStarDetail(args,log,Check);return;}
        if(args.FirstOrDefault()=="--grade21"){await CheckTone21(args,log,Check);return;}
        if(args.FirstOrDefault()=="--grade-demo"){await CheckGradeDemo(args[1],args[2],log,Check);return;}
        if(args.FirstOrDefault()=="--grade20"){await CheckGrade20(args,log,Check);return;}
        if(args.FirstOrDefault()=="--photo-grade"){await CheckPhotoGrade(args[1],log,Check);return;}
        if(args.FirstOrDefault() is "--meteor-scan" or "--meteor-stack"){await CheckMeteor(args,log,Check);return;}
        if(args.FirstOrDefault() is "--meter-rounds" or "--meter-check"){await CheckRounds(args,log,Check);return;}
        if(args.FirstOrDefault()=="--meteor-review"){await CheckMeteorReview(args,log,Check);return;}
        if(args.FirstOrDefault() is "--layer-light" or "--layer-original" or "--layer-day"){await CheckLayerLight(args,log,Check);return;}
        if(args.FirstOrDefault()=="--long-join"){await CheckLongJoin(args,log,Check);return;}
        if(args.FirstOrDefault() is "--long-batch" or "--long-retry" or "--long-resume"){await CheckLongBatch(args,log,Check);return;}
        if(args.FirstOrDefault()=="--recovery"){await CheckRecovery(args[1..],log,Check);return;}
        if(args.FirstOrDefault()=="--workflow"){await WorkflowCheck(args[1..],log,Check);return;}
        if(args.FirstOrDefault()=="--workflow-export"){await WorkflowExport(args[1..],log,Check);return;}
        if(args.FirstOrDefault()=="--studio"){await CheckStudio(args[1..],log,Check);return;}
        if(args.FirstOrDefault()=="--edit-play"){await CheckEditPlay(args[1],log,Check);return;}
        if(args.FirstOrDefault()=="--edit"){await CheckEdit(args[1..],log,Check);return;}
        if(args.FirstOrDefault()=="--video"){await CheckMaster(args[1..],log,Check,true);return;}
        if(masterTest){await CheckMaster(args[1..],log,Check);return;}
        if(consistency){await CheckConsistency(args[1..],log);return;}
        if(lightTest)
        {
            var files=args.Skip(1).Where(Reader.Supports).ToArray();
            var previous=args.Skip(1).SingleOrDefault(path=>path.EndsWith(".json",StringComparison.OrdinalIgnoreCase));
            await CheckLight(files,args.Contains("--export"),args.Contains("--layers"),previous,log,Check);
            return;
        }
        if(timeTest){await CheckTimeline(args[1],args.Skip(2).FirstOrDefault(s=>s!="--export"),args.Contains("--export"),log,Check);return;}
        if(sequenceTest){await CheckSequence(args[1..],log,Check);return;}
        if(batch){await CheckBatch(args[1],args.Contains("--export"),log,Check,
            args.Length==4&&args[2]=="--export"?Path.GetFullPath(args[3]):null);return;}
        if(stack){await CheckStack(args[1],args.Contains("--export"),log,Check);return;}
        await Snapshot("empty.png");
        if(args.Length==0)return;
        await OpenAsync(args[0]);
        Check(original!=null&&developed!=null,"load preview and in-memory rtengine display");
        var first=report;
        Check(GpuPreview.Disabled?gpu==null:gpu?.Edge==Edge,
            $"backend {Backend.Text} {Microsoft.UI.Xaml.Controls.ToolTipService.GetToolTip(Backend)}");
        Check(first.Stage==1 && first.Loads==1 && first.Demosaics==1 && first.Sequence==1,$"cold worker {first}");
        log.WriteLine($"{SourceText.Text} · {original!.Caption} · {PreviewMs.Text} · {RenderMs.Text} · {Peak.Text} · {timings}");
        Check(Math.Max(developed!.Width,developed.Height)<=2560,"preview long edge");
        await stripTask;
        Check(index>=0 && Strip.Children.Count>0 && sequence[index]==source,$"filmstrip {Count.Text}");
        await Snapshot("develop.png");
        Switch(Layer.Original);
        Check(ImageA.Source==original.Bitmap,"original image selected");
        Check(GpuPanel.Opacity==0,"source hides adjustment panel");
        Switch(Layer.Developed);
        Check(ImageA.Source==developed.Bitmap,"developed image selected");
        if(!GpuPreview.Disabled)Check(gpu!.ShowingExact && gpu.Reference==first && GpuPanel.Opacity==1,"developed uses current reference texture");
        if(args.Length<2)return;
        await ReferenceAsync(args[1]);
        Check(reference!=null && layer==Layer.Split && ImageB.Source==developed.Bitmap,"reference and split");
        log.WriteLine($"Reference {reference!.Width} x {reference.Height}");
        await Snapshot("split.png");
        ClearReference(this,new Microsoft.UI.Xaml.RoutedEventArgs());
        Check(reference==null&&layer==Layer.Developed,"remove reference");
        if(args.Length<3)return;
        double Mean(Display d,int i)
        {
            var b=d.Bins[i]; return b.Select((count,k)=>(double)count*k).Sum()/b.Sum();
        }
        (double r,double g,double b) Stats(Display d)=>(Mean(d,0),Mean(d,1),Mean(d,2));
        var neutral=Stats(developed);
        log.WriteLine($"neutral RGB={neutral}");
        async Task Adjust(double ev,int temp,int contrast)
        {
            updating=true;
            Exposure.Value=ev;White.SelectedIndex=temp==0?0:1;Temperature.Value=temp==0?5200:temp;Contrast.Value=contrast;
            updating=false;Labels();await RenderAsync();
            log.WriteLine($"RGB={Stats(developed!)} · {CurrentRecipe} · {RenderMs.Text} · {Peak.Text} · {timings}");
        }
        await Adjust(.75,0,0);
        Check(Mean(developed!,1)>neutral.g,"positive EV brightens image");
        await Adjust(0,7800,0);
        var warm=Stats(developed!);
        Check(warm.r/warm.b>neutral.r/neutral.b,"warm WB increases R/B");
        await Adjust(0,0,40);
        Check(Stats(developed!)!=neutral,"contrast output differs");
        ResetControls();
        var delayed=RenderAsync();
        Switch(Layer.Original);
        await delayed;
        Check(layer==Layer.Original,"background render preserves selected view");
        Check(Stats(developed!)==neutral,"reset reproduces initial rendering");
        Check(report.Pid==first.Pid && report.Loads==1 && report.Demosaics==1 && report.Sequence==5,"one RAW load and demosaic for four recipe changes");
        static string Distribution(IEnumerable<double> data)
        {
            var sorted=data.Order().ToArray();
            return $"median={sorted[sorted.Length/2]:F3} p95={sorted[(int)(sorted.Length*.95)]:F3} max={sorted[^1]:F3}";
        }
        async Task Exact()
        {
            var sw=Stopwatch.StartNew();
            while((busy||changed)&&sw.ElapsedMilliseconds<30000)await Task.Delay(5);
            if(busy||changed||live||refining)throw new InvalidDataException("exact preview timeout");
            if(gpu==null?GpuPanel.Opacity!=0:!gpu.ShowingExact || gpu.Reference!=report || GpuPanel.Opacity!=1)
                throw new InvalidDataException("incorrect exact display");
        }
        async Task ReleaseTest(string tag,bool compare=true)
        {
            if(!live || gpu==null)throw new InvalidDataException("GPU not presenting");
            var w=developed!.Width;var h=developed.Height;
            var target=CurrentRecipe;
            var previous=report;
            var uploads=gpu.ExactUploads;
            var gpuPixels=compare?gpu.Read(w,h):null;
            var clock=Stopwatch.StartNew();
            EndInteraction();
            bool held=live && GpuPanel.Opacity==1;
            await Exact();
            Check(held && gpu.ExactUploads==uploads+1 && report.Sequence==previous.Sequence+1 && report.Pid==previous.Pid &&
                report.Loads==1 && report.Demosaics==previous.Demosaics && CurrentRecipe==target &&
                developed.Width==w && developed.Height==h,
                $"{tag} held GPU frame until exact reply in {clock.ElapsedMilliseconds} ms {target}");
            if(gpuPixels==null)return;
            var bytes=gpu.Read(w,h);
            using(var bitmap=developed.Bitmap.PixelBuffer.AsStream())
            {
                var row=new byte[w*4];
                for(int y=0;y<h;y++)
                {
                    bitmap.ReadExactly(row);
                    if(!bytes.AsSpan(y*row.Length,row.Length).SequenceEqual(row))
                        throw new InvalidDataException($"{tag}: reference texture does not equal engine bitmap, row {y}");
                }
            }
            Check(true,$"{tag} exact BGRA texture is byte-identical to CPU bitmap");
            var preview=Display.From(new Frame(gpuPixels,w,h,w,h,"GPU",0));
            var grid=MeasureGrid(preview);
            var errors=grid.Zip(MeasureGrid(developed),(a,b)=>Math.Abs(a-b)).ToArray();
            log.WriteLine($"{tag} GPU vs exact 64x40 mean abs RGB delta={errors.Average():F4} {Distribution(errors)} GPU={Stats(preview)} reference={Stats(developed)}");
            Check(errors.Average()<4 && errors.Order().ElementAt((int)(errors.Length*.95))<10,$"{tag} average and p95 block color differences within preview guard");
        }
        async Task GpuDrag(string tag)
        {
            if(gpu==null||gpu.Edge!=Edge)throw new InvalidDataException("missing GPU source");
            var initial=report;
            var originalRecipe=CurrentRecipe;
            var before=Stats(developed!);
            var uploads=gpu.Uploads;
            sliderPointer=42;
            Exposure.Value=-.05;
            gpu.WaitForGpu();
            Check(live && GpuPanel.Opacity==1 && gpu.Frames>0 && layer==Layer.Developed,
                $"{tag} {gpu.Adapter} actual surface {gpu.Width}x{gpu.Height} scale {GpuPanel.CompositionScaleX}");
            async Task Sweep(string name,Action<int> set)
            {
                var submit=new List<double>();
                var wait=new List<double>();
                var firstFrame=gpu.Frames;
                var start=Stopwatch.StartNew();
                for(int i=0;i<33;i++)
                {
                    var clock=Stopwatch.StartNew();
                    set(i);
                    submit.Add(clock.Elapsed.TotalMilliseconds);
                    gpu.WaitForGpu();
                    wait.Add(clock.Elapsed.TotalMilliseconds);
                    if(i<32)await Task.Delay(10);
                }
                Check(report.Sequence==initial.Sequence && gpu.Uploads==uploads && gpu.Frames-firstFrame>=33 &&
                    !busy && live && refining && changed && GpuPanel.Opacity==1,
                    $"{tag} {name} 33 changes in {start.ElapsedMilliseconds} ms, {gpu.Frames-firstFrame} GPU frames, no worker requests or reuploads");
                log.WriteLine($"{tag} {name} ms through Present {Distribution(submit)}, through GPU event {Distribution(wait)}");
            }
            await Sweep("EV",i=>Exposure.Value=-.80+i*.05);
            var bright=gpu.Read(320,200);
            Exposure.Value=-.8;
            var dark=gpu.Read(320,200);
            double Channel(byte[] pixels,int c)
            {
                double sum=0;
                for(int k=c;k<pixels.Length;k+=4)sum+=pixels[k];
                return sum/(pixels.Length/4);
            }
            Check(Channel(bright,1)>Channel(dark,1) && Channel(bright,3)==255,$"{tag} GPU exposure brightens pixels");
            Exposure.Value=originalRecipe.Exposure;
            await Sweep("WB",i=>Temperature.Value=3000+i*150);
            var warmPreview=gpu.Read(320,200);
            Temperature.Value=3000;
            var cool=gpu.Read(320,200);
            Check(Channel(warmPreview,2)*Channel(cool,0)>Channel(cool,2)*Channel(warmPreview,0),$"{tag} GPU warm WB increases R/B");
            Temperature.Value=tag=="night"?4600:6200;
            var flat=gpu.Read(320,200);
            await Sweep("contrast",i=>Contrast.Value=-32+i*2);
            Check(!flat.SequenceEqual(gpu.Read(320,200)),$"{tag} GPU contrast changes rendered pixels");
            Exposure.Value=tag=="night"?1.75:.45;
            Switch(Layer.Split);
            var split=gpu.Read(gpu.Width,gpu.Height,true);
            int mid=(gpu.Height/2)*gpu.Width;
            Check(split[(mid+gpu.Width/3)*4+3]==0 && split[(mid+gpu.Width*2/3)*4+3]==255,
                $"{tag} split keeps left transparent and right developed");
            Switch(Layer.Developed);
            var viewport=gpu.Read(gpu.Width,gpu.Height,true);
            await SaveSnapshot(tag+"-gpu.png",viewport,gpu.Width,gpu.Height);
            await ReleaseTest(tag+" mixed");
            sliderPointer=42;
            Exposure.Value=originalRecipe.Exposure;
            Contrast.Value=originalRecipe.Contrast;
            if(originalRecipe.Kelvin==0)White.SelectedIndex=0;
            else Temperature.Value=originalRecipe.Kelvin;
            await ReleaseTest(tag+" restored");
            Check(CurrentRecipe==originalRecipe && Stats(developed!)==before && gpu.Uploads==uploads,$"{tag} exact reset with same GPU texture");
            // Supersede an in-progress precise result without flashing it.
            sliderPointer=42;Exposure.Value=.60;EndInteraction();
            sliderPointer=42;Exposure.Value=-.45;
            for(int i=0;i<300 && busy;i++)await Task.Delay(10);
            Check(!busy && live && refining && CurrentRecipe.Exposure<0 && Stats(developed!)==before,$"{tag} second drag keeps stale CPU frame hidden");
            Exposure.Value=originalRecipe.Exposure;
            EndInteraction();
            await Exact();
            Check(Stats(developed!)==before && report.Loads==1 && report.Demosaics==1,$"{tag} final recipe wins");
        }
        async Task DragTest(string tag)
        {
            if(!GpuPreview.Disabled){await GpuDrag(tag);return;}
            var initial=report;
            var before=Stats(developed!);
            var originalEv=Exposure.Value;
            var wall=new List<long>();
            var core=new List<long>();
            int frames=0;
            async Task SetEv(double ev)
            {
                var sw=Stopwatch.StartNew();
                int previous=report.Sequence;
                Exposure.Value=ev;
                while((busy||changed) && sw.ElapsedMilliseconds<30000)await Task.Delay(5);
                if(busy||changed || report.Sequence<=previous || report.Pid!=initial.Pid || report.Loads!=1 || report.Demosaics!=1)
                    throw new InvalidDataException("session lost during slider test");
                wall.Add(sw.ElapsedMilliseconds);core.Add(report.CoreMs);
            }
            foreach(double ev in new[]{-.20,.10,.40,.60,.30,.15,originalEv})await SetEv(ev);
            log.WriteLine($"{tag} 7 warm exposures core ms [{string.Join(",",core)}], through UI assignment ms [{string.Join(",",wall)}]");
            sliderPointer=42; // Exercise drag scheduling without a real desktop pointer.
            core.Clear();wall.Clear();
            foreach(double ev in new[]{-.20,.10,.40,.60,.30,.15,originalEv})await SetEv(ev);
            Check(developed!.Width==1024 && refining,$"{tag} drag resolution");
            log.WriteLine($"{tag} 7 drag exposures core ms [{string.Join(",",core)}], through UI assignment ms [{string.Join(",",wall)}]");
            var quickGrid=MeasureGrid(developed);
            int from=report.Sequence;
            var drag=Stopwatch.StartNew();
            for(int i=0;i<32;i++)
            {
                Exposure.Value=-.80+i*.05;
                await Task.Delay(18);
            }
            frames=report.Sequence-from;
            Exposure.Value=originalEv;
            EndInteraction();
            while((busy||changed) && drag.ElapsedMilliseconds<30000)await Task.Delay(5);
            Check(!busy && !changed && report.Sequence>from && report.Sequence-from<=34 &&
                report.Pid==initial.Pid && report.Loads==1 && report.Demosaics==1 && Math.Abs(CurrentRecipe.Exposure-originalEv)<.001,
                $"{tag} drag 33 changes, {frames} intermediate and {report.Sequence-from} total replies in {drag.ElapsedMilliseconds} ms");
            Check(developed.Width==2560 && Stats(developed)==before && !refining,$"{tag} release restores same 2560 preview");
            log.WriteLine($"{tag} 1024 to 2560 block mean delta {MeasureGrid(developed).Zip(quickGrid,(a,b)=>Math.Abs(a-b)).Average():F4}");
        }
        await DragTest("landscape");
        Check(Stats(developed!)==neutral,"slider returns to neutral");
        if(!GpuPreview.Disabled)
        {
            sliderPointer=42;Exposure.Value=1.5;Temperature.Value=12000;Contrast.Value=55;
            await ReleaseTest("highlight warm");
            sliderPointer=42;Exposure.Value=-1.5;Temperature.Value=2000;Contrast.Value=-30;
            await ReleaseTest("highlight cool");
            sliderPointer=42;ResetClick(this,new Microsoft.UI.Xaml.RoutedEventArgs());
            await ReleaseTest("extremes reset");
            Check(CurrentRecipe==default && Stats(developed!)==neutral,"extreme temperatures reset without drift");
        }
        var previewGrid=MeasureGrid(developed!);
        var center=new Windows.Foundation.Point(View.ActualWidth/2,View.ActualHeight/2);
        Switch(Layer.Original);
        await NativeZoomAsync(center);
        Check(layer==Layer.Original && FullPreview(original) && NativeScale && Math.Abs(Scale*Dpi-1)<.001,$"original preview {original.Width} x {original.Height}");
        FitView();Switch(Layer.Developed);
        await NativeZoomAsync(center);
        Check(developedNative && developed!.Width>=original.Width*.98 && developed.Height>=original.Height*.98 &&
            developed.Width<=original.Width*1.02 && developed.Height<=original.Height*1.02,
            $"RT 5.13 full-size {developed!.Width} x {developed.Height}, {RenderMs.Text} {Peak.Text} · {timings}");
        Check(Math.Abs(Scale*Dpi-1)<.001 && ImageA.Source==developed.Bitmap,"native 1:1");
        Check(report.Pid==first.Pid && report.Demosaics==1 && report.Loads==1 && report.Scale==1,"switch to native reuses RAW");
        var differences=MeasureGrid(developed).Zip(previewGrid,(a,b)=>Math.Abs(a-b)).Order().ToArray();
        log.WriteLine($"64x40 sRGB block means |delta| on 0..255  mean={differences.Average():F4}  p95={differences[(int)(differences.Length*.95)]:F4}  max={differences.Last():F4}");
        await Snapshot("detail.png");
        if(!GpuPreview.Disabled)
        {
            sliderPointer=42;Exposure.Value=.5;
            Check(live && gpu?.Edge==0 && NativeScale && Math.Abs(Scale*Dpi-1)<.001,"GPU native zoom keeps 1:1");
            Exposure.Value=0;
            await ReleaseTest("native",false);
        }
        offsetX=35;offsetY=60;Draw();
        Check(offsetX==35 && offsetY==60,"pan within native bounds");
        double initialDpi=Dpi;
        MatchDpi(initialDpi*1.5);
        Check(Math.Abs(zoom*initialDpi*1.5-1)<.001 && Math.Abs(offsetX*1.5-35)<.001 &&
            Math.Abs(offsetY*1.5-60)<.001,"simulated DPI change preserves physical position and 1:1");
        MatchDpi(initialDpi);Draw();
        await ReferenceAsync(args[1]);
        await NativeZoomAsync(center);
        Check(layer==Layer.Split && FullPreview(reference!) && Math.Abs(Scale*Dpi-1)<.001,$"native split left {reference!.Width} x {reference.Height}");
        FitView();updating=true;Resolution.SelectedIndex=0;updating=false;
        await RenderAsync();
        Check(report.Stage==2 && report.Pid==first.Pid && report.Loads==1 && report.Demosaics==1 && Stats(developed!)==neutral,"native to preview preserves original rendering");
        await OpenAsync(args[1]);
        Check(original!=null && developed!=null,"16-bit reference TIFF as input");
        log.WriteLine($"TIFF {SourceText.Text} · {PreviewMs.Text} · {RenderMs.Text}");
        var tiff=report;
        await Adjust(.4,0,0);
        Check(tiff.Demosaics==0 && report.Pid==tiff.Pid && report.Loads==1 && report.Stage==4,"TIFF adjustments use same session");
        if(!GpuPreview.Disabled)
        {
            sliderPointer=42;Contrast.Value=20;Temperature.Value=4750;
            await ReleaseTest("TIFF");
        }
        await OpenAsync(args[2]);
        Check(original!=null && developed!=null && developed.Height>developed.Width && original.Height>original.Width,
            $"portrait original {original?.Width}x{original?.Height}, developed {developed?.Width}x{developed?.Height}");
        if(!GpuPreview.Disabled)
        {
            sliderPointer=42;Exposure.Value=-.6;
            await ReleaseTest("portrait");
        }
        if(args.Length>=4)
        {
            await OpenAsync(args[3]);
            Check(original!=null && developed!=null,$"night sky {PreviewMs.Text} · {RenderMs.Text} · {Peak.Text}");
            await Adjust(1.25,4100,12);
            await DragTest("night");
            Switch(Layer.Split);
            await Snapshot("night.png");
            var last=developed;
            updating=true;Resolution.SelectedIndex=1;updating=false;
            var cancelTest=RenderAsync();
            await Task.Delay(80);
            RenderClick(this,new Microsoft.UI.Xaml.RoutedEventArgs());
            updating=true;Resolution.SelectedIndex=0;updating=false;
            Check(!busy && changed && last==developed && State.Text.StartsWith("已取消"),"cancel preserves previous render");
            if(!GpuPreview.Disabled)Check(gpu!.Reference==report && gpu.ShowingExact && GpuPanel.Opacity==1,"cancel retains accepted exact texture");
            // Trigger actual WinUI slider events, including a superseded render.
            Exposure.Value=-.75;
            await cancelTest;
            await Task.Delay(650);
            Exposure.Value=.25;Exposure.Value=.5;Exposure.Value=1.25;
            for(int i=0;i<400 && (busy||changed);i++)await Task.Delay(100);
            Check(!busy && !changed && last!=developed && Stats(developed!)==Stats(last!),"rapid changes apply last recipe");
            var navigating=OpenAsync(args[0]);
            await Task.Delay(420);
            var second=OpenAsync(args[3]);
            await Task.WhenAll(navigating,second);
            await stripTask;
            Check(!busy && !changed && source==Path.GetFullPath(args[3]) && sequence[index]==source && CurrentRecipe==default &&
                layer==Layer.Developed && reference==null,"rapid navigation and clean controls");
            if(!GpuPreview.Disabled)
            {
                Exposure.Value=.45;
                Check(live && sliderPointer==null,"keyboard adjustment starts GPU preview");
                // Invalidate the texture before a geometry redraw, exercising
                // a real failed native draw while no pointer is captured.
                gpu!.Clear();
                Draw();
                await Exact();
                Check(gpu==null && Backend.Text=="CPU 预览" && report.Stage==4 &&
                    Math.Abs(CurrentRecipe.Exposure-.45)<.001,"failed redraw commits pending keyboard recipe on CPU");
            }
        }
        log.WriteLine("COMPLETE");
    }

    // Accumulate identical normalized cells. Do not compare two samples from
    // different physical locations or mix the Lightroom edit into this check.
    static double[] MeasureGrid(Display display)
    {
        const int cols=64, rows=40;
        var grid=new double[cols*rows*3];
        var count=new int[cols*rows];
        using var stream=display.Bitmap.PixelBuffer.AsStream();
        var row=new byte[display.Width*4];
        for(int y=0;y<display.Height;y++)
        {
            stream.ReadExactly(row);
            int line=y*rows/display.Height*cols;
            for(int x=0;x<display.Width;x++)
            {
                int k=line+x*cols/display.Width;
                count[k]++;
                for(int c=0;c<3;c++) grid[k*3+c]+=row[x*4+c];
            }
        }
        for(int i=0;i<grid.Length;i++)grid[i]/=Math.Max(1,count[i/3]);
        return grid;
    }

    async Task Snapshot(string name,Microsoft.UI.Xaml.UIElement? element=null)
    {
        await Task.Delay(300);
        var render=new RenderTargetBitmap();
        await render.RenderAsync(element??Root);
        var pixels=await render.GetPixelsAsync();
        byte[] data=new byte[pixels.Length];
        using(var reader=Windows.Storage.Streams.DataReader.FromBuffer(pixels))reader.ReadBytes(data);
        await SaveSnapshot(name,data,render.PixelWidth,render.PixelHeight);
    }
    static async Task SaveSnapshot(string name,byte[] data,int width,int height)
    {
        using var file=File.Create(System.IO.Path.Combine(App.Results,name));
        using var dest=file.AsRandomAccessStream();
        var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,dest);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,
            (uint)width,(uint)height,96,96,data);
        await encoder.FlushAsync();
    }
}
