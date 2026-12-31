using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json.Serialization;

namespace TimeCraft;

internal readonly record struct Recipe(double Exposure, int Kelvin, int Contrast,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] RawStyle? Color=null);
internal readonly record struct MetricsReport(long Elapsed,long OpenMs,long CoreMs,long CopyMs,
    long EnginePeak,int Pid,int Loads,int Demosaics,int Stage,int Scale,int Sequence)
{
    public string Operation => Stage switch {
        1=>"首次显影", 2=>"切换尺寸", 3=>"白平衡", 4=>"色调更新", 5=>"复用画面", _=>"显影"
    };
}
internal record RenderResult(Frame Image,MetricsReport Report,byte[]? Preview,byte[]? Rgba16=null);

// One instance per opened file. Only one writer may touch the shared buffer.
// A superseding request drains the current reply, while switching files or an
// explicit Cancel ends the entire session, including a blocked native call.
internal sealed partial class Develop(string path,RawStyle? color=null,int space=0) : IDisposable,IAsyncDisposable
{
    const int Capacity=640_000_000;
    const int PhotoCapacity=840_000_000;
    readonly SemaphoreSlim serial=new(1,1);
    readonly CancellationTokenSource lifetime=new();
    readonly string session=Guid.NewGuid().ToString("N");
    readonly StringBuilder errors=new();
    MemoryMappedFile? memory;
    MemoryMappedViewAccessor? pixels;
    Process? child;
    CacheFiles? engineFolder;
    RawStyle.Lease? profile;
    internal RawStyle? Color=>color;
    internal sealed record WhiteReading(double Kelvin,double Green);
    internal WhiteReading? Balance {get;private set;}
    RenderGroup? group;
    int sequence;
    readonly object disposeLock=new();
    Task? cleanup;

