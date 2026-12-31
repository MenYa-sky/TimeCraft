using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Graphics.Imaging;

namespace TimeCraft;

internal sealed record StackOrigin(StackInput[] Inputs,long[] Times,int[] Boundary,int Feather,int[] SkyRadii,string?[] Digests,MeteorTrail[]? Trails=null,bool Legacy=false,bool V9=false,int[]? GroundMasks=null,RawStyle? Color=null)
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<int,string> frameHashes=new();
    public async Task<string> Identify(int index,Stream file,bool verify,CancellationToken ct)
    {
        if(!verify&&frameHashes.TryGetValue(index,out var known))return known;
        string digest=await ProxyStore.Fingerprint(file,ct);
        file.Position=0;
        if((Digests[index] is {} expected&&digest!=expected)||frameHashes.GetOrAdd(index,digest)!=digest)
            throw new IOException($"第 {index+1} 帧与堆栈记录不符，请核对序列");
        return digest;
    }
    public BatchPlan Bind(TimeClip clip,string root,CancellationToken ct,Func<string,StackInput>? verifiedInput=null)
    {
        // Legacy manifests list leaf names only. Never consume a directory
        // from a project file or trust a newly selected file just by name.
        if(Inputs.Any(f=>f.Path!=Path.GetFileName(f.Path)||f.Path.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
            throw new IOException("原片文件名无效");
        var inputs=BatchPlan.Select(Inputs.Select(f=>Path.Combine(root,f.Path)),ct,verifiedInput);
        for(int i=0;i<inputs.Length;i++)
            if(Inputs[i].Path!=Path.GetFileName(inputs[i].Path)||Inputs[i].Size!=inputs[i].Size||Inputs[i].Modified!=inputs[i].Modified)
                throw new IOException($"原片不匹配，请检查 {Inputs[i].Path}");
        return new(inputs,new(clip.Sky/2,clip.Land/2,Feather,Boundary,false,Trails),clip.Width,clip.Height,1,Legacy,V9,Color);
    }
}

internal static class TiffPixels
{
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_reduce_tiff_v11([In]byte[] input,nuint bytes,nuint sw,nuint sh,
        [Out]byte[] output,nuint len,nuint w,nuint h);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_reduce_reference_v61([In]byte[] input,nuint bytes,nuint sw,nuint sh,
        [Out]byte[] output,nuint len,nuint w,nuint h);
    public static async Task<byte[]> Read(BitmapDecoder decoder,bool stack,CancellationToken ct,bool alpha=false)
    {
        ct.ThrowIfCancellationRequested();
        var data=await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba16,alpha?BitmapAlphaMode.Straight:BitmapAlphaMode.Ignore,new BitmapTransform(),
            stack?ExifOrientationMode.IgnoreExifOrientation:ExifOrientationMode.RespectExifOrientation,
            stack?ColorManagementMode.DoNotColorManage:ColorManagementMode.ColorManageToSRgb);
        ct.ThrowIfCancellationRequested();
        return data.DetachPixelData();
    }
    public static async Task<Frame> Reduce(BitmapDecoder decoder,bool stack,int sw,int sh,int edge,CancellationToken ct,bool alpha=false)
    {
        double scale=Math.Min(1,(double)edge/Math.Max(sw,sh));
        int w=Math.Max(1,(int)Math.Round(sw*scale)),h=Math.Max(1,(int)Math.Round(sh*scale));
        var src=await Read(decoder,stack,ct,alpha);
        var output=new byte[4*w*h];
        int ok=alpha
            ?tc_reduce_reference_v61(src,(nuint)src.Length,(nuint)sw,(nuint)sh,output,(nuint)output.Length,(nuint)w,(nuint)h)
            :tc_reduce_tiff_v11(src,(nuint)src.Length,(nuint)sw,(nuint)sh,output,(nuint)output.Length,(nuint)w,(nuint)h);
        if(ok!=1)
            throw new IOException("TIFF 代理尺寸不匹配");
        ct.ThrowIfCancellationRequested();
        return new(output,w,h,sw,sh,stack?"堆栈预览":"TIFF 预览",0);
    }
}

