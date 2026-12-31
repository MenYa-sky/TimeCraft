using System.Diagnostics;
using Windows.Foundation;

namespace TimeCraft;

// Diagnostic only. Compare actual physical viewport pixels at the last slider
// value with the final, independently computed rtengine result. No alignment
// or normalization of the two captures: a half-pixel move must be visible here.
internal static class Consistency
{
    internal sealed record Result(int Dark,double Bias,double DarkMae,double Dark95,double RgbMae,
        int Stars,int Faint,int Lost,double Peak95,double Center95,double Faint95,double Flux95);
    static double P95(List<double> values)
    {
        if(values.Count==0)return double.NaN;
        values.Sort();
        return values[(int)(.95*values.Count)];
    }
    static int Y(byte[] a,int i)=>(54*a[i*4+2]+183*a[i*4+1]+19*a[i*4]+128)>>8;
    // Native star images span several pixels. Detect on 3x3 means to reject
    // high ISO noise, then measure peaks and centroids in original pixels.
    internal sealed class NativeStars
    {
        readonly List<double> peaks=[], shifts=[], faint=[];
        int lost;
        public void Add(byte[] a,byte[] b,int width,int height)
        {
            int w=width/3,h=height/3;
            var mean=new double[w*h];
            for(int v=0;v<h;v++)for(int u=0;u<w;u++){
                int sum=0;
                for(int y=0;y<3;y++)for(int x=0;x<3;x++)sum+=Y(b,(3*v+y)*width+3*u+x);
                mean[v*w+u]=sum/9.0;
            }
            (double peak,double x,double y) Measure(byte[] pixels,int i,double floor)
            {
                double bg=0;
                for(int v=-15;v<=15;v++)for(int u=-15;u<=15;u++)
                    if(Math.Max(Math.Abs(u),Math.Abs(v))==15)bg+=Y(pixels,i+v*width+u);
                bg/=120;
                double peak=0,sx=0,sy=0,sum=0;
                for(int v=-10;v<=10;v++)for(int u=-10;u<=10;u++){
                    if(u*u+v*v>100)continue;
                    double value=Y(pixels,i+v*width+u)-bg;
                    if(Math.Max(Math.Abs(u),Math.Abs(v))<=4)peak=Math.Max(peak,value);
                    double weight=Math.Max(0,value-floor);
                    sx+=u*weight;sy+=v*weight;sum+=weight;
                }
                return (peak,sx/Math.Max(.01,sum),sy/Math.Max(.01,sum));
            }
            for(int y=6;y<h-6;y++)for(int x=6;x<w-6;x++)
            {
                int i=y*w+x;
                if(mean[i]<20||mean[i]<=mean[i+1]||mean[i]<=mean[i-1])continue;
                bool max=true;
                double sum=0,sq=0;
                int support=0;
                for(int v=-5;v<=5 && max;v++)for(int u=-5;u<=5;u++){
                    double c=mean[i+v*w+u];
                    if((u!=0||v!=0)&&c>=mean[i]){max=false;break;}
                    if(Math.Max(Math.Abs(u),Math.Abs(v))==5){sum+=c;sq+=c*c;}
                }
                if(!max)continue;
                double bg=sum/40,sigma=Math.Sqrt(Math.Max(0,sq/40-bg*bg));
                if(mean[i]-bg<Math.Max(16,5*sigma))continue;
                for(int v=-1;v<=1;v++)for(int u=-1;u<=1;u++)
                    if(mean[i+v*w+u]>bg+sigma*2)support++;
                if(support<4)continue;
                int center=(3*y+1)*width+3*x+1;
                double cut=Math.Max(3,3*sigma);
                var l=Measure(a,center,cut);
                var r=Measure(b,center,cut);
                peaks.Add(Math.Abs(l.peak-r.peak));
                if(mean[i]-bg<50)faint.Add(peaks[^1]);
                if(l.peak<r.peak*.5)lost++;
                shifts.Add(Math.Sqrt(Math.Pow(l.x-r.x,2)+Math.Pow(l.y-r.y,2)));
            }
        }
        public void Report(StreamWriter log)
        {
            log.WriteLine(FormattableString.Invariant($"native tiles stars={peaks.Count} faint={faint.Count} lost={lost} peakP95={P95(peaks):F3} faintP95={P95(faint):F3} centerP95={P95(shifts):F4}"));
            if(peaks.Count<10||faint.Count==0||lost!=0||P95(peaks)>2||P95(faint)>2||P95(shifts)>.15)
                throw new InvalidDataException("native star stability check");
        }
    }

