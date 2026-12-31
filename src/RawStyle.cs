using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace TimeCraft;

// Store the content identity and a display name. No paths from a project or
// preset control where a worker looks for profiles on another machine.
internal sealed record RawStyle(string Input,string? Digest=null,string? Name=null,bool Look=false,
    string? Balance=null,int Temperature=0,double Green=1,bool Highlights=false,int Shadows=0)
{
    [JsonIgnore] internal string Label=>Input switch{
        "matrix"=>"相机矩阵","embedded"=>"嵌入配置","dcp" or "icc"=>Name+(Look?" · 风格":""),_=>"自动匹配"};
    [JsonIgnore] internal bool NeedsRaw=>Input is "dcp" or "matrix"||Balance!=null||Highlights||Shadows!=0;
    [JsonIgnore] internal string Fingerprint=>$"raw58/{Input}/{Digest}/{(Look?1:0)}"+
        (Balance==null&&!Highlights&&Shadows==0?"":FormattableString.Invariant($"/59/{Balance}/{Temperature}/{Green:R}/{Highlights}/{Shadows}"));
    internal void Validate(bool linear=false)
    {
        if(Balance is not (null or "camera" or "auto" or "manual")||Shadows is <0 or >100||
            !double.IsFinite(Green)||(Balance=="manual"?Temperature is <1500 or >60000||Green is <0.02 or >100:
                Temperature!=0||Green!=1))
            throw new InvalidDataException("RAW 白平衡或暗部参数无效");
        if(Input is not ("auto" or "matrix" or "embedded" or "dcp" or "icc")||
            Look&&(Input!="dcp"||linear))throw new InvalidDataException("不支持的相机色彩配置或显影方式");
        if(Input is "dcp" or "icc")
        {
            if(Digest==null||!CacheFiles.IsKey(Digest)||string.IsNullOrWhiteSpace(Name)||Name.Length>255||
               Name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||Name.Any(char.IsControl)||
               ProfileKind(Name)!=Input)throw new InvalidDataException("色彩配置的名称或指纹无效");
        }
        else if(Digest!=null||Name!=null)throw new InvalidDataException("色彩配置类型与文件不符");
    }

    static string ProfileKind(string path)=>Path.GetExtension(path).ToLowerInvariant() switch{
        ".dcp"=>"dcp",".icc" or ".icm"=>"icc",_=>throw new InvalidDataException("请选择 DCP 或 RGB ICC 文件")};
    const int Limit=32*1024*1024;
    static string LibraryPath=>Path.Combine(App.Verifying?App.Results:App.Work,"CameraProfiles");
    [JsonIgnore] string FilePath=>Path.Combine(LibraryPath,Digest+"."+Input);

    internal static RawStyle Import(string file)
    {
        string kind=ProfileKind(file);
        using var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<(kind=="icc"?128:8)||input.Length>Limit)
            throw new InvalidDataException("配置文件为空、过小或超过 32 MB");
        var bytes=new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if(kind=="icc"?!bytes.AsSpan(36,4).SequenceEqual("acsp"u8):
            !(bytes.AsSpan(0,2).SequenceEqual("II"u8)||bytes.AsSpan(0,2).SequenceEqual("MM"u8)))
            throw new InvalidDataException("文件头与所选色彩配置类型不符");
        var item=new RawStyle(kind,Convert.ToHexString(SHA256.HashData(bytes)),Path.GetFileName(file));
        item.Validate();
        using var directory=new CacheFiles(LibraryPath,true);
        string dest=item.FilePath;
        if(!File.Exists(dest))
        {
            string temp=dest+"."+Guid.NewGuid().ToString("N")+".part";
            using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                try{output.Write(bytes);output.Flush(true);}
                catch{output.Dispose();File.Delete(temp);throw;}
            }
            try{File.Move(temp,dest,false);}
            catch(IOException) when(File.Exists(dest)){}
            finally{File.Delete(temp);}
        }
        try
        {
            using var name=File.Open(dest+".name",FileMode.CreateNew,FileAccess.Write,FileShare.None);
            name.Write(System.Text.Encoding.UTF8.GetBytes(item.Name!));
        }
        catch(IOException)when(File.Exists(dest+".name")){}
        using var verified=item.Hold();
        return item;
    }

    internal static RawStyle[] Library()
    {
        if(!Directory.Exists(LibraryPath))return [];
        using var directory=new CacheFiles(LibraryPath,false);
        static RawStyle Entry(string path)
        {
            string key=Path.GetFileNameWithoutExtension(path);
            var result=new RawStyle(ProfileKind(path),key,key[..10]+Path.GetExtension(path));
            try
            {
                var named=result with{Name=System.Text.Encoding.UTF8.GetString(CacheFiles.ReadSmall(path+".name"))};
                named.Validate();
                return named;
            }
            catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException){return result;}
        }
        return Directory.EnumerateFiles(LibraryPath).Where(p=>(Path.GetExtension(p) is ".icc" or ".dcp")&&
            CacheFiles.IsKey(Path.GetFileNameWithoutExtension(p))).Select(Entry).OrderBy(p=>p.Name).ToArray();
    }

    // Deny writes and replacement for the lifetime of the decoder. A missing
    // file is actionable and should never turn into an automatic matrix.
    internal sealed class Lease:IDisposable
    {
        readonly CacheFiles directory;
        readonly FileStream? file;
        internal Lease(string path,string expected)
        {
            directory=new CacheFiles(LibraryPath,false);
            try
            {
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("配置文件链接无效");
                file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(file.Length is <=0 or >Limit||Convert.ToHexString(SHA256.HashData(file))!=expected)
                    throw new InvalidDataException("配置文件内容已变化");
            }
            catch{Dispose();throw;}
        }
        public void Dispose(){file?.Dispose();directory.Dispose();}
    }
    internal Lease? Hold()
    {
        Validate();
        if(Digest==null)return null;
        try{return new Lease(FilePath,Digest);}
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {throw new IOException($"找不到匹配的 {Name} · {Digest[..10]}，请在相机色彩中重新导入原配置",ex);}
    }

    internal static Lease? Configure(ProcessStartInfo start,RawStyle? style,bool linear,int space)
    {
        foreach(var key in new[]{"TC_INPUT_PROFILE","TC_INPUT_PROFILE_PATH","TC_DCP_STYLE","TC_RAW_WB",
            "TC_RAW_KELVIN","TC_RAW_TINT","TC_RAW_HIGHLIGHTS","TC_RAW_SHADOWS","TC_PHOTO_ICC"})start.Environment.Remove(key);
        if(space is <0 or >2||linear&&space!=0)throw new InvalidDataException("输出色域无效");
        if(space!=0)start.Environment["TC_PHOTO_ICC"]=space.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(style==null)return null;
        style.Validate(linear);
        start.Environment["TC_INPUT_PROFILE"]=style.Input;
        if(style.Digest!=null)start.Environment["TC_INPUT_PROFILE_PATH"]=style.FilePath;
        if(style.Look)start.Environment["TC_DCP_STYLE"]="1";
        if(style.Balance!=null)start.Environment["TC_RAW_WB"]=style.Balance;
        if(style.Balance=="manual")
        {
            start.Environment["TC_RAW_KELVIN"]=FormattableString.Invariant($"{style.Temperature}");
            start.Environment["TC_RAW_TINT"]=FormattableString.Invariant($"{style.Green:R}");
        }
        if(style.Highlights)start.Environment["TC_RAW_HIGHLIGHTS"]="1";
        if(style.Shadows!=0)start.Environment["TC_RAW_SHADOWS"]=FormattableString.Invariant($"{style.Shadows}");
        return style.Hold();
    }
}
