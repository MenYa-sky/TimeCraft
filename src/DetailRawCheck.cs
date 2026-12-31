using System.Buffers.Binary;
using System.Diagnostics;

namespace TimeCraft;

internal sealed partial class Develop
{
    // The stacker owns this mapping until the write callback returns and ACK is sent.
    // Reuse exactly the same alignment and pixels for both branches of the measurement.
    internal Task ProbeDenoise(MasterRender before,MasterRender after,BatchPlan plan,
        Action<int,MasterImage,MasterImage> compare,Action<string> report,CancellationToken ct)=>
        StackMaster(before,plan,(i,input)=>compare(i,input,FromMap(after,i,plan.Width,plan.Height)),report,ct);
}

public sealed partial class MainWindow
{
    async Task CheckStarDetail(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        SetWorkspace(Workbench.Time);
        int index=int.Parse(args[3])-1;
        await OpenTime(args[1],index);await timeStripTask;await timeSeekTask;
        check(clip?.Origin!=null&&clip.Scale==4&&timeLoaded==index,"open RAW stack "+TimeNotice.Text);
        var current=clip!;
        var neutral=TimeKeys.Create(current.Id);
        var sky=new GradeTrack(Guid.NewGuid(),1,0,new()).SetTone(20,index,.60f).SetTone(21,index,.70f);
        var recipe=neutral.WithGrades([sky]);
        var proxy=current.Apply(await current.Read(index,1280,ct),recipe,index);
        var timer=Stopwatch.StartNew();
        await Task.Run(async ()=>{
            var plan=current.Origin!.Bind(current,args[2],ct);
            var job=new MasterRender(current,neutral,index,index+1);
            using var worker=new Develop(plan.Inputs[plan.Radius].Path);
            Frame? pair=null;
            await worker.ProbeDenoise(job,job with{Keys=recipe},plan,(i,input,output)=>{
                check(i==index&&input.Width==current.Width&&input.Height==current.Height,
                    $"raw pair frame {i+1}, {input.Width} x {input.Height}, {timer.Elapsed.TotalSeconds:F1}s");
                var reduced=Rebin(output,proxy);
                double sum=0;
                for(int k=0;k<proxy.Bgra.Length;k++)if(k%4!=3)sum+=Math.Abs(proxy.Bgra[k]-reduced.Bgra[k]);
                double mae=sum/(3d*proxy.Width*proxy.Height);
                check(mae<5,$"denoised proxy vs master MAE={mae:F4}/255");
                pair=StarPair(input,output);
                MeasureStars(input,output,current.Origin.Boundary,log,check);
            },log.WriteLine,ct);
            plan.Validate(ct);
            if(pair!=null)
            {
                var path=Path.Combine(App.Results,"detail-pair-"+NewTimeName()+".png");
                using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                await file.WriteAsync(await Landscape.Pack(pair,false),ct);
                log.WriteLine(path);
            }
        });
    }

