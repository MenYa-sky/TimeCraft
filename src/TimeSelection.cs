using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;

namespace TimeCraft;

// A fixed-camera key owns coverage, not an expression evaluated on every
// subsequent frame. No image files or proxy cache entries are needed to
// recover the selection on seek, after a trim, or in a full-size render.
internal sealed record TimeSelection(int Width,int Height,PhotoSelection Selection,bool Inverted=false)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public EdgePlane? Detail {get;init;}

    // Only the storage representation pairs Mapping with the original planes.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RasterPose? Mapping {get;init;}
    internal TimeSelection? Basis {get;init;}
    internal RasterPose? Pose {get;init;}
    internal TimeSelection WithoutDetail()=>this with{Detail=null,Basis=Basis is {} source?source with{Detail=null}:null};

    // Range sliders may emit many values before the preview worker runs.
    // Defer the raster pass to the first consumer of the accepted snapshot.
    // Lazy releases the captured neutral frame after materialization.
    Lazy<byte[]>? pending;
    byte[]? stored;
    [JsonRequired]
    public byte[] Packed
    {
        get=>pending?.Value??stored!;
        init{stored=value;pending=null;}
    }
    internal int StoredLength=>pending is {IsValueCreated:false}?0:Packed?.Length??0;

    internal static long EncodedSize(GradeTrack[]? tracks)
    {
        long total=0;
        foreach(var track in tracks??[])
            if(track.Masks!=null)
                foreach(var key in track.Masks.Values)
                {
                    var source=key.Basis??key;
                    total+=4L*((source.StoredLength+2)/3)+4L*(((source.Detail?.Packed.Length??0)+2)/3)+(key.Pose==null?320:580);
                }
        return total;
    }

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_coverage_v26([In]byte[] guide,nuint bytes,nuint w,nuint h,
        [In]float[] ops,nuint len,[In,Out]byte[] plane,nuint size);

    internal TimeSelection Copy()=>this with{Packed=Packed.ToArray()};

    internal static byte[] Compress(byte[] plane,int quality=1)
    {
        var scratch=ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(plane.Length));
        try
        {
            if(!BrotliEncoder.TryCompress(plane,scratch,out int n,quality,20))
                throw new IOException("无法保存选区覆盖图");
            return scratch.AsSpan(0,n).ToArray();
        }
        finally{ArrayPool<byte>.Shared.Return(scratch);}
    }

    bool Decode(Span<byte> dest,bool invert)
    {
        if(Width is <1 or >1280||Height is <1 or >1280||Selection?.Valid!=true||
            dest.Length!=Width*Height||Packed is not {Length:>0}||
            Packed.Length>BrotliEncoder.GetMaxCompressedLength(dest.Length))return false;
        using var decoder=new BrotliDecoder();
        if(decoder.Decompress(Packed,dest,out int consumed,out int written)!=OperationStatus.Done||
            consumed!=Packed.Length||written!=dest.Length)return false;
        if(invert)
            for(int i=0;i<dest.Length;i++)dest[i]=(byte)(255-dest[i]);
        return true;
    }

    internal void Read(Span<byte> dest)
    {
        if(!Decode(dest,Inverted))throw new InvalidDataException("选区覆盖图损坏或尺寸不符");
    }

    internal static bool ValidFor(TimeClip clip,GradeTrack[] tracks)
    {
        int w,h;
        if(clip.Source!=null)
        {
            w=clip.Source.AutoMask.Width;h=clip.Source.AutoMask.Height;
        }
        else
        {
            double scale=Math.Min(1,1280.0/Math.Max(clip.W,clip.H));
            w=Math.Max(1,(int)Math.Round(clip.W*scale));h=Math.Max(1,(int)Math.Round(clip.H*scale));
        }
        if(w is <1 or >1280||h is <1 or >1280)return false;
        // Validate even off-cut keys. Reuse one bounded buffer, and never
        // allocate a destination sized from untrusted compressed data.
        var temp=new byte[w*h];
        foreach(var t in tracks)
            if(t.Masks!=null)
                foreach(var m in t.Masks.Values)
                    if(m==null||m.Width!=w||m.Height!=h||!m.Decode(temp,false))return false;
        return true;
    }

    static void Apply(Frame source,PhotoPart part,byte[] pixels)
    {
        if(!part.Valid||source.Bgra.Length!=4*pixels.Length)
            throw new InvalidDataException("选区参数无效");
        var neutral=GradePoint.Neutral;
        PhotoAdjustment blank=new(0,0,neutral);
        var op=PhotoPart.Pack([blank,blank,blank,new(0,3,neutral,Parts:[part])]);
        if(tc_coverage_v26(source.Bgra,(nuint)source.Bgra.Length,(nuint)source.Width,
            (nuint)source.Height,op,(nuint)op.Length,pixels,(nuint)pixels.Length)!=1)
            throw new IOException("选区生成失败，请检查当前帧与笔画");
    }

    internal static TimeSelection Range(Frame source,int kind,PhotoSelection selection)
    {
        int w=source.Width,h=source.Height;
        if(kind is <3 or >5||w is <1 or >1280||h is <1 or >1280||!selection.Valid)
            throw new InvalidDataException("选区参考图或范围无效");
        return new(w,h,selection){pending=new Lazy<byte[]>(()=>{
            var plane=new byte[w*h];
            if(kind!=3)Apply(source,new(1,kind,GradePoint.Neutral,0,[],selection),plane);
            return Compress(plane);
        })};
    }

    internal TimeSelection SourceKey()=>Basis is {} source?
        source with{Inverted=Inverted,Selection=Selection}:this;

    internal TimeSelection Mapped(RasterPose pose)=>this with{
        Basis=this,Pose=pose,
        pending=new Lazy<byte[]>(()=>RasterRecipe.Render(this,pose,null,default,allowEmpty:true).Packed)
    };

    internal TimeSelection Paint(Frame source,PhotoPart part)
    {
        if(source.Width!=Width||source.Height!=Height||part.Kind is not (3 or 6))
            throw new InvalidDataException("画笔与当前帧不匹配");
        var pixels=new byte[Width*Height];
        Read(pixels);
        Apply(source,part,pixels);
        // Apply add/erase to the visible selection, then store its original polarity.
        if(Inverted)for(int i=0;i<pixels.Length;i++)pixels[i]=(byte)(255-pixels[i]);
        return this with{Packed=Compress(pixels),Detail=null,Basis=null,Pose=null};
    }

    internal static TimeSelection Between(TimeSelection left,TimeSelection right,float amount,PhotoSelection parameters)
    {
        if(amount<=0)return left;
        if(amount>=1)return right;
        bool inverse=left.Inverted&&right.Inverted;
        byte[] a=new byte[left.Width*left.Height],b=new byte[a.Length];
        left.Read(a);right.Read(b);
        for(int i=0;i<a.Length;i++)
        {
            int v=(int)MathF.Round(a[i]+(b[i]-a[i])*amount);
            a[i]=(byte)(inverse?255-v:v);
        }
        return new(left.Width,left.Height,parameters,inverse){Packed=Compress(a)};
    }
}