    public static Result Compare(byte[] a,byte[] b,int w,int h)
    {
        if(a.Length!=w*h*4||a.Length!=b.Length)throw new InvalidDataException("viewport size changed");
        var dark=new int[256];
        long signed=0,total=0,channels=0;
        int count=0,valid=0,lost=0;
        var peaks=new List<double>();var shifts=new List<double>();
        var weak=new List<double>();var flux=new List<double>();
        bool Visible(int i)=>a[i*4+3]==255 && b[i*4+3]==255;
        (double mean,double sigma) Ring(byte[] data,int i)
        {
            double sum=0,sq=0;
            for(int v=-5;v<=5;v++)for(int u=-5;u<=5;u++)
            {
                if(Math.Max(Math.Abs(u),Math.Abs(v))!=5)continue;
                int c=Y(data,i+v*w+u);sum+=c;sq+=c*c;
            }
            double mean=sum/40;
            return (mean,Math.Sqrt(Math.Max(0,sq/40-mean*mean)));
        }
        (double peak,double x,double y,double flux) Star(byte[] data,int i,double bg,double floor)
        {
            double sum=0,sx=0,sy=0,peak=0,light=0;
            for(int v=-3;v<=3;v++)for(int u=-3;u<=3;u++)
            {
                if(u*u+v*v>10)continue;
                double z=Y(data,i+v*w+u)-bg;
                if(Math.Max(Math.Abs(u),Math.Abs(v))<=1)peak=Math.Max(peak,z);
                double weight=Math.Max(0,z-floor);
                sx+=u*weight;sy+=v*weight;sum+=weight;light+=z;
            }
            return (peak,sx/Math.Max(.01,sum),sy/Math.Max(.01,sum),light);
        }
        for(int y=6;y<h-6;y++)for(int x=6;x<w-6;x++)
        {
            int i=y*w+x;
            // Exclude letterbox edges independently of the background brush.
            if(!Visible(i-5*w-5)||!Visible(i+5*w+5))continue;
            int right=Y(b,i),d=Y(a,i)-right;
            valid++;
            for(int c=0;c<3;c++)channels+=Math.Abs(a[4*i+c]-b[4*i+c]);
            if(right<=64)
            {
                count++;signed+=d;total+=Math.Abs(d);dark[Math.Abs(d)]++;
            }
            // Select isolated, multi-pixel peaks in the upper sky of the
            // reference. Reject ties, single-pixel hot pixels and most noise.
            if(y>=h*.55 || right<16 || right<=Y(b,i-1)||right<=Y(b,i+1)||
                right<=Y(b,i-w)||right<=Y(b,i+w))continue;
            bool maximum=true;
            for(int v=-3;v<=3 && maximum;v++)for(int u=-3;u<=3;u++)
                if((u!=0||v!=0) && Y(b,i+v*w+u)>=right){maximum=false;break;}
            if(!maximum)continue;
            var ring=Ring(b,i);
            if(right-ring.mean<Math.Max(14,ring.sigma*5))continue;
            int support=0;
            for(int v=-1;v<=1;v++)for(int u=-1;u<=1;u++)
                if(Y(b,i+v*w+u)>ring.mean+Math.Max(3,ring.sigma*2))support++;
            if(support<3)continue;
            double cut=Math.Max(2,ring.sigma*1.5);
            var exact=Star(b,i,ring.mean,cut);
            var live=Star(a,i,Ring(a,i).mean,cut);
            double delta=Math.Abs(live.peak-exact.peak);
            peaks.Add(delta);
            if(exact.peak<50)weak.Add(delta);
            if(live.peak<exact.peak*.5)lost++;
            shifts.Add(Math.Sqrt(Math.Pow(live.x-exact.x,2)+Math.Pow(live.y-exact.y,2)));
            flux.Add(Math.Abs(live.flux-exact.flux));
        }
        if(valid==0)throw new InvalidDataException("empty viewport");
        int p95=0,n=0;
        while(p95<255 && (n+=dark[p95])<count*.95)p95++;
        return new(count,signed/(double)Math.Max(1,count),total/(double)Math.Max(1,count),p95,
            channels/(valid*3.0),peaks.Count,weak.Count,lost,P95(peaks),P95(shifts),P95(weak),P95(flux));
    }
}

