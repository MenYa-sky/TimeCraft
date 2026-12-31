using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Windows.Graphics.Imaging;

namespace TimeCraft;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct TimeExposure(float Ev,float Center,float Width);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct TimeGrade(float Ev,float Center,float Width,float Warmth=0,float Saturation=0)
{
    internal static readonly TimeGrade Neutral=new(0,.5f,.6f);
    internal bool Valid=>Ev is >=-3 and <=3 && Center is >=0 and <=1 && Width is >=.05f and <=2 &&
        Warmth is >=-1 and <=1 && Saturation is >=-1 and <=1;
    internal static TimeGrade Interpolate(TimeGrade a,TimeGrade b,float t)
    {
        float Mix(float x,float y)=>Math.Clamp(x+(y-x)*t,Math.Min(x,y),Math.Max(x,y));
        return new(Mix(a.Ev,b.Ev),Mix(a.Center,b.Center),Mix(a.Width,b.Width),
            Mix(a.Warmth,b.Warmth),Mix(a.Saturation,b.Saturation));
    }
}

// BeforeEdits is written only if group animation was edited after tracking.
// In memory it always points to the immutable, originally applied motion.
internal sealed record SavedTracking(TrackingArchive Data,GroupMotion? BeforeEdits=null)
{
    internal SavedTracking Bind(GroupMotion current,TimeClip clip)
    {
        var applied=BeforeEdits??current;
        if(Data==null||applied.Width!=current.Width||applied.Height!=current.Height||
            applied.PivotX!=current.PivotX||applied.PivotY!=current.PivotY||!applied.Valid(clip.Count))
            throw new InvalidDataException("跟踪记录与蒙版组不符");
        Data.Restore(applied,clip.Count,clip.Id);
        return this with{BeforeEdits=applied};
    }
}

