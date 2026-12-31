using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TimeCraft;

// Files referenced by the report always come from the already selected take.
// A report never supplies an absolute media path to a decoder.
internal static class SurveyArchive
{
    const string Magic="TimeCraft.survey/1\n";
    const int MaxBytes=320_000_000;
    sealed record Entry(int Index,SurveySample Sample,SurveyEvent Event);
    sealed record Body(int Version,string Sequence,int Count,int Upper,int Lower,int Selected,Entry[] Items,SurveyMark[] Marks,
        TrailTag[]? Labels=null,BlindVote[]? Samples=null,string? Owner=null,string? First=null);
    static readonly JsonSerializerOptions Options=new(){RespectRequiredConstructorParameters=true,
        UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow};

    internal static void CheckFiles(StackInput[] files,CancellationToken ct)
    {
        // A single directory enumeration also refreshes network file metadata.
        foreach(var group in files.GroupBy(f=>Path.GetDirectoryName(f.Path)!,StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var pending=group.ToDictionary(f=>Path.GetFileName(f.Path),StringComparer.OrdinalIgnoreCase);
            foreach(var f in new DirectoryInfo(group.Key).EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                if(!pending.Remove(f.Name,out var expected))continue;
                if(f.Length!=expected.Size||f.LastWriteTimeUtc.Ticks!=expected.Modified)
                    throw new IOException($"原片已变化，请重新巡检 {f.Name}");
                if(pending.Count==0)break;
            }
            if(pending.Count>0)throw new IOException("缺少巡检素材 "+pending.Keys.First());
        }
    }
    internal static string Fingerprint(StackInput[] files,string identity)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(identity+"\0"));
        foreach(var f in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFullPath(f.Path).ToUpperInvariant()+"\0"));
            hash.AppendData(BitConverter.GetBytes(f.Size));hash.AppendData(BitConverter.GetBytes(f.Modified));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    static void ValidateSample(SurveySample s)
    {
        if(s==null||s.Zones==null||string.IsNullOrWhiteSpace(s.Source)||s.Source.Length>96)
            throw new InvalidDataException("分区来源无效");
        if(s.Error!=null)
        {
            if(s.Error.Length>4096||s.Zones.Length!=0||s.Width!=0||s.Height!=0)
                throw new InvalidDataException("读取失败记录无效");
            return;
        }
        if(s.Width is <120 or >100000||s.Height is <96 or >100000||s.Zones.Length!=8||
            s.Zones.Any(z=>z==null||z.Count is <0 or >48||z.X is <0 or >1||z.Y is <0 or >1||
                z.Major is <0 or >5||z.Minor is <0 or >4||z.Minor>z.Major||z.Stretch is <0 or >6||
                Math.Abs(z.Cos)>1.000001||Math.Abs(z.Sin)>1.000001||z.Noise is <0 or >16383||z.Sky is <0 or >16383))
            throw new InvalidDataException("分区读数无效");
    }
    internal static string Save(string folder,StackInput[] files,string identity,SurveyReview review,
        int upper,int lower,int selected,CancellationToken ct)
    {
        CheckFiles(files,ct);
        var entries=review.Points.Select(p=>p.Index>=0&&p.Index<files.Length&&files[p.Index]==p.Record.Input?
            new Entry(p.Index,p.Sample,review.Event(p.Index)):throw new IOException("巡检来源不匹配")).ToArray();
        var report=new Body(4,Fingerprint(files,identity),files.Length,upper,lower,selected,entries,review.Marks,review.Tags,review.Samples,
            identity,Path.GetFileName(files[0].Path));
        var json=JsonSerializer.SerializeToUtf8Bytes(report,Options);
        if(json.Length>MaxBytes)throw new InvalidDataException("巡检结果过大，请分区间保存");
        string path=Path.Combine(folder,$"TimeCraft-巡检-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}.tcsurvey");
        string temp=path+".part";
        ct.ThrowIfCancellationRequested();
        bool own=false;
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                own=true;
                stream.Write(Encoding.ASCII.GetBytes(Magic));stream.Write(SHA256.HashData(json));
                stream.Write(json);stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp,path,false);own=false;
            return path;
        }
        finally
        {
            if(own)
            {
                try{File.Delete(temp);}
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){App.Diagnostic(ex);}
            }
        }
    }
    internal static (SurveyReview Review,int Upper,int Lower,int Selected) Open(string path,StackInput[] files,
        string identity,Func<int,SurveyRisk> known,CancellationToken ct,StackInput[]? alternateTake=null)
    {
        ct.ThrowIfCancellationRequested();
        if(!string.Equals(Path.GetExtension(path),".tcsurvey",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 .tcsurvey 巡检文件");
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        int prefix=Magic.Length+32;
        if(stream.Length<=prefix||stream.Length-prefix>MaxBytes)throw new InvalidDataException("巡检文件大小异常");
        var header=new byte[prefix];
        stream.ReadExactly(header);
        if(!header.AsSpan(0,Magic.Length).SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
            throw new InvalidDataException("巡检格式或版本不受支持");
        var bytes=new byte[(int)stream.Length-prefix];stream.ReadExactly(bytes);
        if(!SHA256.HashData(bytes).AsSpan().SequenceEqual(header.AsSpan(Magic.Length)))
            throw new InvalidDataException("巡检文件校验失败，请使用完整文件");
        var body=JsonSerializer.Deserialize<Body>(bytes,Options);
        if(body==null||body.Version is not (1 or 2 or 3 or 4)||
           (body.Version==4?(body.Owner==null||body.Owner.Length>256||string.IsNullOrEmpty(body.First)||body.First.Length>512||
             body.First!=Path.GetFileName(body.First)||body.Count<1):body.Owner!=null||body.First!=null))
            throw new InvalidDataException("巡检版本或来源无效");
        bool Matches(StackInput[] take,string id)=>body.Count==take.Length&&body.Sequence==Fingerprint(take,id);
        if(!Matches(files,identity))
        {
            // Protection handoff only. Locate a candidate span in an already
            // enumerated source directory. A stored name is never opened.
            StackInput[]? Resolve(StackInput[] take)
            {
                if(body.Version<4)return Matches(take,"")?take:null;
                int at=Array.FindIndex(take,f=>string.Equals(Path.GetFileName(f.Path),body.First,StringComparison.OrdinalIgnoreCase));
                if(at<0||body.Count>take.Length-at)return null;
                var span=take[at..(at+body.Count)];
                return Matches(span,body.Owner!)?span:null;
            }
            if(alternateTake==null||(Resolve(files)??Resolve(alternateTake)) is not {} match)
                throw new InvalidDataException("原片路径、顺序、大小、时间或序列已变化，请选择对应序列");
            files=match;
        }
        if(body.Version==4&&(!Matches(files,body.Owner!)||!string.Equals(body.First,Path.GetFileName(files[0].Path),StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("巡检与关联原片不符");
        if((body.Upper,body.Lower) is not ((12,36) or (9,28) or (26,56))||body.Items==null||
           body.Items.Length==0||body.Items.Length>files.Length||body.Marks==null||body.Marks.Length>body.Items.Length||
           (body.Version>=2)!=(body.Labels!=null)||body.Labels?.Length>body.Items.Length||
            (body.Version>=3)!=(body.Samples!=null)||body.Samples?.Length>2L*body.Items.Length||
            body.Version<3&&body.Items.Any(e=>e?.Event?.Additional!=null))
            throw new InvalidDataException("取样设置或复核清单无效");
        var samples=new SurveyRecord[body.Items.Length];
        var events=new SurveyEvent[body.Items.Length];
        int last=-1;
        for(int k=0;k<body.Items.Length;k++)
        {
            ct.ThrowIfCancellationRequested();
            var row=body.Items[k];
            if(row==null||row.Index<=last||row.Index>=files.Length||row.Event==null||row.Event.Index!=row.Index)
                throw new InvalidDataException("巡检文件帧号无效");
            last=row.Index;
            ValidateSample(row.Sample);
            samples[k]=new(row.Index,files[row.Index],row.Sample);
            events[k]=row.Event;
        }
        if(!samples.Any(r=>r.Index==body.Selected))throw new InvalidDataException("定位帧不在巡检范围");
        CheckFiles(files,ct);
        var review=new SurveyReview(SurveyAnalysis.Analyze(samples,ct),events,body.Marks,body.Labels,body.Samples);
        review.AddProtection(known);
        return (review,body.Upper,body.Lower,body.Selected);
    }
}