public sealed partial class MainWindow
{
    // A small, deterministic uncompressed float TIFF with no ICC profile.
    // Generate only in the diagnostic cache, never in a source directory.
    async Task CheckFloatHeadroom(StreamWriter log)
    {
        const int w=640,h=384;
        float[] levels=[0,.003f,.03f,.18f,.5f,1,2,3];
        string path=Path.Combine(App.Results,"linear-wedge.tif");
        using var file=new MemoryStream();
        using(var writer=new BinaryWriter(file,System.Text.Encoding.UTF8,true))
        {
            const int entries=11,bits=8+2+entries*12+4,format=bits+6,pixels=format+6;
            writer.Write((ushort)0x4949);writer.Write((ushort)42);writer.Write(8);writer.Write((ushort)entries);
            void Field(ushort tag,ushort type,int count,int value)
            {
                writer.Write(tag);writer.Write(type);writer.Write(count);writer.Write(value);
            }
            Field(256,4,1,w);Field(257,4,1,h);Field(258,3,3,bits);Field(259,3,1,1);
            Field(262,3,1,2);Field(273,4,1,pixels);Field(277,3,1,3);Field(278,4,1,h);
            Field(279,4,1,w*h*12);Field(284,3,1,1);Field(339,3,3,format);
            writer.Write(0);
            for(int i=0;i<3;i++)writer.Write((ushort)32);
            for(int i=0;i<3;i++)writer.Write((ushort)3);
            for(int y=0;y<h;y++)foreach(float level in levels)
                for(int j=0;j<3*w/levels.Length;j++)writer.Write(level);
        }
        if(!File.Exists(path)){
            using var target=new FileStream(path,FileMode.CreateNew,FileAccess.Write);
            file.Position=0;file.CopyTo(target);
        }else if(new FileInfo(path).Length!=file.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(file.ToArray()))
            throw new InvalidDataException("Unexpected content in test fixture path");
        // Feed the real TIFF to an isolated develop worker, bypassing the
        // camera-thumbnail reader. This checks the color pipeline only.
        using var worker=new Develop(path);
        var recipe=new Recipe(-2,0,0);
        var result=await Task.Run(()=>worker.RunAsync(recipe,2560,true,CancellationToken.None));
        if(gpu==null||result.Preview==null||result.Image.Width!=w||result.Image.Height!=h)
            throw new InvalidDataException("missing float TIFF preview");
        gpu.Upload(result.Preview,2560);
        gpu.Accept(result);
        gpu.Present(GpuPanel,false,recipe,0,0,w,h,0);
        var a=gpu.Read(w,h);
        var b=result.Image.Bgra;
        int[] Centers(byte[] data)=>Enumerable.Range(0,levels.Length)
            .Select(i=>(int)data[4*(w*(h/2)+(2*i+1)*w/(2*levels.Length))+1]).ToArray();
        var preview=Centers(a);
        var exact=Centers(b);
        log.WriteLine($"linear TIFF -2 EV green: GPU [{string.Join(',',preview)}] exact [{string.Join(',',exact)}]");
        if(preview[5]>=preview[6] || preview[6]>=preview[7] || exact[5]>=exact[6] || exact[6]>=exact[7] ||
            preview.Zip(exact,(x,y)=>Math.Abs(x-y)).Max()>2)throw new InvalidDataException("lost float highlight headroom");
    }

