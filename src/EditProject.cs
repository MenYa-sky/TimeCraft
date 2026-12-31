using System.Text;
using System.Text.Json;

namespace TimeCraft;

internal sealed record EditSource(TimeClip Clip,TimeKeys Keys,string? Originals);
internal sealed record VolumeKey(int Frame,double Gain);
internal sealed record MusicTrack(string Path,long Size,long Modified,int Start,int Offset,int Length,double Gain,bool Muted,VolumeKey[] Keys,BeatMarks? Marks=null);
internal sealed partial record Subtitle(int Start,int End,string Text,int Size,int Position,CaptionStyle? Style=null);
internal enum BlendKind { Cut,Dissolve,Black,Wipe,PushLeft,WipeSoft }
internal sealed partial record EditCut(EditSource Source,int Start,int End,BlendKind Blend=BlendKind.Cut,int Overlap=0,ShotMotion? Motion=null,ShotFade? Fade=null)
{
    public int Count=>Motion?.Count(End-Start)??End-Start;
}

internal sealed partial record EditProject(EditSource[] Sources,EditCut[] Cuts,VideoSettings Options)
{
    MusicTrack[] music=[];
    Subtitle[] captions=[];
    public MusicTrack[] Music {get=>music;init=>music=ValidateMusic(value);}
    public Subtitle[] Captions {get=>captions;init=>captions=ValidateCaptions(value);}

    const int LegacyVersion=1,FormatVersion=2,MotionVersion=3,LayerVersion=4,BeatVersion=5,TitleVersion=6;
    const int MaxSources=256,MaxCuts=100_000,MaxFrames=100_000;
    const long MaxBytes=128_000_000;
    static readonly JsonSerializerOptions Json=new(){RespectRequiredConstructorParameters=true};

