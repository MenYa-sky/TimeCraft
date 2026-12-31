using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Windows.Graphics.Imaging;

namespace TimeCraft;

internal sealed record BatchPlan(StackInput[] Inputs,StackRequest Recipe,int Width,int Height,int Scale,bool Legacy=false,bool V9=false,RawStyle? Color=null)
{
    public int Radius=>Math.Max(Recipe.Sky,Recipe.Ground);
    public int Count=>Inputs.Length-2*Radius;
    public int W=>(Width+Scale-1)/Scale;
    public int H=>(Height+Scale-1)/Scale;
    public string Name(int ordinal)=>$"frame-{ordinal:D6}."+(Scale==1?"tif":"jpg");
    public string Source(int index)=>Path.GetFileName(Inputs[index].Path);
    public string[] Span(int center,int radius)=>[Source(center-radius),Source(center+radius)];

    // FileInfo can cost an SMB round trip for each NEF. Keep every validation
    // pass independent. Project relinking callbacks own ordered, mutable state.
    internal static void CheckInputs(int count,bool ordered,CancellationToken token,Action<int> read)
    {
        if(ordered||count<64||Environment.GetEnvironmentVariable("TIMECRAFT_SERIAL_INPUTS")=="1")
        {
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();
                read(i);
            }
            token.ThrowIfCancellationRequested();
            return;
        }
        // Break lets earlier indices finish. Preserve the original exception
        // and report the earliest failing input regardless of worker order.
        var errors=new ExceptionDispatchInfo?[count];
        var options=new ParallelOptions{MaxDegreeOfParallelism=8,CancellationToken=token};
        var result=Parallel.For(0,count,options,(i,loop)=>{
            if(token.IsCancellationRequested||loop.ShouldExitCurrentIteration)return;
            try{read(i);}
            catch(Exception ex)
            {
                errors[i]=ExceptionDispatchInfo.Capture(ex);
                loop.Break();
            }
        });
        token.ThrowIfCancellationRequested();
        if(result.LowestBreakIteration is long index)errors[index]!.Throw();
    }

    // The worker resolves names using the first center's trailing digits.
    // Verify every selected path against that rule before starting it.
    public static StackInput[] Select(IEnumerable<string> files,CancellationToken token,Func<string,StackInput>? verifiedInput=null)
    {
        var sorted=files.Select(file=>Path.GetFullPath(file)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if(sorted.Length is <3 or >100000)throw new IOException("请一次选择同一目录中至少 3 张连续的 NEF");
        var first=sorted[0];
        int i=Path.GetFileNameWithoutExtension(first).Length;
        var prefix=Path.GetFileNameWithoutExtension(first);
        while(i>0&&char.IsAsciiDigit(prefix[i-1]))i--;
        if(!long.TryParse(prefix[i..],NumberStyles.None,CultureInfo.InvariantCulture,out var initial))
            throw new IOException("序列文件名需以连续数字结尾");
        var inputs=new StackInput[sorted.Length];
        CheckInputs(sorted.Length,verifiedInput!=null,token,j=>
        {
            var digits=checked(initial+j).ToString("D"+(prefix.Length-i),CultureInfo.InvariantCulture);
            var expected=Path.Combine(Path.GetDirectoryName(first)!,prefix[..i]+digits+".nef");
            if(!string.Equals(expected,sorted[j],StringComparison.OrdinalIgnoreCase))
                throw new IOException($"第 {j+1} 张应为 {Path.GetFileName(expected)}，请检查缺片、重复、目录和编号");
            inputs[j]=verifiedInput?.Invoke(sorted[j])??StackInput.Read(sorted[j]);
        });
        return inputs;
    }
    public bool Matches(BatchPlan journal)=>Legacy==journal.Legacy&&V9==journal.V9&&Color==journal.Color&&Width==journal.Width&&Height==journal.Height&&Scale==journal.Scale&&
        Recipe.Sky==journal.Recipe.Sky&&Recipe.Ground==journal.Recipe.Ground&&Recipe.Feather==journal.Recipe.Feather&&
        Recipe.Active.SequenceEqual(journal.Recipe.Active)&&Recipe.Boundary.SequenceEqual(journal.Recipe.Boundary)&&Inputs.Length==journal.Inputs.Length&&
        Inputs.Select((f,i)=>f with{Path=Source(i)}).SequenceEqual(journal.Inputs);

    public void Validate(CancellationToken token)
    {
        Color?.Validate(true);
        if(Color!=null&&(Legacy||V9))throw new InvalidDataException("早期堆栈不能更换相机配置");
        MeteorTrail.Validate(Recipe.Active,Inputs.Length);
        if(Count<1||Radius<1||Scale is not (1 or 4)||Recipe.Boundary.Length!=Width)
            throw new IOException("取帧窗口或天地分界无效");
        CheckInputs(Inputs.Length,false,token,i=>
        {
            var f=Inputs[i];
            if(StackInput.Read(f.Path)!=f)throw new IOException($"{Path.GetFileName(f.Path)} 已变化，请重新选择序列");
        });
    }
}

