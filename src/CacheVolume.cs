namespace TimeCraft;

internal record CacheEntry(string Key,long Bytes,long Stamp,uint Volume=0,ulong Index=0);
internal sealed record CacheUsage(long Total,long Proxies,long Free,int Skipped,
    long Limit,long Reserve,CacheEntry[] Entries)
{
    public long Other=>Total-Proxies;
    public long Remaining=>Math.Max(0,Limit-Total);
    public long Balance=>Math.Min(Limit-Total,Free)-Reserve;
    public long Available=>Math.Max(0,Balance);
    public long Reclaimable=>Entries.Sum(e=>e.Bytes);
    public static string Size(long bytes)=>bytes>=1_000_000_000?$"{bytes/1e9:0.000} GB":
        bytes>=1_000_000?$"{bytes/1e6:0.0} MB":bytes>=1000?$"{bytes/1e3:0.0} KB":$"{bytes} B";
    // These are estimates for a cold import, never permission to delete a file.
    public static long Estimate(int count,bool raw)=>count*(raw?500_000L:1_500_000L);
    public static string Forecast(long bytes,long available)=>$"预计新增 {Size(bytes)}"+(bytes>available?
        $"，复用和回收前差 {Size(bytes-available)}":"，当前额度可容纳");
}

internal sealed class CacheVolume
{
    internal static CacheVolume Shared=>App.Cache.Active;
    internal CacheProfile? Profile {get;init;}
    internal string? Unavailable {get;init;}
    internal string ValidRoot=>Unavailable==null?Root:throw new IOException(Unavailable);
    internal CacheVolume? Legacy=>Profile?.Legacy;
    internal readonly string Root,Folder;
    internal readonly long Limit,Reserve;
    internal volatile bool AutoRecycle=true;
    readonly Func<long> readFree;
    internal long DiskFree=>readFree();
    internal CacheVolume(string root,long limit=CacheProfile.DefaultBytes,long reserve=8_000_000,Func<long>? diskFree=null)
    {
        Root=Path.GetFullPath(root);
        Folder=Path.Combine(Root,"work","proxies-011");
        Limit=limit;Reserve=reserve;
        var drive=new DriveInfo(Path.GetPathRoot(Root)!);
        readFree=diskFree??(()=>drive.AvailableFreeSpace);
    }
    internal static bool Ordinary(string folder)=>(File.GetAttributes(folder)&(FileAttributes.ReparsePoint|FileAttributes.Directory))==FileAttributes.Directory;

    // Walk the entire quota, but do not descend through reparse points. On error
    // the caller refuses new disk writes instead of assuming missing bytes are free.
    internal CacheUsage Inspect(CancellationToken ct,bool verify=false)
    {
        using var guard=new CacheFiles(ValidRoot,false);
        Profile?.CheckMarker(Root);
        long total=0,proxies=0;
        int skipped=0;
        List<CacheEntry> entries=[];
        void Visit(DirectoryInfo dir)
        {
            ct.ThrowIfCancellationRequested();
            if(!Ordinary(dir.FullName))throw new IOException("缓存目录包含链接，已停止扫描");
            bool proxy=dir.FullName.Equals(Folder,StringComparison.OrdinalIgnoreCase);
            foreach(var child in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if((child.Attributes&FileAttributes.ReparsePoint)!=0){skipped++;continue;}
                if(child is DirectoryInfo sub)
                {
                    Visit(sub);
                    continue;
                }
                var file=(FileInfo)child;
                long length=file.Length;
                total=checked(total+length);
                if(proxy&&file.Name.EndsWith(".tcp",StringComparison.Ordinal)&&CacheFiles.IsKey(file.Name[..^4]))
                {
                    proxies+=length;
                    if(length is >=107 and <=ProxyStore.MaxFrame)
                        entries.Add(new(file.Name[..^4],length,file.LastWriteTimeUtc.ToFileTimeUtc()));
                }
            }
        }
        Visit(new DirectoryInfo(Root));
        var ordered=entries.OrderBy(e=>e.Stamp).ThenBy(e=>e.Key,StringComparer.Ordinal).ToArray();
        if(verify&&ordered.Length!=0)
        {
            using var files=new CacheFiles(this,false);
            var valid=new List<CacheEntry>();
            foreach(var entry in ordered)
            {
                ct.ThrowIfCancellationRequested();
                using var match=files.Verify(entry,false);
                if(match!=null)valid.Add(match.Entry);
            }
            ordered=valid.ToArray();
        }
        return new(total,proxies,DiskFree,skipped,Limit,Reserve,ordered);
    }

    // Manual cleanup is restricted to the exact preview. A subsequent read
    // updates the timestamp, so newly active files drop out of this pass.
    internal (int Count,long Bytes) Recycle(CacheUsage preview,long requested,CancellationToken ct,Action<int,long>? report=null)
    {
        ct.ThrowIfCancellationRequested();
        if(requested<=0||preview.Entries.Length==0)return (0,0);
        using var lease=Profile?.Acquire(this);
        using var files=new CacheFiles(this,false);
        using var writer=files.Writer();
        long bytes=0;
        int count=0;
        foreach(var entry in preview.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if(entry.Index==0)continue;
            using var match=files.Verify(entry,true);
            ct.ThrowIfCancellationRequested();
            if(match==null||!match.Retire())continue;
            bytes+=entry.Bytes;
            report?.Invoke(++count,bytes);
            if(bytes>=requested)break;
        }
        return (count,bytes);
    }
}
