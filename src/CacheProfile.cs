using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TimeCraft;

// Preferences belong to the Windows user. Projects and recoverable data
// must survive a change of drive, limit, or cache contents.
internal sealed class CacheProfile
{
    internal const long GB=1_000_000_000,DefaultBytes=50*GB;
    internal const string Leaf="TimeCraft-Cache";
    const string Marker=".timecraft-cache";
    static ReadOnlySpan<byte> Signature=>"TimeCraft cache v1\n"u8;
    sealed record Options(string Root,long Gigabytes);
    readonly string home,settings,lockFile;
    readonly string? verificationRoot;
    internal string DefaultRoot=>Path.Combine(home,Leaf);
    internal readonly CacheVolume Legacy;
    readonly object sync=new();
    volatile CacheVolume active=null!;
    internal CacheVolume Active=>active;

    internal CacheProfile(string home,string legacy,string? verificationRoot=null)
    {
        this.home=Path.GetFullPath(home);
        this.verificationRoot=verificationRoot;
        settings=Path.Combine(home,"cache-settings.json");
        lockFile=Path.Combine(home,"cache-settings.lock");
        Legacy=new(legacy);
        Reload();
    }

    internal static string InFolder(string parent)
    {
        var path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return Path.GetFileName(path).Equals(Leaf,StringComparison.OrdinalIgnoreCase)?path:Path.Combine(path,Leaf);
    }
    static bool Inside(string path,string parent)=>path.Equals(parent,StringComparison.OrdinalIgnoreCase)||
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);

    Options Validate(string root,long gb)
    {
        if(gb<1||gb>long.MaxValue/GB)throw new IOException("请输入至少 1 GB 的整数容量");
        if(string.IsNullOrWhiteSpace(root)||!Path.IsPathFullyQualified(root)||
            root.Length<3||!char.IsAsciiLetter(root[0])||root[1]!=':'||root[2]!='\\')
            throw new IOException("请选择一个本地磁盘目录");
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if(!Path.GetFileName(root).Equals(Leaf,StringComparison.OrdinalIgnoreCase)||
            root[3..].Split('\\').Any(s=>s.EndsWith('.')||s.EndsWith(' ')||s.Contains(':')))
            throw new IOException("请使用 TimeCraft 的专用缓存子目录");
        // Verification never reads or changes real preferences or proxy destinations.
        if(verificationRoot!=null?!Inside(root,verificationRoot):Inside(root,App.DevelopmentRoot))
            throw new IOException("运行缓存与开发项目缓存必须分开");
        if((Inside(root,Legacy.Root)&&verificationRoot==null)||Inside(root,AppContext.BaseDirectory))
            throw new IOException("请选择程序、旧缓存和开发目录以外的位置");
        var drive=new DriveInfo(Path.GetPathRoot(root)!);
        if(drive.DriveType is not (DriveType.Fixed or DriveType.Removable)||!drive.IsReady)
            throw new IOException("请选择可用的本地磁盘");
        return new(root,gb);
    }

    Options Read()
    {
        if(!File.Exists(settings))return Validate(DefaultRoot,DefaultBytes/GB);
        var o=JsonSerializer.Deserialize<Options>(CacheFiles.ReadSmall(settings))??throw new IOException("无法读取缓存设置");
        return Validate(o.Root,o.Gigabytes);
    }
    internal void CheckMarker(string root)
    {
        if(!CacheFiles.ReadSmall(Path.Combine(root,Marker)).AsSpan().SequenceEqual(Signature))
            throw new IOException("无法确认缓存目录的归属，请重新选择位置");
    }

    CacheVolume Prepare(Options options,bool changing)
    {
        string root=options.Root;
        string parent=Path.GetDirectoryName(root)!;
        using var guard=new CacheFiles(parent,false);
        // Compare normalized volume paths too, including drive aliases and short names.
        var real=CacheFiles.RealFolder(parent);
        if(verificationRoot!=null&&!Inside(real,CacheFiles.RealFolder(verificationRoot)))
            throw new IOException("验收缓存超出隔离目录");
        if(Directory.Exists(Legacy.Root)&&(verificationRoot==null||!Inside(verificationRoot,Legacy.Root))&&
            Inside(real,CacheFiles.RealFolder(Legacy.Root)))
            throw new IOException("所选位置在开发缓存中");
        if(Inside(real,CacheFiles.RealFolder(AppContext.BaseDirectory)))
            throw new IOException("请选择程序目录以外的位置");
        for(var dir=new DirectoryInfo(parent);dir!=null;dir=dir.Parent)
            if(dir.Name.Equals(Leaf,StringComparison.OrdinalIgnoreCase)||File.Exists(Path.Combine(dir.FullName,Marker)))
                throw new IOException("不可在另一个运行缓存内新建缓存");
        using var hold=new CacheFiles(root,true);
        var marker=Path.Combine(root,Marker);
        if(!File.Exists(marker))
        {
            if(Directory.EnumerateFileSystemEntries(root).Any())throw new IOException("同名目录中已有其他文件，请选择别的位置");
            using var file=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            file.Write(Signature);
            file.Flush(true);
        }
        CheckMarker(root);
        var next=new CacheVolume(root,checked(options.Gigabytes*GB)){Profile=this,AutoRecycle=active?.AutoRecycle??!App.Verifying};
        using var files=new CacheFiles(next,true);
        if(changing){using var writer=files.Writer();}
        return next;
    }

    internal CacheVolume Snapshot()
    {
        Reload();
        return active;
    }

    internal CacheFiles EngineWork()
    {
        var v=Snapshot();
        try
        {
            using var guard=new CacheFiles(v.ValidRoot,false);
            CheckMarker(v.Root);
            return new CacheFiles(Path.Combine(v.Root,"work","engine"),true);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException)
        {
            // A missing cache disk must not prevent RAW processing or export.
            return new CacheFiles(Path.Combine(home,"EngineScratch"),true);
        }
    }

    internal void Reload()
    {
        lock(sync)Load();
    }
    void Load()
    {
        try
        {
            using var guard=new CacheFiles(home,true);
            var o=Read();
            if(active!=null&&active.Unavailable==null&&active.Root==o.Root&&active.Limit==o.Gigabytes*GB)return;
            active=Prepare(o,false);
        }
        catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            active=new(DefaultRoot){Profile=this,Unavailable="代理写入已暂停。请检查磁盘或调整缓存设置。"+e.Message,
                AutoRecycle=active?.AutoRecycle??!App.Verifying};
        }
    }

    // Serialize settings with proxy writers, including writers in other windows.
    // A stale task may still read, but cannot write to or retire from an old volume.
    internal SafeFileHandle Acquire(CacheVolume volume)
    {
        using var guard=new CacheFiles(home,false);
        var lease=CacheFiles.Exclusive(lockFile);
        try
        {
            if(!ReferenceEquals(volume,active)||volume.Unavailable!=null||Read()!=new Options(volume.Root,volume.Limit/GB))
                throw new IOException("缓存设置已变化，请刷新后重试");
            return lease;
        }
        catch{lease.Dispose();throw;}
    }

    internal void Apply(string root,long gb)
    {
        lock(sync)Save(Validate(root,gb));
    }
    void Save(Options o)
    {
        using var guard=new CacheFiles(home,false);
        using var lease=CacheFiles.Exclusive(lockFile);
        var next=Prepare(o,true);
        var temp=settings+"."+Guid.NewGuid().ToString("N")+".part";
        using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(file,o);
            file.Flush(true);
        }
        File.Move(temp,settings,true);
        active=next;
    }
}
