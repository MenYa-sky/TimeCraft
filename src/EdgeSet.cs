using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TimeCraft;

// Local planes store signed changes modulo 256 relative to the frozen V9
// projection. Sky is absolute. Only the reduced, derived projection stays
// resident in the editor. An export owns its full-size endpoint window.
internal sealed class EdgePlane(byte[] packed,string digest)
{
    public byte[] Packed {get;}=packed;
    public bool Retouched {get;init;}
    public string Digest {get;}=digest;
    readonly object gate=new();
    byte[]? proxy;
    int pw,ph,layer;
    string? skyDigest;

    internal static EdgePlane Encode(byte[] data,byte[]? baseline,bool retouched=false)
    {
        string hash=Convert.ToHexString(SHA256.HashData(data));
        if(baseline!=null)
            for(int i=0;i<data.Length;i++)data[i]=unchecked((byte)(data[i]-baseline[i]));
        return new(TimeSelection.Compress(data,3),hash){Retouched=retouched};
    }

    internal byte[] Decode(int count,byte[]? baseline)
    {
        if(Packed is not {Length:>0}||Packed.Length>BrotliEncoder.GetMaxCompressedLength(count)||
            Digest is not {Length:64}||baseline!=null&&baseline.Length!=count)
            throw new InvalidDataException("原片蒙版数据不完整");
        var data=GC.AllocateUninitializedArray<byte>(count);
        using var decoder=new BrotliDecoder();
        if(decoder.Decompress(Packed,data,out int consumed,out int written)!=OperationStatus.Done||
            consumed!=Packed.Length||written!=count)throw new InvalidDataException("原片蒙版解压失败");
        if(baseline!=null)
            for(int i=0;i<count;i++)data[i]=unchecked((byte)(data[i]+baseline[i]));
        if(Convert.ToHexString(SHA256.HashData(data))!=Digest)
            throw new InvalidDataException("原片蒙版与选区不匹配，请重新细化");
        return data;
    }

    internal byte[] Proxy(EdgeSet set,int w,int h,Func<byte[]?> baseline,int parent=0,Func<byte[]>? sky=null)
    {
        lock(gate)
        {
            if(proxy!=null&&w==pw&&h==ph&&layer==parent&&skyDigest==set.Sky.Digest)return proxy;
            var full=Decode(set.Width*set.Height,baseline());
            var next=set.Reduce(full,w,h,parent,parent==0?null:sky!());
            pw=w;ph=h;layer=parent;skyDigest=set.Sky.Digest;
            return proxy=next;
        }
    }
}

