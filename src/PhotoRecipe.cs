using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed record PhotoAdjustment(int Parent,int Kind,GradePoint Point,float[]? Tones=null,PhotoPart[]? Parts=null,string? Name=null,bool Inverted=false,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Hidden=false,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Group=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool GroupHidden=false)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Stellar {get;init;}
    internal PhotoAdjustment Copy()=>this with{Point=Point.Copy(),Tones=Tones?.ToArray(),Parts=Parts?.Select(t=>t.Copy()).ToArray()};
    [JsonIgnore]
    internal bool IsHidden=>Hidden||GroupHidden;
    internal bool HasGroup=>Group!=null||GroupHidden;
    internal bool NeedsVersion5=>HasGroup||Parts?.Any(p=>p?.Mapping!=null)==true;
    internal bool Active=>!IsHidden&&(Kind!=0 || Tones?.Where((v,i)=>!ToneCurves.IsHue(i)&&v!=0).Any()==true ||
        Point.Ev!=0 || Point.Warmth!=0 || Point.Saturation!=0 ||
        !Point.Curves.AsSpan().SequenceEqual(Neutral.Curves) || !Point.Hsl.AsSpan().SequenceEqual(Neutral.Hsl));
    static readonly GradePoint Neutral=GradePoint.Neutral;
}

// Portable settings only. The automatic matte is owned by the destination photo.
internal sealed record PhotoRecipe(int Version,Recipe Basic,PhotoAdjustment[] Items,PhotoBoundary? Boundary=null,bool Refine=false)
{
    internal const int MaxMasks=32;
    internal const int VisibilityVersion=4,GroupVersion=5,FramingVersion=6,LensVersion=7,ColorVersion=8,StellarVersion=9;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Framing? Crop {get;init;}
    internal const int MaxOps=512,MaxPoints=65536;
    static readonly JsonSerializerOptions Options=new()
    {
        MaxDepth=12,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters=true
    };
    internal PhotoRecipe Copy()=>this with{Items=Items.Select(t=>t.Copy()).ToArray(),
        Boundary=Boundary==null?null:Boundary with{Bits=Boundary.Bits.ToArray()}};
    internal PhotoRecipe Validate()
    {
        Basic.Color?.Validate();
        if(Version is <1 or >StellarVersion||Version!=StellarVersion&&(Version==ColorVersion)!=(Basic.Color!=null)||
           (Version==StellarVersion)!=(Items?.Any(t=>t?.Stellar==true)==true)||
           Version<ColorVersion&&((Version>=FramingVersion)!=(Crop!=null)||(Version==LensVersion)!=(Crop?.Optics!=null))||
           Crop is {Valid:false}||
           Version<3&&Refine || Boundary!=null&&(Version<2||!Boundary.Valid) || !double.IsFinite(Basic.Exposure) || Math.Abs(Basic.Exposure)>5 ||
           Basic.Kelvin!=0&&(Basic.Kelvin is <2000 or >12000||Basic.Color?.Balance!=null) || Basic.Contrast is <-100 or >100 ||
           Items is not {Length:>=3 and <=MaxMasks+3})
            throw new InvalidDataException("单张调色配方版本、基本参数或图层数无效");
        int ops=0,points=0;
        for(int i=0;i<Items.Length;i++)
        {
            var t=Items[i];
            if(t==null || t.Parent is <0 or >2 || (i<3?t.Parent!=i||t.Kind!=0:t.Kind is <1 or >3||Version==1&&t.Kind==3) ||
                t.Point?.Valid!=true || i<3&&t.Point.Opacity!=1 ||
                t.Tones!=null&&(t.Tones.Length!=ToneCurves.Count||t.Tones.Where((v,n)=>!ToneCurves.Valid(n,v)).Any()))
                throw new InvalidDataException("配方包含不合法的调色参数或蒙版");
            if((i<3||Version<3)&&(t.Inverted||t.Name!=null)||
                t.Name!=null&&(string.IsNullOrWhiteSpace(t.Name)||t.Name.Length>40||t.Name.Any(char.IsControl)))
                throw new InvalidDataException("蒙版名称或反选设置无效");
            if(t.Hidden&&(i<3||Version<VisibilityVersion))
                throw new InvalidDataException("配方的蒙版显隐设置无效");
            if((i<3&&t.HasGroup)||(Version<GroupVersion&&t.NeedsVersion5))
                throw new InvalidDataException("配方的蒙版分组或选区变换设置无效");
            if(t.Parts==null)continue;
            if(i<3||Version<2||(ops+=t.Parts.Length)>MaxOps||
                t.Parts.Any(part=>part?.Valid!=true||Version<3&&part.Kind>=4||(points+=part.Path.Length/2)>MaxPoints))
                throw new InvalidDataException("配方的组合蒙版或画笔路径无效");
        }
        if(!MaskGroups.Valid(Items.Select(t=>(t.Group,t.GroupHidden))))
            throw new InvalidDataException("蒙版组名或整组显隐状态无效");
        return this;
    }
    internal static PhotoRecipe Read(string path)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length is <2 or >4194304)throw new InvalidDataException("调色配方大小异常");
        return JsonSerializer.Deserialize<PhotoRecipe>(input,Options)?.Validate()
            ??throw new InvalidDataException("调色配方为空");
    }
    internal void Save(string path)
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(Validate(),Options);
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        output.Write(data);output.Flush(true);
    }
}