    async Task CheckConsistency(string[] paths,StreamWriter log)
    {
        if(paths.Length==0)throw new ArgumentException("Expected at least one NEF");
        async Task Compare(string tag,double ev,int temp,int contrast,bool save=false)
        {
            sliderPointer=42;
            updating=true;
            Exposure.Value=ev;White.SelectedIndex=temp==0?0:1;
            Temperature.Value=temp==0?5200:temp;Contrast.Value=contrast;
            updating=false;
            Schedule();
            if(gpu==null || gpu.ShowingExact || !live || busy || GpuPanel.Opacity!=1)throw new InvalidDataException("Missing live frame");
            var initial=report;
            var recipe=CurrentRecipe;
            int w=gpu.Width,h=gpu.Height;
            var before=gpu.Read(w,h,true);
            byte[][] Tiles()
            {
                var samples=new List<byte[]>();
                double oldX=offsetX,oldY=offsetY;
                foreach(double y in new[]{.39,.24,.09})foreach(double x in new[]{-.36,-.12,.12,.36})
                {
                    offsetX=developed!.Width*x/Dpi;offsetY=developed.Height*y/Dpi;
                    Draw();
                    samples.Add(gpu.Read(w,h,true));
                }
                offsetX=oldX;offsetY=oldY;Draw();
                return samples.ToArray();
            }
            bool native=tag=="night-native";
            var locations=native?Tiles():null;
            var timer=Stopwatch.StartNew();
            EndInteraction();
            while((busy||changed) && timer.Elapsed.TotalSeconds<45)await Task.Delay(5);
            if(busy||changed||live||refining||recipe!=CurrentRecipe||report.Pid!=initial.Pid||
                report.Sequence!=initial.Sequence+1 || report.Demosaics!=1)
                throw new InvalidDataException("stale or missing exact result");
            var elapsed=timer.ElapsedMilliseconds;
            if(gpu==null || !gpu.ShowingExact || gpu.Reference!=report || GpuPanel.Opacity!=1)
                throw new InvalidDataException("lost reference surface");
            var after=gpu.Read(w,h,true);
            var m=Consistency.Compare(before,after,w,h);
            log.WriteLine(FormattableString.Invariant($"{tag} {w}x{h} ev={ev} K={temp} contrast={contrast} exact={elapsed}ms dark={m.Dark} bias={m.Bias:F4} darkMAE={m.DarkMae:F4} darkP95={m.Dark95} RGB_MAE={m.RgbMae:F4} stars={m.Stars} faint={m.Faint} lost={m.Lost} peakP95={m.Peak95:F3} faintP95={m.Faint95:F3} centerP95={m.Center95:F4} fluxP95={m.Flux95:F3}"));
            if(locations!=null)
            {
                var final=Tiles();
                var stars=new Consistency.NativeStars();
                for(int i=0;i<final.Length;i++)stars.Add(locations[i],final[i],w,h);
                stars.Report(log);
            }
            if(m.Dark==0 || m.DarkMae>.5 || m.Dark95>2 || m.RgbMae>.65 ||
                (!native && (m.Stars<50 || m.Faint<10 || m.Lost>0 || m.Center95>.15 ||
                m.Peak95>2 || m.Faint95>2 || m.Flux95>12)))
                throw new InvalidDataException(tag+" failed stability check");
            if(save)
            {
                await SaveSnapshot(tag+"-drag.png",before,w,h);
                await SaveSnapshot(tag+"-release.png",after,w,h);
            }
        }
        await OpenAsync(paths[0]);
        await stripTask;
        log.WriteLine($"Scene {NameLabel.Text} {gpu?.Adapter}");
        await Compare("night-fit",1.75,4600,32,true);
        await Compare("night-low",.35,4100,12);
        await Compare("night-raised",2.5,3650,48);
        await Compare("night-camera",0,0,0);
        var center=new Point(View.ActualWidth/2,View.ActualHeight/2);
        await NativeZoomAsync(center);
        if(!developedNative || !NativeScale)throw new InvalidDataException("expected native");
        offsetY=developed!.Height*.21/Dpi;Draw();
        await Compare("night-native",1.75,4600,32,true);
        FitView();
        await Compare("night-full-fit",1.25,4100,12,true);
        updating=true;Resolution.SelectedIndex=0;updating=false;
        for(int i=1;i<paths.Length;i++){
            await OpenAsync(paths[i]);await stripTask;
            log.WriteLine($"Scene {NameLabel.Text}");
            await Compare($"night-adjacent-{i}",1.75,4600,32);
        }
        await CheckFloatHeadroom(log);
        log.WriteLine("COMPLETE");
    }
}