internal sealed partial record TimeKeys(int Version,string Sequence,bool Smooth,SortedList<int,TimeGrade>[] Tracks,LightCurve? Light=null,SkyMask? Mask=null,string? ContentId=null,GradeTrack[]? Grades=null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EdgeSet? Edge {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,GroupMotion>? GroupAnimations {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,SavedTracking>? Tracking {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Framing? Crop {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? InnerVersion {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SceneVersion {get;init;}
    bool HasDayNight=>Light?.Layers?.Sky?.DayNight==true||Light?.Layers?.Ground?.DayNight==true;
    internal const int FramingVersion=19,LensVersion=20,StellarVersion=21,DayNightVersion=22,ChannelVersion=23;
    public static TimeKeys Create(string id)=>new(1,id,true,[new(),new(),new(),new(),new()]);
    int BaseVersion(LightCurve? light)=>light?.Layers switch{
        {Extended:true}=>5,not null=>4,_=>light==null?1:Mask==null?2:3};
    static int GradeVersion(GradeTrack[] tracks)
    {
        if(tracks.Any(t=>t?.Masks!=null))return 9;
        if(tracks.Any(t=>t?.Stellar==true))return 8;
        int version=6;
        foreach(var track in tracks)
        {
            if(track?.Tones is not {} curves)continue;
            if(curves.Keys.Any(channel=>channel>=ToneCurves.ToneCountV7))return 8;
            version=7;
        }
        return version;
    }
    public TimeKeys WithLight(LightCurve light)=>this with{Version=Edge!=null?Edge.Format(Grades):Grades!=null?GradeVersion(Grades):BaseVersion(light),Light=light};
    public TimeKeys WithGrades(GradeTrack[] grades)=>this with{
        Version=Edge!=null?Edge.Format(grades):grades.Length>0?GradeVersion(grades):BaseVersion(Light),Grades=grades.Length>0?grades:null};
    internal TimeKeys WithoutEdge()
    {
        var plain=this with{Edge=null};
        return plain.WithGrades((Grades??[]).Select(t=>t.Masks==null?t with{Repair=null}:t with{
            Masks=new(t.Masks.ToDictionary(p=>p.Key,p=>p.Value.WithoutDetail()))
        }).ToArray());
    }
    public TimeKeys Snapshot()=>this with{Parameters=Parameters?.Copy(),Grades=Grades?.Select(t=>t.Copy()).ToArray(),Mask=Mask?.Copy(),Tracks=Tracks.Select(track=>new SortedList<int,TimeGrade>(track)).ToArray()};
    TimeGrade BaseAt(int layer,int frame)
    {
        var list=Tracks[layer];
        if(list.Count==0)return TimeGrade.Neutral;
        int lo=0,hi=list.Count;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(list.Keys[mid]<frame)lo=mid+1;
            else hi=mid;
        }
        if(lo==0)return list.Values[0];
        if(lo==list.Count)return list.Values[lo-1];
        if(list.Keys[lo]==frame)return list.Values[lo];
        float t=(float)(frame-list.Keys[lo-1])/(list.Keys[lo]-list.Keys[lo-1]);
        return TimeGrade.Interpolate(list.Values[lo-1],list.Values[lo],KeyChannels.Map(Parameters,Lane(layer,0),list.Keys[lo-1],t,Smooth));
    }
    public TimeGrade[] Evaluate(int index)=>Enumerable.Range(0,5).Select(i=>At(i,index)).ToArray();
    internal const int EdgeLimit=112_000_000;
    const int StandardLimit=40_000_000;
    internal const int MaskMetadataVersion=12,MaskGroupVersion=13,MaskPoseVersion=14,MotionVersion=15,EaseVersion=16,SkyVersion=17,TrackingVersion=18;
    bool HasMaskMetadata=>Grades?.Any(t=>t?.HasMaskMetadata==true)==true;
    bool HasMaskGroups=>Grades?.Any(t=>t?.HasGroup==true)==true;

    // Keep the renderer's version tied to the grade data layout. Old readers
    // must reject files with mask metadata they cannot preserve.
    internal TimeKeys ForStorage()
    {
        if(InnerVersion!=null||SceneVersion!=null||Crop is {Valid:false})throw new InvalidDataException("无效的取景配方");
        var body=StoreBody();
        if(Grades?.Any(t=>t.Stellar)==true)body=body with{Version=StellarVersion,InnerVersion=body.Version};
        else if(Crop!=null)body=body with{InnerVersion=body.Version,Version=Crop.Optics==null?FramingVersion:LensVersion};
        return HasIndependent?body with{SceneVersion=body.Version,Version=ChannelVersion}:
            HasDayNight?body with{SceneVersion=body.Version,Version=DayNightVersion}:body;
    }
    TimeKeys StoreBody()
    {
        var data=RasterRecipe.HasPose(this)?RasterRecipe.Store(this):
            HasMaskGroups?this with{Version=MaskGroupVersion}:
            HasMaskMetadata?this with{Version=MaskMetadataVersion}:this;
        if(Grades?.Any(t=>t.Motion!=null)!=true)return data;
        var animations=new Dictionary<string,GroupMotion>(StringComparer.Ordinal);
        foreach(var t in Grades)
            if(t.Motion is {} motion)animations.TryAdd(t.Group!,motion);
        var reviews=new Dictionary<string,SavedTracking>(StringComparer.Ordinal);
        foreach(var (group,motion) in animations)
            if(motion.Review is {} review)
                reviews.Add(group,motion.Same(review.BeforeEdits)?review with{BeforeEdits=null}:review);
        if(reviews.Count!=0)return data with{Version=TrackingVersion,GroupAnimations=animations,Tracking=reviews};
        return data with{Version=animations.Values.Any(m=>m.HasProjection)?SkyVersion:animations.Values.Any(m=>m.HasEasing)?EaseVersion:MotionVersion,GroupAnimations=animations};
    }

    internal static TimeKeys ValidateStored(TimeKeys? data,TimeClip clip,CancellationToken ct=default)
    {
        if((data?.Version==ChannelVersion)!=(data?.HasIndependent==true))
            throw new InvalidDataException("独立参数曲线与配方版本不符");
        if(data is {Version:ChannelVersion})
        {
            if(data.SceneVersion is not (>=1 and <=StellarVersion))throw new InvalidDataException("参数曲线缺少原有配方");
            data=data with{Version=data.SceneVersion.Value,SceneVersion=null};
        }
        else if(data is {Version:DayNightVersion})
        {
            if(!data.HasDayNight||data.SceneVersion is not (>=1 and <=StellarVersion))throw new InvalidDataException("日夜过渡配方版本无效");
            data=data with{Version=data.SceneVersion.Value,SceneVersion=null};
        }
        else if(data?.HasDayNight==true||data?.SceneVersion!=null)throw new InvalidDataException("日夜过渡与配方版本不符");
        if((data?.Version==StellarVersion)!=(data?.Grades?.Any(t=>t?.Stellar==true)==true))
            throw new InvalidDataException("星空细节配方版本不符");
        if(data is {Version:StellarVersion})
        {
            if(data.InnerVersion is not (>=1 and <=TrackingVersion)||data.Crop is {Valid:false})
                throw new InvalidDataException("星空细节配方缺少原有设置");
            data=data with{Version=data.InnerVersion.Value,InnerVersion=null};
        }
        else if(data?.Version is FramingVersion or LensVersion)
        {
            if(data.Crop is not {Valid:true}||(data.Version==LensVersion)!=(data.Crop.Optics!=null)||data.InnerVersion is not (>=1 and <=TrackingVersion))
                throw new InvalidDataException("裁剪和镜头校正配方不完整");
            data=data with{Version=data.InnerVersion.Value,InnerVersion=null};
        }
        else if(data?.Crop!=null||data?.InnerVersion!=null)throw new InvalidDataException("取景信息与配方版本不符");
        if(data?.Tracking!=null&&data.Version!=TrackingVersion)
            throw new InvalidDataException("跟踪记录与配方版本不符");
        if(data is {Version:MotionVersion or EaseVersion or SkyVersion or TrackingVersion})
        {
            if(data.GroupAnimations is not {Count:>0 and <=32} animations||!GradeTrack.Valid(data.Grades,clip.Count))
                throw new InvalidDataException("组动画配方不完整");
            if(data.Version==TrackingVersion)
            {
                if(data.Tracking is not {Count:>0 and <=32} saved||saved.Keys.Any(k=>!animations.ContainsKey(k))||
                    saved.Values.Any(v=>v==null))throw new InvalidDataException("跟踪记录缺失或没有对应的蒙版组");
            }
            else if(animations.Values.Any(m=>m?.HasProjection==true)!=(data.Version==SkyVersion)||
                data.Version!=SkyVersion&&animations.Values.Any(m=>m?.HasEasing==true)!=(data.Version==EaseVersion))
                throw new InvalidDataException("组缓动曲线与配方版本不符");
            var grades=data.Grades!;
            var (width,height)=EdgeSet.Grid(clip);
            foreach(var (name,motion) in animations)
                if(!grades.Any(t=>t.Group==name)||motion==null||!motion.Valid(clip.Count)||
                    motion.Width!=width||motion.Height!=height)
                    throw new InvalidDataException("组动画名称、画幅或关键帧无效");
            if(data.Tracking is {} reviews)
            {
                animations=new(animations,StringComparer.Ordinal);
                foreach(var (name,review) in reviews)
                {
                    ct.ThrowIfCancellationRequested();
                    var current=animations[name];
                    animations[name]=current with{Review=review.Bind(current,clip)};
                }
            }
            data=data with{GroupAnimations=null,Tracking=null,Version=RasterRecipe.HasMapping(data)?MaskPoseVersion:MaskGroupVersion,
                Grades=grades.Select(t=>t with{Motion=t.Group is {} name?animations.GetValueOrDefault(name):null}).ToArray()};
        }
        else if(data?.GroupAnimations!=null)throw new InvalidDataException("组动画与配方版本不符");
        if(data is {Version:MaskPoseVersion})return RasterRecipe.Load(data,clip,ct);
        if(data?.HasMaskMetadata==true&&data.Version!=(data.HasMaskGroups?MaskGroupVersion:MaskMetadataVersion))
            throw new InvalidDataException("蒙版列表配方版本无效");
        return Validate(data,clip);
    }

    public static TimeKeys Read(string path,TimeClip clip)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length>EdgeLimit)throw new InvalidDataException("关键帧文件过大");
        var data=JsonSerializer.Deserialize<TimeKeys>(file);
        if(file.Length>StandardLimit&&(data?.Edge==null||(data.InnerVersion??data.SceneVersion??data.Version) is <10 or >TrackingVersion))
            throw new InvalidDataException("关键帧文件过大");
        return ValidateStored(data,clip);
    }
    internal static TimeKeys Validate(TimeKeys? settings,TimeClip clip)
    {
        if(settings?.Crop is {Valid:false}||settings?.InnerVersion!=null||settings?.SceneVersion!=null)
            throw new InvalidDataException("取景配方参数无效");
        if(settings!=null&&(settings.GroupAnimations!=null||RasterRecipe.HasMapping(settings)||settings.Edge?.Upper?.Mapping!=null||settings.Edge?.Lower?.Mapping!=null))
            throw new InvalidDataException("栅格蒙版变换信息与配方版本不符");
        if(settings is {Version:MaskMetadataVersion or MaskGroupVersion})
        {
            if(!settings.HasMaskMetadata||settings.Grades==null||settings.HasMaskGroups!=(settings.Version==MaskGroupVersion))
                throw new InvalidDataException("蒙版列表配方不完整");
            int format=settings.Edge?.Format(settings.Grades)??GradeVersion(settings.Grades);
            settings=settings with{Version=format};
        }
        if(settings is {Version:10 or 11,Edge:{} edge})
        {
            if(settings.Version!=edge.Format(settings.Grades)||(clip.Source!=null&&(settings.Mask==null||settings.ContentId!=clip.Source.ContentId))||
                (settings.Grades!=null&&!GradeTrack.Valid(settings.Grades,clip.Count)))
                throw new InvalidDataException("原片细化配方不完整");
            var plain=settings.WithoutEdge();
            Validate(plain,clip);
            edge.Validate(clip,settings);
            return settings;
        }
        if(settings?.Edge!=null||settings?.Grades?.Any(t=>t?.Repair!=null)==true||settings is not {Version:1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9,Tracks.Length:5}||settings.Sequence!=clip.Id||
           (settings.ContentId!=null&&settings.ContentId!=clip.Source?.ContentId)||
           (settings.Version>=6?!GradeTrack.Valid(settings.Grades,clip.Count)||settings.Version!=GradeVersion(settings.Grades!):
               settings.Grades!=null||settings.Version!=settings.BaseVersion(settings.Light))||
           (settings.Version==9&&(!TimeSelection.ValidFor(clip,settings.Grades!)||settings.Grades!.Any(t=>t.Masks?.Values.Any(m=>m.Detail!=null)==true)))||
           (settings.Light!=null&&!settings.Light.Matches(clip.Count))||
           (settings.Version==3&&clip.Source==null)||
           (settings.Version>=3&&clip.Source!=null?settings.Mask?.ValidFor(clip.Source.AutoMask)!=true:settings.Mask!=null)||
           (settings.Light?.Layers is {} layers&&!layers.MatchesMask(clip,settings.Mask))||
           settings.Tracks.Any(t=>t==null||t.Any(k=>k.Key<0||k.Key>=clip.Count||!k.Value.Valid))||
            !settings.ValidParameters(clip.Count)||
           (clip.Source!=null&&(settings.Light==null||(settings.Version<3&&settings.Tracks.Skip(1).Any(t=>t.Count!=0))))||
           settings.Tracks.Where((_,i)=>clip.Source==null||settings.Version<3||i is 2 or 4)
               .Any(t=>t.Values.Any(v=>v.Warmth!=0||v.Saturation!=0)))
            throw new InvalidDataException("关键帧文件无效或属于其他序列");
        // V009 ordinary clips only carried global keys. Enable fresh local
        // tracks on the new auto mask without changing their existing look.
        return clip.Source==null?settings:settings with{Version=Math.Max(3,settings.Version),Mask=settings.Mask??clip.Source.AutoMask,ContentId=clip.Source.ContentId};
    }
    public void Write(string path)
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(ForStorage());
        if(data.Length>(Edge!=null?EdgeLimit:StandardLimit))throw new InvalidDataException("配方超过关键帧文件上限，请减少关键帧或加入剪辑后保存工程");
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(data);
        file.Flush(true);
    }
}

internal sealed record TimeClip(string Folder,string Id,int Width,int Height,int Scale,int Feather,
    int Sky,int Land,int[] Ridge,string[] Centers,StackInput[] Files,Landscape? Source=null,StackOrigin? Origin=null)
{
    public int Count=>Files.Length;
    public bool MeteorProtected(int index)=>Origin?.Trails is {Length:>0} trails&&
        Array.BinarySearch(trails,new MeteorTrail(index+Math.Max(Sky,Land)/2,0,0,0,0,0),MeteorTrail.ByIndex)>=0;
    public int W=>(Width+Scale-1)/Scale;
    public int H=>(Height+Scale-1)/Scale;
    public static string Code(int i)=>$"{i/108000:00}:{i/1800%60:00}:{i/30%60:00}:{i%30:00}";

    // File paths are derived here, never taken from untrusted manifest strings.
    public static TimeClip Open(string folder,CancellationToken ct)=>Open(folder,ct,null,out _);

    // Reconstruct the previous identity from the saved timestamps and the
    // actual ordered journal. It is usable only after verifying all frame bytes.
    internal string? VerifiedPrior {get;private init;}
    static TimeClip Open(string folder,CancellationToken ct,long[]? priorTimes,out string? priorId)
    {
        folder=Path.GetFullPath(folder);
        if(File.Exists(Path.Combine(folder,"incomplete.json"))||!File.Exists(Path.Combine(folder,"complete.json")))
            throw new InvalidDataException("请选择已完成的 TimeCraft 堆栈任务文件夹");
        using var done=JsonDocument.Parse(File.ReadAllBytes(BatchJournal.Local(folder,"complete.json",32768)));
        var journal=BatchJournal.Read(folder);
        var plan=journal.Plan;
        int count=plan.Count,r=plan.Radius,s=plan.Scale,f=plan.Recipe.Feather;
        if(done.RootElement.GetProperty("frames").GetInt32()!=count||done.RootElement.GetProperty("fps").GetInt32()!=30)
            throw new InvalidDataException("堆栈任务的帧数不匹配");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(journal.Bytes);
        using var prior=journal.Version>=7&&priorTimes?.Length==count?IncrementalHash.CreateHash(HashAlgorithmName.SHA256):null;
        prior?.AppendData(journal.Bytes);
        var boundary=plan.Recipe.Boundary;
        var ridge=boundary.Chunk(s).Select(xs=>!plan.Legacy&&xs.Min()>=plan.Height?plan.H:xs.Min()/s).ToArray();
        var files=new StackInput[count];
        var times=new long[count];
        var radii=new int[count];
        var digests=new string?[count];
        var groundMasks=journal.Version>=10?new int[count]:null;
        int i=0;
        long previous=0;
        foreach(var line in journal.Lines())
        {
            ct.ThrowIfCancellationRequested();
            if(i>=count||line.Length>16384)throw new InvalidDataException("帧表超出范围");
            var bytes=Encoding.UTF8.GetBytes(line+"\n");
            hash.AppendData(bytes);
            prior?.AppendData(bytes);
            using var row=JsonDocument.Parse(line);
            (radii[i],times[i])=journal.ValidateRow(row.RootElement,i,previous);
            if(groundMasks!=null)groundMasks[i]=row.RootElement.GetProperty("groundMask").GetInt32();
            if(journal.Version>=7)digests[i]=row.RootElement.GetProperty("sha256").GetString();
            var snapshot=StackInput.Read(BatchJournal.Local(folder,plan.Name(i+1),420_000_000));
            hash.AppendData(BitConverter.GetBytes(snapshot.Size));
            hash.AppendData(BitConverter.GetBytes(snapshot.Modified));
            prior?.AppendData(BitConverter.GetBytes(snapshot.Size));
            prior?.AppendData(BitConverter.GetBytes(priorTimes![i]));
            previous=times[i];
            files[i++]=snapshot;
        }
        if(i!=count||Directory.EnumerateFiles(folder,"frame-*").Count(path=>
            Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".tif")!=count)
            throw new InvalidDataException("帧表与图像数量不一致");
        priorId=prior==null?null:Convert.ToHexString(prior.GetHashAndReset());
        return new(folder,Convert.ToHexString(hash.GetHashAndReset()),plan.Width,plan.Height,s,(f+s-1)/s,
            2*plan.Recipe.Sky+1,2*plan.Recipe.Ground+1,ridge,plan.Inputs[r..^r].Select(v=>v.Path).ToArray(),files,null,
            new StackOrigin(plan.Inputs,times,boundary,f,radii,digests,plan.Recipe.Active,plan.Legacy,plan.V9,groundMasks,plan.Color));
    }

    internal static async Task<TimeClip> ReopenStack(string folder,string expected,long[]? times,bool relocated,CancellationToken ct)
    {
        var clip=Open(folder,ct,times,out var previous);
        bool changed=clip.Id!=expected;
        if(!changed&&!relocated)return clip;
        bool hasDigests=clip.Origin!.Digests.All(d=>d!=null);
        if(!changed&&!hasDigests)return clip; // Pre-digest journals require the exact old identity.
        if(changed&&(previous!=expected||!hasDigests))
            throw new InvalidDataException("堆栈序列身份已变化。旧工程须保留任务文件及每帧图像的修改时间");
        for(int i=0;i<clip.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            using var stream=new FileStream(clip.Files[i].Path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,FileOptions.SequentialScan);
            await clip.Origin.Identify(i,stream,true,ct).ConfigureAwait(false);
        }
        clip.ValidateFiles(ct);
        return clip with{VerifiedPrior=expected};
    }

    public void ValidateFiles(CancellationToken ct)
    {
        foreach(var file in Files)
        {
            ct.ThrowIfCancellationRequested();
            if(StackInput.Read(file.Path)!=file)throw new IOException($"图像已变化，请重新打开 {Path.GetFileName(file.Path)}");
        }
    }
    public async Task<Frame> Read(int index,int edge,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(Source!=null)return await Source.Read(index,edge,ct);
        var file=Files[index];
        using var input=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(StackInput.Read(file.Path)!=file)throw new IOException("序列图像已变化，请重新打开");
        if(Scale==1)
        {
            var content="stack:"+await Origin!.Identify(index,input,false,ct);
            var key=ProxyStore.Key(false,"",content);
            var pins=CachePins.For(this);
            using var reader=new ProxyStore(readOnly:true,pins:pins);
            var saved=reader.Read(key);
            if((saved??reader.ReadLegacy(false,"",content)) is {} cached&&cached.W==W&&cached.H==H)
            {
                using var png=new MemoryStream(cached.Packed,false);
                var proxy=await Landscape.DecodeStream(png,BitmapDecoder.PngDecoderId,edge,ct);
                if(saved==null)
                {
                    using var copy=new ProxyStore(pins:pins,ct:ct);
                    copy.Store(key,cached,single:true);
                }
                return proxy with{OriginalWidth=W,OriginalHeight=H};
            }
            using var tiff=input.AsRandomAccessStream();
            var full=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,tiff);
            if(full.PixelWidth!=W||full.PixelHeight!=H)throw new IOException("全尺寸堆栈尺寸不匹配");
            var frame=await TiffPixels.Reduce(full,true,W,H,1280,ct);
            var packed=await Landscape.Pack(frame,false);
            ct.ThrowIfCancellationRequested();
            using var store=new ProxyStore(pins:pins,ct:ct);
            store.Store(key,new(packed,W,H,0,LightCurve.Measure(frame)),single:true);
            if(edge>=1280)return frame;
            using var small=new MemoryStream(packed,false);
            return await Landscape.DecodeStream(small,BitmapDecoder.PngDecoderId,edge,ct);
        }
        if(Origin!.Digests[index]!=null)await Origin.Identify(index,input,false,ct);
        using var stream=input.AsRandomAccessStream();
        var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId,stream);
        if(decoder.PixelWidth!=W||decoder.PixelHeight!=H)throw new IOException($"第 {index+1} 帧尺寸与任务记录不符");
        double size=Math.Min(1,(double)edge/Math.Max(W,H));
        int w=Math.Max(1,(int)Math.Round(W*size)),h=Math.Max(1,(int)Math.Round(H*size));
        ct.ThrowIfCancellationRequested();
        var transform=new BitmapTransform{ScaledWidth=(uint)w,ScaledHeight=(uint)h};
        var data=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,transform,
            ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
        ct.ThrowIfCancellationRequested();
        var pixels=data.DetachPixelData();
        if(pixels.Length!=w*h*4)throw new IOException("图像数据不完整");
        return new(pixels,w,h,W,H,"堆栈预览",0);
    }

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_timeline_v18([In,Out]byte[] pixels,nuint size,nuint w,nuint h,[In]float[] ridge,
        float feather,[In]TimeExposure[] settings,int overlay,float skyEv,float groundEv);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_landgrade_v18([In,Out]byte[] pixels,nuint size,nuint w,nuint h,
        [In]byte[] matte,nuint length,[In]TimeGrade[] settings,int overlay,float skyEv,float groundEv);

    internal float[] PreviewRidge(int w,int h)
    {
        var edge=new float[w];
        for(int x=0;x<w;x++)edge[x]=(float)Ridge[(int)((x+.5)*W/w)]*h/H;
        return edge;
    }
    public Frame Apply(Frame frame,TimeKeys recipe,int index,int overlay=0,CancellationToken ct=default)=>
        recipe.Grades!=null||recipe.Edge!=null?GradeRender.Preview(this,frame,recipe,index,overlay,ct):
        Grade(frame,recipe.Evaluate(index),overlay,recipe.Light?.LayerEv(index,true)??0,recipe.Mask,recipe.Light?.LayerEv(index,false)??0);
    public Frame Output(Frame frame,TimeKeys recipe,int index,CancellationToken ct=default)=>
        Apply(frame,recipe,index,ct:ct).Framed(recipe.Crop,ct);
    public Frame Grade(Frame frame,TimeGrade[] values,int overlay=0,float compensation=0,SkyMask? mask=null,float? groundEv=null)
    {
        int w=frame.Width,h=frame.Height;
        if(values.Length!=5||frame.Bgra.Length!=w*h*4)throw new InvalidDataException("预览参数无效");
        var pixels=(byte[])frame.Bgra.Clone();
        int result;
        if(Source!=null)
        {
            var m=mask??Source.AutoMask;
            if(m.Width!=w||m.Height!=h)throw new IOException("蒙版与画面尺寸不匹配，请重新导入序列");
            result=tc_landgrade_v18(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,m.Weights,(nuint)m.Sky.Length,values,overlay,compensation,groundEv??compensation);
        }
        else
        {
            var edge=PreviewRidge(w,h);
            var exposure=values.Select(v=>new TimeExposure(v.Ev,v.Center,v.Width)).ToArray();
            result=tc_timeline_v18(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,edge,(float)Feather*h/H,exposure,overlay,compensation,groundEv??compensation);
        }
        if(result!=1)throw new IOException("延时调色参数无效");
        return frame with{Bgra=pixels};
    }
}