internal static class PhotoPixels
{
    static PhotoAdjustment[] Visible(PhotoAdjustment[] items)=>
        items.Any(t=>t.IsHidden)?items.Where(t=>!t.IsHidden).ToArray():items;

    internal static Frame Preview(Frame input,PhotoAdjustment[] items,SkyMask mask,CancellationToken ct,PhotoReference? reference=null)=>
        items.Any(t=>t.Active)?GradeRender.Photo(input,Visible(items),mask,ct,reference):input;

    internal static Frame Overlay(Frame input,PhotoAdjustment[] items,SkyMask mask,int selected,CancellationToken ct,PhotoReference? reference=null,int mode=0)
    {
        // Coverage inspection needs only the selected mask and the three base tracks.
        PhotoAdjustment[] inspection=selected<3?items[..3]:[items[0],items[1],items[2],items[selected]];
        return GradeRender.PhotoOverlay(input,inspection,mask,Math.Min(selected,3)+100*mode,ct,reference);
    }

    internal static byte[] Display8(byte[] rgb,int w,int h,int channels,CancellationToken ct)
    {
        if(channels is not (3 or 4)||rgb.Length!=(long)channels*w*h*2)throw new InvalidDataException("原尺寸调色数据不完整");
        var bgra=GC.AllocateUninitializedArray<byte>(checked(w*h*4));
        Parallel.For(0,h,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=4},y=>{
            var values=MemoryMarshal.Cast<byte,ushort>(rgb.AsSpan());
            for(int x=0;x<w;x++)
            {
                int i=(y*w+x)*channels,k=4*(y*w+x);
                bgra[k]=(byte)((values[i+2]+128)/257);
                bgra[k+1]=(byte)((values[i+1]+128)/257);
                bgra[k+2]=(byte)((values[i]+128)/257);
                bgra[k+3]=255;
            }
        });
        return bgra;
    }

    internal static MasterImage Grade(byte[] rgba,int w,int h,PhotoAdjustment[] items,SkyMask mask,CancellationToken ct,PhotoReference? reference=null,WidePhoto? wide=null)
    {
        if(w<1||h<1||rgba.LongLength!=8L*w*h)throw new InvalidDataException("原尺寸显影数据无效");
        ct.ThrowIfCancellationRequested();
        var projection=wide?.Projection;
        var bytes=GC.AllocateUninitializedArray<byte>(checked(w*h*(projection!=null?12:6)));
        if(projection!=null||items.Any(t=>t.Active))
        {
            items=Visible(items);
            // RGBA16 uses the exact oriented extent (not RAW proxy skip blocks).
            var data=GradeRender.PackPhoto(items);
            var ops=PhotoPart.Pack(items,w,h);
            int ok;
            if(wide!=null)
                ok=wide.Grade(rgba,w,h,mask,reference,bytes,data,items.Length,ops,ct);
            else if(reference!=null)
            {
                var weights=reference.Weights(mask,w,h,ct);
                var guide=reference.Guide.Pixels;
                ok=MasterRender.tc_master_v25(0,rgba,(nuint)rgba.Length,(nuint)w,(nuint)h,
                    Enumerable.Repeat(TimeGrade.Neutral,5).ToArray(),0,0,weights,(nuint)weights.Length,
                    (nuint)w,(nuint)h,0,null,0,0,bytes,(nuint)bytes.Length,data,(nuint)items.Length,
                    ops,(nuint)ops.Length,guide,(nuint)guide.Length);
            }
            else
            {
                MasterRender.PhotoGrade run=ops.Length==0&&!items.Any(t=>t.Kind==3)
                    ?MasterRender.OriginalPhoto:MasterRender.tc_master_v24;
                ok=run(0,rgba,(nuint)rgba.Length,(nuint)w,(nuint)h,
                    Enumerable.Repeat(TimeGrade.Neutral,5).ToArray(),0,0,mask.Weights,(nuint)mask.Weights.Length,
                    (nuint)mask.Width,(nuint)mask.Height,mask.Soft?1:0,null,0,0,bytes,(nuint)bytes.Length,data,(nuint)items.Length,ops,(nuint)ops.Length);
            }
            if(ok!=1)throw new IOException("16 位分层调色失败");
        }
        else
        {
            for(int i=0;i<w*h;i++)
            {
                if(i%65536==0)ct.ThrowIfCancellationRequested();
                rgba.AsSpan(i*8,6).CopyTo(bytes.AsSpan(i*6,6));
            }
        }
        ct.ThrowIfCancellationRequested();
        return projection!=null?projection.WideMaster(bytes,w,h,wide!,ct):new(w,h,bytes);
    }
}