    // Same 1:1 crop and fixed linear stretch in display code values, for inspection
    // only. All measurements below use the unmodified 16-bit outputs.
    static Frame StarPair(MasterImage input,MasterImage output)
    {
        int w=Math.Min(input.Width,640),h=Math.Min(input.Height/2,480);
        int left=(input.Width-w)/2,top=input.Height/4-h/2;
        var pixels=new byte[w*2*h*4];
        for(int y=0;y<h;y++)
        for(int x=0;x<2*w;x++)
        {
            var src=x<w?input.Rgb16:output.Rgb16;
            int p=6*((top+y)*input.Width+left+x%w),k=4*(y*2*w+x);
            for(int c=0;c<3;c++)
            {
                double code=BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(p+2*(2-c),2))/257d;
                pixels[k+c]=(byte)Math.Clamp(Math.Round((code-12)*4),0,255);
            }
            pixels[k+3]=255;
        }
        return new Frame(pixels,2*w,h,2*w,h,"降噪前后核对",0);
    }

    // RGB16 sRGB, in 8-bit-equivalent code values. Use a fixed sky ROI on the
    // fixed-camera test sequence. These are point candidates, not a star catalog.
    static void MeasureStars(MasterImage before,MasterImage after,int[] ridge,StreamWriter log,Action<bool,string> check)
    {
        int w=before.Width,h=before.Height;
        var a=before.Rgb16;var b=after.Rgb16;
        double Sample(byte[] data,int p,bool color=false)
        {
            int k=6*p;
            double r=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(k,2));
            double g=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(k+2,2));
            double blue=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(k+4,2));
            return (color?r-blue:.2126*r+.7152*g+.0722*blue)/257;
        }
        static double Median(List<double> data)
        {
            data.Sort();
            return data.Count==0?double.NaN:data[data.Count/2];
        }
        double Noise(byte[] data,bool color)
        {
            // Median absolute high-pass residual limits the contribution of stars.
            var values=new List<double>();
            for(int y=h/10;y<h*4/10;y+=5)
            for(int x=w/5;x<w*4/5;x+=5)
            {
                if(y+5>=ridge[x])continue;
                int p=y*w+x;
                double near=(Sample(data,p-1,color)+Sample(data,p+1,color)+Sample(data,p-w,color)+Sample(data,p+w,color))/4;
                values.Add(Math.Abs(Sample(data,p,color)-near));
            }
            return Median(values);
        }
        double l0=Noise(a,false),l1=Noise(b,false),c0=Noise(a,true),c1=Noise(b,true);
        double sigma=l0*1.4826/Math.Sqrt(1.25);
        int[] neighbors=[-w-1,-w,-w+1,-1,1,w-1,w,w+1];
        int[] annulus=(from y in Enumerable.Range(-5,11) from x in Enumerable.Range(-5,11)
                       where x*x+y*y is >=16 and <=25 select y*w+x).ToArray();
        var peaks=new List<double>();var signals=new List<double>();
        double Background(byte[] data,int p)
        {
            double sum=0;
            foreach(int d in annulus)sum+=Sample(data,p+d);
            return sum/annulus.Length;
        }
        for(int y=h/10;y<h*4/10;y++)
        for(int x=w/5;x<w*4/5;x++)
        {
            if(y+5>=ridge[x])continue;
            int p=y*w+x;
            double center=Sample(a,p);
            if(center<Sample(a,p-1)||center<=Sample(a,p+1)||center<Sample(a,p-w)||center<=Sample(a,p+w))continue;
            double bg=Background(a,p),peak=center-bg;
            if(peak<4*sigma||peak>10*sigma||bg>55)continue;
            double total=peak;
            int support=0;
            foreach(int d in neighbors)
            {
                double v=Sample(a,p+d)-bg;
                if(v>peak){support=-1;break;}
                if(v>peak*.35)support++;
                total+=v;
            }
            if(support<3||total<peak*3)continue;
            double floor=Background(b,p),tip=Sample(b,p)-floor,flux=tip;
            foreach(int d in neighbors)flux+=Sample(b,p+d)-floor;
            peaks.Add(tip/peak);signals.Add(flux/total);
        }
        double keepPeak=Median(peaks),keepSignal=Median(signals);
        log.WriteLine($"sky residual luma {l0:F5} -> {l1:F5}, R-B {c0:F5} -> {c1:F5}, sigma estimate {sigma:F5}");
        log.WriteLine($"candidates {peaks.Count}, median peak ratio {keepPeak:F5}, 3x3 signal ratio {keepSignal:F5}");
        if(peaks.Count>0)
        {
            foreach(var (name,ratios) in new[]{("peaks",peaks),("signals",signals)})
                log.WriteLine($"{name} p10={ratios[ratios.Count/10]:F5}, p90={ratios[ratios.Count*9/10]:F5}, below 80%={ratios.Count(v=>v<.8)}, above 120%={ratios.Count(v=>v>1.2)}");
        }
        check(l1<l0&&c1<c0,"both high-frequency residuals decrease");
        check(peaks.Count>=20&&keepPeak>.75&&keepSignal>.8,"faint point contrast and integrated signal retained");
        int leaks=0;
        for(int x=0;x<w;x++)
        for(int y=ridge[x];y<h;y+=7)
        {
            int k=(y*w+x)*6;
            if(!a.AsSpan(k,6).SequenceEqual(b.AsSpan(k,6)))leaks++;
        }
        check(leaks==0,$"sampled ground changes {leaks}");
    }
}
