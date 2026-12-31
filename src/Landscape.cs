using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;

namespace TimeCraft;

internal sealed partial class Develop
{
    // The worker processes one request at a time and retains the initial WB.
    public async Task<(Frame Image,float[] Meter,long Capture)> LandscapeAsync(StackInput file,CancellationToken token)
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if(child==null)Start(landscape:true);
            var worker=child!;
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);
            limit.CancelAfter(TimeSpan.FromMinutes(2));
            using var interrupt=limit.Token.Register(group!.Dispose);
            try
            {
                using var hold=Landscape.Lock(file);
                await worker.StandardInput.WriteLineAsync(file.Path).ConfigureAwait(false);
                string? line;
                do
                {
                    line=await worker.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false);
                    if(line==null)
                    {
                        worker.WaitForExit(1000);
                        lock(errors)throw new IOException("风光显影中断 "+errors.ToString().Trim());
                    }
                }while(!line.StartsWith("TL9 ",StringComparison.Ordinal));
                var a=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                int Num(int i)=>int.Parse(a[i],CultureInfo.InvariantCulture);
                if(a.Length!=9||Num(1)!=sequence++||Num(2) is <1 or >1280||Num(3) is <1 or >1280)
                    throw new InvalidDataException("风光显影返回帧序或尺寸异常");
                int w=Num(2),h=Num(3);
                var data=new byte[4*w*h];
                if(pixels!.ReadArray(0,data,0,data.Length)!=data.Length)throw new IOException("预览像素不完整");
                var meter=a[5..].Select(x=>float.Parse(x,CultureInfo.InvariantCulture)).ToArray();
                return (new(data,w,h,w,h,"NEF 显影预览",0),meter,long.Parse(a[4],CultureInfo.InvariantCulture));
            }
            catch(Exception)when(token.IsCancellationRequested){throw new OperationCanceledException(token);}
            catch(Exception)when(limit.IsCancellationRequested){throw new TimeoutException("等待风光显影超时");}
        }
        finally{serial.Release();}
    }
}

