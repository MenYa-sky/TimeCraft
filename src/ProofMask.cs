using System.Runtime.InteropServices;

namespace TimeCraft;

internal static class ProofMask
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int CancelMask();

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_proof_mask_v28(nuint w,nuint h,int native,int version,int overlay,
        [In]TimeGrade[] settings,nuint settingsLength,[In]byte[]? mask,nuint maskLength,
        nuint maskWidth,nuint maskHeight,int soft,[In]int[]? ridge,nuint cols,int feather,
        [In]float[]? data,nuint dataLength,[In]byte[]? maps,nuint mapsLength,
        nuint gridWidth,nuint gridHeight,[In]float[]? mix,nuint mixLength,
        [Out]byte[] output,nuint outputLength,CancelMask? cancel);

    // Return the effective selection, before the display tint is applied.
    internal static byte[] Render(TimeClip clip,TimeKeys keys,int index,int overlay,int width,int height,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool raw=clip.Source?.Raw==true;
        if(index<0||index>=clip.Count||keys.Sequence!=clip.Id||keys.ContentId!=clip.Source?.ContentId||
            keys.Version is <1 or >11||(keys.Edge!=null)!=(keys.Version>=10)||
            width is <1 or >65535||height is <1 or >65535||(long)width*height>(raw?64_000_000:105_000_000)||
            overlay<1||(overlay>=5&&(keys.Grades==null||overlay-5>=keys.Grades.Length)))
            throw new InvalidDataException("原片蒙版范围或配方无效");

        var mask=keys.Mask;
        var origin=clip.Origin;
        if(clip.Source!=null)
        {
            int step=raw?(Math.Max(width,height)+1279)/1280:1;
            if(mask==null||(raw?(mask.Width!=(width+step-1)/step||mask.Height!=(height+step-1)/step):
                (clip.Width!=width||clip.Height!=height)))
                throw new IOException("原片尺寸与代理蒙版不匹配");
        }
        else if(origin==null||width!=clip.Width||height!=clip.Height)
            throw new IOException("原尺寸堆栈画幅不匹配");

        int pixels=width*height;
        byte[]? sky;
        int mw,mh,soft;
        if(keys.Edge is {} edge)
        {
            if(edge.Width!=width||edge.Height!=height)throw new IOException("原片与细化蒙版尺寸不同，请重新细化");
            sky=edge.Sky.Decode(pixels,null);
            mw=width;mh=height;soft=0;
        }
        else
        {
            sky=mask?.Weights;
            mw=mask?.Width??0;mh=mask?.Height??0;soft=mask?.Soft==true?1:0;
        }

        // Reuse the master's endpoint loading and grade packing, limiting
        // temporary full-resolution planes to the track under inspection.
        var local=overlay>=5?keys.Grades![overlay-5]:null;
        var edgeOnly=keys.Edge is {} basis?basis with{
            Upper=overlay==2?basis.Upper:null,Lower=overlay==4?basis.Lower:null}:null;
        var selected=keys with{Grades=local==null?null:[local],Edge=edgeOnly};
        ct.ThrowIfCancellationRequested();
        using var coverage=TimeCoverage.Has(selected)?TimeCoverage.At(selected,index,keys.Edge!=null,ct:ct):null;
        var data=local==null?null:GradeRender.Pack(selected,index,overlay:5);
        var settings=keys.Evaluate(index);
        ct.ThrowIfCancellationRequested();

        var output=GC.AllocateUninitializedArray<byte>(pixels);
        CancelMask? cancel=ct.CanBeCanceled?()=>ct.IsCancellationRequested?1:0:null;
        var boundary=origin?.Boundary;
        int ok=tc_proof_mask_v28((nuint)width,(nuint)height,raw?1:0,Math.Min(10,keys.Version),Math.Min(5,overlay),
            settings,(nuint)settings.Length,sky,(nuint)(sky?.Length??0),(nuint)mw,(nuint)mh,soft,
            boundary,(nuint)(boundary?.Length??0),origin?.Feather??0,data,(nuint)(data?.Length??0),
            coverage?.Planes,(nuint)(coverage?.Planes.Length??0),(nuint)(coverage?.Width??0),(nuint)(coverage?.Height??0),
            coverage?.Mix,(nuint)(coverage?.Mix.Length??0),output,(nuint)output.Length,cancel);
        ct.ThrowIfCancellationRequested();
        if(ok!=1)throw new IOException("原片蒙版或调色参数无效");
        return output;
    }
}
