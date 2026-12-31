using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Re-bin the actual RGB16 result in linear light. Compare the whole image
    // and a separate band at the fixed mask, not just a few preview pixels.
    static Frame Rebin(MasterImage image,Frame proxy,bool rawGrid=false)
    {
        int w=proxy.Width,h=proxy.Height;
        int sw=image.Width,sh=image.Height;
        int step=rawGrid?(Math.Max(sw,sh)+1279)/1280:0;
        if(step>0&&(w!=(sw+step-1)/step||h!=(sh+step-1)/step))throw new InvalidDataException("RAW 代理取样网格和画幅不匹配");
        var bits=MemoryMarshal.Cast<byte,ushort>(image.Rgb16);
        double[] lut=Enumerable.Range(0,65536).Select(i=>{
            double x=i/65535.0;
            return x<=.04045?x/12.92:Math.Pow((x+.055)/1.055,2.4);
        }).ToArray();
        byte Encode(double x)=>(byte)Math.Round(255*(x<=.0031308?12.92*x:1.055*Math.Pow(x,1/2.4)-.055));
        byte[] bgra=new byte[4*w*h];
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            int top=(int)Math.Round(y*(double)sh/h),bottom=(int)Math.Round((y+1)*(double)sh/h);
            int left=(int)Math.Round(x*(double)sw/w),right=(int)Math.Round((x+1)*(double)sw/w);
            if(step>0)
            {
                top=y*step;bottom=Math.Min(sh,top+step);
                left=x*step;right=Math.Min(sw,left+step);
            }
            double r=0,g=0,b=0;
            for(int v=top;v<bottom;v++)
            for(int k=3*(v*sw+left);k<3*(v*sw+right);k+=3)
            {r+=lut[bits[k]];g+=lut[bits[k+1]];b+=lut[bits[k+2]];}
            int count=(bottom-top)*(right-left),i=4*(y*w+x);
            bgra[i]=Encode(b/count);bgra[i+1]=Encode(g/count);bgra[i+2]=Encode(r/count);bgra[i+3]=255;
        }
        return proxy with{Bgra=bgra};
    }

    async Task CheckMaster(string[] args,StreamWriter log,Action<bool,string> check,bool video=false)
    {
        SetWorkspace(Workbench.Time);
        bool stack=args.Contains("--stacked"),save=args.Contains("--save-frame");
        string? rawFolder=stack&&args.Length>=3?args[2]:null;
        string[] photos=args.Where(Reader.Supports).ToArray();
        var clock=Stopwatch.StartNew();
        if(stack)await OpenTime(args[1]);else await OpenTime("",0,photos);
        await timeStripTask;
        check(clip!=null,"open "+TimeNotice.Text);
        var original=clip!;
        int n=original.Count,mid=n/2;
        log.WriteLine($"import {clock.ElapsedMilliseconds} ms {original.Source?.ProxySummary}");
        if(!stack&&!video)
        {
            var before=keys;
            clock.Restart();await OpenTime("",0,photos);await timeStripTask;
            var src=clip!.Source!;
            log.WriteLine($"second import {clock.ElapsedMilliseconds} ms {src.ProxySummary}");
            check(clip!=original&&src.Hits==n&&keys.Mask!.Sky.SequenceEqual(before.Mask!.Sky)&&
                before.Light!.Correction.SequenceEqual(keys.Light!.Correction),"cache hit, identical matte and deflicker");
            using var store=new ProxyStore(readOnly:true);
            var key=src.CacheKey(0);
            check(key!=ProxyStore.Key(src.Raw,src.Digests[0],new string('0',64))&&
                (!src.Raw||key!=ProxyStore.Key(true,new string('0',64),src.Digests[0])),"source and WB anchor invalidate cache");
            var record=File.ReadAllBytes(store.FileFor(key));
            record[^40]^=1;
            check(ProxyStore.Parse(record,key)==null&&store.Read(key)!=null,"reject damaged cache, real record intact");
        }
        else if(stack&&n>=3){await AnalyzeTime();await timeSeekTask;}
        var current=clip!;
        check(n<=(video?120:8)&&(!stack||current.Origin!=null),"short reference sequence");
        var k=keys.Snapshot();
        k.Tracks[1][0]=new(.20f,.5f,.6f,stack?0:-.15f,stack?0:.12f);
        k.Tracks[1][n-1]=new(.48f,.5f,.6f,stack?0:.20f,stack?0:.24f);
        k.Tracks[3][0]=new(.65f,.5f,.6f);
        k.Tracks[3][n-1]=new(.35f,.5f,.6f);
        k.Tracks[2][mid]=new(-.22f,.75f,1.35f);
        k.Tracks[4][mid]=new(.15f,.6f,1.2f);
        keys=k;SelectTimeLayer(1);SeekTime(mid);await timeSeekTask;
        if(video)
        {
            await CheckVideo(args,rawFolder,log,check);
            return;
        }
        string prefix=stack?(current.Scale==1?"full-stack":"stack"):current.Source!.Raw?"nef":"tiff";
        await Snapshot("master-"+prefix+".png");
        var job=new MasterRender(current,k.Snapshot(),0,n);
        using var cts=new CancellationTokenSource();cts.Cancel();
        bool aborted=false;
        try{await job.Render(rawFolder,(_,_)=>throw new Exception("cancel failed"),_=>{},cts.Token);}
        catch(OperationCanceledException){aborted=true;}
        check(aborted,"cancel before rendering");
        if(!stack)
        {
            var wrong=job with{Keys=k with{ContentId=new string('0',64)}};
            bool mismatch=false;
            try{await wrong.Render(null,(_,_)=>throw new Exception("used stale recipe"),_=>{},CancellationToken.None);}
            catch(IOException){mismatch=true;}
            check(mismatch,"reject recipe for replaced source");
        }
        if(stack&&current.Scale==4)
        {
            bool missing=false;
            try{await job.Render(null,(_,_)=>throw new Exception("used JPEG"),_=>{},CancellationToken.None);}
            catch(IOException){missing=true;}
            check(missing,"no substitution for missing NEF");
        }
        var preview=new Frame[n];
        for(int i=0;i<n;i++)preview[i]=current.Apply(await current.Read(i,1280,CancellationToken.None),k,i);
        string digest="";
        int rendered=0;
        await Task.Run(()=>job.Render(rawFolder,(i,result)=>{
            var p=preview[i];
            if(i==mid)digest=Convert.ToHexString(SHA256.HashData(result.Rgb16));
            void Compare(bool grid)
            {
                var q=Rebin(result,p,grid);
                long sum=0,band=0;
                int border=0;
                for(int j=0;j<p.Width*p.Height;j++)
                {
                    int delta=0;
                    for(int c=0;c<3;c++)delta+=Math.Abs(p.Bgra[j*4+c]-q.Bgra[j*4+c]);
                    sum+=delta;
                    if(stack?Math.Abs(j/p.Width-current.Origin!.Boundary[(int)((j%p.Width+.5)*current.Width/p.Width)]*
                        (double)p.Height/current.Height)<2:k.Mask!.Weights[j] is >0 and <255){border++;band+=delta;}
                }
                double error=sum/(3.0*p.Width*p.Height);
                var ev=LightCurve.Measure(q)[0]-LightCurve.Measure(p)[0];
                log.WriteLine($"{(grid?"skip-grid":"frame")} {i+1} {result.Width}x{result.Height} RGB MAE {error:F4} edge MAE {band/(3.0*Math.Max(1,border)):F4} dEV {ev:F5} compensation {k.Light?.Ev(i):F6}");
                check(error<4&&Math.Abs(ev)<.03&&band/(3.0*Math.Max(1,border))<(stack||current.Source?.Raw!=true?5:12),
                    "proxy vs master "+(i+1));
            }
            Compare(false);
            if(current.Source?.Raw==true)Compare(true);
            rendered++;
        },log.WriteLine,CancellationToken.None));
        check(rendered==n&&digest.Length==64,"rendered complete range");
        if(save)
        {
            var folder=await ExportMaster(App.Results,rawFolder,mid,mid+1);
            check(folder!=null&&File.Exists(Path.Combine(folder,"master.json")),"single frame export "+TimeNotice.Text);
            using var report=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder!,"master.json")));
            var row=report.RootElement.GetProperty("frames")[0];
            check(row.GetProperty("ordinal").GetInt32()==mid+1&&row.GetProperty("center").GetString()==current.Centers[mid]&&
                row.GetProperty("compensationEv").GetSingle()==(k.Light?.Ev(mid)??0),"native frame mapping");
            var saved=TimeKeys.Read(Path.Combine(folder!,"keyframes.json"),current);
            check(saved.Evaluate(mid).SequenceEqual(k.Evaluate(mid))&&(stack||saved.Mask!.Sky.SequenceEqual(k.Mask!.Sky)),"export snapshot");
            using var stream=File.OpenRead(Path.Combine(folder!,$"frame-{mid+1:D6}.tif"));
            using var reader=new BinaryReader(stream);
            check(reader.ReadUInt16()==0x4949&&reader.ReadUInt16()==42,"TIFF header");
            stream.Position=8;
            int tags=reader.ReadUInt16();int offset=0,bytes=0;
            for(int j=0;j<tags;j++)
            {
                int tag=reader.ReadUInt16();reader.ReadUInt16();reader.ReadInt32();
                int value=reader.ReadInt32();
                if(tag==273)offset=value;
                if(tag==279)bytes=value;
            }
            stream.Position=offset;
            check(bytes==stream.Length-offset&&Convert.ToHexString(await SHA256.HashDataAsync(stream))==digest,
                "written RGB16 equals corresponding frame of full render");
            log.WriteLine(folder);
        }
        else if(n>1)
        {
            string single="";
            var cut=job with{Start=mid,End=mid+1};
            await Task.Run(()=>cut.Render(rawFolder,(i,result)=>single=Convert.ToHexString(SHA256.HashData(result.Rgb16)),
                log.WriteLine,CancellationToken.None));
            check(digest==single,"single frame matches whole render RGB16");
        }
    }
}
