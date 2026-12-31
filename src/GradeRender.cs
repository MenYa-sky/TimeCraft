using System.Runtime.InteropServices;

namespace TimeCraft;

internal static class GradeRender
{
    // One record = 2 selectors + 10 adjustment values + 4×5 curve knots + 8×3 HSL values.
    const int LegacyStride=56;
    static int Channels(int version)=>version switch
    {
        6=>0,7=>ToneCurves.ToneCountV7,8 or 9=>ToneCurves.Count,
        _=>throw new InvalidDataException("不支持的调色版本")
    };
    internal static float[] Pack(IEnumerable<(int Parent,int Kind,GradePoint Point,float[]? Tones)> items,int count,int version,bool photo=false)
    {
        if(count is <1 or >35)throw new InvalidDataException("调色轨道数量无效");
        int channels=Channels(version);
        var buffer=new float[count*(LegacyStride+channels)];
        int n=0;
        foreach(var (parent,kind,p,tones) in items)
        {
            if(parent is <0 or >2||(kind<0||kind>(photo||version==9?3:2))||!p.Valid)throw new InvalidDataException("调色或渐变参数无效");
            buffer[n++]=parent;buffer[n++]=kind;
            buffer[n++]=p.X;buffer[n++]=p.Y;buffer[n++]=p.RadiusX;buffer[n++]=p.RadiusY;
            buffer[n++]=p.Angle;buffer[n++]=p.Feather;buffer[n++]=p.Opacity;buffer[n++]=p.Ev;
            buffer[n++]=p.Warmth;buffer[n++]=p.Saturation;
            p.Curves.CopyTo(buffer,n);n+=20;
            p.Hsl.CopyTo(buffer,n);n+=24;
            if(tones!=null)
            {
                if(channels==0||tones.Length!=ToneCurves.Count)throw new InvalidDataException("色调参数长度不正确");
                for(int i=0;i<tones.Length;i++)
                {
                    if(!ToneCurves.Valid(i,tones[i]))throw new InvalidDataException("色调参数越界");
                    if(i<channels)buffer[n+i]=tones[i];
                    else if(tones[i]!=0)throw new InvalidDataException("配方版本与调色参数不符");
                }
            }
            n+=channels;
        }
        if(n!=buffer.Length)throw new InvalidDataException("调色轨道不完整");
        return buffer;
    }

    internal static float[] Pack(TimeKeys recipe,int frame,int overlay=0)
    {
        if(recipe.Grades==null&&recipe.Edge!=null)
            return Pack([(0,0,GradePoint.Neutral,null)],1,8);
        var tracks=recipe.Grades!;
        var packed=Pack(tracks.Select((t,i)=>Track(t,frame,recipe.Smooth,overlay==i+5)),
            tracks.Length,recipe.Edge==null?recipe.Version:9);
        // V27 coverage pairs also carry a fixed floor and retention field
        // for animated linear (4) and radial (5) tracks.
        int stride=packed.Length/tracks.Length;
        var projections=new List<(int Index,SkyWarp Inverse)>();
        for(int i=0;i<tracks.Length;i++)
        {
            var track=tracks[i];
            int offset=i*stride;
            if(track.Stellar&&!track.IsHidden)MarkStellar(packed,offset,stride);
            if(recipe.Edge!=null&&track.Repair!=null)packed[offset+1]=track.Kind+3;
            if(track.Kind is not (1 or 2)||track.Motion is not {} motion)continue;
            // Interpolate local geometry in group space first. Only the render
            // record may have a centre outside the frame or a scaled radius.
            var group=motion.At(frame,recipe.Smooth);
            if(group.Warp!=null)
            {
                var inverse=motion.Placement(group).Inverse();
                if(!inverse.Valid)throw new InvalidDataException("广角蒙版投影无效");
                projections.Add((i,inverse));
                continue;
            }
            var delta=motion.TransformAt(frame,recipe.Smooth);
            var pose=RasterPose.Identity.Then(delta,motion.Width,motion.Height);
            double x=packed[offset+2],y=packed[offset+3];
            packed[offset]+=10;
            packed[offset+2]=(float)(pose.M11*x+pose.M12*y+pose.OffsetX);
            packed[offset+3]=(float)(pose.M21*x+pose.M22*y+pose.OffsetY);
            if(track.Kind==2)packed[offset+4]=(float)(packed[offset+4]*delta.Scale);
            packed[offset+5]=(float)(packed[offset+5]*delta.Scale);
            packed[offset+6]=(float)Math.IEEERemainder(packed[offset+6]+delta.Degrees,360);
        }
        if(projections.Count>0)
        {
            // Trailing inverse maps are data records, never grading operations.
            int offset=packed.Length;
            Array.Resize(ref packed,offset+stride*projections.Count);
            foreach(var (index,map) in projections)
            {
                packed[offset]=-38;packed[offset+1]=index;
                map.Floats().CopyTo(packed,offset+2);
                offset+=stride;
            }
        }
        return packed;
    }