    void Start(bool stacking=false,bool forceCpu=false,bool landscape=false,bool master=false,bool legacy=false,bool v9=false)
    {
        engineFolder=App.Cache.EngineWork();
        string work=engineFolder.Location;
        int capacity=master?768_000_000:landscape?20_000_000:stacking?Capacity:PhotoCapacity;
        memory=MemoryMappedFile.CreateNew(@"Local\TimeCraft-"+session,capacity);
        pixels=memory.CreateViewAccessor(0,capacity,MemoryMappedFileAccess.Read);
        group=new RenderGroup();
        var start=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"timecraft-core.exe"))
        {
            WorkingDirectory=AppContext.BaseDirectory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true,
            StandardInputEncoding=new UTF8Encoding(false), StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8
        };
        start.ArgumentList.Add(path);
        start.ArgumentList.Add(session);
        if(master)start.ArgumentList.Add(stacking?"--stack-master":"--master");
        else if(stacking)start.ArgumentList.Add("--stack");
        if(landscape)start.ArgumentList.Add("--landscape");
        // Never let the launcher's environment silently change a saved stack.
        if(stacking&&legacy)start.Environment["TC_STACK_LEGACY"]="1";
        else start.Environment.Remove("TC_STACK_LEGACY");
        if(stacking&&v9)start.Environment["TC_STACK_PRE_PULSE"]="1";
        else start.Environment.Remove("TC_STACK_PRE_PULSE");
        if(forceCpu)start.Environment["TIMECRAFT_DISABLE_GPU"]="1";
        start.Environment["OMP_NUM_THREADS"]="6";
        start.Environment["OMP_WAIT_POLICY"]="PASSIVE";
        foreach (var name in new[]{"TEMP","TMP","RT_CACHE","RT_SETTINGS","TIMECRAFT_ENGINE_WORK"})start.Environment[name]=work;
        profile=RawStyle.Configure(start,color,stacking||landscape||master,space);
        child=Process.Start(start)??throw new IOException("无法启动显影引擎");
        group.Attach(child);
        child.ErrorDataReceived+=(_,e)=>{if(!string.IsNullOrEmpty(e.Data))lock(errors){
            if(errors.Length>2048)errors.Clear();
            errors.AppendLine(e.Data);
        }};
        child.BeginErrorReadLine();
        lifetime.Token.ThrowIfCancellationRequested();
        child.StandardInput.WriteLine("GO");
    }

    public async Task<RenderResult> RunAsync(Recipe recipe,int edge,bool wantPreview,CancellationToken token,bool precise=false)
    {
        if(color!=null)wantPreview=false;
        if(recipe.Color!=color)throw new InvalidOperationException("相机配置已变化，请更新显影会话");
        if(precise&&(edge!=0||wantPreview))throw new ArgumentException("原片精算请求无效");
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            var sw=Stopwatch.StartNew();
            if(child==null)Start();
            var process=child!;
            var id=++sequence;
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(90));
            using var interrupt=limit.Token.Register(group!.Dispose);
            try
            {
                var request=FormattableString.Invariant($"{id} {recipe.Exposure:F3} {recipe.Kelvin} {recipe.Contrast} {edge} {(precise?2:wantPreview?1:0)}");
                await process.StandardInput.WriteLineAsync(request).ConfigureAwait(false);
                string? line;
                do
                {
                    line=await process.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false);
                    if(line!=null&&line.StartsWith("WB59 ",StringComparison.Ordinal))
                    {
                        var reading=line.Split(' ');
                        if(reading.Length!=3||
                            !double.TryParse(reading[1],NumberStyles.Float,CultureInfo.InvariantCulture,out double k)||
                            !double.TryParse(reading[2],NumberStyles.Float,CultureInfo.InvariantCulture,out double g)||
                            k is not (>=1500 and <=60000)||g is not (>=.02 and <=100))
                            throw new InvalidDataException("白平衡读数不完整");
                        Balance=new(k,g);
                    }
                    if(line==null)
                    {
                        process.WaitForExit(1500);
                        string err;
                        lock(errors)err=errors.ToString().Trim();
                        var code=process.HasExited?process.ExitCode.ToString("X8"):"?";
                        throw new IOException($"显影进程中断 ({code}) {err[..Math.Min(300,err.Length)]}");
                    }
                } while(!line.StartsWith("TC3 ",StringComparison.Ordinal));
                token.ThrowIfCancellationRequested();
                var a=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                if(a.Length!=11)throw new InvalidDataException("显影结果格式错误");
                int Field(int i)=>int.Parse(a[i],NumberStyles.None,CultureInfo.InvariantCulture);
                int w=Field(2),h=Field(3);
                int extra=Field(10);
                if(Field(1)!=id || w<1 || h<1 || (long)w*h>105_000_000 || (edge>0 && Math.Max(w,h)>edge) ||
                    (precise?extra!=(long)w*h*8:(long)w*h*4+extra>PhotoCapacity || (!wantPreview && extra!=0)))
                    throw new InvalidDataException("显影结果序号或大小异常");
                var core=Field(4);var open=Field(5);
                var copy=Stopwatch.StartNew();
                var data=GC.AllocateUninitializedArray<byte>(precise?extra:checked(w*h*4));
                if(pixels!.ReadArray(0,data,0,data.Length)!=data.Length)
                    throw new InvalidDataException("共享内存像素不完整");
                byte[]? rgba16=precise?data:null;
                if(precise)data=PhotoPixels.Display8(data,w,h,4,token);
                byte[]? preview=null;
                if(!precise&&extra!=0)
                {
                    preview=GC.AllocateUninitializedArray<byte>(extra);
                    if(pixels.ReadArray(data.Length,preview,0,extra)!=extra)
                        throw new InvalidDataException("共享内存调色底图不完整");
                }
                token.ThrowIfCancellationRequested();
                long copyMs=copy.ElapsedMilliseconds;
                process.Refresh();
                var report=new MetricsReport(sw.ElapsedMilliseconds,open,core,copyMs,process.PeakWorkingSet64,
                    process.Id,Field(6),Field(7),Field(8),Field(9),id);
                string caption=edge switch{0=>"原尺寸显影",1024=>"拖动预览",_=>"快速显影"};
                return new(new Frame(data,w,h,w,h,caption,copyMs),report,preview,rgba16);
            }
            catch(Exception) when(lifetime.IsCancellationRequested){throw new OperationCanceledException(lifetime.Token);}
            catch(Exception) when(limit.IsCancellationRequested){throw new TimeoutException("引擎响应超时，请重新显影");}
        }
        finally{serial.Release();}
    }

    public void Dispose()=>_=CloseWorker();
    public ValueTask DisposeAsync()=>new(CloseWorker());
    Task CloseWorker()
    {
        lock(disposeLock)return cleanup??=Shutdown();
    }
    Task Shutdown()
    {
        lifetime.Cancel();
        return Task.Run(async ()=>{
            await serial.WaitAsync().ConfigureAwait(false);
            try
            {
                if(child!=null)
                {
                    try
                    {
                        if(!child.HasExited){
                            child.StandardInput.WriteLine("QUIT");
                            child.WaitForExit(900);
                        }
                    }catch(Exception ex){Debug.WriteLine(ex);}
                }
            }
            finally
            {
                group?.Dispose();child?.Dispose();pixels?.Dispose();memory?.Dispose();engineFolder?.Dispose();profile?.Dispose();
                serial.Release();
            }
        });
    }
}
