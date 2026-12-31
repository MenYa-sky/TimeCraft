using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace TimeCraft;

internal enum AssetType { Photo=1, Video, Audio }

internal sealed record Asset(string FileName,long Size,long Modified,CameraTags Tags,
    int Stars=0,int Flag=0,int Color=0,bool Cut=false)
{
    [JsonIgnore] public PhotoRecipe? Look {get;init;}
    [JsonIgnore] public string Name=>Path.GetFileName(FileName);
    [JsonIgnore] public AssetType Type=>Library.TypeOf(FileName)!.Value;
    [JsonIgnore] public string Folder=>Path.GetDirectoryName(FileName)!;
    [JsonIgnore] public string Suffix=>Path.GetExtension(FileName)[1..].ToUpperInvariant();
    [JsonIgnore] public string Marks=>(Look!=null?"◈  ":"")+(Flag==1?"⚑  ":Flag==2?"×  ":"")+new string('★',Stars)+(Cut?"   ┆":"");
    public bool Matches(string search)=>string.IsNullOrWhiteSpace(search)||
        $"{FileName} {Tags.Model} {Tags.Lens} {Tags.Settings} {Tags.Taken:yyyy-MM-dd HH:mm:ss}".Contains(search.Trim(),StringComparison.OrdinalIgnoreCase);
}

internal sealed partial record LibraryState(Asset[] Items,int Focus)
{
    public LibraryState Remap(ProjectLinks links,Dictionary<string,ProjectMedia> media)
    {
        if(Items is not {Length:<=Library.MaxItems}||Focus< -1||Focus>=Items.Length)
            throw new InvalidDataException("素材库状态无效");
        var used=new HashSet<string>(Library.Paths);
        var mapped=new Asset[Items.Length];
        for(int i=0;i<Items.Length;i++)
        {
            var a=Items[i];
            if(a==null||a.FileName==null||a.Tags is not {Model.Length:<=256,Lens.Length:<=256,Settings.Length:<=256}||
                a.Stars is <0 or >5||a.Flag is <0 or >2||a.Color is <0 or >5||
                a.Cut&&!Reader.Supports(a.FileName)||Library.TypeOf(a.FileName)==null)
                throw new InvalidDataException("素材库包含不支持的文件或无效标记");
            var file=links.Map(a.FileName);
            if(!used.Add(file)||!media.TryGetValue(file,out var actual)||a.Size!=actual.Size)
                throw new InvalidDataException("素材库引用重复或与工程清单不符");
            mapped[i]=a with{FileName=file,Modified=actual.Modified,Look=null};
        }
        BindLooks(mapped);
        return Capture(mapped,Focus);
    }
}

internal static class Library
{
    public const int MaxItems=100_000;
    public static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;
    internal static readonly string[] Extensions=[".nef",".tif",".tiff",".jpg",".jpeg",".png",
        ".mp4",".mov",".m4v",".mkv",".avi",".wav",".mp3",".m4a",".flac"];
    public static AssetType? TypeOf(string path)=>Path.GetExtension(path).ToLowerInvariant() switch{
        ".nef" or ".tif" or ".tiff" or ".jpg" or ".jpeg" or ".png"=>AssetType.Photo,
        ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi"=>AssetType.Video,
        ".wav" or ".mp3" or ".m4a" or ".flac"=>AssetType.Audio,
        _=>null
    };
    internal sealed record Scan(Asset[] Added,int Duplicates,int Skipped,string? Problem);
    public static Scan Read(string[] input,Asset[] current,bool recursive,CancellationToken ct,IProgress<int>? progress=null)
    {
        var known=current.Select(x=>x.FileName).ToHashSet(Paths);
        int repeats=0,skipped=0;
        string? first=null;
        var paths=new List<string>();
        void Skip(string path,Exception ex){skipped++;first??=Path.GetFileName(path)+"  "+ex.Message;}
        void Add(string path)
        {
            ct.ThrowIfCancellationRequested();
            if(TypeOf(path)==null)return;
            if(!known.Add(path)){repeats++;return;}
            if(known.Count>MaxItems)throw new InvalidOperationException("当前工程素材库上限为 100000 项，请缩小导入范围");
            paths.Add(path);
        }
        var directories=new Stack<string>();
        foreach(string path in input)
        {
            var full=Path.GetFullPath(path);
            try
            {
                var flags=File.GetAttributes(full);
                if(flags.HasFlag(FileAttributes.ReparsePoint)){skipped++;continue;}
                if(flags.HasFlag(FileAttributes.Directory))directories.Push(full);
                else Add(full);
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){Skip(full,e);}
        }
        var visited=new HashSet<string>(Paths);
        while(directories.TryPop(out var directory))
        {
            if(!visited.Add(directory))continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach(var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if((entry.Attributes&(FileAttributes.ReparsePoint|FileAttributes.System|FileAttributes.Hidden))!=0)continue;
                    if(entry is DirectoryInfo){if(recursive)directories.Push(entry.FullName);}
                    else Add(entry.FullName);
                }
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){Skip(directory,ex);}
        }
        paths.Sort(Paths);
        var found=new Asset?[paths.Count];
        int done=0;
        Parallel.For(0,paths.Count,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=5},i=>{
            var path=paths[i];
            try
            {
                var info=StackInput.Read(path);
                if(info.Size<=0)throw new IOException("空文件");
                var tags=Reader.Supports(path)?CameraTags.Read(path):CameraTags.Empty;
                ct.ThrowIfCancellationRequested();
                found[i]=new(path,info.Size,info.Modified,tags);
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException)
            {lock(found)Skip(path,e);}
            int n=Interlocked.Increment(ref done);
            if(n%10==0||n==paths.Count)progress?.Report(n);
        });
        ct.ThrowIfCancellationRequested();
        return new(found.OfType<Asset>().ToArray(),repeats,skipped,first);
    }

    // Two consecutive EXIF times alone do not indicate an interval change.
    // Prefer the median cadence of the numbered run. Missing EXIF never
    // makes a modification time into a camera timestamp.
    public static List<Asset[]> Takes(Asset[] items)
    {
        var map=items.ToDictionary(a=>a.FileName,Paths);
        var result=new List<Asset[]>();
        foreach(var run in Landscape.Groups(map.Keys))
        {
            var rows=run.Select(p=>map[p]).ToArray();
            static double? Gap(Asset a,Asset b)=>(b.Tags.Taken-a.Tags.Taken)?.TotalSeconds;
            var gaps=rows.Zip(rows.Skip(1),Gap).OfType<double>().Where(g=>g>0).Order().ToArray();
            double limit=gaps.Length==0?60:Math.Max(10,gaps[(gaps.Length-1)/2]*3);
            int start=0;
            for(int i=1;i<=rows.Length;i++)
            {
                if(i<rows.Length&&!rows[i].Cut&&!(Gap(rows[i-1],rows[i]) is double gap&&(gap<0||gap>limit)))continue;
                if(i-start>=3)result.Add(rows[start..i]);
                start=i;
            }
        }
        return result.OrderBy(r=>r[0].FileName,Paths).ToList();
    }
}