internal record BatchProgress(int Saved,int Source,string Backend,Frame? Preview=null,int SkyRadius=-1);
internal record BatchResult(string Folder,int Decodes,string Backend,int WeakFrames,string Mode,long WaitMs,int[] SkyRadii,int Reused,int[]? GroundMasks=null)
{
    internal int ActualGround(int index,int requested)=>GroundMasks==null?2*requested+1:
        System.Numerics.BitOperations.PopCount((uint)GroundMasks[index]);
}

// PERF follows the last ACK. All durations are monotonic milliseconds.
// Native and prefetch service times overlap rendering and must not be summed.
internal record BatchTiming(string Mode,int Prefetched,long PrefetchedBytes,long CoreMs,
    long PrefetchMs,long DecodeMs,long WaitMs,long TripodMs,long SpikesMs,long DetectMs,
    long ReduceMs,long AlignMs,long SetupMs,long AddMs,long ReadbackMs,long ComposeMs,
    long DisplayMs,long AckMs,long LoadRawMs,long PreprocessMs,long DemosaicMs,long ColorMs,
    int HostFrames=0,int GpuProxyFrames=0,int GpuGroundFrames=0,int GpuFullFrames=0,
    int HostGroundFrames=0,long HostCacheBytes=0,int CacheReloads=0,long MinHostCacheBytes=0)
{
    public static BatchTiming Parse(string[] a)
    {
        if(a.Length is not (24 or 28 or 30 or 32)||a[2] is not ("serial" or "pipeline" or "decode" or "prefetch"))
            throw new IOException("批量性能报告格式异常");
        long N(int i)=>long.Parse(a[i],NumberStyles.None,CultureInfo.InvariantCulture);
        int Slots(int i)=>a.Length<=i?0:checked((int)N(i));
        return new(a[2],checked((int)N(3)),N(4),N(5),N(6),N(7),N(8),N(9),N(10),N(11),N(12),
            N(13),N(14),N(15),N(16),N(17),N(18),N(19),N(20),N(21),N(22),N(23),Slots(24),Slots(25),Slots(26),Slots(27),
            Slots(28),a.Length>=30?N(29):0,Slots(30),a.Length==32?N(31):a.Length==30?N(29):0);
    }
}

