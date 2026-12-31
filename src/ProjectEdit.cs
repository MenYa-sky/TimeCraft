using System.Text.Json;

namespace TimeCraft;

internal sealed partial record EditProject
{
    static readonly string[] StackManifestNames=["complete.json","plan.json","frames.jsonl"];

    public byte[] Pack(CancellationToken ct)
    {
        var project=CreateFile(ct);
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(project,Json);
        if(data.Length>MaxBytes)throw new InvalidDataException("剪辑工程文件过大");
        ct.ThrowIfCancellationRequested();
        return data;
    }

    public static async Task<EditProject> Unpack(byte[] data,Func<string,string> map,Action<string> report,CancellationToken ct,Func<string,StackInput>? verifiedInput=null)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(map);
        if(data.LongLength is <1 or >MaxBytes)throw new InvalidDataException("剪辑工程文件为空或过大");
        ProjectFile? project;
        try{project=JsonSerializer.Deserialize<ProjectFile>(data,Json);}
        catch(JsonException ex){throw new InvalidDataException("剪辑工程文件格式无效",ex);}
        return await Restore(project,map,report,ct,verifiedInput).ConfigureAwait(false);
    }

    public IEnumerable<string> MediaFiles()=>EnumerateMediaFiles().Distinct(StringComparer.OrdinalIgnoreCase);

    IEnumerable<string> EnumerateMediaFiles()
    {
        foreach(var source in Sources)
        {
            var clip=source.Clip;
            if(clip.Source!=null)
            {
                foreach(var file in clip.Files)yield return Absolute(file.Path);
            }
            else
            {
                foreach(string name in StackManifestNames)yield return Path.Combine(Absolute(clip.Folder),name);
                if(source.Originals is {} originals&&clip.Origin is {} origin)
                    foreach(var file in origin.Inputs)yield return Path.Combine(Absolute(originals),file.Path);
            }
        }
        foreach(var track in Music)yield return AudioPath(track.Path);
    }

    static string RestoreFolder(string folder,IEnumerable<string> names,Func<string,string> map,CancellationToken ct)
    {
        folder=Path.TrimEndingDirectorySeparator(Absolute(folder));
        string mappedFolder=Path.TrimEndingDirectorySeparator(Absolute(map(folder)));
        string? relocated=null;
        foreach(string name in names)
        {
            ct.ThrowIfCancellationRequested();
            string original=Path.Combine(folder,name);
            string path=Absolute(map(original));
            string parent=Path.GetDirectoryName(path)!;
            if(!string.Equals(Path.GetFileName(path),name,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"请保留序列中的文件名 {name}");
            if(string.Equals(path,original,StringComparison.OrdinalIgnoreCase))
                parent=mappedFolder;
            else if(!string.Equals(folder,mappedFolder,StringComparison.OrdinalIgnoreCase)&&
                !string.Equals(parent,mappedFolder,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"文件和目录的重定位不一致：{name}");
            relocated??=parent;
            if(!string.Equals(relocated,parent,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("同一序列的素材必须放在同一目录");
        }
        return relocated??mappedFolder;
    }

    internal static string? RestoreOriginals(string? originals,TimeClip clip,Func<string,string> map,CancellationToken ct,Func<string,StackInput>? verifiedInput)
    {
        if(originals==null)return null;
        var origin=clip.Origin??throw new InvalidDataException("原片关联必须对应已完成的堆栈序列");
        string folder=RestoreFolder(originals,origin.Inputs.Select(input=>input.Path),map,ct);
        origin.Bind(clip,folder,ct,verifiedInput);
        return folder;
    }

    static MusicTrack[] RestoreMusic(MusicTrack[] music,Func<string,string> map,CancellationToken ct,Func<string,StackInput>? verifiedInput)
    {
        var tracks=new MusicTrack[music.Length];
        for(int i=0;i<tracks.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var track=music[i];
            string path=AudioPath(map(track.Path));
            if(string.Equals(path,track.Path,StringComparison.OrdinalIgnoreCase))
                path=AudioPath(Path.Combine(Absolute(map(Path.GetDirectoryName(path)!)),Path.GetFileName(path)));
            if(!string.Equals(Path.GetExtension(path),Path.GetExtension(track.Path),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("配乐重定位前后必须使用相同的音频格式");
            var file=verifiedInput?.Invoke(path)??StackInput.Read(path);
            if(file.Size!=track.Size||verifiedInput==null&&file.Modified!=track.Modified)
                throw new InvalidDataException($"配乐文件已变更，请重新导入：{Path.GetFileName(path)}");
            tracks[i]=track with{Path=path,Modified=file.Modified};
        }
        return tracks;
    }

    internal static TimeKeys RestoreRecipe(TimeKeys keys,TimeClip clip,CancellationToken ct)
    {
        if(keys.Sequence==clip.Id)return TimeKeys.ValidateStored(keys,clip,ct);
        if(clip.VerifiedPrior is {} old&&old==keys.Sequence)
            return TimeKeys.ValidateStored(RebindSequence(keys,old,clip.Id),clip,ct);
        if(clip.Source==null||!Identity(keys.Sequence)||!Identity(keys.ContentId)||keys.ContentId!=clip.Source.ContentId)
            throw new InvalidDataException("关键帧文件无效或属于其他序列");
        return TimeKeys.ValidateStored(RebindSequence(keys,keys.Sequence,clip.Id),clip,ct);
    }

    static TimeKeys RebindSequence(TimeKeys keys,string previous,string sequence)
    {
        // The ordered content identity was verified before replacing an ID
        // that also depends on file metadata.
        var tracking=keys.Tracking?.ToDictionary(p=>p.Key,p=>{
            if(p.Value?.Data is not {} archive||archive.Sequence!=previous)
                throw new InvalidDataException("跟踪复核存档与原图像序列不符");
            return p.Value with{Data=archive with{Sequence=sequence}};
        },StringComparer.Ordinal);
        return keys with{Sequence=sequence,Tracking=tracking};
    }
}
