using System.Buffers;
using System.Security.Cryptography;

namespace TimeCraft;

internal sealed record AuditResult(Dictionary<string,string> Digests,string[] Errors,long Bytes,int Established);

internal static class ProjectAudit
{
    const int BlockSize=1024*1024;
    const int SampleSize=16384;
    const int SampleCount=4;
    static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;

    sealed record Input(string Path,ProjectMedia? Media,StackInput? Frame);
    sealed record FileResult(string? Digest,string? Error,long Bytes,bool Established);

    public static AuditResult Run(ProjectMedia[] files,StackInput[] frames,Dictionary<string,string> expected,
        CancellationToken ct,IProgress<int>? done=null)
    {
        ct.ThrowIfCancellationRequested();
        var errors=new List<string>();
        var inputs=new Dictionary<string,Input>(Names);
        void Add(string path,ProjectMedia? media,StackInput? frame)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if(!Path.IsPathFullyQualified(path))throw new InvalidDataException("素材路径必须是绝对路径");
                string full=Path.GetFullPath(path);
                if(inputs.TryGetValue(full,out var prior))
                {
                    if(media!=null&&prior.Media is {} m&&(m.Size!=media.Size||m.Digest!=media.Digest)||
                        frame!=null&&prior.Frame is {} f&&f.Size!=frame.Size)
                        throw new InvalidDataException("同一素材的已有校验记录不一致");
                    media??=prior.Media;
                    frame??=prior.Frame;
                }
                inputs[full]=new(full,media,frame);
            }
            catch(Exception error)when(error is IOException or InvalidDataException or ArgumentException or NotSupportedException)
            {
                errors.Add($"{path}：{error.Message}");
            }
        }

        foreach(var media in files)Add(media.FileName,media,null);
        foreach(var frame in frames)Add(frame.Path,null,frame);
        var baselines=new Dictionary<string,string>(expected,Names);
        var work=inputs.Values.ToArray();
        var results=new FileResult[work.Length];
        int completed=0;
        var progressLock=new object();
        Parallel.ForEachAsync(Enumerable.Range(0,work.Length),
            new ParallelOptions{MaxDegreeOfParallelism=6,CancellationToken=ct},async (i,token)=>
        {
            var item=work[i];
            baselines.TryGetValue(item.Path,out var baseline);
            results[i]=await Inspect(item,baseline,token).ConfigureAwait(false);
            if(done!=null)
            {
                lock(progressLock)done.Report(++completed);
            }
        }).GetAwaiter().GetResult();

        ct.ThrowIfCancellationRequested();
        var digests=new Dictionary<string,string>(work.Length,Names);
        long bytes=0;
        int established=0;
        for(int i=0;i<results.Length;i++)
        {
            var result=results[i];
            bytes+=result.Bytes;
            if(result.Error is {} error)errors.Add($"{work[i].Path}：{error}");
            if(result.Digest is {} digest)digests.Add(work[i].Path,digest);
            if(result.Established)established++;
        }
        if(errors.Count>0)
        {
            digests.Clear();
            established=0;
        }
        return new(digests,[..errors],bytes,established);
    }

    static async ValueTask<FileResult> Inspect(Input item,string? baseline,CancellationToken ct)
    {
        long bytes=0;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var file=new FileStream(item.Path,FileMode.Open,FileAccess.Read,FileShare.Read,1,
                FileOptions.Asynchronous|FileOptions.SequentialScan);
            long size=file.Length;
            if(size<=0)throw new InvalidDataException("文件为空");
            if(item.Media is {} m&&size!=m.Size||item.Frame is {} f&&size!=f.Size)
                throw new InvalidDataException("文件长度与已有记录不符");
            long modified=File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;

            // Match ProjectMedia's V041 fingerprint while streaming the full file.
            bool sampled=item.Media!=null&&size>BlockSize&&
                Path.GetExtension(item.Path).ToLowerInvariant() is not (".wav" or ".mp3" or ".m4a" or ".flac");
            using var fullHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sampleHash=sampled?IncrementalHash.CreateHash(HashAlgorithmName.SHA256):null;
            int sample=0;
            var buffer=ArrayPool<byte>.Shared.Rent(BlockSize);
            try
            {
                while(bytes<size)
                {
                    ct.ThrowIfCancellationRequested();
                    long offset=bytes;
                    int count=await file.ReadAsync(buffer.AsMemory(0,(int)Math.Min(BlockSize,size-bytes)),ct).ConfigureAwait(false);
                    if(count==0)throw new EndOfStreamException("读取期间文件被截短");
                    bytes+=count;
                    fullHash.AppendData(buffer,0,count);
                    if(sampleHash!=null)
                    {
                        // A sample can cross a read boundary or a short read.
                        while(sample<SampleCount)
                        {
                            long start=(size-SampleSize)*sample/(SampleCount-1);
                            if(start>=bytes)break;
                            long from=Math.Max(start,offset);
                            long to=Math.Min(start+SampleSize,bytes);
                            sampleHash.AppendData(buffer,(int)(from-offset),(int)(to-from));
                            if(to<start+SampleSize)break;
                            sample++;
                        }
                    }
                }
            }
            finally{ArrayPool<byte>.Shared.Return(buffer);}

            ct.ThrowIfCancellationRequested();
            if(file.Length!=size||File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks!=modified)
                throw new IOException("文件在校验期间发生变化");
            string digest=Convert.ToHexString(fullHash.GetHashAndReset());
            if(item.Media is {} media)
            {
                string fingerprint=sampleHash==null?digest:Convert.ToHexString(sampleHash.GetHashAndReset());
                if(!Names.Equals(fingerprint,media.Digest))
                    throw new InvalidDataException("文件内容指纹与工程记录不符");
            }
            if(baseline!=null&&!Names.Equals(digest,baseline))
                throw new InvalidDataException("完整 SHA-256 与已有记录不符");
            return new(digest,null,bytes,baseline==null);
        }
        catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return new(null,error.Message,bytes,false);
        }
    }
}