internal sealed record EdgeSet(int Width,int Height,int Step,int Reference,EdgePlane Sky)
{
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_refine_v27([In]byte[] rgb,nuint bytes,nuint w,nuint h,
        [In,Out]byte[] matte,nuint n,float scale,int kind,[In]float[] values,nuint len);

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_rooftops_v27([In]byte[] rgb,nuint bytes,nuint width,nuint height,
        [In,Out]byte[] mask,nuint n,nuint w,nuint h,nuint skip);

    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GradientRepair? Upper {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GradientRepair? Lower {get;init;}
    internal int Format(GradeTrack[]? grades)=>Upper!=null||Lower!=null||grades?.Any(t=>t?.Repair!=null)==true?11:10;
    internal int Pairs(GradeTrack[]? grades)=>(grades?.Count(t=>t.Masks!=null||t.Repair!=null)??0)+
        (Upper==null?0:1)+(Lower==null?0:1);

    internal void CheckBudget(GradeTrack[]? grades)
    {
        int n=Pairs(grades);
        if(2L*n*Width*Height>768_000_000)
            throw new InvalidDataException("原片选区占用过大，请减少精细蒙版数量或还原原片细化");
    }

    internal void Validate(TimeClip clip,TimeKeys keys)
    {
        bool raw=clip.Source?.Raw==true;
        int step=raw?(Math.Max(Width,Height)+1279)/1280:0;
        if(Width is <1 or >65535||Height is <1 or >65535||Reference<0||Reference>=clip.Count||
            (long)Width*Height>(raw?64_000_000:105_000_000)||Sky==null||step!=Step||
            (raw?((Width+step-1)/step!=clip.Source!.AutoMask.Width||(Height+step-1)/step!=clip.Source.AutoMask.Height):
                Width!=clip.Width||Height!=clip.Height))
            throw new InvalidDataException("原片蒙版尺寸或参考帧无效");
        CheckBudget(keys.Grades);
        var selections=(keys.Grades??[]).Where(t=>t.Masks!=null).SelectMany(t=>t.Masks!.Values.Select(m=>(t.Parent,m)))
            .Where(p=>p.m.Detail!=null).ToArray();
        if(selections.Length>32)throw new InvalidDataException("原片选区键数量超限");
        var (w,h)=Grid(clip);
        SkyProxy(w,h);
        byte[]? sky=null;
        void CheckRepair(GradientRepair? repair,int parent)
        {
            if(repair==null)return;
            if(repair.Floor==null||repair.Keep==null)throw new InvalidDataException("渐变修正不完整");
            foreach(var plane in new[]{repair.Floor,repair.Keep})
                plane.Proxy(this,w,h,()=>null,parent,()=>sky??=Sky.Decode(Width*Height,null));
        }
        CheckRepair(Upper,1);CheckRepair(Lower,2);
        foreach(var track in keys.Grades??[])CheckRepair(track.Repair,track.Parent);
        foreach(var (parent,m) in selections)
            m.Detail!.Proxy(this,w,h,()=>Project(m,default),parent,()=>sky??=Sky.Decode(Width*Height,null));
    }

    internal static (int W,int H) Grid(TimeClip clip)
    {
        if(clip.Source!=null)return (clip.Source.AutoMask.Width,clip.Source.AutoMask.Height);
        double scale=Math.Min(1,1280d/Math.Max(clip.W,clip.H));
        return (Math.Max(1,(int)Math.Round(clip.W*scale)),Math.Max(1,(int)Math.Round(clip.H*scale)));
    }

    // rtengine averages integer skip blocks, including a partial final
    // block. Other proxies span the entire oriented image.
    internal byte[] Reduce(byte[] full,int w,int h,int parent=0,byte[]? sky=null)
    {
        if(w<1||h<1||w>Width||h>Height||full.Length!=Width*Height)
            throw new InvalidDataException("细化蒙版预览尺寸错误");
        if(w==Width&&h==Height)return full;
        bool skip=Step>0&&(Width+Step-1)/Step==w&&(Height+Step-1)/Step==h;
        int Bound(int x,int n,int length)=>skip?Math.Min(length,x*Step):(int)Math.Round((double)x*length/n);
        var result=new byte[w*h];
        var xs=Enumerable.Range(0,w+1).Select(x=>Bound(x,w,Width)).ToArray();
        Parallel.For(0,h,new ParallelOptions{MaxDegreeOfParallelism=4},y=>{
            int a=Bound(y,h,Height),b=Bound(y+1,h,Height);
            for(int x=0;x<w;x++)
            {
                // Conditional area mean. After the renderer clips to
                // the parent, coverage equals mean(parent * selection).
                long sum=0,weight=0;
                for(int j=a;j<b;j++)
                    for(int i=j*Width+xs[x];i<j*Width+xs[x+1];i++)
                    {
                        int a8=parent==0?1:parent==1?sky![i]:255-sky![i];
                        sum+=full[i]*a8;weight+=a8;
                    }
                result[y*w+x]=weight==0?(byte)0:(byte)((sum+weight/2)/weight);
            }
        });
        return result;
    }

    internal float[] Ridge(StackOrigin source,int w,int h)
    {
        var line=new float[w];
        for(int x=0;x<w;x++)
            line[x]=(float)source.Boundary[(int)((x+.5)*Width/w)]*h/Height;
        return line;
    }

    internal byte[] SkyProxy(int w,int h)=>Sky.Proxy(this,w,h,()=>null);

    internal byte[] Project(TimeSelection m,CancellationToken ct)
    {
        var pixels=new byte[m.Width*m.Height];
        (m with{Inverted=false}).Read(pixels);
        return new SkyMask(m.Width,m.Height,pixels,false,false,false).PhotoWeights(Width,Height,ct,Step,true);
    }

    internal void Read(TimeSelection m,Span<byte> dest,bool full,int parent)
    {
        byte[] data;
        if(full)
        {
            var coarse=Project(m,default);
            data=m.Detail?.Decode(Width*Height,coarse)??coarse;
        }
        else if(m.Detail!=null)
            data=m.Detail.Proxy(this,m.Width,m.Height,()=>Project(m,default),parent,()=>Sky.Decode(Width*Height,null));
        else data=Reduce(Project(m,default),m.Width,m.Height,parent,parent==0?null:Sky.Decode(Width*Height,null));
        if(data.Length!=dest.Length)throw new InvalidDataException("原片选区尺寸不符");
        data.CopyTo(dest);
        if(m.Inverted)for(int i=0;i<dest.Length;i++)dest[i]=(byte)(255-dest[i]);
    }

    // A sky stroke changes classification only in painted cells. Keep
    // fine local keys and the old sky detail outside the touched area.
    internal EdgeSet Correct(SkyMask prior,SkyMask next)
    {
        var revised=next.PhotoWeights(Width,Height,default,Step);
        if(next.Corrected&&prior.Soft==next.Soft)
        {
            var a=prior.PhotoWeights(Width,Height,default,Step);
            var full=Sky.Decode(Width*Height,null);
            for(int i=0;i<full.Length;i++)
                if(a[i]!=revised[i])full[i]=revised[i];
            revised=full;
        }
        return this with{Sky=EdgePlane.Encode(revised,null,true)};
    }

    // Inserting a key must freeze the visible high-resolution interpolation.
    // Rasterize a stroke independently so it can fully erase or fill even
    // where the coarse mask was already transparent or opaque.
    internal TimeSelection Retain(GradeTrack track,int frame,bool smooth,TimeSelection next,
        Frame? guide=null,PhotoPart? stroke=null)
    {
        var (left,right,t)=track.MaskPair(frame,smooth);
        if(left.Detail==null&&(t==0||right.Detail==null))return next;
        if(t==0&&stroke==null)return next;
        var pose=next.Pose;
        if(pose!=null&&track.Motion!=null&&t>0&&pose==left.Pose&&pose==right.Pose)
        {
            left=left.SourceKey();right=right.SourceKey();next=next.SourceKey();
        }
        else pose=null;
        var baseline=Project(next,default);
        var full=new byte[baseline.Length];
        Read(left,full,true,track.Parent);
        if(t>0)
        {
            var other=new byte[full.Length];
            Read(right,other,true,track.Parent);
            for(int i=0;i<full.Length;i++)
                full[i]=(byte)MathF.Round(full[i]+t*(other[i]-full[i]));
        }
        if(stroke!=null)
        {
            var blank=TimeSelection.Range(guide!,3,new());
            var alpha=Project(blank.Paint(guide!,stroke with{Op=1}),default);
            // Match V24 max-union and multiplicative subtraction on the
            // visible polarity, before converting to the stored polarity.
            for(int i=0;i<full.Length;i++)
                full[i]=stroke.Op==1?Math.Max(full[i],alpha[i]):(byte)((full[i]*(255-alpha[i])+127)/255);
        }
        if(track.MaskInvertedAt(frame,smooth))
            for(int i=0;i<full.Length;i++)full[i]=(byte)(255-full[i]);
        var detail=EdgePlane.Encode(full,baseline,stroke!=null||left.Detail?.Retouched==true||t>0&&right.Detail?.Retouched==true);
        var result=next with{Basis=null,Pose=null,Detail=detail};
        return pose==null?result:RasterRecipe.Render(result,pose,this,default,allowEmpty:true);
    }

    static void Refine(MasterImage guide,byte[] plane,float scale,int kind,PhotoSelection s)
    {
        float[] args=[s.Low,s.High,s.Soft,s.Color.R,s.Color.G,s.Color.B,s.Tolerance];
        if(tc_refine_v27(guide.Rgb16,(nuint)guide.Rgb16.Length,(nuint)guide.Width,(nuint)guide.Height,
            plane,(nuint)plane.Length,Math.Clamp(scale,1,128),kind,args,(nuint)args.Length)!=1)
            throw new IOException("原片边缘细化失败，请检查参考帧和选区");
    }

    internal static async Task<TimeKeys> Build(TimeClip clip,TimeKeys keys,int reference,string? originals,
        Action<string> report,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if((keys.Grades?.Sum(t=>t.Masks?.Count??0)??0)>32)
            throw new InvalidDataException("一次最多细化 32 个选区关键帧");
        // Render the neutral original once, never a graded frame or a JPEG.
        var neutral=TimeKeys.Create(clip.Id) with{ContentId=clip.Source?.ContentId,Mask=keys.Mask};
        var job=new MasterRender(clip,neutral,reference,reference+1);
        MasterImage? image=null;
        await job.Render(originals,(_,frame)=>image=frame,report,ct);
        ct.ThrowIfCancellationRequested();
        return Create(clip,keys,reference,image!,report,ct);
    }

    internal static TimeKeys Create(TimeClip clip,TimeKeys keys,int reference,MasterImage image,
        Action<string> report,CancellationToken ct)
    {
        int w=image.Width,h=image.Height;
        var (pw,ph)=Grid(clip);
        int step=clip.Source?.Raw==true?(Math.Max(w,h)+1279)/1280:0;
        var grades=keys.Grades?.ToArray()??[];
        int total=grades.Sum(t=>t.Masks?.Count??0),done=0;
        if(total>32)throw new InvalidDataException("一次最多细化 32 个选区关键帧");
        report("正在细化天地轮廓…");
        float scale=step>0?step:Math.Max(w/(float)pw,h/(float)ph);
        byte[] sky;
        if(keys.Mask is {} mask)
        {
            if(!mask.Corrected)
            {
                mask=mask.Copy();
                if(tc_rooftops_v27(image.Rgb16,(nuint)image.Rgb16.Length,(nuint)w,(nuint)h,mask.Sky,
                    (nuint)mask.Sky.Length,(nuint)mask.Width,(nuint)mask.Height,(nuint)step)!=1)
                    throw new IOException("建筑轮廓细化失败，请核对原片尺寸");
            }
            sky=mask.PhotoWeights(w,h,ct,step);
            if(ReferenceEquals(sky,mask.Weights))sky=sky.ToArray();
        }
        else
        {
            var line=clip.Origin!.Boundary;
            sky=new byte[w*h];
            for(int y=0;y<h;y++)
                for(int x=0;x<w;x++)if(y<line[x])sky[y*w+x]=255;
        }
        ct.ThrowIfCancellationRequested();
        Refine(image,sky,scale,0,new());
        var set=new EdgeSet(w,h,step,reference,EdgePlane.Encode(sky,null)){Upper=keys.Edge?.Upper,Lower=keys.Edge?.Lower};
        set.CheckBudget(grades);
        long packed=set.Sky.Packed.Length;
        for(int i=0;i<grades.Length;i++)
        {
            var track=grades[i];
            if(track.Masks==null)continue;
            var masks=new SortedList<int,TimeSelection>();
            foreach(var (f,m) in track.Masks)
            {
                ct.ThrowIfCancellationRequested();
                report($"细化局部选区   {++done} / {total}");
                var source=track.Motion==null?m:m.SourceKey();
                var coarse=set.Project(source,ct);
                var plane=coarse.ToArray();
                Refine(image,plane,scale,track.Kind,m.Selection);
                var detail=EdgePlane.Encode(plane,coarse);
                packed+=detail.Packed.Length;
                if(packed>TimeKeys.EdgeLimit*3L/4)throw new InvalidDataException("细化数据较大，请减少选区关键帧");
                var refined=source with{Basis=null,Pose=null,Detail=detail};
                masks.Add(f,track.Motion!=null&&m.Pose is {} pose?
                    RasterRecipe.Render(refined,pose,set,ct,allowEmpty:true):refined);
            }
            grades[i]=track with{Masks=masks};
        }
        ct.ThrowIfCancellationRequested();
        var result=keys.WithGrades(grades) with{Edge=set,Version=set.Format(grades)};
        report("核对原片与代理覆盖图…");
        set.Validate(clip,result);
        if(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result.ForStorage()).Length>TimeKeys.EdgeLimit)
            throw new InvalidDataException("细化结果超出 112 MB 配方上限，请减少选区关键帧");
        ct.ThrowIfCancellationRequested();
        return result;
    }
}
