using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace TimeCraft;

internal record StackInput(string Path,long Size,long Modified)
{
    public static StackInput Read(string file)
    {
        var f=new FileInfo(file);
        if(!f.Exists)throw new IOException($"缺少 {f.Name}，请换中心帧或减少张数");
        return new(f.FullName,f.Length,f.LastWriteTimeUtc.Ticks);
    }
    public static StackInput[] Window(string file,int radius)
    {
        var stem=System.IO.Path.GetFileNameWithoutExtension(file);
        var i=stem.Length;
        while(i>0 && char.IsAsciiDigit(stem[i-1]))i--;
        if(!long.TryParse(stem[i..],NumberStyles.None,CultureInfo.InvariantCulture,out var n) || n<radius)
            throw new IOException("请选取编号连续、前后张数足够的中心 NEF");
        var dir=System.IO.Path.GetDirectoryName(file)!;
        return Enumerable.Range(-radius,radius*2+1).Select(k=>{
            var id=checked(n+k).ToString("D"+(stem.Length-i),CultureInfo.InvariantCulture);
            return Read(System.IO.Path.Combine(dir,stem[..i]+id+System.IO.Path.GetExtension(file)));
        }).ToArray();
    }
}
internal record StackRequest(int Sky,int Ground,int Feather,int[] Boundary,bool Check,MeteorTrail[]? Trails=null)
{
    public MeteorTrail[] Active=>Trails??[];
    public string Protocol=>Active.Length==0?"":$" M19 {Active.Length} "+string.Join(" ",Active.Select(line=>line.Command()));
}
internal record StackedFrame(Frame Frame,Frame? Small,int[]? Ridge,byte[]? Rgb16,string Summary,string Log,int GroundKept=0);

internal sealed partial class Develop
{
    int stackWidth,stackHeight;

    // WinUI scales a WriteableBitmap with bilinear sampling. Pre-filter the
    // full-resolution pair before fitting it to avoid aliasing high-ISO noise.
    static Frame? ReduceForDisplay(Frame f,CancellationToken token)
    {
        int step=Math.Max(f.Width,f.Height)/1800;
        if(step<2)return null;
        int w=(f.Width+step-1)/step,h=(f.Height+step-1)/step;
        var dst=new byte[w*h*4];
        var linear=Enumerable.Range(0,256).Select(i=>{
            double x=i/255.0;
            return (int)Math.Round(65535*(x<=.04045?x/12.92:Math.Pow((x+.055)/1.055,2.4)));
        }).ToArray();
        var encode=Enumerable.Range(0,65536).Select(i=>{
            double v=i/65535.0;
            return (byte)Math.Round(255*(v<=.0031308?v*12.92:1.055*Math.Pow(v,1/2.4)-.055));
        }).ToArray();
        Parallel.For(0,h,new ParallelOptions{MaxDegreeOfParallelism=5,CancellationToken=token},y=>{
            int top=y*f.Height/h,bottom=(y+1)*f.Height/h;
            for(int x=0;x<w;x++)
            {
                int left=x*f.Width/w,right=(x+1)*f.Width/w;
                int b=0,g=0,r=0,n=(right-left)*(bottom-top);
                for(int j=top;j<bottom;j++)for(int i=left;i<right;i++)
                {
                    int k=(j*f.Width+i)*4;
                    b+=linear[f.Bgra[k]];g+=linear[f.Bgra[k+1]];r+=linear[f.Bgra[k+2]];
                }
                int d=(y*w+x)*4;
                dst[d]=encode[b/n];dst[d+1]=encode[g/n];dst[d+2]=encode[r/n];dst[d+3]=255;
            }
        });
        return new(dst,w,h,f.Width,f.Height,"适合窗口",0);
    }

