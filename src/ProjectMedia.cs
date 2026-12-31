using System.Security.Cryptography;

namespace TimeCraft;

// A directory mapping must keep every relative name. Never fall back to the
// first match in a recursive search or silently merge two source directories.
internal sealed class ProjectLinks
{
    readonly Dictionary<string,string> roots=new(StringComparer.OrdinalIgnoreCase);
    public void Add(string from,string to)=>roots[Full(from)]=Full(to);
    static string Full(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new InvalidDataException("工程中的素材路径必须是绝对路径");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    public string Map(string path)
    {
        var full=Full(path);
        for(string? dir=full;dir!=null;dir=Path.GetDirectoryName(dir))
            if(roots.TryGetValue(dir,out var target))
                return Path.GetFullPath(Path.Combine(target,Path.GetRelativePath(dir,full)));
        return full;
    }
}

internal sealed class ProjectMediaError(string path,Exception cause)
    :IOException($"无法确认素材 {path}\n{cause.Message}",cause)
{
    public string Folder=>Path.GetDirectoryName(path)!;
}

internal sealed record ProjectMedia(string FileName,long Size,string Digest)
{
    static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    [System.Text.Json.Serialization.JsonIgnore]
    public long Modified {get;init;}
    static ProjectMedia Inspect(string path,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.RandomAccess);
        long size=file.Length;
        if(size<=0)throw new InvalidDataException("文件为空");
        // Bound first-save traffic for long RAW sequences on network storage.
        // Keep the full digest for smaller files, sample four regions otherwise.
        long modified=File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer=stackalloc byte[16384];
        if(size<=1024*1024||Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".mp3" or ".m4a" or ".flac")
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                int count=file.Read(buffer);
                if(count==0)break;
                hash.AppendData(buffer[..count]);
            }
            return new(path,size,Convert.ToHexString(hash.GetHashAndReset())){Modified=modified};
        }
        for(int i=0;i<4;i++)
        {
            ct.ThrowIfCancellationRequested();
            file.Position=(size-buffer.Length)*i/3;
            file.ReadExactly(buffer);
            hash.AppendData(buffer);
        }
        return new(path,size,Convert.ToHexString(hash.GetHashAndReset())){Modified=modified};
    }
    public static ProjectMedia[] Capture(IEnumerable<string> paths,ProjectMedia[] known)
    {
        var existing=known.ToDictionary(x=>x.FileName,Names);
        var files=paths.Select(Path.GetFullPath).Distinct(Names).Order(Names).ToArray();
        return Gather(files.Length,i=>files[i],i=>existing.TryGetValue(files[i],out var prior)?prior:Inspect(files[i]));
    }
    static ProjectMedia[] Gather(int count,Func<int,string> name,Func<int,ProjectMedia> inspect,CancellationToken ct=default)
    {
        var result=new ProjectMedia[count];
        try
        {
            Parallel.For(0,count,new ParallelOptions{MaxDegreeOfParallelism=10,CancellationToken=ct},i=>{
                try{result[i]=inspect(i);}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException)
                {throw new ProjectMediaError(name(i),error);}
            });
        }
        catch(AggregateException ex)when(ex.InnerException is ProjectMediaError failure){throw failure;}
        return result;
    }
    public static ProjectMedia[] Verify(ProjectMedia[] stored,ProjectLinks links,CancellationToken ct=default)
    {
        var paths=stored.Select(x=>links.Map(x.FileName)).ToArray();
        if(paths.Distinct(Names).Count()!=paths.Length)throw new InvalidDataException("重新链接后多个素材指向同一文件");
        return Gather(stored.Length,i=>stored[i].FileName,i=>{
            var actual=Inspect(paths[i],ct);
            if(actual.Size!=stored[i].Size||actual.Digest!=stored[i].Digest)
                throw new InvalidDataException($"文件长度或内容指纹不符，请核对目录\n{paths[i]}");
            return actual;
        },ct);
    }
    public static void CheckCoverage(IEnumerable<string> paths,ProjectMedia[] verified)
    {
        if(!verified.Select(x=>x.FileName).ToHashSet(Names).SetEquals(paths.Select(Path.GetFullPath)))
            throw new InvalidDataException("素材清单与工作台引用不一致");
    }
}
