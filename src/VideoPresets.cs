using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed partial record VideoSettings
{
    internal string EncoderPreset=>Effort switch{0=>"fast",1=>"medium",2=>"veryfast",_=>throw new InvalidDataException("编码速度无效")};
    internal VideoSettings Validate()
    {
        if(Crf is <12 or >28||Effort is <0 or >2)throw new InvalidDataException("输出质量或速度无效");
        return this;
    }
    internal bool Custom=>Crf!=16||Effort!=0;
    internal string Summary=>$"{Label}  ·  CRF {Crf}  ·  "+(Effort switch{1=>"精细",2=>"快速",_=>"标准"});
}

// A project stores actual output settings, never a reference to a mutable preset.
internal sealed record VideoPreset(Guid Id,string Name,bool Hevc,bool Fill,int Crf,int Effort)
{
    internal VideoSettings Settings=>new VideoSettings(Hevc,Fill,Crf,Effort).Validate();
    internal static VideoPreset[] BuiltIn=>
    [
        new(Guid.Empty,"4K 星夜  ·  保留细节",true,true,14,1),
        new(Guid.Empty,"4K 高画质  ·  完整画面",true,false,16,0),
        new(Guid.Empty,"4K 分享  ·  H.264",false,true,18,0),
        new(Guid.Empty,"4K 小体积  ·  HEVC",true,true,22,0),
        new(Guid.Empty,"4K 快速检查  ·  H.264",false,false,23,2)
    ];
    static string Home=>Path.Combine(App.Verifying?App.Results:App.Work,"VideoPresets");
    static readonly JsonSerializerOptions Json=new(){MaxDepth=5,RespectRequiredConstructorParameters=true,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    void Check()
    {
        if(Id==Guid.Empty||Name is not {Length:>0 and <=48}||Name.Trim()!=Name||Name.Any(char.IsControl))
            throw new InvalidDataException("预设名称需为 1–48 个字符");
        _=Settings;
    }
    internal static VideoPreset[] Read(out int bad)
    {
        bad=0;
        var all=BuiltIn.ToList();
        if(!Directory.Exists(Home))return [..all];
        using var folder=new CacheFiles(Home,false);
        foreach(string file in Directory.EnumerateFiles(Home,"*.tcvideo").Order(StringComparer.Ordinal))
        {
            try
            {
                if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException();
                var item=JsonSerializer.Deserialize<VideoPreset>(CacheFiles.ReadSmall(file),Json);
                if(item==null||Path.GetFileNameWithoutExtension(file)!=item.Id.ToString("N"))throw new InvalidDataException();
                item.Check();
                all.Add(item);
            }
            catch(Exception ex)when(ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException){bad++;}
        }
        return [..all.Take(BuiltIn.Length),..all.Skip(BuiltIn.Length).OrderBy(p=>p.Name)];
    }
    internal static VideoPreset Save(string name,VideoSettings options)
    {
        var item=new VideoPreset(Guid.NewGuid(),name.Trim(),options.Hevc,options.Fill,options.Crf,options.Effort);
        item.Check();
        using var guard=new CacheFiles(Home,true);
        using var writer=guard.Writer();
        if(Read(out _).Any(p=>string.Equals(p.Name,item.Name,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("这个名字已有预设，请换一个名称");
        string file=Path.Combine(Home,item.Id.ToString("N")+".tcvideo");
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool pending=false;
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                pending=true;
                JsonSerializer.Serialize(output,item,Json);
                output.Flush(true);
            }
            File.Move(temp,file,false);
            pending=false;
        }
        finally
        {
            if(pending)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        return item;
    }
}