    sealed record SourceEntry(string Folder,string[]? Files,int Frames,string Sequence,string? ContentId,
        string? Originals,TimeKeys Keys,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] RawStyle? Color=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long[]? StackTimes=null);
    sealed record CutEntry(int Source,int Start,int End,BlendKind? Blend=null,int? Overlap=null,ShotMotion? Motion=null,ShotFade? Fade=null);
    sealed record LayerEntry(Guid Id,int Track,int Start,CutEntry Shot,VideoPlacement Place,bool Hidden);
    sealed record VideoEntry(bool Hevc,bool Fill,int Crf=16,int Effort=0);
    sealed record ProjectFile(int Version,SourceEntry[] Sources,CutEntry[] Cuts,VideoEntry Video,
        MusicTrack[]? Music=null,Subtitle[]? Captions=null,LayerEntry[]? Layers=null,FilmCard? Opening=null,FilmCard? Closing=null);
    sealed class ImportProgress(Action<int> report):IProgress<int>
    {
        public void Report(int value)=>report(value);
    }

    ProjectFile CreateFile(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(Sources.Length>MaxSources||Cuts.Length>MaxCuts)throw new InvalidDataException("剪辑工程的素材或片段数量过多");
        var indexes=new Dictionary<EditSource,int>(ReferenceEqualityComparer.Instance);
        var sources=new SourceEntry[Sources.Length];
        for(int i=0;i<Sources.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var source=Sources[i];
            if(!indexes.TryAdd(source,i))throw new InvalidDataException("素材库重复引用了同一素材项");
            var clip=source.Clip;
            var keys=TimeKeys.Validate(source.Keys,clip);
            string? originals=string.IsNullOrWhiteSpace(source.Originals)?null:Absolute(source.Originals);
            sources[i]=new(Absolute(clip.Folder),clip.Source==null?null:clip.Files.Select(f=>Path.GetFileName(f.Path)).ToArray(),
                clip.Count,clip.Id,clip.Source?.ContentId,originals,keys.ForStorage(),clip.Source?.Color,
                clip.Origin?.Digests.All(d=>d!=null)==true?clip.Files.Select(f=>f.Modified).ToArray():null);
        }
        CutEntry Entry(EditCut cut)
        {
            ct.ThrowIfCancellationRequested();
            if(!indexes.TryGetValue(cut.Source,out int index))throw new InvalidDataException("剪辑片段引用了素材库之外的素材");
            return new(index,cut.Start,cut.End,cut.Blend,cut.Overlap,cut.Motion,cut.Fade);
        }
        var cuts=Cuts.Select(Entry).ToArray();
        var layers=Overlays.Select(o=>new LayerEntry(o.Id,o.Track,o.Start,Entry(o.Shot),o.Place,o.Hidden)).ToArray();
        Options.Validate();
        int version=HasCards||Options.Custom||Captions.Any(s=>s.Style!=null)?TitleVersion:
            Music.Any(t=>t.Marks!=null)?BeatVersion:Layered(cuts,layers)?LayerVersion:cuts.Any(c=>c.Motion!=null)?MotionVersion:FormatVersion;
        return Validate(new(version,sources,cuts,new(Options.Hevc,Options.Fill,Options.Crf,Options.Effort),Music,Captions,layers.Length>0?layers:null,Opening,Closing),ct);
    }

    public string Save(string root,CancellationToken ct)
    {
        var project=CreateFile(ct);
        string folder=Path.GetFullPath(root);
        string path=Path.Combine(folder,$"TimeCraft-Edit-{DateTime.Now:yyyyMMdd_HHmmss_fff}-{Guid.NewGuid():N}.tcedit");
        string temp=path+".part";
        bool created=false;
        try
        {
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                JsonSerializer.Serialize(file,project,Json);
                if(file.Length>MaxBytes)throw new InvalidDataException("剪辑工程文件过大");
                ct.ThrowIfCancellationRequested();
                file.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp,path,false);
            created=false;
            return path;
        }
        finally
        {
            if(created)
            {
                try{File.Delete(temp);}
                catch(IOException){}
                catch(UnauthorizedAccessException){}
            }
        }
    }

    public static async Task<EditProject> Load(string path,Action<string> report,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(!string.Equals(Path.GetExtension(path),".tcedit",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 TimeCraft .tcedit 剪辑工程");
        ProjectFile? project;
        using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,
            FileOptions.Asynchronous|FileOptions.SequentialScan))
        {
            if(file.Length is <1 or >MaxBytes)throw new InvalidDataException("剪辑工程文件为空或过大");
            try{project=await JsonSerializer.DeserializeAsync<ProjectFile>(file,Json,ct).ConfigureAwait(false);}
            catch(JsonException ex){throw new InvalidDataException("剪辑工程文件格式无效",ex);}
        }
        return await Restore(project,null,report,ct).ConfigureAwait(false);
    }

    static async Task<EditProject> Restore(ProjectFile? project,Func<string,string>? map,Action<string> report,CancellationToken ct,Func<string,StackInput>? verifiedInput=null)
    {
        if(project==null)throw new InvalidDataException("剪辑工程文件为空");
        project=Validate(project,ct);
        var music=map==null?project.Music!:RestoreMusic(project.Music!,map,ct,verifiedInput);
        var sources=new EditSource[project.Sources.Length];
        var copies=new Dictionary<(string Folder,string Sequence),(long[]? Times,TimeClip Clip)>();
        for(int i=0;i<sources.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry=project.Sources[i];
            string status=$"恢复素材 {i+1} / {sources.Length}";
            report(status);
            var names=entry.Files??StackManifestNames;
            string folder=map==null?entry.Folder:RestoreFolder(entry.Folder,names,map,ct);
            TimeClip clip;
            if(entry.Files!=null)
            {
                var paths=names.Select(name=>Path.Combine(folder,name)).ToArray();
                var progress=new ImportProgress(n=>report($"{status} · {n} / {names.Length} 帧"));
                (clip,_)=await Landscape.Import(paths,progress,ct,color:entry.Color).ConfigureAwait(false);
            }
            else
            {
                var key=(Path.TrimEndingDirectorySeparator(folder).ToUpperInvariant(),entry.Sequence);
                if(copies.TryGetValue(key,out var match)&&(match.Clip.Id==entry.Sequence||
                    entry.StackTimes is {} times&&match.Times!=null&&times.SequenceEqual(match.Times)))
                    clip=match.Clip;
                else
                {
                    bool moved=!string.Equals(Path.TrimEndingDirectorySeparator(entry.Folder),Path.TrimEndingDirectorySeparator(folder),StringComparison.OrdinalIgnoreCase);
                    clip=await TimeClip.ReopenStack(folder,entry.Sequence,entry.StackTimes,moved,ct).ConfigureAwait(false);
                    if(clip.VerifiedPrior!=null)copies[key]=(entry.StackTimes,clip);
                }
            }
            try
            {
                bool canRebind=map!=null&&clip.Source!=null||clip.VerifiedPrior==entry.Sequence;
                if(clip.Count!=entry.Frames||clip.Source?.ContentId!=entry.ContentId||(!canRebind&&clip.Id!=entry.Sequence))
                    throw new InvalidDataException($"{status}：序列身份已变化，请恢复原有素材后重试");
                var keys=RestoreRecipe(entry.Keys,clip,ct);
                string? originals=map==null?entry.Originals:RestoreOriginals(entry.Originals,clip,map,ct,verifiedInput);
                sources[i]=new(clip,keys,originals);
            }
            finally{clip.Source?.ReleasePreviews();}
        }
        ct.ThrowIfCancellationRequested();
        bool legacy=project.Version==LegacyVersion;
        EditCut RestoreCut(CutEntry cut)=>new(sources[cut.Source],cut.Start,cut.End,
            legacy?BlendKind.Cut:cut.Blend.GetValueOrDefault(),legacy?0:cut.Overlap.GetValueOrDefault(),cut.Motion,cut.Fade);
        var cuts=project.Cuts.Select(RestoreCut).ToArray();
        return new(sources,cuts,new(project.Video.Hevc,project.Video.Fill,project.Video.Crf,project.Video.Effort))
        {
            Overlays=project.Layers?.Select(l=>new VideoLayer(l.Id,l.Track,l.Start,RestoreCut(l.Shot),l.Place,l.Hidden)).ToArray()??[],
            Music=music,
            Captions=project.Captions??[],Opening=project.Opening,Closing=project.Closing
        };
    }

    static bool Layered(CutEntry[] cuts,LayerEntry[]? layers)=>layers is {Length:>0}||
        cuts.Any(c=>c?.Fade!=null||c?.Blend is BlendKind.PushLeft or BlendKind.WipeSoft);
    static void CheckVideoTracks(ProjectFile project,CancellationToken ct)
    {
        if(project.Layers==null)return;
        if(project.Layers.Length is <1 or >MaxCuts)throw new InvalidDataException("叠加轨片段数量无效");
        var ids=new HashSet<Guid>();
        int lane=0,end=0;
        foreach(var item in project.Layers)
        {
            ct.ThrowIfCancellationRequested();
            if(item?.Shot is not {Blend:BlendKind.Cut,Overlap:0} shot||!ids.Add(item.Id)||
                (uint)shot.Source>=(uint)project.Sources.Length||shot.Start<0||shot.End<=shot.Start||
                shot.End>project.Sources[shot.Source].Frames)throw new InvalidDataException("叠加轨的片段或素材无效");
            int length=shot.Motion?.Count(shot.End-shot.Start)??shot.End-shot.Start;
            VideoLayer.Validate(item.Id,item.Track,item.Start,length,item.Place);
            if(item.Track<lane||item.Track==lane&&item.Start<end||shot.Fade?.Valid(length)==false)
                throw new InvalidDataException("叠加轨片段重叠、排序或淡入淡出无效");
            lane=item.Track;end=item.Start+length;
        }
    }
    static ProjectFile Validate(ProjectFile project,CancellationToken ct)
    {
        if(project is not {Version:LegacyVersion or FormatVersion or MotionVersion or LayerVersion or BeatVersion or TitleVersion,Sources.Length:<=MaxSources,Cuts.Length:<=MaxCuts,Video:not null})
            throw new InvalidDataException("剪辑工程版本、素材数量、片段数量或视频选项无效");
        foreach(var source in project.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if(source is not {Frames:>=1 and <=MaxFrames,Keys:{}}||!Identity(source.Sequence)||
                source.Keys.Sequence!=source.Sequence||source.Keys.ContentId!=source.ContentId)
                throw new InvalidDataException("剪辑工程素材身份或关键帧无效");
            Absolute(source.Folder);
            source.Color?.Validate(true);
            if(source.Color!=null&&(source.Files is not {Length:>0}||string.IsNullOrEmpty(source.Files[0])||!Reader.IsRaw(source.Files[0])))
                throw new InvalidDataException("相机配置需要 NEF 原片序列");
            if(source.Originals!=null)Absolute(source.Originals);
            if(source.StackTimes is {} times&&(source.Files!=null||times.Length!=source.Frames||
                times.Any(t=>t<=0||t>DateTime.MaxValue.Ticks)))
                throw new InvalidDataException("堆栈修改时间记录与序列不匹配");
            if(source.Files is {} names)
            {
                if(names.Length!=source.Frames||names.Length<3||!Identity(source.ContentId)||
                    source.Keys is not {Version:>=3 and <=TimeKeys.ChannelVersion,Mask:not null,Light:not null}||names.Any(name=>
                        string.IsNullOrWhiteSpace(name)||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||!Reader.Supports(name)))
                    throw new InvalidDataException("剪辑工程普通序列、配方或文件名无效");
            }
            else if(source.ContentId!=null)throw new InvalidDataException("剪辑工程堆栈序列身份无效");
        }
        bool legacy=project.Version==LegacyVersion;
        var video=new VideoSettings(project.Video.Hevc,project.Video.Fill,project.Video.Crf,project.Video.Effort).Validate();
        bool styled=video.Custom||project.Opening!=null||project.Closing!=null||project.Captions?.Any(t=>t?.Style!=null)==true;
        if((project.Version==TitleVersion)!=styled)throw new InvalidDataException("字幕、标题卡或输出设置不符合工程版本");
        project.Opening?.Validate();project.Closing?.Validate();
        if(project.Version<TitleVersion&&(project.Version==BeatVersion)!=(project.Music?.Any(t=>t?.Marks!=null)==true))
            throw new InvalidDataException("手工节拍不符合剪辑工程版本");
        if(project.Version<BeatVersion&&(project.Version==LayerVersion)!=Layered(project.Cuts,project.Layers))
            throw new InvalidDataException("多轨画面或转场不符合工程版本");
        CheckVideoTracks(project,ct);
        if(project.Version<LayerVersion&&(project.Version==MotionVersion)!=project.Cuts.Any(c=>c?.Motion!=null))
            throw new InvalidDataException("变速与运镜不符合工程版本");
        long frames=0;
        int previous=0;
        for(int i=0;i<project.Cuts.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var cut=project.Cuts[i];
            if(cut==null||(uint)cut.Source>=(uint)project.Sources.Length||cut.Start<0||cut.End<=cut.Start||
                cut.End>project.Sources[cut.Source].Frames)
                throw new InvalidDataException("剪辑工程片段范围或素材引用无效");
            int count=cut.Motion?.Count(cut.End-cut.Start)??cut.End-cut.Start;
            if(cut.Fade?.Valid(count)==false)throw new InvalidDataException("淡入淡出超出片段范围");
            int overlap=0;
            if(!legacy)
            {
                if(cut.Blend is not {} blend||cut.Overlap is not {} length||
                    !EditTimeline.ValidTransition(blend,length,EditTimeline.TransitionLimit(previous,count)))
                    throw new InvalidDataException($"片段 {i+1} 的入场转场无效");
                overlap=length;
            }
            frames+=count-overlap;
            previous=count-overlap;
        }
        if(frames>int.MaxValue)throw new InvalidDataException("剪辑工程时间线过长");
        return legacy?project with{Music=[],Captions=[]}:project with
        {
            Music=ValidateMusic(project.Music),
            Captions=ValidateCaptions(project.Captions)
        };
    }

    static MusicTrack[] ValidateMusic(MusicTrack[]? items)
    {
        if(items is not {Length:<=8})throw new InvalidDataException("剪辑工程最多支持八条音轨");
        var tracks=new MusicTrack[items.Length];
        for(int i=0;i<items.Length;i++)
        {
            var track=items[i];
            if(track is not {Size:>0,Modified:>0,Start:>=0,Offset:>=0,Length:>0,Keys.Length:<=32}||
                track.Modified>DateTime.MaxValue.Ticks||track.Start>int.MaxValue-track.Length||
                track.Offset>int.MaxValue-track.Length||!ValidGain(track.Gain))
                throw new InvalidDataException($"音轨 {i+1} 的范围、音量或文件身份无效");
            if(track.Keys.Any(key=>key==null||key.Frame<0||key.Frame>=track.Length||!ValidGain(key.Gain)))
                throw new InvalidDataException($"音轨 {i+1} 的音量关键帧无效");
            track.Marks?.Validate();
            var keys=track.Keys.OrderBy(key=>key.Frame).ToArray();
            for(int j=1;j<keys.Length;j++)
                if(keys[j].Frame==keys[j-1].Frame)
                    throw new InvalidDataException($"音轨 {i+1} 的音量关键帧位置重复");
            tracks[i]=track with{Path=AudioPath(track.Path),Keys=keys};
        }
        return tracks;
    }

    static bool ValidGain(double gain)=>gain is >=0 and <=2;

    static string AudioPath(string path)
    {
        const string error="音频必须使用本地绝对路径，支持 WAV、MP3、M4A 和 FLAC";
        if(path is not {Length:>=4}||!char.IsAsciiLetter(path[0])||path[1]!=':'||path[2] is not ('\\' or '/')||
            !Path.IsPathFullyQualified(path))
            throw new InvalidDataException(error);
        char[] separators=['\\','/'];
        var invalid=Path.GetInvalidFileNameChars();
        if(path[3..].Split(separators).Any(part=>part.IndexOfAny(invalid)>=0))
            throw new InvalidDataException(error);
        string full=Path.GetFullPath(path);
        if(Path.GetExtension(full).ToLowerInvariant() is not (".wav" or ".mp3" or ".m4a" or ".flac"))
            throw new InvalidDataException(error);
        return full;
    }

    static Subtitle[] ValidateCaptions(Subtitle[]? items)
    {
        if(items==null)throw new InvalidDataException("剪辑工程字幕列表无效");
        var captions=new Subtitle[items.Length];
        for(int i=0;i<items.Length;i++)
        {
            var item=items[i];
            if(item is not {Start:>=0,Size:>=44 and <=160,Position:>=0 and <=2}||item.End<=item.Start||
                string.IsNullOrWhiteSpace(item.Text))
                throw new InvalidDataException($"字幕 {i+1} 的范围、文字或样式无效");
            item.Style?.Validate();
            var content=item.Text.Replace("\r\n","\n").Replace('\r','\n');
            int length=0,lines=1;
            foreach(var rune in content.EnumerateRunes())
            {
                length++;
                if(rune.Value=='\n')lines++;
                else if(Rune.IsControl(rune))throw new InvalidDataException($"字幕 {i+1} 含无效控制字符");
                if(length>120||lines>3)throw new InvalidDataException($"字幕 {i+1} 最多允许三行、一百二十个字符");
            }
            captions[i]=item with{Text=content};
        }
        Array.Sort(captions,(a,b)=>a.Start.CompareTo(b.Start));
        for(int i=1;i<captions.Length;i++)
            if(captions[i].Start<captions[i-1].End)throw new InvalidDataException("字幕时间范围不能重叠");
        return captions;
    }

    static bool Identity(string? text)=>text is {Length:64}&&text.All(char.IsAsciiHexDigit);

    static string Absolute(string path)
    {
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("剪辑工程中的素材目录必须使用绝对路径");
        return Path.GetFullPath(path);
    }
}