    // Keep a prepared reference alive until the first stack. A new run after
    // completion/cancellation starts a new worker, with the same input checks.
    public async Task<StackedFrame> StackAsync(StackRequest? request,bool cpu,Action<string> progress,CancellationToken token,
        int? comparisonOffset=null,int comparisonScale=1)
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if(child==null)Start(true,cpu);
            var p=child!;
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);
            using var interrupt=limit.Token.Register(group!.Dispose);
            var log=new StringBuilder();
            async Task<string[]> Next()
            {
                limit.CancelAfter(TimeSpan.FromSeconds(120));
                while(true)
                {
                    var msg=await p.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false);
                    if(msg==null)
                    {
                        p.WaitForExit(1500);
                        string error;
                        lock(errors)error=errors.ToString().Trim();
                        throw new IOException(error.Length>0?error.Replace("TimeCraft: ",""):"堆栈引擎意外停止，请检查可用内存");
                    }
                    if(!msg.StartsWith("TS5 ",StringComparison.Ordinal))continue;
                    log.AppendLine(msg);
                    progress(msg);
                    return msg.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                }
            }
            if(stackWidth==0)
            {
                var a=await Next().ConfigureAwait(false);
                if(a.Length!=11||a[1]!="REF")throw new IOException("无效的中心帧");
                stackWidth=int.Parse(a[2]);stackHeight=int.Parse(a[3]);
                if(stackWidth<128||stackHeight<128||stackWidth>16384||stackHeight>16384||
                    (long)stackWidth*stackHeight*10>Capacity)throw new IOException("堆栈画幅超限");
                if(request==null)
                {
                    if(comparisonOffset is int offset)
                    {
                        if(offset is <0 or >=100000||comparisonScale is not (1 or 4))throw new IOException("对照中心参数无效");
                        await p.StandardInput.WriteLineAsync($"CENTER {offset} {comparisonScale}").ConfigureAwait(false);
                        var echo=await Next().ConfigureAwait(false);
                        int w=(stackWidth+comparisonScale-1)/comparisonScale,h=(stackHeight+comparisonScale-1)/comparisonScale;
                        if(echo.Length!=6||echo[1]!="CENTER"||echo[2]!=$"{w}"||echo[3]!=$"{h}"||
                            echo[4]!=$"{offset}"||echo[5]!=$"{comparisonScale}")throw new IOException("对照中心回执不匹配");
                        stackWidth=w;stackHeight=h;
                        return ReadResult([],"单帧同源显影");
                    }
                    var line=new float[stackWidth];
                    if(pixels!.ReadArray((long)stackWidth*stackHeight*4,line,0,line.Length)!=line.Length)
                        throw new IOException("未能读取分界线");
                    var aperture=double.Parse(a[6],CultureInfo.InvariantCulture).ToString("0.##",CultureInfo.InvariantCulture);
                    var summary=$"{stackWidth} × {stackHeight}  ·  {a[7]} mm\nISO {a[4]}  ·  {a[5]} s  ·  f/{aperture}\n中心白平衡  {a[8]} K";
                    return ReadResult(line.Select(v=>(int)Math.Round(v)).ToArray(),summary);
                }
            }
            int excludedGround=0;
            if(request==null||request.Boundary.Length!=stackWidth)throw new IOException("分界线和中心帧尺寸不一致");
            await p.StandardInput.WriteLineAsync($"{request.Sky} {request.Ground} {request.Feather} {(request.Check?1:0)}{request.Protocol} {string.Join(' ',request.Boundary)}").ConfigureAwait(false);
            while(true)
            {
                var a=await Next().ConfigureAwait(false);
                if(a[1]=="GROUND_LIGHT")excludedGround++;
                if(a[1]!="DONE")continue;
                if(a.Length!=5 || int.Parse(a[4])!=2*Math.Max(request.Sky,request.Ground)+1)throw new IOException("输出张数异常");
                p.Refresh();
                if(!p.HasExited)log.AppendLine($"PeakWorkingSet {p.PeakWorkingSet64}");
                return ReadResult(null,$"{a[2]}  ·  {a[4]} 张  ·  {int.Parse(a[3])/1000.0:0.0} 秒"+
                    (excludedGround>0?$"  ·  地景实际 {2*request.Ground+1-excludedGround} 张":"")) with{GroundKept=2*request.Ground+1-excludedGround};
            }
            StackedFrame ReadResult(int[]? ridge,string text)
            {
                var n=checked(stackWidth*stackHeight);
                var data=GC.AllocateUninitializedArray<byte>(4*n);
                if(pixels!.ReadArray(0,data,0,data.Length)!=data.Length)throw new IOException("堆栈画面不完整");
                byte[]? rgb=null;
                if(ridge==null)
                {
                    rgb=GC.AllocateUninitializedArray<byte>(6*n);
                    if(pixels.ReadArray(data.Length,rgb,0,rgb.Length)!=rgb.Length)throw new IOException("16 位成片不完整");
                }
                token.ThrowIfCancellationRequested();
                var full=new Frame(data,stackWidth,stackHeight,stackWidth,stackHeight,"堆栈",0);
                return new(full,ReduceForDisplay(full,token),ridge,rgb,text,log.ToString());
            }
        }
        catch(Exception) when(token.IsCancellationRequested||lifetime.IsCancellationRequested)
        {throw new OperationCanceledException(token);}
        finally{serial.Release();}
    }
}