internal sealed class Landscape(StackInput[] files,CacheVolume? volume=null,RawStyle? style=null)
{
    public bool Raw {get;}=Reader.IsRaw(files[0].Path);
    public string[] Digests {get;}=new string[files.Length];
    public string ContentId {get;private set;}="";
    public int Hits {get;private set;}
    public string ProxySummary {get;private set;}="";
    readonly ProxyStore cacheReader=new(readOnly:true,volume:volume);
    public RawStyle? Color {get;}=style;
    string Anchor=>Digests[0]+(Color==null?"":"|"+Color.Fingerprint);
    internal string CacheKey(int i)=>ProxyStore.Key(Raw,Anchor,Digests[i]);
    public async Task<FileStream> Verified(int i,CancellationToken ct)
    {
        var stream=Lock(files[i]);
        try
        {
            if(await ProxyStore.Fingerprint(stream,ct)!=Digests[i])throw new IOException($"源文件内容已改变，请重新导入 {Path.GetFileName(files[i].Path)}");
            stream.Position=0;
            return stream;
        }
        catch{stream.Dispose();throw;}
    }
    public SkyMask AutoMask {get;private set;}=null!;
    public long[] Capture {get;}=new long[files.Length];
    // Only compressed display copies are kept. A cache miss re-renders with
    // the same first exposure, never the current frame as the WB anchor.
    readonly byte[]?[] previews=new byte[files.Length][];
    const long Budget=192_000_000;
    readonly bool[] persisted=new bool[files.Length];
    internal int PersistedCount=>persisted.Count(x=>x);
    static readonly List<WeakReference<Landscape>> residents=new();
    // The film can hold many sequences. Drop redundant disk-backed copies
    // first; share the compressed RAM budget among the remaining sources.
    internal void ReleasePreviews()
    {
        lock(residents)
        {
            for(int i=0;i<previews.Length;i++)if(persisted[i])previews[i]=null;
            residents.RemoveAll(r=>!r.TryGetTarget(out var x)||ReferenceEquals(x,this));
            residents.Add(new(this));
            long remaining=Budget;
            for(int i=residents.Count-1;i>=0;i--)
                if(residents[i].TryGetTarget(out var owner))
                    for(int j=0;j<owner.previews.Length;j++)
                        if(owner.previews[j] is {} data)
                        {
                            if(data.Length<=remaining)remaining-=data.Length;
                            else owner.previews[j]=null;
                        }
        }
    }
    public static FileStream Lock(StackInput file)
    {
        var input=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if(StackInput.Read(file.Path)!=file)throw new IOException($"源图像已变化，请重新导入 {Path.GetFileName(file.Path)}");
            return input;
        }
        catch{input.Dispose();throw;}
    }

    // Partition a folder into contiguous takes. Explicit selections never
    // silently skip a missing number or merge differently named cameras.
    public static List<string[]> Groups(IEnumerable<string> paths)
    {
        var groups=new List<string[]>();
        var numbered=paths.Select(Path.GetFullPath).Where(Reader.Supports)
            .Select(path=>(path,stem:Path.GetFileNameWithoutExtension(path)))
            .Select(f=>(f.path,f.stem,match:Regex.Match(f.stem,@"[0-9]+$")))
            .Where(f=>f.match.Success)
            .GroupBy(f=>Path.Combine(Path.GetDirectoryName(f.path)!,f.stem[..f.match.Index]+"#"+f.match.Length+Path.GetExtension(f.path)),
                StringComparer.OrdinalIgnoreCase);
        foreach(var take in numbered)
        {
            var group=new List<string>();
            long prev=0;
            foreach(var f in take.OrderBy(x=>x.path,StringComparer.OrdinalIgnoreCase))
            {
                if(!long.TryParse(f.match.Value,NumberStyles.None,CultureInfo.InvariantCulture,out long n))continue;
                if(group.Count>0&&prev+1!=n)
                {
                    if(group.Count>=3)groups.Add(group.ToArray());
                    group.Clear();
                }
                prev=n;group.Add(f.path);
            }
            if(group.Count>=3)groups.Add(group.ToArray());
        }
        return groups.OrderByDescending(g=>g.Length).ToList();
    }

    public static async Task<(TimeClip Clip,LightCurve Light)> Import(string[] paths,IProgress<int> progress,CancellationToken ct,
        StackInput[]? expected=null,bool cacheOnly=false,Action<CacheUsage>? inspected=null,Action<int,int>? checking=null,
        CacheVolume? volume=null,RawStyle? color=null)
    {
        if(paths.Length is <3 or >100000)throw new IOException("请选择至少 3 张同一目录的连续 NEF 或 TIFF");
        var groups=Groups(paths);
        if(groups.Count!=1||groups[0].Length!=paths.Length)
            throw new IOException("请检查缺片、重号和格式，选择同一目录、相同前缀、等宽连续编号的 NEF 或 TIFF");
        var list=groups[0];
        var files=new StackInput[list.Length];
        var selection=expected?.ToDictionary(f=>f.Path,StringComparer.OrdinalIgnoreCase);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("TimeCraft landscape v9"u8);
        if(color!=null)
        {
            if(!Reader.IsRaw(list[0]))throw new InvalidDataException("TIFF 序列按文件内的色彩空间解码");
            color.Validate(true);
            using var check=color.Hold();
            hash.AppendData(Encoding.UTF8.GetBytes(color.Fingerprint+"\0"));
        }
        for(int i=0;i<list.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var f=files[i]=StackInput.Read(list[i]);
            if(selection!=null&&(!selection.TryGetValue(f.Path,out var saved)||saved!=f))
                throw new IOException($"排队期间素材已变化，请重新选择 {Path.GetFileName(f.Path)}");
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(f.Path)+"\0"));
            hash.AppendData(BitConverter.GetBytes(f.Size));hash.AppendData(BitConverter.GetBytes(f.Modified));
        }
        var data=new Landscape(files,volume,color);
        using var store=new ProxyStore(volume:volume,pins:cacheOnly?null:CachePins.For(data),ct:ct,inspected:inspected);
        bool primed=false;
        var meter=new float[files.Length][];
        var samples=new SkyMask.Samples(files.Length);
        int width=0,height=0;
        long cached=0;
        await using var worker=data.Raw?new Develop(files[0].Path,color):null;
        for(int i=0;i<files.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report(i+1);
            try
            {
                using var input=Lock(files[i]);
                data.Digests[i]=await ProxyStore.Fingerprint(input,ct);
                string key=data.CacheKey(i);
                var stored=store.Read(key);
                bool needsCopy=stored==null;
                if(color==null)stored??=store.ReadLegacy(data.Raw,data.Digests[0],data.Digests[i]);
                Frame? frame=null;
                if(stored!=null&&(!data.Raw||stored.Capture>0))
                {
                    try{frame=await data.Decode(stored.Packed,1280,ct);}
                    catch(Exception)when(!ct.IsCancellationRequested){frame=null;}
                }
                if(frame!=null&&stored!=null)
                {
                    store.Hits++;data.persisted[i]=!needsCopy;
                    meter[i]=stored.Meter;
                    data.Capture[i]=stored.Capture;
                }
                else
                {
                    if(worker!=null)
                    {
                        // A partial cache hit must not make the first missing
                        // frame the white-balance reference.
                        if(!primed&&i!=0)
                        {
                            using var anchor=await data.Verified(0,ct);
                            await worker.LandscapeAsync(files[0],ct);
                        }
                        (frame,meter[i],data.Capture[i])=await worker.LandscapeAsync(files[i],ct);
                        primed=true;
                    }
                    else
                    {
                        input.Position=0;
                        frame=await DecodeStream(input,BitmapDecoder.TiffDecoderId,1280,ct);
                        meter[i]=LightCurve.Measure(frame);
                    }
                    byte[] bytes=await Pack(frame,data.Raw);
                    stored=new(bytes,frame.OriginalWidth,frame.OriginalHeight,data.Capture[i],meter[i]);
                    // Use exactly the same geometry and pixels for cold and warm masks.
                    frame=await data.Decode(bytes,1280,ct);
                }
                if(!data.persisted[i])
                {
                    ct.ThrowIfCancellationRequested();
                    // Only on actual pressure, reserve the existing entries of the
                    // remaining sequence before choosing the first LRU victim.
                    if(store.NeedsPlan(stored.Packed.Length))
                    {
                        for(int j=i+1;j<files.Length;j++)
                        {
                            ct.ThrowIfCancellationRequested();
                            checking?.Invoke(j+1,files.Length);
                            using var future=Lock(files[j]);
                            string digest=await ProxyStore.Fingerprint(future,ct);
                            store.Protect(ProxyStore.Key(data.Raw,data.Anchor,digest));
                        }
                    }
                    int previous=store.Stored;
                    store.Store(key,stored);
                    data.persisted[i]=store.Stored>previous;
                }
                if(i>0&&data.Capture[i]<data.Capture[i-1])throw new IOException("拍摄时间倒序");
                if(cached+stored.Packed.Length<=Budget){data.previews[i]=stored.Packed;cached+=stored.Packed.Length;}
                frame=frame with{OriginalWidth=stored.W,OriginalHeight=stored.H};
                samples.Add(i,frame);
                if(i==0){width=frame.OriginalWidth;height=frame.OriginalHeight;}
                if(frame.OriginalWidth!=width||frame.OriginalHeight!=height)throw new IOException("画幅或方向改变");
            }
            catch(Exception ex)when(!ct.IsCancellationRequested){throw new IOException($"{Path.GetFileName(list[i])}  ·  {ex.Message}",ex);}
        }
        ct.ThrowIfCancellationRequested();
        data.Hits=store.Hits;
        data.ProxySummary=store.Summary+(data.PersistedCount<list.Length?"  ·  部分未缓存":"");
        data.ContentId=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes((color==null?"":color.Fingerprint+"|")+string.Concat(data.Digests))));
        data.AutoMask=samples.Finish();
        ct.ThrowIfCancellationRequested();
        string id=Convert.ToHexString(hash.GetHashAndReset());
        var clip=new TimeClip(Path.GetDirectoryName(list[0])!,id,width,height,1,0,0,0,[],
            list.Select(x=>Path.GetFileName(x)).ToArray(),files,data);
        clip.ValidateFiles(ct);
        return (clip,LightCurve.Create(meter));
    }

    internal static async Task<byte[]> Pack(Frame frame,bool jpeg=true)
    {
        using var memory=new MemoryStream();
        using var stream=memory.AsRandomAccessStream();
        var options=new BitmapPropertySet{{"ImageQuality",new BitmapTypedValue(.98f,Windows.Foundation.PropertyType.Single)}};
        var encoder=jpeg?await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId,stream,options):
            await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,(uint)frame.Width,(uint)frame.Height,96,96,frame.Bgra);
        await encoder.FlushAsync();
        return memory.ToArray();
    }
    async Task<byte[]> Rebuild(int i,CancellationToken ct)
    {
        using var anchor=await Verified(0,ct);
        using var worker=new Develop(files[0].Path,Color);
        var frame=await worker.LandscapeAsync(files[0],ct);
        if(i!=0)frame=await worker.LandscapeAsync(files[i],ct);
        return await Pack(frame.Image);
    }
    public async Task<Frame> Read(int i,int edge,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input=Lock(files[i]);
        var packed=previews[i]??cacheReader.Read(CacheKey(i),CachePins.For(this))?.Packed??
            (Color==null?cacheReader.ReadLegacy(Raw,Digests[0],Digests[i])?.Packed:null);
        if(packed!=null)return await Decode(packed,edge,ct);
        using var verified=await Verified(i,ct);
        if(Raw)return await Decode(await Rebuild(i,ct),edge,ct);
        return await DecodeStream(verified,BitmapDecoder.TiffDecoderId,edge,ct);
    }
    async Task<Frame> Decode(byte[] data,int edge,CancellationToken ct)
    {
        using var input=new MemoryStream(data,false);
        return await DecodeStream(input,Raw?BitmapDecoder.JpegDecoderId:BitmapDecoder.PngDecoderId,edge,ct);
    }
    internal static async Task<Frame> DecodeStream(Stream input,Guid codec,int edge,CancellationToken ct)
    {
        using var stream=input.AsRandomAccessStream();
        var decoder=await BitmapDecoder.CreateAsync(codec,stream);
        int w=checked((int)decoder.OrientedPixelWidth),h=checked((int)decoder.OrientedPixelHeight);
        if(w<=0||h<=0||(long)w*h>105_000_000||(codec!=BitmapDecoder.TiffDecoderId&&Math.Max(w,h)>1280))throw new IOException("画幅超出预览范围");
        if(codec==BitmapDecoder.TiffDecoderId)return await TiffPixels.Reduce(decoder,false,w,h,edge,ct);
        double scale=Math.Min(1,(double)edge/Math.Max(w,h));
        var transform=new BitmapTransform{ScaledWidth=(uint)Math.Max(1,Math.Round(decoder.PixelWidth*scale)),
            ScaledHeight=(uint)Math.Max(1,Math.Round(decoder.PixelHeight*scale))};
        var pixels=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,transform,
            ExifOrientationMode.RespectExifOrientation,ColorManagementMode.ColorManageToSRgb);
        ct.ThrowIfCancellationRequested();
        var bytes=pixels.DetachPixelData();
        int width=Math.Max(1,(int)Math.Round(w*scale)),height=Math.Max(1,(int)Math.Round(h*scale));
        if(bytes.Length!=4*width*height)throw new IOException("风光预览尺寸不匹配");
        return new(bytes,width,height,w,h,codec==BitmapDecoder.JpegDecoderId?"NEF 显影预览":"TIFF 预览",0);
    }
}