internal sealed partial class Develop
{
    public int SavedBatchFrames {get; private set;}
    internal static async Task SaveProxy(string target,Frame frame,Action prepare,Action<string>? journal=null)
    {
        string part=target+"."+Guid.NewGuid().ToString("N")+".part";
        var stream=new FileStream(part,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        try
        {
            await using(stream)
            {
                using var output=stream.AsRandomAccessStream();
                var options=new BitmapPropertySet{{"ImageQuality",new BitmapTypedValue(0.94f,Windows.Foundation.PropertyType.Single)}};
                var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId,output,options);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,(uint)frame.Width,(uint)frame.Height,96,96,frame.Bgra);
                await encoder.FlushAsync();
                stream.Flush(true);
            }
            prepare();
            journal?.Invoke(part);
            File.Move(part,target,false);
        }
        catch
        {
            // Only an uncommitted temporary file created by this invocation.
            try{File.Delete(part);}catch(IOException){}catch(UnauthorizedAccessException){}
            throw;
        }
    }

    // Each job has its own process, output directory and commit marker.
    // Only complete.json certifies the entire sequence. A cancelled or failed
    // job keeps valid individual frames and its last durable mapping.
    public async Task<BatchResult> BatchAsync(BatchPlan plan,string folder,bool cpu,Func<BatchProgress,Task> progress,CancellationToken token,bool adaptive,BatchJournal? resume)
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        int saved=0,active=plan.Radius;
        string? alignment=null;
        SavedBatchFrames=0;
        bool started=false;
        try
        {
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);
            var ct=stop.Token;
            var wall=Stopwatch.StartNew();
            TimeSpan copy=default,save=default,ui=default;
            long firstFrameMs=0;
            BatchTiming? timing=null;
            plan.Validate(ct);
            if(path!=plan.Inputs[plan.Radius].Path||child!=null)throw new IOException("批量参考帧无效");
            StackTiff.CheckDirectory(path,Path.GetDirectoryName(folder)!);
            if(Directory.Exists(folder))throw new IOException("任务目录已存在");
            var root=Path.GetPathRoot(folder)!;
            if(plan.Scale==1&&root.Length==3&&new DriveInfo(root).AvailableFreeSpace<((long)plan.W*plan.H*6+65536)*plan.Count)
                throw new IOException("磁盘空间不足以写入整段 TIFF 序列");
            Directory.CreateDirectory(folder);
            void Record(string name,object record)
            {
                var dst=Path.Combine(folder,name);
                using(var recordFile=new FileStream(dst+".part",FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    JsonSerializer.Serialize(recordFile,record);
                    recordFile.Flush(true);
                }
                File.Move(dst+".part",dst,false);
            }
            var request=plan.Recipe;
            Record("plan.json",new{version=plan.Legacy?(request.Active.Length==0?7:8):plan.V9?9:plan.Color==null?10:11,plan.Color,meteors=request.Active,inputs=plan.Inputs.Select(f=>new{name=Path.GetFileName(f.Path),f.Size,f.Modified}),
                frames=plan.Count,fps=30,sky=2*request.Sky+1,ground=2*request.Ground+1,feather=request.Feather,
                reference=plan.Source(active),plan.Width,plan.Height,plan.Scale,request.Boundary,adaptive});
            string planHash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder,"plan.json"))));
            started=true;
            using var manifest=new FileStream(Path.Combine(folder,"frames.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            int weak=0;
            var radii=new int[plan.Count];
            var groundMasks=new int[plan.Count];
            int reused=0;
            if(resume!=null)
            {
                if(!plan.Matches(resume.Plan))throw new IOException("参数与断点不同，请按原计划续算或新建任务");
                reused=await resume.CopyPrefix(folder,planHash,manifest,adaptive,async (n,r,bad,used)=>{
                    radii[n-1]=r;groundMasks[n-1]=used;
                    if(bad>0)weak++;
                    SavedBatchFrames=saved=n;
                    await progress(new(n,n-1+plan.Radius,"复用",null,r)).WaitAsync(ct).ConfigureAwait(false);
                },ct).ConfigureAwait(false);
            }
            BatchResult Finish(string backend,int decodes,int? kelvin,string mode,long wait)
            {
                plan.Validate(ct);
                for(int i=1;i<=saved;i++)
                    if(!File.Exists(Path.Combine(folder,plan.Name(i))))throw new IOException($"缺少输出帧 {i}");
                ct.ThrowIfCancellationRequested();
                Record("complete.json",new{frames=saved,fps=30,decodes,backend,weakFrames=weak,kelvin,reused,
                    reduced=radii.Count(r=>r<request.Sky)});
                return new(folder,decodes,backend,weak,mode,wait,radii,reused,groundMasks);
            }
            if(saved==plan.Count)
            {
                Record("performance.json",new{version=1,frames=saved,reused,decodes=0,wallMs=wall.ElapsedMilliseconds});
                return Finish("复用",0,null,"reuse",0);
            }
            if(Color!=plan.Color)throw new InvalidDataException("代理与批量工作进程的显影配置不一致");
            Start(true,cpu,legacy:plan.Legacy,v9:plan.V9);
            var p=child!;
            using var interrupt=ct.Register(group!.Dispose);
            async Task<string[]> Next()
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                try
                {
                    while(true)
                    {
                        var line=await p.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                        if(line==null)
                        {
                            p.WaitForExit(1500);
                            string error;
                            lock(errors)error=errors.ToString().Trim();
                            throw new IOException(error.Length==0?"批量引擎意外退出":error.Replace("TimeCraft: ",""));
                        }
                        if(line.StartsWith("TS6 ",StringComparison.Ordinal)||line.StartsWith("TS5 ",StringComparison.Ordinal))
                            return line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                    }
                }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested){throw new TimeoutException("读取或计算超时");}
            }
            var header=await Next().ConfigureAwait(false);
            if(header.Length!=11||header[1]!="REF"||int.Parse(header[2])!=plan.Width||int.Parse(header[3])!=plan.Height)
                throw new IOException("参考画幅与天地分界不符");
            await p.StandardInput.WriteLineAsync($"BATCH16 {plan.Inputs.Length} {plan.Scale} {request.Sky} {request.Ground} {request.Feather} 0{request.Protocol} {string.Join(' ',request.Boundary)}").ConfigureAwait(false);
            await p.StandardInput.WriteLineAsync($"WINDOWS {reused} {plan.Count} {(adaptive?1:0)}").ConfigureAwait(false);
            while(true)
            {
                var a=await Next().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if(a.Length==4&&a[1]=="ALIGN")
                {
                    int c=int.Parse(a[2])-1,neighbor=int.Parse(a[3])-1;
                    alignment=$"第 {saved+1} 帧  ·  中心 {plan.Source(c)}  ·  相邻 {plan.Source(neighbor)}";
                    continue;
                }
                if(a.Length==3&&a[1]=="LOAD")
                {
                    active=int.Parse(a[2])-1;
                    if((uint)active>=plan.Inputs.Length)throw new IOException("原片编号异常");
                    var f=plan.Inputs[active];
                    if(StackInput.Read(f.Path)!=f)throw new IOException("原片发生变化");
                    var posted=Stopwatch.GetTimestamp();
                    await progress(new(saved,active,"")).WaitAsync(ct).ConfigureAwait(false);
                    ui+=Stopwatch.GetElapsedTime(posted);
                    continue;
                }
                if(a.Length>=2&&a[1]=="PERF"&&timing==null&&saved==plan.Count)
                {
                    timing=BatchTiming.Parse(a);
                    continue;
                }
                if(a.Length==5&&a[1]=="DONE"&&saved==plan.Count&&int.Parse(a[2])==saved-reused&&timing!=null)
                {
                    int decodes=int.Parse(a[3]);
                    Record("performance.json",new{version=1,frames=saved,reused,decodes,backend=a[4],wallMs=wall.ElapsedMilliseconds,
                        firstFrameMs,referenceMs=long.Parse(header[10]),copyMs=(long)copy.TotalMilliseconds,
                        writeMs=(long)save.TotalMilliseconds,progressMs=(long)ui.TotalMilliseconds,core=timing});
                    return Finish(a[4],decodes,int.Parse(header[8]),timing.Mode,timing.WaitMs);
                }
                int ordinal=saved+1;
                active=saved+plan.Radius;
                if(a.Length!=14||a[1]!="READY"||ordinal>plan.Count||int.Parse(a[2])!=ordinal||
                    int.Parse(a[3])!=active+1||int.Parse(a[4])!=plan.W||int.Parse(a[5])!=plan.H)
                    throw new IOException("中心编号、画幅或输出顺序异常");
                int actual=int.Parse(a[11]),failed=int.Parse(a[12]);
                BatchJournal.ValidateRadius(plan,active,actual,failed);
                int groundMask=groundMasks[saved]=BatchJournal.GroundMask(plan,int.Parse(a[13]));
                if(!adaptive&&failed!=0)throw new IOException("严格模式不允许减少天空张数");
                radii[saved]=actual;
                int n=checked(plan.W*plan.H);
                var name=plan.Name(ordinal);
                var target=Path.Combine(folder,name);
                var readStart=Stopwatch.GetTimestamp();
                var data=GC.AllocateUninitializedArray<byte>(plan.Scale==1?6*n:4*n);
                if(pixels!.ReadArray(plan.Scale==1?4L*n:0,data,0,data.Length)!=data.Length)
                    throw new IOException("共享画面不完整");
                ct.ThrowIfCancellationRequested();
                copy+=Stopwatch.GetElapsedTime(readStart);
                var writeStart=Stopwatch.GetTimestamp();
                var uncertain=int.Parse(a[9]);

                // Flush the mapping before the final rename. If that rename
                // fails, only the prefix with published files is committed.
                void Prepare(string part)
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream=File.OpenRead(part);
                    var mapping=JsonSerializer.Serialize(new{ordinal,pts=ordinal-1,timeBase="1/30",file=name,center=plan.Source(active),
                        inputIndex=active+1,captureTime=long.Parse(a[6]),sky=plan.Span(active,actual),ground=plan.Span(active,request.Ground),
                        skyRadius=actual,groundMask,failedInput=failed,planHash,sha256=Convert.ToHexString(SHA256.HashData(stream)),
                        backend=a[7],maxP95=double.Parse(a[8],CultureInfo.InvariantCulture),weakInputs=uncertain,partialSkyPixels=int.Parse(a[10])});
                    manifest.Write(Encoding.UTF8.GetBytes(mapping+"\n"));
                    manifest.Flush(true);
                }
                Frame? preview=null;
                if(plan.Scale==1)StackTiff.Save(target,plan.W,plan.H,data,journal:Prepare);
                else
                {
                    preview=new(data,plan.W,plan.H,plan.W,plan.H,"批量预览",0);
                    await SaveProxy(target,preview,ct.ThrowIfCancellationRequested,Prepare).ConfigureAwait(false);
                }
                save+=Stopwatch.GetElapsedTime(writeStart);
                if(ordinal==reused+1)firstFrameMs=wall.ElapsedMilliseconds;
                if(uncertain>0)weak++;
                SavedBatchFrames=saved=ordinal;
                var previewStart=Stopwatch.GetTimestamp();
                await progress(new(saved,active,a[7],preview,actual)).WaitAsync(ct).ConfigureAwait(false);
                ui+=Stopwatch.GetElapsedTime(previewStart);
                ct.ThrowIfCancellationRequested();
                await p.StandardInput.WriteLineAsync($"ACK {saved}").ConfigureAwait(false);
            }
        }
        catch(Exception e)
        {
            group?.Dispose();
            bool cancel=token.IsCancellationRequested||lifetime.IsCancellationRequested;
            string label=alignment??plan.Source(Math.Clamp(active,0,plan.Inputs.Length-1));
            string error=cancel?"已取消":$"{label}  ·  {e.Message}";
            if(started)
            {
                try
                {
                    using var report=new StreamWriter(new FileStream(Path.Combine(folder,"incomplete.json"),FileMode.CreateNew,FileAccess.Write,FileShare.None));
                    report.WriteLine(JsonSerializer.Serialize(new{saved,cancel,error}));
                }
                catch(Exception secondary){System.Diagnostics.Debug.WriteLine(secondary);}
            }
            if(cancel)throw new OperationCanceledException(token);
            throw new IOException(error,e);
        }
        finally{serial.Release();}
    }
}