    internal static nuint Records(TimeKeys keys,float[] packed)=>
        (nuint)(packed.Length/(LegacyStride+Channels(keys.Edge==null?keys.Version:9)));

    static (int Parent,int Kind,GradePoint Point,float[]? Tones) Track(GradeTrack track,int frame,bool smooth,bool showSelection)
    {
        var point=track.At(frame,smooth);
        int kind=Math.Min(3,track.Kind);
        if(!track.IsHidden)
            return (track.Parent,kind,point,track.Tones==null?null:track.ToneValues(frame,smooth));
        // Retain the track's spatial record and coverage slot. Showing a hidden
        // selection requires its animated opacity but none of its adjustments.
        point=showSelection
            ?GradePoint.Neutral with{X=point.X,Y=point.Y,RadiusX=point.RadiusX,RadiusY=point.RadiusY,
                Angle=point.Angle,Feather=point.Feather,Opacity=point.Opacity}
            :point with{Opacity=0};
        return (track.Parent,kind,point,null);
    }

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_preview_v20([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]TimeGrade[] settings,
        float skyEv,float groundEv,[In]byte[]? mask,nuint length,[In]float[]? ridge,nuint cols,float feather,
        int overlay,[In]float[] data,nuint count);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_preview_v21([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]TimeGrade[] settings,
        float skyEv,float groundEv,[In]byte[]? mask,nuint length,[In]float[]? ridge,nuint cols,float feather,
        int overlay,[In]float[] data,nuint count);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_preview_v22([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]TimeGrade[] settings,
        float skyEv,float groundEv,[In]byte[]? mask,nuint length,[In]float[]? ridge,nuint cols,float feather,
        int overlay,[In]float[] data,nuint count);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_preview_v26([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]TimeGrade[] settings,
        float skyEv,float groundEv,[In]byte[]? mask,nuint length,[In]float[]? ridge,nuint cols,float feather,
        int overlay,[In]float[] data,nuint count,
        [In]byte[] maps,nuint mapLength,nuint gridWidth,nuint gridHeight,[In]float[] mix,nuint mixLength);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_preview_v27([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]TimeGrade[] settings,
        float skyEv,float groundEv,[In]byte[]? mask,nuint length,[In]float[]? ridge,nuint cols,float feather,
        int overlay,[In]float[] data,nuint count,
        [In]byte[]? maps,nuint mapLength,nuint gridWidth,nuint gridHeight,[In]float[]? mix,nuint mixLength);
    delegate int PreviewGrade(byte[] pixels,nuint bytes,nuint w,nuint h,TimeGrade[] settings,
        float skyEv,float groundEv,byte[]? mask,nuint length,float[]? ridge,nuint cols,float feather,
        int overlay,float[] data,nuint count);

    static Frame Render(Frame input,TimeGrade[] settings,float sky,float ground,byte[]? weights,float[]? ridge,
        float feather,int overlay,float[] data,int version,TimeCoverage? coverage=null,CancellationToken ct=default)
    {
        int w=input.Width,h=input.Height;
        if(w<=0||h<=0||input.Bgra.Length!=(long)w*h*4||settings.Length!=5)
            throw new InvalidDataException("调色预览尺寸无效");
        ct.ThrowIfCancellationRequested();
        var pixels=(byte[])input.Bgra.Clone();
        if(version==10)
        {
            if(tc_preview_v27(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,settings,sky,ground,
                weights,(nuint)(weights?.Length??0),ridge,(nuint)(ridge?.Length??0),feather,overlay,data,
                (nuint)(data.Length/(LegacyStride+Channels(9))),coverage?.Planes,
                (nuint)(coverage?.Planes.Length??0),(nuint)(coverage?.Width??0),
                (nuint)(coverage?.Height??0),coverage?.Mix,(nuint)(coverage?.Mix.Length??0))!=1)
                throw new IOException("原片细化预览失败，请检查蒙版或画幅");
            return input with{Bgra=pixels};
        }
        if(version==9&&coverage!=null)
        {
            if(tc_preview_v26(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,settings,sky,ground,
                weights,(nuint)(weights?.Length??0),ridge,(nuint)(ridge?.Length??0),feather,overlay,data,
                (nuint)(data.Length/(LegacyStride+Channels(version))),
                coverage.Planes,(nuint)coverage.Planes.Length,(nuint)coverage.Width,
                (nuint)coverage.Height,coverage.Mix,(nuint)coverage.Mix.Length)!=1)
                throw new IOException("精细选区预览失败，请检查关键帧或画幅");
            return input with{Bgra=pixels};
        }
        PreviewGrade run=version switch
        {
            6=>tc_preview_v20,7=>tc_preview_v21,8=>tc_preview_v22,
            _=>throw new InvalidDataException("不支持的预览版本")
        };
        int result=run(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,settings,sky,ground,
            weights,(nuint)(weights?.Length??0),ridge,(nuint)(ridge?.Length??0),feather,overlay,data,
            (nuint)(data.Length/(LegacyStride+Channels(version))));
        if(result!=1)throw new IOException("调色轨道或父蒙版参数无效");
        ct.ThrowIfCancellationRequested();
        return input with{Bgra=pixels};
    }