// Render snapshots are copy-on-write. Cache the current rendered pair and
// the bounded set of immutable sources needed for its motion.
internal sealed class TimeCoverage : IDisposable
{
    internal byte[] Planes {get;}
    internal int Width {get;}
    internal int Height {get;}
    internal float[] Mix {get;}
    Window? owner;

    TimeCoverage(Window window,int w,int h,float[] mix)
    {
        owner=window;window.Readers++;
        Planes=window.Planes!;Width=w;Height=h;Mix=mix;
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref owner,null) is {} window)
            lock(window)window.Readers--;
    }

    internal readonly record struct Endpoint(TimeSelection? Selection,EdgePlane? Plane,int Parent,
        RasterPose? Pose=null,bool Inverted=false,byte Outside=0);
    internal sealed class Window
    {
        internal int Readers;
        internal EdgeSet? Edge;
        internal Endpoint[]? Endpoints;
        internal byte[]? Planes;
        internal int Width,Height;
        internal bool Full;
        internal MotionCoverage? Motion;
    }
    static readonly ConditionalWeakTable<TimeKeys,Window> Windows=new();
    internal static bool Has(TimeKeys keys)=>keys.Edge is {} edge?edge.Pairs(keys.Grades)>0:
        keys.Grades?.Any(t=>t.Masks!=null)==true;
    internal static TimeCoverage At(TimeKeys keys,int index,bool full=false,Window? renderWindow=null,int pw=0,int ph=0,
        CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        var tracks=keys.Grades??[];
        var edge=keys.Edge;
        int n=edge?.Pairs(tracks)??tracks.Count(t=>t.Masks!=null);
        if(n==0)throw new InvalidDataException("缺少精细蒙版");
        var endpoints=new Endpoint[2*n];
        var mix=new float[n];
        int j=0;
        void Fixed(GradientRepair fix,int parent,float tag,RasterPose? pose=null)
        {
            endpoints[2*j]=new(null,fix.Floor,parent,pose);
            endpoints[2*j+1]=new(null,fix.Keep,parent,pose,Outside:255);
            mix[j++]=tag;
        }
        foreach(var track in tracks)
        {
            if(track.Repair==null&&track.Masks==null)continue;
            var motion=track.Motion;
            RasterPose? Compose(RasterPose? prior)=>motion?.Compose(prior,index,keys.Smooth);
            Endpoint Selection(TimeSelection key)=>motion==null
                ?new(key,null,track.Parent)
                :new(key.Basis??key,null,track.Parent,Compose(key.Pose),key.Inverted);

            if(track.Repair is {} repair)
                Fixed(motion==null?repair:repair.Basis??repair,track.Parent,0,Compose(repair.Pose));
            else if(track.Masks!=null)
            {
                var (a,b,t)=track.MaskPair(index,keys.Smooth);
                endpoints[2*j]=Selection(a);
                endpoints[2*j+1]=Selection(b);
                mix[j++]=t;
                if(pw==0){pw=a.Width;ph=a.Height;}
            }
        }
        if(edge?.Upper is {} upper)Fixed(upper,1,-2);
        if(edge?.Lower is {} lower)Fixed(lower,2,-4);
        int w=pw,h=ph;
        if(j!=n||(!full||pw!=0)&&(w is <1 or >1280||h is <1 or >1280||
            endpoints.Any(k=>k.Selection is {} m&&(m.Width!=w||m.Height!=h))))
            throw new InvalidDataException("蒙版网格不一致");
        if(full)
        {
            if(edge==null)throw new InvalidDataException("缺少原片细化数据");
            edge.CheckBudget(tracks);
            w=edge.Width;h=edge.Height;
        }
        var window=full?renderWindow??new Window():Windows.GetOrCreateValue(keys);
        lock(window)
        {
            ct.ThrowIfCancellationRequested();
            bool sameGrid=ReferenceEquals(window.Edge,edge)&&window.Width==w&&window.Height==h&&window.Full==full;
            var previous=sameGrid&&window.Endpoints?.Length==endpoints.Length?window.Endpoints:null;
            window.Width=w;window.Height=h;
            window.Full=full;
            window.Edge=edge;
            if(previous==null||!endpoints.SequenceEqual(previous))
            {
                window.Endpoints=null;
                window.Motion?.Retain(endpoints,sameGrid);
                int size=w*h;
                var old=window.Planes;
                // Update only changed tracks. An overlapping asynchronous editor
                // preview must retain its original pair until its native call ends.
                bool reuse=window.Readers==0&&old?.Length==endpoints.Length*size;
                var data=reuse?old!:GC.AllocateUninitializedArray<byte>(checked(endpoints.Length*size));
                for(int i=0;i<endpoints.Length;i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if(previous!=null&&endpoints[i]==previous[i])
                    {
                        if(!reuse)old!.AsSpan(i*size,size).CopyTo(data.AsSpan(i*size,size));
                        continue;
                    }
                    var dest=data.AsSpan(i*size,size);
                    if(i%2==1&&endpoints[i]==endpoints[i-1])
                        data.AsSpan((i-1)*size,size).CopyTo(dest);
                    else if(i%2==0&&previous!=null&&endpoints[i]==previous[i+1])
                        old!.AsSpan((i+1)*size,size).CopyTo(dest);
                    else if(endpoints[i].Pose!=null)
                        (window.Motion??=new()).Read(endpoints[i],edge,full,w,h,dest,ct);
                    else if(endpoints[i].Plane is {} plane)
                    {
                        var fixedMap=full?plane.Decode(size,null):plane.Proxy(edge!,w,h,()=>null,
                            endpoints[i].Parent,()=>edge!.Sky.Decode(edge.Width*edge.Height,null));
                        fixedMap.CopyTo(dest);
                    }
                    else if(edge!=null)
                        edge.Read(endpoints[i].Selection!,dest,full,endpoints[i].Parent);
                    else endpoints[i].Selection!.Read(dest);
                }
                window.Planes=data;window.Endpoints=endpoints;
            }
            return new(window,w,h,mix);
        }
    }
}