// Little-endian, interleaved RGB16. Commit by renaming a new file on
// the same volume, so an interrupted export cannot masquerade as a TIFF.
internal static class StackTiff
{
    [StructLayout(LayoutKind.Explicit,Size=52)]
    struct FileInfoByHandle
    {
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public uint IndexHigh;
        [FieldOffset(48)] public uint IndexLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint creation,uint flags,nint template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInfoByHandle info);
    public static void CheckDirectory(string source,string output)
    {
        static (uint,uint,uint) Identity(string folder)
        {
            using var dir=CreateFileW(folder,0,7,0,3,0x02000000,0);
            if(dir.IsInvalid||!GetFileInformationByHandle(dir,out var data))
                throw new IOException("无法核对文件夹，请选择可访问的本地输出目录");
            return (data.Volume,data.IndexHigh,data.IndexLow);
        }
        if(Identity(Path.GetDirectoryName(source)!)==Identity(output))
            throw new IOException("请选择原片目录以外的输出文件夹");
    }
    public static void Save(string target,int width,int height,byte[] pixels,Action? prepare=null,Action<string>? journal=null)
    {
        if(pixels.LongLength!=(long)width*height*6)throw new InvalidDataException("16 位图像大小异常");
        if(File.Exists(target))throw new IOException("目标文件已存在，请另选位置");
        var profile=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"engine","iccprofiles","output","RTv4_sRGB.icc"));
        const int tags=12;
        const int bits=8+2+12*tags+4,icc=bits+6;
        int start=icc+profile.Length;
        var temporary=target+"."+Guid.NewGuid().ToString("N")+".part";
        var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try
        {
            using(output)
            using(var w=new BinaryWriter(output))
            {
                void Tag(ushort tag,ushort type,int value,int count=1)
                {w.Write(tag);w.Write(type);w.Write(count);w.Write(value);}
                w.Write((ushort)0x4949);w.Write((ushort)42);w.Write(8);w.Write((ushort)tags);
                Tag(256,4,width);Tag(257,4,height);Tag(258,3,bits,3);Tag(259,3,1);Tag(262,3,2);
                Tag(273,4,start);Tag(274,3,1);Tag(277,3,3);Tag(278,4,height);Tag(279,4,pixels.Length);
                Tag(284,3,1);Tag(34675,7,icc,profile.Length);w.Write(0);
                for(int i=0;i<3;i++)w.Write((ushort)16);
                w.Write(profile);w.Write(pixels);output.Flush(true);
            }
            prepare?.Invoke();
            journal?.Invoke(temporary);
            File.Move(temporary,target,false);
        }
        catch
        {
            // Only our own, successfully created, incomplete export.
            try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}
            throw;
        }
    }
}
