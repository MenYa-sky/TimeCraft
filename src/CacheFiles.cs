using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TimeCraft;

// Hold directory handles without delete sharing through the operation. A directory
// junction or file symlink must never redirect either publication or retirement.
internal sealed class CacheFiles : IDisposable
{
    const uint Read=0x80000000,Delete=0x10000,WriteAttributes=0x100;
    const uint NoFollow=0x00200000,DirectoryFlag=0x02000000;
    const FileShare Shared=FileShare.ReadWrite;
    readonly List<SafeFileHandle> directories=[];
    readonly string folder;
    internal string Location=>folder;
    [StructLayout(LayoutKind.Explicit,Size=52)]
    struct Info
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(20)] public long Written;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(32)] public uint High;
        [FieldOffset(36)] public uint Low;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint IndexHigh;
        [FieldOffset(48)] public uint IndexLow;
        public long Length=>((long)High<<32)|Low;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,FileShare share,nint security,uint mode,uint flags,nint template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out Info info);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int type,ref byte disposition,uint size);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetFileTime(SafeFileHandle file,nint creation,nint access,ref long written);

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,System.Text.StringBuilder path,uint size,uint flags);

    internal static string RealFolder(string path)
    {
        using var handle=Open(Path.TrimEndingDirectorySeparator(path),0,Shared,true,false,out _);
        var name=new System.Text.StringBuilder(32768);
        uint length=GetFinalPathNameByHandleW(handle,name,(uint)name.Capacity,1); // volume GUID + normalized path
        if(length==0||length>=name.Capacity)throw new IOException("无法核对缓存所在磁盘");
        return Path.TrimEndingDirectorySeparator(name.ToString());
    }

    static SafeFileHandle Open(string path,uint access,FileShare share,bool directory,bool create,out Info info)
    {
        var handle=CreateFileW(path,access,share,0,create?4u:3u,NoFollow|(directory?DirectoryFlag:0),0);
        if(handle.IsInvalid||!GetFileInformationByHandle(handle,out info))
        {
            int error=Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(new Win32Exception(error).Message);
        }
        if((info.Attributes&FileAttributes.ReparsePoint)!=0||directory!=info.Attributes.HasFlag(FileAttributes.Directory)||
            !directory&&info.Links!=1)
        {
            handle.Dispose();
            throw new IOException("缓存路径包含链接或异常文件");
        }
        return handle;
    }

    // Resolve every directory from the drive down. A selected parent may
    // itself be a junction even if the last component looks ordinary.
    internal CacheFiles(string directory,bool create)
    {
        folder=Path.GetFullPath(directory);
        string path=Path.GetPathRoot(folder)!;
        try
        {
            foreach(var part in folder[path.Length..].Split(Path.DirectorySeparatorChar,StringSplitOptions.RemoveEmptyEntries))
            {
                path=Path.Combine(path,part);
                Hold(path,create);
            }
        }
        catch{Dispose();throw;}
    }
    void Hold(string path,bool create)
    {
        if(create&&!Directory.Exists(path))Directory.CreateDirectory(path);
        directories.Add(Open(path,0,Shared,true,false,out _));
    }
    internal CacheFiles(CacheVolume volume,bool create):this(volume.ValidRoot,create&&volume.Profile==null)
    {
        try
        {
            volume.Profile?.CheckMarker(folder);
            Hold(Path.Combine(folder,"work"),create);
            folder=volume.Folder;
            Hold(folder,create);
        }
        catch{Dispose();throw;}
    }
    internal static SafeFileHandle Exclusive(string file)=>
        Open(file,Read|0x40000000,FileShare.None,false,true,out _);

    internal static byte[] ReadSmall(string path)
    {
        using var handle=Open(path,Read,FileShare.Read,false,false,out var info);
        if(info.Length is <1 or >64_000)throw new IOException("文件大小异常");
        using var stream=new FileStream(handle,FileAccess.Read);
        byte[] bytes=new byte[(int)info.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
    public void Dispose()
    {
        foreach(var handle in directories)handle.Dispose();
        directories.Clear();
    }
    internal SafeFileHandle Writer()=>Exclusive(Path.Combine(folder,"writer.lock"));

    internal static bool IsKey(string key)=>key.Length==64&&key.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');
    string FileFor(string key)=>IsKey(key)?Path.Combine(folder,key+".tcp"):throw new IOException("无效的代理标识");

    static ProxyFrame? Decode(SafeFileHandle handle,Info info,string key)
    {
        if(info.Length is <107 or >ProxyStore.MaxFrame)return null;
        var bytes=GC.AllocateUninitializedArray<byte>((int)info.Length);
        int n=0;
        while(n<bytes.Length)
        {
            int count=RandomAccess.Read(handle,bytes.AsSpan(n),n);
            if(count==0)return null;
            n+=count;
        }
        return ProxyStore.Parse(bytes,key);
    }

    // Proxy timestamps record successful use, independent of Windows last-access policy.
    internal ProxyFrame? ReadFrame(string key,CachePins? pins,bool touch=true)
    {
        string path=FileFor(key);
        if(!File.Exists(path))return null;
        SafeFileHandle handle;
        Info info;
        try{handle=Open(path,touch?Read|WriteAttributes:Read,Shared,false,false,out info);}
        catch(IOException){touch=false;handle=Open(path,Read,Shared,false,false,out info);}
        using(handle)
        {
            var frame=Decode(handle,info,key);
            if(frame==null)return null;
            if(touch)
            {
                long now=DateTime.UtcNow.ToFileTimeUtc();
                SetFileTime(handle,0,0,ref now);
            }
            pins?.Keep(path,()=>Open(path,Read,Shared,false,false,out _));
            return frame;
        }
    }

    internal void Pin(string key,CachePins pins)=>pins.Keep(FileFor(key),()=>Open(FileFor(key),Read,Shared,false,false,out _));

    internal sealed class Candidate(SafeFileHandle handle,CacheEntry entry):IDisposable
    {
        internal CacheEntry Entry=>entry;
        internal bool Retire()
        {
            byte disposition=1;
            return SetFileInformationByHandle(handle,4,ref disposition,1);
        }
        public void Dispose()=>handle.Dispose();
    }

    // A damaged proxy can be repaired only when its original TCP1 header
    // identifies this key. Hold the identity until the staged replacement exists.
    internal Candidate? RepairTarget(string key)
    {
        var handle=Open(FileFor(key),Read|Delete,FileShare.None,false,false,out var info);
        try
        {
            Span<byte> header=stackalloc byte[36];
            if(info.Length is >=107 and <=ProxyStore.MaxFrame&&RandomAccess.Read(handle,header,0)==header.Length&&
                header[..4].SequenceEqual("TCP1"u8)&&header[4..].SequenceEqual(Convert.FromHexString(key))&&
                (info.Attributes&(FileAttributes.ReadOnly|FileAttributes.Hidden|FileAttributes.System))==0)
            {
                var candidate=new Candidate(handle,new(key,info.Length,info.Written));
                handle=null!;
                return candidate;
            }
            return null;
        }
        finally{handle?.Dispose();}
    }

    // Preview only probes delete sharing briefly. Reading and verifying the
    // content during a scan must not keep other proxy readers out.
    internal Candidate? Verify(CacheEntry entry,bool forRetirement)
    {
        SafeFileHandle? handle=null;
        try
        {
            string path=FileFor(entry.Key);
            if(!forRetirement)
            {
                using var probe=Open(path,Delete,Shared,false,false,out _);
            }
            handle=Open(path,forRetirement?Read|Delete:Read,forRetirement?FileShare.None:Shared,false,false,out var info);
            if(info.Length!=entry.Bytes||info.Written!=entry.Stamp||
                (info.Attributes&(FileAttributes.ReadOnly|FileAttributes.System|FileAttributes.Hidden))!=0)return null;
            var verified=entry with{Volume=info.Volume,Index=((ulong)info.IndexHigh<<32)|info.IndexLow};
            if(entry.Index!=0&&verified!=entry)return null;
            if(Decode(handle,info,entry.Key) is not {} frame||
                !(frame.Packed.AsSpan().StartsWith(new byte[]{0xff,0xd8,0xff})||
                  frame.Packed.AsSpan().StartsWith(new byte[]{0x89,0x50,0x4e,0x47,0x0d,0x0a,0x1a,0x0a})))return null;
            var candidate=new Candidate(handle,verified);
            handle=null;
            return candidate;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return null;}
        finally{handle?.Dispose();}
    }
}

// Sharing reads but denying DELETE protects live clips across windows. The owning
// sequence retains handles only for its persisted proxies, never original photos.
internal sealed class CachePins
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,CachePins> leases=new();
    internal static CachePins For(object owner)=>leases.GetValue(owner,static _=>new CachePins());
    readonly Dictionary<string,SafeFileHandle> handles=[];
    internal void Keep(string key,Func<SafeFileHandle> open)
    {
        lock(handles)
        {
            if(!handles.ContainsKey(key))handles.Add(key,open());
        }
    }
}