internal sealed record MasterImage(int Width,int Height,byte[] Rgb16);
internal sealed record MasterRender(TimeClip Clip,TimeKeys Keys,int Start,int End)
{
    internal bool CpuStack { get; init; }
    MasterRender NewJob()=>new(Clip,Keys,Start,End){CpuStack=CpuStack};
    public int Count=>End-Start;
    public string SourceKind=>Clip.Source!=null?(Clip.Source.Raw?"NEF":"TIFF"):Clip.Scale==4?"NEF-stack":"TIFF-stack";
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_master_v18(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_master_v20(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_master_v21(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    internal static extern int tc_master_v22(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    internal static extern int tc_master_v26(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count,
        [In]byte[] maps,nuint mapLength,nuint gridWidth,nuint gridHeight,[In]float[] mix,nuint mixLength);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_master_v27(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[] mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count,
        [In]byte[]? maps,nuint mapLength,nuint gridWidth,nuint gridHeight,[In]float[]? mix,nuint mixLength);
    byte[]? originalSky;
    TimeCoverage.Window? originalWindow;

    internal delegate int PhotoGrade(nint raw,byte[]? rgba,nuint bytes,nuint w,nuint h,TimeGrade[] grades,
        float skyEv,float groundEv,byte[]? mask,nuint len,nuint mw,nuint mh,int soft,int[]? boundary,nuint cols,
        int feather,byte[] output,nuint size,float[] data,nuint count,float[] ops,nuint length);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    internal static extern int tc_master_v24(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count,[In]float[] ops,nuint length);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    internal static extern int tc_master_v25(nint raw,[In]byte[]? rgba,nuint bytes,nuint w,nuint h,[In]TimeGrade[] grades,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,nuint mw,nuint mh,int soft,[In]int[]? boundary,nuint cols,
        int feather,[Out]byte[] output,nuint size,[In]float[] data,nuint count,[In]float[] ops,nuint length,[In]byte[] guide,nuint guideLength);
    internal static int OriginalPhoto(nint raw,byte[]? rgba,nuint bytes,nuint w,nuint h,TimeGrade[] grades,
        float skyEv,float groundEv,byte[]? mask,nuint len,nuint mw,nuint mh,int soft,int[]? boundary,nuint cols,
        int feather,byte[] output,nuint size,float[] data,nuint count,float[] ops,nuint length)=>
        tc_master_v22(raw,rgba,bytes,w,h,grades,skyEv,groundEv,mask,len,mw,mh,soft,boundary,cols,feather,output,size,data,count);

    delegate int MasterGrade(nint raw,byte[]? rgba,nuint bytes,nuint w,nuint h,TimeGrade[] grades,
        float skyEv,float groundEv,byte[]? mask,nuint len,nuint mw,nuint mh,int soft,int[]? boundary,nuint cols,
        int feather,byte[] output,nuint size,float[] data,nuint count);

    (TimeKeys? Before,CancellationToken Token,bool Capture)? proof;
    MasterImage? comparisonImage;
    ProofSource? proofSource;

    internal MasterImage Grade(int i,int w,int h,nint raw,byte[]? rgba,CancellationToken ct=default)
    {
        if(proof is not {} trial)return Grade(Keys,i,w,h,raw,rgba,ct);
        var result=GradeProof(trial.Before,i,w,h,raw,rgba,trial.Token);
        comparisonImage=result.Before;
        // The TIFF buffer or native mapping is still owned by this frame.
        if(trial.Capture)proofSource=ProofSource.FromFrame(Clip,i,w,h,raw,rgba,trial.Token);
        return result.Current;
    }

    internal (MasterImage Current,MasterImage? Before) GradeProof(TimeKeys? before,int i,int w,int h,
        nint raw,byte[]? rgba,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateRecipe();
        var current=Grade(Keys,i,w,h,raw,rgba,ct);
        ct.ThrowIfCancellationRequested();
        var comparison=before==null?null:Grade(before,i,w,h,raw,rgba,ct);
        ct.ThrowIfCancellationRequested();
        return (current,comparison);
    }

    MasterImage Grade(TimeKeys keys,int i,int w,int h,nint raw,byte[]? rgba,CancellationToken ct)
    {
        var mask=keys.Mask;
        var origin=Clip.Origin;
        if(i<Start||i>=End||w<1||h<1||(long)w*h>105_000_000||
            (raw==0?rgba?.Length!=w*h*8:(long)w*h>64_000_000))throw new IOException("原尺寸像素缓冲区不匹配");
        if(Clip.Source is {} src)
        {
            int step=src.Raw?(Math.Max(w,h)+1279)/1280:1;
            if(mask==null||(src.Raw?(mask.Width!=(w+step-1)/step||mask.Height!=(h+step-1)/step):
                (Clip.Width!=w||Clip.Height!=h)))throw new IOException("原片尺寸与代理蒙版不匹配");
        }
        else if(origin==null||w!=Clip.Width||h!=Clip.Height)throw new IOException("原尺寸堆栈画幅不匹配");
        var bytes=GC.AllocateUninitializedArray<byte>(checked(6*w*h));
        var data=keys.Edge!=null||keys.Grades!=null?GradeRender.Pack(keys,i):[];
        MasterGrade run=keys.Version switch
        {
            8=>tc_master_v22,7=>tc_master_v21,_=>tc_master_v20
        };
        if(keys.Edge is {} edge)
        {
            if(edge.Width!=w||edge.Height!=h)throw new IOException("原片与细化蒙版尺寸不同，请重新细化");
            var sky=originalSky??=edge.Sky.Decode(w*h,null);
            using var coverage=TimeCoverage.Has(keys)?TimeCoverage.At(keys,i,true,originalWindow??=new(),ct:ct):null;
            if(tc_master_v27(raw,rgba,(nuint)(rgba?.Length??(12*w*h)),(nuint)w,(nuint)h,keys.Evaluate(i),
                keys.Light?.LayerEv(i,true)??0,keys.Light?.LayerEv(i,false)??0,sky,(nuint)sky.Length,
                (nuint)w,(nuint)h,0,origin?.Boundary,(nuint)(origin?.Boundary.Length??0),origin?.Feather??0,bytes,(nuint)bytes.Length,data,
                GradeRender.Records(keys,data),coverage?.Planes,(nuint)(coverage?.Planes.Length??0),
                (nuint)(coverage?.Width??0),(nuint)(coverage?.Height??0),coverage?.Mix,(nuint)(coverage?.Mix.Length??0))!=1)
                throw new IOException("原片细化选区或调色参数无效");
            return new(w,h,bytes);
        }
        if(keys.Version==9)
        {
            using var coverage=TimeCoverage.At(keys,i,ct:ct);
            if(tc_master_v26(raw,rgba,(nuint)(rgba?.Length??(12*w*h)),(nuint)w,(nuint)h,keys.Evaluate(i),
                keys.Light?.LayerEv(i,true)??0,keys.Light?.LayerEv(i,false)??0,mask?.Weights,(nuint)(mask?.Sky.Length??0),
                (nuint)(mask?.Width??0),(nuint)(mask?.Height??0),mask?.Soft==true?1:0,
                origin?.Boundary,(nuint)(origin?.Boundary.Length??0),origin?.Feather??0,
                bytes,(nuint)bytes.Length,data,GradeRender.Records(keys,data),
                coverage.Planes,(nuint)coverage.Planes.Length,(nuint)coverage.Width,
                (nuint)coverage.Height,coverage.Mix,(nuint)coverage.Mix.Length)!=1)
                throw new IOException("原尺寸精细选区或调色参数无效");
            return new(w,h,bytes);
        }
        var ok=keys.Grades==null?tc_master_v18(raw,rgba,(nuint)(rgba?.Length??(12*w*h)),(nuint)w,(nuint)h,keys.Evaluate(i),
            keys.Light?.LayerEv(i,true)??0,keys.Light?.LayerEv(i,false)??0,mask?.Weights,(nuint)(mask?.Sky.Length??0),(nuint)(mask?.Width??0),
            (nuint)(mask?.Height??0),mask?.Soft==true?1:0,origin?.Boundary,(nuint)(origin?.Boundary.Length??0),
            origin?.Feather??0,bytes,(nuint)bytes.Length):
            run(raw,rgba,(nuint)(rgba?.Length??(12*w*h)),(nuint)w,(nuint)h,keys.Evaluate(i),
            keys.Light?.LayerEv(i,true)??0,keys.Light?.LayerEv(i,false)??0,mask?.Weights,(nuint)(mask?.Sky.Length??0),(nuint)(mask?.Width??0),
            (nuint)(mask?.Height??0),mask?.Soft==true?1:0,origin?.Boundary,(nuint)(origin?.Boundary.Length??0),
            origin?.Feather??0,bytes,(nuint)bytes.Length,data,GradeRender.Records(keys,data));
        if(ok!=1)throw new IOException("全尺寸调色或蒙版参数无效");
        return new(w,h,bytes);
    }

    async Task<MasterImage> Tiff(int index,CancellationToken ct)
    {
        using var file=Clip.Source!=null?await Clip.Source.Verified(index,ct):Landscape.Lock(Clip.Files[index]);
        if(Clip.Source==null)await Clip.Origin!.Identify(index,file,true,ct);
        using var stream=file.AsRandomAccessStream();
        var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,stream);
        int w=checked((int)decoder.OrientedPixelWidth),h=checked((int)decoder.OrientedPixelHeight);
        if(w!=Clip.Width||h!=Clip.Height||(long)w*h>105_000_000)throw new IOException("TIFF 原片尺寸不一致");
        return Grade(index,w,h,0,await TiffPixels.Read(decoder,Clip.Source==null,ct),ct);
    }

    // The edit timeline owns render descriptors for all cuts. Keep full
    // planes only on an execution-local job, including on failure or cancel.
    public Task Render(string? originals,Action<int,MasterImage> write,Action<string> report,CancellationToken ct)=>
        NewJob().Run(originals,
            (i,image)=>write(i,Keys.Crop?.Master(image,ct)??image),report,ct);

    // Grading, deflicker and masks use the original exposure index. The virtual
    // camera and transitions use the film clock, including duplicated samples.
    internal async Task RenderShot(EditCut? cut,string? originals,Action<int,int,MasterImage> write,Action<string> report,CancellationToken ct)
    {
        if(cut?.Motion is not {} motion)
        {
            await Render(originals,(i,result)=>write(i-Start,i,result),report,ct);
            return;
        }
        if(cut.Source.Clip!=Clip||Start!=cut.Start||End!=cut.End||!motion.ValidFor(Count))
            throw new InvalidDataException("运镜的源帧范围不匹配");
        var samples=Enumerable.Range(0,cut.Count).Select(cut.SourceAt).ToArray();
        var order=samples.Distinct().ToArray();
        bool natural=order.Length==Count&&order[0]==Start;
        int local=0;
        await NewJob().Run(originals,(i,image)=>{
            if(local>=samples.Length||samples[local]!=i)throw new IOException("抽帧源序号不匹配");
            var composed=Keys.Crop?.Master(image,ct)??image;
            do
            {
                ct.ThrowIfCancellationRequested();
                write(local,i,motion.Apply(composed,local,samples.Length,ct));
                local++;
            }while(local<samples.Length&&samples[local]==i);
        },report,ct,natural?null:order);
        if(local!=samples.Length)throw new IOException("变速输出帧不完整");
    }

    internal async Task<(MasterImage Current,MasterImage? Before,ProofSource? Source)> RenderProof(
        string? originals,TimeKeys? before,Action<string> report,CancellationToken ct,bool capture=false)
    {
        if(Count!=1)throw new IOException("原片检查一次只能回算一帧");
        var job=NewJob();
        if(before!=null||capture)job.proof=(before,ct,capture);
        MasterImage? current=null;
        await job.Run(originals,(_,image)=>current=image,report,ct);
        return (current!,job.comparisonImage,job.proofSource);
    }

    void ValidateRecipe()
    {
        if(Start<0||End>Clip.Count||Count<1||Keys.Sequence!=Clip.Id||Keys.ContentId!=Clip.Source?.ContentId||
            (Clip.Source!=null&&Keys.Mask==null))throw new IOException("回算范围或配方不匹配");
    }

    async Task Run(string? originals,Action<int,MasterImage> write,Action<string> report,CancellationToken ct,int[]? selected=null)
    {
        ValidateRecipe();
        Clip.ValidateFiles(ct);
        var order=selected??Enumerable.Range(Start,Count).ToArray();
        int emitted=0;
        void Accept(int i,MasterImage result)
        {
            ct.ThrowIfCancellationRequested();
            if(emitted>=order.Length||i!=order[emitted])throw new IOException("回算输出顺序异常");
            write(i,result);emitted++;
        }
        if(Clip.Source==null&&Clip.Scale==4)
        {
            if(string.IsNullOrWhiteSpace(originals))throw new IOException("需要原始 NEF 目录，不能从 JPEG 代理导出");
            var plan=Clip.Origin!.Bind(Clip,originals,ct);
            // Validate the selected proxy range even if it was never played.
            foreach(int i in order)
            {
                ct.ThrowIfCancellationRequested();
                if(Clip.Origin.Digests[i]==null)continue;
                using var file=Landscape.Lock(Clip.Files[i]);
                await Clip.Origin.Identify(i,file,true,ct);
            }
            await using var worker=new Develop(plan.Inputs[plan.Radius].Path,plan.Color);
            await worker.StackMaster(this,plan,Accept,report,ct,selected);
            plan.Validate(ct);
        }
        else if(Clip.Source?.Raw==true)
        {
            await using var worker=new Develop(Clip.Files[0].Path,Clip.Source.Color);
            await worker.RawMaster(this,Accept,report,ct,order);
        }
        else
        {
            foreach(int i in order)
            {
                ct.ThrowIfCancellationRequested();
                report($"回算 TIFF   {emitted+1} / {order.Length}");
                Accept(i,await Tiff(i,ct));
            }
        }
        ct.ThrowIfCancellationRequested();
        if(emitted!=order.Length)throw new IOException("回算帧数不完整");
        Clip.ValidateFiles(ct);
    }

    public void CheckOutput(string root,string? originals)
    {
        StackTiff.CheckDirectory(Clip.Files[0].Path,root);
        if(Clip.Scale==4&&Clip.Source==null)
        {
            if(string.IsNullOrWhiteSpace(originals))throw new IOException("需要原始 NEF 文件夹");
            StackTiff.CheckDirectory(Path.Combine(originals,Clip.Centers[0]),root);
        }
    }

    public async Task<string> Export(string root,string? originals,Action<string> report,CancellationToken ct,Action<int>? saved=null,Action<string>? created=null)
    {
        ct.ThrowIfCancellationRequested();
        CheckOutput(root,originals);
        string folder=Path.Combine(root,"TimeCraft-Master-"+DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+"_"+Guid.NewGuid().ToString("N")[..8]);
        if(Directory.Exists(folder))throw new IOException("目标任务已存在");
        Directory.CreateDirectory(folder);
        created?.Invoke(folder);
        Keys.Write(Path.Combine(folder,"keyframes.json"));
        int width=0,height=0;
        await Render(originals,(i,img)=>{
            if(i==Start)
            {
                width=img.Width;height=img.Height;
                var drive=Path.GetPathRoot(folder)!;
                if(drive.Length==3&&new DriveInfo(drive).AvailableFreeSpace<(img.Rgb16.LongLength+65536)*Count)
                    throw new IOException("磁盘空间不足，请缩短区间或选择其他位置");
            }
            if(width!=img.Width||height!=img.Height)throw new IOException("输出画幅不一致");
            report($"写入原尺寸 TIFF   {i-Start+1} / {Count}");
            StackTiff.Save(Path.Combine(folder,$"frame-{i+1:D6}.tif"),width,height,img.Rgb16,ct.ThrowIfCancellationRequested);
            saved?.Invoke(i-Start+1);
        },report,ct);
        var frames=Enumerable.Range(Start,Count).Select(i=>new{ordinal=i+1,pts=i,center=Clip.Centers[i],
            captureTime=Clip.Origin?.Times[i]??Clip.Source?.Capture[i],compensationEv=Keys.Light?.Ev(i)??0,
            skyEv=Keys.Light?.LayerEv(i,true)??0,groundEv=Keys.Light?.LayerEv(i,false)??0,
            file=$"frame-{i+1:D6}.tif"});
        using(var output=new FileStream(Path.Combine(folder,"master.json.part"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(output,new{version=11,fps=30,sequence=Clip.Id,source=SourceKind,width,height,
                start=Start+1,end=End,count=Count,format="RGB16 sRGB",frames});
            output.Flush(true);
        }
        ct.ThrowIfCancellationRequested();
        File.Move(Path.Combine(folder,"master.json.part"),Path.Combine(folder,"master.json"),false);
        return folder;
    }
}

internal sealed partial class Develop
{
    // One master job owns this worker. It cannot write to the map again
    // until the caller finishes processing and sends the next request/ACK.
    MasterImage FromMap(MasterRender job,int index,int w,int h,CancellationToken ct=default)
    {
        if(w<=0||h<=0||w>16384||h>16384||(long)w*h*12>pixels!.Capacity)throw new IOException("回算共享内存尺寸无效");
        var handle=pixels.SafeMemoryMappedViewHandle;
        bool added=false;
        try
        {
            handle.DangerousAddRef(ref added);
            return job.Grade(index,w,h,handle.DangerousGetHandle(),null,ct);
        }
        finally{if(added)handle.DangerousRelease();}
    }
    async Task<string[]> MasterReply(CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        while(true)
        {
            var line=await child!.StandardOutput.ReadLineAsync(timeout.Token);
            if(line==null)
            {
                child.WaitForExit(1000);
                lock(errors)throw new IOException("原片回算中断 "+errors.ToString().Trim());
            }
            if(line.StartsWith("TM11 ")||line.StartsWith("TS6 ")||line.StartsWith("TS5 "))
                return line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        }
    }
    public async Task RawMaster(MasterRender job,Action<int,MasterImage> write,Action<string> report,CancellationToken ct,int[]? selected=null)
    {
        Start(master:true);
        using var interrupt=ct.Register(group!.Dispose);
        var src=job.Clip.Source!;
        var order=selected??Enumerable.Range(job.Start,job.Count).ToArray();
        int sequence=0,done=0;
        async Task Read(int i,bool anchor)
        {
            ct.ThrowIfCancellationRequested();
            report(anchor?"读取首帧白平衡…":$"回算 NEF   {++done} / {order.Length}");
            using var input=await src.Verified(i,ct);
            await child!.StandardInput.WriteLineAsync(job.Clip.Files[i].Path);
            var a=await MasterReply(ct);
            if(a.Length!=5||a[0]!="TM11"||int.Parse(a[1])!=sequence++||long.Parse(a[4])!=src.Capture[i])
                throw new IOException("原片帧序或拍摄时间不匹配");
            ct.ThrowIfCancellationRequested();
            if(!anchor)write(i,FromMap(job,i,int.Parse(a[2]),int.Parse(a[3]),ct));
        }
        if(order[0]>0)await Read(0,true);
        foreach(int i in order)await Read(i,false);
    }

    public async Task StackMaster(MasterRender job,BatchPlan plan,Action<int,MasterImage> write,Action<string> report,CancellationToken ct,int[]? selected=null)
    {
        plan.Validate(ct);
        Start(stacking:true,forceCpu:job.CpuStack||plan.Legacy||plan.V9,master:true,legacy:plan.Legacy,v9:plan.V9);
        using var interrupt=ct.Register(group!.Dispose);
        var header=await MasterReply(ct);
        if(header.Length!=11||header[1]!="REF"||int.Parse(header[2])!=plan.Width||int.Parse(header[3])!=plan.Height)
            throw new IOException("原片参考画幅不匹配");
        var r=plan.Recipe;
        await child!.StandardInput.WriteLineAsync($"BATCH16 {plan.Inputs.Length} 1 {r.Sky} {r.Ground} {r.Feather} 0{r.Protocol} {string.Join(' ',r.Boundary)}");
        var radii=job.Clip.Origin!.SkyRadii;
        var order=selected??Enumerable.Range(job.Start,job.Count).ToArray();
        string request=selected==null?$"0 {string.Join(' ',radii[job.Start..job.End])}":
            $"2 {order.Length} {string.Join(' ',order.Select(i=>$"{i} {radii[i]}"))}";
        await child.StandardInput.WriteLineAsync($"WINDOWS {job.Start} {job.End} {request}");
        int position=0;
        BatchTiming? timing=null;
        long gradeTicks=0,writeTicks=0;
        while(true)
        {
            var a=await MasterReply(ct);
            ct.ThrowIfCancellationRequested();
            int next=position<order.Length?order[position]:job.End;
            if(a[1]=="LOAD")
            {
                int i=int.Parse(a[2])-1;
                var file=plan.Inputs[i];
                if(StackInput.Read(file.Path)!=file)throw new IOException("原片已变化");
                report($"原尺寸堆栈   {position+1} / {order.Length}   ·   {Path.GetFileName(file.Path)}");
                continue;
            }
            if(a[1]=="ALIGN"&&a.Length==4)
            {
                string pair=$"回算第 {next+1} 帧复核失败，中心 {plan.Source(int.Parse(a[2])-1)}，相邻 {plan.Source(int.Parse(a[3])-1)}";
                try{await MasterReply(ct);}
                catch(IOException ex){throw new IOException(pair+"  ·  "+ex.Message,ex);}
                throw new IOException(pair);
            }
            if(a[1]=="PERF"&&next==job.End&&timing==null){timing=BatchTiming.Parse(a);continue;}
            if(a[1]=="DONE"&&a.Length==5&&position==order.Length&&int.Parse(a[2])==order.Length)
            {
                if(App.Verifying)
                {
                    double Ms(long t)=>Math.Round(t*1000.0/System.Diagnostics.Stopwatch.Frequency,2);
                    var metrics=Directory.CreateDirectory(Path.Combine(App.Results,"timings"));
                    File.AppendAllText(Path.Combine(metrics.FullName,"render-performance.jsonl"),JsonSerializer.Serialize(new{
                        job.Start,job.End,frames=order.Length,decoded=int.Parse(a[3]),backend=a[4],
                        gradeMs=Ms(gradeTicks),writeMs=Ms(writeTicks),timing})+Environment.NewLine);
                }
                return;
            }
            if(a.Length!=14||a[1]!="READY"||next>=job.End||int.Parse(a[2])!=next+1||
                int.Parse(a[11])!=radii[next]||int.Parse(a[12])!=0||
                job.Clip.Origin.GroundMasks is {} masks&&int.Parse(a[13])!=masks[next]||
                int.Parse(a[3])!=next+plan.Radius+1||int.Parse(a[4])!=plan.Width||int.Parse(a[5])!=plan.Height||
                long.Parse(a[6])!=job.Clip.Origin!.Times[next])throw new IOException("原始堆栈映射不匹配");
            long start=System.Diagnostics.Stopwatch.GetTimestamp();
            var image=FromMap(job,next,plan.Width,plan.Height,ct);
            gradeTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
            // Grade owns its RGB16 bytes now. Release the linear map so that
            // stacking can overlap resizing, 4:2:0 conversion and encoding.
            ct.ThrowIfCancellationRequested();
            await child.StandardInput.WriteLineAsync($"ACK {next+1}");
            start=System.Diagnostics.Stopwatch.GetTimestamp();
            write(next,image);
            writeTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
            position++;
        }
    }
}