    // Keep the stored luma slider normalized. The native ABI reserves 2..3
    // for this optional detail mode, only after normal range validation.
    static void MarkStellar(float[] packed,int start,int stride)
    {
        if(stride!=LegacyStride+ToneCurves.Count)throw new InvalidDataException("星空细节需要当前调色格式");
        packed[start+LegacyStride+20]+=2;
    }
    internal static float[] PackPhoto(PhotoAdjustment[] items)
    {
        var data=Pack(items.Select(t=>(t.Parent,t.Kind,t.Point,t.Tones)),items.Length,8,true);
        int stride=LegacyStride+ToneCurves.Count;
        for(int i=0;i<items.Length;i++)if(items[i].Stellar&&!items[i].IsHidden)MarkStellar(data,i*stride,stride);
        return data;
    }

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_photo_overlay_v25([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]byte[] mask,
        nuint len,[In]float[] data,nuint count,nuint selected,[In]float[] ops,nuint length,[In]byte[] guide,nuint guideLength);

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_preview_v25([In,Out]byte[] pixels,nuint bytes,nuint w,nuint h,[In]TimeGrade[] settings,
        float skyEv,float groundEv,[In]byte[]? mask,nuint len,[In]float[]? ridge,nuint cols,float feather,
        int overlay,[In]float[] data,nuint count,[In]float[] ops,nuint length,[In]byte[] guide,nuint guideLength);

    internal static Frame PhotoOverlay(Frame input,PhotoAdjustment[] items,SkyMask mask,int overlay,CancellationToken ct,PhotoReference? reference=null)
    {
        var weights=reference?.Weights(mask,input.Width,input.Height,ct)??mask.PhotoWeights(input.Width,input.Height,ct);
        var pixels=(byte[])input.Bgra.Clone();
        var ops=PhotoPart.Pack(items,input.Width,input.Height);
        var guide=reference?.Guide.Pixels??input.Bgra;
        if(tc_photo_overlay_v25(pixels,(nuint)pixels.Length,(nuint)input.Width,(nuint)input.Height,
            weights,(nuint)weights.Length,PackPhoto(items),(nuint)items.Length,(nuint)overlay,ops,(nuint)ops.Length,guide,(nuint)guide.Length)!=1)
            throw new IOException("显示照片蒙版失败");
        return input with{Bgra=pixels};
    }

    internal static Frame Photo(Frame input,PhotoAdjustment[] items,SkyMask mask,CancellationToken ct,PhotoReference? reference=null)
    {
        if(items.Length is <3 or >35)
            throw new InvalidDataException("照片调色轨道无效");
        var weights=reference?.Weights(mask,input.Width,input.Height,ct)??mask.PhotoWeights(input.Width,input.Height,ct);
        var ops=PhotoPart.Pack(items,input.Width,input.Height);
        var guide=reference?.Guide.Pixels??input.Bgra;
        var pixels=input.Bgra.ToArray();
        if(tc_preview_v25(pixels,(nuint)pixels.Length,(nuint)input.Width,(nuint)input.Height,
            Enumerable.Repeat(TimeGrade.Neutral,5).ToArray(),0,0,weights,(nuint)weights.Length,
            null,0,0,0,PackPhoto(items),(nuint)items.Length,ops,(nuint)ops.Length,guide,(nuint)guide.Length)!=1)
            throw new IOException("照片蒙版或调色参数无效");
        ct.ThrowIfCancellationRequested();
        return input with{Bgra=pixels};
    }

    internal static Frame Preview(TimeClip clip,Frame frame,TimeKeys recipe,int index,int overlay,CancellationToken ct=default)
    {
        var mask=recipe.Mask;
        if(clip.Source!=null&&(mask==null||mask.Width!=frame.Width||mask.Height!=frame.Height))
            throw new IOException("蒙版与画面尺寸不匹配，请重新导入序列");
        bool fine=TimeCoverage.Has(recipe);
        using var coverage=fine?TimeCoverage.At(recipe,index,pw:frame.Width,ph:frame.Height,ct:ct):null;
        if(recipe.Edge is {} edge)
            return Render(frame,recipe.Evaluate(index),recipe.Light?.LayerEv(index,true)??0,
                recipe.Light?.LayerEv(index,false)??0,edge.SkyProxy(frame.Width,frame.Height),
                clip.Origin==null?null:edge.Ridge(clip.Origin,frame.Width,frame.Height),
                clip.Origin==null?0:(float)clip.Origin.Feather*frame.Height/edge.Height,
                overlay,Pack(recipe,index,overlay%100),10,coverage);
        return Render(frame,recipe.Evaluate(index),recipe.Light?.LayerEv(index,true)??0,
            recipe.Light?.LayerEv(index,false)??0,mask?.Weights,
            clip.Source==null?clip.PreviewRidge(frame.Width,frame.Height):null,
            clip.Source==null?(float)clip.Feather*frame.Height/clip.H:0,overlay,Pack(recipe,index,overlay%100),recipe.Version,coverage);
    }
}
