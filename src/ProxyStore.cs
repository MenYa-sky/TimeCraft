using System.Security.Cryptography;
using System.Text;

namespace TimeCraft;

// Persistent ungraded base frames only. No paths, creative keys or masks
// from a previous project are interpreted as instructions on a cache hit.
internal sealed record ProxyFrame(byte[] Packed,int W,int H,long Capture,float[] Meter);
internal sealed class ProxyStore:IDisposable
{
    internal const int MaxFrame=10_000_000;
    readonly CacheVolume? bound;
    CacheVolume volume=>bound??CacheVolume.Shared;
    IDisposable? lease;
    readonly CachePins? pins;
    readonly HashSet<string> keep=new(StringComparer.Ordinal);
    readonly CancellationToken ct;
    CacheFiles? files;
    Microsoft.Win32.SafeHandles.SafeFileHandle? writer;
    CacheUsage? usage;
    int oldest;
    long balance,scanned,remaining;
    bool planned,checkedPressure;
    public int Hits,Stored,Retired;
    public long Freed {get;private set;}
    public string Issue {get;private set;}="";
    public string Summary=>$"代理复用 {Hits} 帧  ·  新存 {Stored} 帧"+
        (Retired==0?"":$"  ·  回收 {Retired} 帧 / {CacheUsage.Size(Freed)}")+
        (Issue==""?"":"  ·  "+Issue);
    public static async Task<string> Fingerprint(Stream input,CancellationToken ct)=>
        Convert.ToHexString(await SHA256.HashDataAsync(input,ct).ConfigureAwait(false));

    static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static readonly Lazy<(string Current,string? Previous)> Engine=new(()=>{
        string Digest(string file)
        {
            using var input=File.OpenRead(Path.Combine(AppContext.BaseDirectory,file));
            return Convert.ToHexString(SHA256.HashData(input));
        }
        string core=Digest("timecraft-core.exe");
        string rest=Digest("timecraft_timeline.dll")+Digest("native/timecraft-rt.dll")+Digest("engine/camconst.json");
        string Stamp(string worker)=>Hash("TC11-v1|1280|"+worker+rest);
        // This particular worker changed only the work directory passed to
        // rtengine. No other worker or changed component gets a free match.
        const string v46="B7FCEC821EC6A58B98C081AE718D6A0925D779AE9E558E01A47781A91CC9C6A6";
        const string v461="F20C4C37ABA503B8CBBD6A1192495A93A4201B3F4A269C9CDFE7639EB6760530";
        return (Stamp(core),core==v461?Stamp(v46):null);
    });
    public static string Key(bool raw,string anchor,string content)=>Hash(Engine.Value.Current+(raw?"NEF"+anchor:"TIFF")+content);
    internal static string? LegacyKey(bool raw,string anchor,string content)=>Engine.Value.Previous is {} old?
        Hash(old+(raw?"NEF"+anchor:"TIFF")+content):null;
    public string FileFor(string key)=>Path.Combine(volume.Folder,key+".tcp");

    public ProxyStore(bool readOnly=false,CacheVolume? volume=null,CachePins? pins=null,CancellationToken ct=default,
        Action<CacheUsage>? inspected=null)
    {
        bound=readOnly?volume:volume??App.Cache.Snapshot();
        this.pins=pins;this.ct=ct;
        if(readOnly)return;
        try
        {
            lease=this.volume.Profile?.Acquire(this.volume);
            files=new CacheFiles(this.volume,true);
            writer=files.Writer();
            Scan();
            inspected?.Invoke(usage!);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            Dispose();
            Issue=this.volume.Unavailable??"缓存正忙、设置已变化或不可写，请刷新缓存管理";
        }
        catch{Dispose();throw;}
    }

    void Scan()
    {
        usage=volume.Inspect(ct);
        balance=usage.Limit-usage.Total-usage.Reserve;
        oldest=0;remaining=usage.Reclaimable;
        scanned=Environment.TickCount64;
    }
    public void Dispose()
    {
        writer?.Dispose();writer=null;
        files?.Dispose();files=null;
        lease?.Dispose();lease=null;
    }

    public ProxyFrame? Read(string key,CachePins? live=null)
    {
        try
        {
            if(writer!=null)keep.Add(key);
            if(files!=null)return files.ReadFrame(key,pins);
            using var reader=new CacheFiles(volume,false);
            return reader.ReadFrame(key,live??pins);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return null;}
    }

    // Old releases kept proxies under the development tree. Never create
    // a directory, touch timestamps or reclaim files in that legacy store.
    internal ProxyFrame? ReadLegacy(bool raw,string anchor,string content)
    {
        var old=volume.Legacy;
        if(old==null||LegacyKey(raw,anchor,content) is not {} key||!Directory.Exists(old.Folder))return null;
        try
        {
            using var reader=new CacheFiles(old,false);
            return reader.ReadFrame(key,null,touch:false);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return null;}
    }

