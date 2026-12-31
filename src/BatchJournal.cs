using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windows.Graphics.Imaging;

namespace TimeCraft;

// A journal is never a source of absolute paths. Both import and recovery
// derive the file at each ordinal from the validated plan.
internal sealed record BatchJournal(string Folder,BatchPlan Plan,int Version,bool Adaptive,byte[] Bytes)
{
    public string Digest {get;}=Convert.ToHexString(SHA256.HashData(Bytes));
    public static string Local(string folder,string name,long cap)
    {
        var f=new FileInfo(Path.Combine(folder,name));
        if(!f.Exists||f.Length<1||f.Length>cap||(f.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException($"缺少或无法使用 {name}");
        return f.FullName;
    }

    public static BatchJournal Read(string folder)
    {
        var raw=File.ReadAllBytes(Local(folder,"plan.json",40_000_000));
        using var doc=JsonDocument.Parse(raw);
        var p=doc.RootElement;
        int N(string key)=>p.GetProperty(key).GetInt32();
        int version=N("version"),count=N("frames"),w=N("Width"),h=N("Height"),s=N("Scale"),
            f=N("feather"),sky=N("sky"),land=N("ground");
        int r=Math.Max(sky,land)/2;
        if(version is not (6 or 7 or 8 or 9 or 10 or 11)||N("fps")!=30||count is <1 or >100000||s is not (1 or 4)||
            w is <128 or >16384||h is <128 or >16384||(long)w*h>64_000_000||f is <0 or >500||
            sky is <1 or >31||land is <1 or >31||sky%2==0||land%2==0||r==0)
            throw new InvalidDataException("堆栈任务的版本、画幅或帧数不匹配");
        RawStyle? color=p.TryGetProperty("Color",out var entry)?entry.Deserialize<RawStyle>():null;
        if((color!=null)!=(version==11))throw new InvalidDataException("堆栈计划缺少匹配的色彩信息");
        color?.Validate(true);
        var inputs=p.GetProperty("inputs");
        if(inputs.GetArrayLength()!=count+2*r||inputs.GetArrayLength()>100000||p.GetProperty("Boundary").GetArrayLength()!=w)
            throw new InvalidDataException("原片范围或分界宽度不匹配");
        var originals=inputs.EnumerateArray().Select(v=>new StackInput(v.GetProperty("name").GetString()??"",
            v.GetProperty("Size").GetInt64(),v.GetProperty("Modified").GetInt64())).ToArray();
        var boundary=p.GetProperty("Boundary").EnumerateArray().Select(v=>v.GetInt32()).ToArray();
        if(originals.Any(v=>v.Path!=Path.GetFileName(v.Path)||v.Path.IndexOfAny(Path.GetInvalidFileNameChars())>=0||
            !Reader.IsRaw(v.Path)||v.Size<=0)||originals.Select(v=>v.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=originals.Length||
            originals[r].Path!=p.GetProperty("reference").GetString()||boundary.Any(y=>y<0||y>h))
            throw new InvalidDataException("原片名称或分界坐标无效");
        var trails=version>=8?p.GetProperty("meteors").Deserialize<MeteorTrail[]>():[];
        if(trails==null||version==8&&trails.Length==0)throw new InvalidDataException("缺少流星保护轨迹");
        MeteorTrail.Validate(trails,originals.Length);
        return new(folder,new(originals,new(sky/2,land/2,f,boundary,false,trails),w,h,s,version<9,version==9,color),version,version>=7&&p.GetProperty("adaptive").GetBoolean(),raw);
    }

    public IEnumerable<string> Lines()=>File.ReadLines(Local(Folder,"frames.jsonl",100_000_000));
    public (int Sky,long Time) ValidateRow(JsonElement row,int index,long previous)
    {
        int c=index+Plan.Radius;
        bool Span(string key,int radius)
        {
            var span=row.GetProperty(key);
            return span.GetArrayLength()==2&&span[0].GetString()==Plan.Source(c-radius)&&span[1].GetString()==Plan.Source(c+radius);
        }
        int sky=Plan.Recipe.Sky;
        if(Version>=7)
        {
            if(row.GetProperty("planHash").GetString()!=Digest||row.GetProperty("sha256").GetString() is not {Length:64})
                throw new InvalidDataException("帧表与原计划不一致，请勿拼接任务");
            sky=row.GetProperty("skyRadius").GetInt32();
            int failed=row.GetProperty("failedInput").GetInt32();
            ValidateRadius(Plan,c,sky,failed);
            if(Version>=10)GroundMask(Plan,row.GetProperty("groundMask").GetInt32());
            if(!Adaptive&&failed!=0)throw new InvalidDataException("严格模式的任务包含缩减帧");
        }
        long time=row.GetProperty("captureTime").GetInt64();
        if(row.GetProperty("ordinal").GetInt32()!=index+1||row.GetProperty("pts").GetInt32()!=index||
            row.GetProperty("timeBase").GetString()!="1/30"||row.GetProperty("inputIndex").GetInt32()!=c+1||
            row.GetProperty("center").GetString()!=Plan.Source(c)||row.GetProperty("file").GetString()!=Plan.Name(index+1)||
            !Span("sky",sky)||!Span("ground",Plan.Recipe.Ground)||time<=previous)
            throw new InvalidDataException($"第 {index+1} 帧的原片映射或时码无效");
        return (sky,time);
    }

    public static int GroundMask(BatchPlan plan,int mask)
    {
        int radius=plan.Recipe.Ground;
        if(mask<1||(mask&(1<<radius))==0||(mask>>(2*radius+1))!=0)
            throw new InvalidDataException("实际地景取片超出范围或缺少中心帧");
        return mask;
    }

    public static void ValidateRadius(BatchPlan plan,int center,int sky,int failed)
    {
        if(sky<0||sky>plan.Recipe.Sky||(sky==plan.Recipe.Sky?failed!=0:
            failed<1||failed>plan.Inputs.Length||Math.Abs(failed-1-center)!=sky+1))
            throw new InvalidDataException($"中心 {plan.Source(center)} 的天空取片范围无效");
    }

    public BatchPlan Bind(string root,CancellationToken ct)
    {
        if(File.Exists(Path.Combine(Folder,"complete.json")))throw new IOException("任务已完成，请在延时摄影中打开");
        if(Plan.Recipe.Feather>200)throw new IOException("羽化宽度超出当前堆栈范围");
        var inputs=BatchPlan.Select(Plan.Inputs.Select(f=>Path.Combine(root,f.Path)),ct);
        for(int i=0;i<inputs.Length;i++)
            if(Plan.Inputs[i]!=(inputs[i] with{Path=Path.GetFileName(inputs[i].Path)}))
                throw new IOException($"原片不匹配，无法续算 {Plan.Source(i)}");
        return Plan with{Inputs=inputs};
    }

    // Copy only the contiguous, published prefix to a fresh sibling. Previous
    // outputs and a torn final record remain intact even on a second failure.
    public async Task<int> CopyPrefix(string destination,string digest,FileStream manifest,bool adaptive,
        Func<int,int,int,int,Task> accepted,CancellationToken ct)
    {
        var path=Path.Combine(Folder,"frames.jsonl");
        if(!File.Exists(path)||new FileInfo(path).Length==0)return 0;
        long previous=0;
        int i=0;
        foreach(var line in Lines())
        {
            ct.ThrowIfCancellationRequested();
            if(i==Plan.Count)throw new InvalidDataException("帧表超过计划帧数");
            string name=Plan.Name(i+1);
            if(!File.Exists(Path.Combine(Folder,name)))break;
            if(line.Length>16384)throw new InvalidDataException("帧表超出范围");
            using var row=JsonDocument.Parse(line);
            var data=row.RootElement;
            var (radius,time)=ValidateRow(data,i,previous);
            // A stricter retry cannot silently inherit an earlier adaptive frame.
            if(!adaptive&&radius<Plan.Recipe.Sky)break;
            string source=Local(Folder,name,420_000_000);
            using var input=File.OpenRead(source);
            string hash=Convert.ToHexString(await SHA256.HashDataAsync(input,ct));
            if(Version>=7&&hash!=data.GetProperty("sha256").GetString())break;
            if(Version==6)
            {
                // Old tasks did not record output hashes. Decode and verify
                // the actual format and dimensions before accepting the frame.
                using var check=File.OpenRead(source);
                using var stream=check.AsRandomAccessStream();
                var decoder=await BitmapDecoder.CreateAsync(Plan.Scale==4?BitmapDecoder.JpegDecoderId:BitmapDecoder.TiffDecoderId,stream);
                if(decoder.PixelWidth!=Plan.W||decoder.PixelHeight!=Plan.H)throw new IOException($"旧帧尺寸不符 {name}");
                await decoder.GetPixelDataAsync();
            }
            input.Position=0;
            var target=Path.Combine(destination,name);
            int weak=data.GetProperty("weakInputs").GetInt32();
            if(weak<0||weak>2*Plan.Radius+1)throw new InvalidDataException($"第 {i+1} 帧的复核记录无效");
            var part=target+"."+Guid.NewGuid().ToString("N")+".part";
            var output=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            try
            {
                using(output)
                {
                    await input.CopyToAsync(output,ct);
                    output.Flush(true);
                }
                var updated=JsonNode.Parse(line)!.AsObject();
                updated["skyRadius"]=radius;
                updated["failedInput"]=Version>=7?data.GetProperty("failedInput").GetInt32():0;
                updated["sha256"]=hash;
                updated["planHash"]=digest;
                ct.ThrowIfCancellationRequested();
                manifest.Write(Encoding.UTF8.GetBytes(updated.ToJsonString()+"\n"));
                manifest.Flush(true);
                File.Move(part,target,false);
            }
            catch
            {
                // Only the temporary copy this call created, never a published frame.
                try{File.Delete(part);}catch(IOException){}catch(UnauthorizedAccessException){}
                throw;
            }
            previous=time;
            int mask=Version>=10?data.GetProperty("groundMask").GetInt32():(int)((1u<<(2*Plan.Recipe.Ground+1))-1);
            await accepted(++i,radius,weak,mask);
        }
        return i;
    }
}