// Bounded TIFF/NEF header reader. Skip unsupported directories and tags,
// never follow a manufacturer pointer into the full RAW payload.
internal sealed record CameraTags(string Model,string Lens,DateTime? Taken,string Settings)
{
    public static readonly CameraTags Empty=new("","",null,"");
    public static CameraTags Read(string path)=>Read(path,65536,out _);
    internal static LensMetadata ReadLens(string path)
    {
        Read(path,65536,out var optics);
        if(optics.Lens.Length==0||optics.Focal<=0||optics.Aperture<=0||optics.Camera.Length==0)
            Read(path,1024*1024,out optics);
        return optics;
    }
    internal static double? ExposureIndex(string path)
    {
        Read(path,65536,out _,out var index);
        return index;
    }
    static CameraTags Read(string path,int cap,out LensMetadata optics)=>Read(path,cap,out optics,out _);
    static CameraTags Read(string path,int cap,out LensMetadata optics,out double? index)
    {
        byte[] buf=ArrayPool<byte>.Shared.Rent(cap);
        try
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.RandomAccess);
            int n=stream.ReadAtLeast(buf.AsSpan(0,cap),cap,throwOnEndOfStream:false);
            return Parse(buf,n,out optics,out index);
        }
        finally{ArrayPool<byte>.Shared.Return(buf);}
    }
    static CameraTags Parse(byte[] data,int n,out LensMetadata optics,out double? index)
    {
        index=null;
        optics=LensMetadata.Empty;
        if(n<8||data[0]!=data[1]||data[0] is not (73 or 77))return Empty;
        bool little=data[0]==73;
        int U16(int p)=>little?BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p)):BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p));
        uint U32(int p)=>little?BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p)):BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
        if(U16(2)!=42)return Empty;
        string maker="",model="",lens="",date="",original="";
        int iso=0,equivalent=0;
        double exposure=0,aperture=0,focal=0;
        uint exif=0;
        void Directory(uint pointer)
        {
            if(pointer<8||pointer>n-2)return;
            int p=(int)pointer, count=Math.Min(U16(p),512);
            for(int i=0;i<count;i++)
            {
                int pos=p+2+12*i;
                if(pos>n-12)break;
                int id=U16(pos),type=U16(pos+2);
                uint size=U32(pos+4),value=U32(pos+8);
                if(id==34665&&type==4&&size==1){exif=value;continue;}
                if(type==2&&size is >0 and <=256)
                {
                    uint offset=size<=4?(uint)(pos+8):value;
                    if(offset>n-(int)size)continue;
                    string text=Encoding.ASCII.GetString(data,(int)offset,(int)size).Split('\0')[0].Trim();
                    if(id==271)maker=text;
                    if(id==272)model=text;
                    if(id==42036)lens=text;
                    if(id==306)date=text;
                    if(id==36867)original=text;
                }
                if(id==34855&&size>=1&&type==3&&size<=2)iso=U16(pos+8);
                if(id==41989&&size==1&&type==3)equivalent=U16(pos+8);
                if(type!=5||size!=1||value>n-8)continue;
                double numerator=U32((int)value),denominator=U32((int)value+4);
                if(denominator==0)continue;
                double v=numerator/denominator;
                if(id==33434)exposure=v;
                if(id==33437)aperture=v;
                if(id==37386)focal=v;
            }
        }
        Directory(U32(4));Directory(exif);
        if(iso is >0 and <65535&&aperture is >=.4 and <=256&&exposure is >0 and <=3600)
            index=Math.Log2(exposure*iso/(aperture*aperture));
        optics=new(maker,model,lens,focal,aperture,equivalent);
        DateTime? taken=DateTime.TryParseExact(original.Length>0?original:date,"yyyy:MM:dd HH:mm:ss",
            CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)?time:null;
        var parts=new List<string>();
        if(focal>0)parts.Add($"{focal:0.#} mm");
        if(aperture>0)parts.Add($"f/{aperture:0.##}");
        if(exposure>0)parts.Add(exposure<.5?$"1/{1/exposure:0} s":$"{exposure:0.###} s");
        if(iso>0)parts.Add($"ISO {iso}");
        return new(model,lens,taken,string.Join("   ·   ",parts));
    }
}