    internal void Protect(string key)=>keep.Add(key);
    internal bool NeedsPlan(int packed)
    {
        if(writer==null||planned||!volume.AutoRecycle||packed>MaxFrame-100)return false;
        if(packed+100<=balance||packed+100>balance+remaining||packed+100>usage!.Free-usage.Reserve)return false;
        planned=true;
        return true;
    }
    bool Reserve(long bytes)
    {
        // File length counts toward the project quota. It cannot promise
        // physical space back on disk (e.g. compressed and sparse files).
        if(volume.DiskFree-volume.Reserve<bytes){Issue="硬盘可用空间不足";return false;}
        if(balance>=bytes)return true;
        if(volume.AutoRecycle&&planned)
        {
            // Protecting a long sequence may have taken time. Recheck the
            // budget before choosing any victims, then account per frame.
            if(!checkedPressure){Scan();checkedPressure=true;}
            if(balance<bytes&&balance+remaining>=bytes)MakeRoom(bytes);
            if(volume.DiskFree-volume.Reserve<bytes){Issue="硬盘可用空间不足";return false;}
            if(balance>=bytes)return true;
        }
        Issue="可写额度不足";
        return false;
    }

    void MakeRoom(long bytes)
    {
        // Validate and lock enough candidates for the whole frame first.
        // Do not empty a cache if even all eligible entries cannot make it fit.
        List<CacheFiles.Candidate> selected=[];
        long credit=0;
        int next=oldest;
        var entries=usage!.Entries;
        try
        {
            while(next<entries.Length&&balance+credit<bytes)
            {
                ct.ThrowIfCancellationRequested();
                var old=entries[next++];
                if(keep.Contains(old.Key))continue;
                var match=files!.Verify(old,true);
                if(match==null)continue;
                selected.Add(match);
                credit+=old.Bytes;
            }
            if(balance+credit<bytes)
            {
                remaining=credit;
                return;
            }
            ct.ThrowIfCancellationRequested();
            if(!volume.AutoRecycle||volume.DiskFree-volume.Reserve<bytes)return;
            oldest=next;
            remaining-=credit;
            foreach(var match in selected)
            {
                if(!match.Retire())break;
                balance+=match.Entry.Bytes;Freed+=match.Entry.Bytes;Retired++;
                match.Dispose();
            }
        }
        finally{foreach(var match in selected)match.Dispose();}
    }

    internal static ProxyFrame? Parse(byte[] bytes,string key)
    {
        if(bytes.Length is <107 or >MaxFrame||!bytes.AsSpan(0,4).SequenceEqual("TCP1"u8)||
           !bytes.AsSpan(4,32).SequenceEqual(Convert.FromHexString(key))||
           !SHA256.HashData(bytes.AsSpan(0,bytes.Length-32)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length-32)))return null;
        using var br=new BinaryReader(new MemoryStream(bytes,false));
        br.BaseStream.Position=36;
        int w=br.ReadInt32(),h=br.ReadInt32();
        long capture=br.ReadInt64();
        float[] meter=[br.ReadSingle(),br.ReadSingle(),br.ReadSingle(),br.ReadSingle()];
        if(w<=0||h<=0||(long)w*h>105_000_000||meter.Any(v=>!(v is >=-16 and <=2)))return null;
        return new(bytes[68..^32],w,h,capture,meter);
    }
    public void Store(string key,ProxyFrame item,bool single=false)
    {
        if(writer==null||files==null||!CacheFiles.IsKey(key))return;
        if(item.Packed.Length>MaxFrame-100){Issue="单帧代理过大";return;}
        keep.Add(key);
        if(single)planned=true;
        try
        {
            using var m=new MemoryStream();
            using var b=new BinaryWriter(m);
            b.Write("TCP1"u8);b.Write(Convert.FromHexString(key));b.Write(item.W);b.Write(item.H);b.Write(item.Capture);
            foreach(float ev in item.Meter)b.Write(ev);
            b.Write(item.Packed);
            b.Write(SHA256.HashData(m.GetBuffer().AsSpan(0,(int)m.Length)));
            string dst=FileFor(key);
            if(Environment.TickCount64-scanned>10_000)Scan();
            ct.ThrowIfCancellationRequested();
            bool replace=File.Exists(dst);
            CacheFiles.Candidate? target;
            try{target=replace?files.RepairTarget(key):null;}
            catch(IOException){Issue="目标文件正在使用或无法安全替换";return;}
            using var prior=target;
            if(replace&&prior==null){Issue="目标文件无法安全替换";return;}
            if(!Reserve(m.Length))return;
            string temp=dst+"."+Guid.NewGuid().ToString("N")+".part";
            balance-=m.Length;
            var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            try
            {
                using(output){m.WriteTo(output);output.Flush(true);}
                ct.ThrowIfCancellationRequested();
                if(prior!=null)
                {
                    if(!prior.Retire())throw new IOException("无法安全修复损坏代理");
                    prior.Dispose();
                    balance+=prior.Entry.Bytes;
                }
                File.Move(temp,dst,false);
            }
            catch
            {
                // Only the unpublished temporary file created in this call.
                File.Delete(temp);
                throw;
            }
            Stored++;
            if(pins!=null)files.Pin(key,pins);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){Issue="缓存写入失败";Dispose();}
    }
}
