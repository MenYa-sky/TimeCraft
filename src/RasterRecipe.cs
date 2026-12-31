namespace TimeCraft;

// In memory the existing renderers consume current coverage. The immutable
// source and cumulative pose travel with each key through history and copies.
// On disk only the source planes and Mapping are needed.
internal static class RasterRecipe
{
    static int OriginalSize(EdgeSet? edge)
    {
        if(edge==null||edge.Width is <1 or >65535||edge.Height is <1 or >65535||
            (long)edge.Width*edge.Height>105_000_000)
            throw new InvalidDataException("缺少有效的原片蒙版尺寸");
        return edge.Width*edge.Height;
    }

    static byte[] Move(RasterPose pose,byte[] data,int w,int h,byte outside,CancellationToken ct,bool check=true)
    {
        ct.ThrowIfCancellationRequested();
        var moved=pose.Warp(data,w,h,outside,ct);
        if(check&&moved.AsSpan().IndexOfAnyExcept(outside)<0&&data.AsSpan().IndexOfAnyExcept(outside)>=0)
            throw new InvalidDataException("变换后有选区完全消失，请减小移动或缩放幅度");
        return moved;
    }

    internal static TimeSelection Render(TimeSelection key,RasterPose pose,EdgeSet? edge,CancellationToken ct,bool allowEmpty=false)
    {
        var source=key.Basis??key;
        if(pose.IsIdentity)return source with{Inverted=key.Inverted,Selection=key.Selection};
        var pixels=new byte[source.Width*source.Height];
        (source with{Inverted=false}).Read(pixels);
        var moved=Move(pose,pixels,source.Width,source.Height,0,ct,!allowEmpty&&source.Detail==null);
        var result=key with{Basis=source,Pose=pose,Packed=TimeSelection.Compress(moved),Detail=null};
        if(source.Detail is {} detail)
        {
            int size=OriginalSize(edge);
            var full=detail.Decode(size,edge!.Project(source,ct));
            var fine=Move(pose,full,edge.Width,edge.Height,0,ct,!allowEmpty);
            result=result with{Detail=EdgePlane.Encode(fine,edge.Project(result,ct),detail.Retouched)};
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal static GradientRepair Render(GradientRepair repair,RasterPose pose,EdgeSet? edge,CancellationToken ct,bool allowEmpty=false)
    {
        var source=repair.Basis??repair;
        if(pose.IsIdentity)return source;
        int size=OriginalSize(edge);
        EdgePlane Transform(EdgePlane plane,byte fill)
        {
            var moved=Move(pose,plane.Decode(size,null),edge!.Width,edge.Height,fill,ct,!allowEmpty);
            return EdgePlane.Encode(moved,null,plane.Retouched);
        }
        return new(Transform(source.Floor,0),Transform(source.Keep,255)){Basis=source,Pose=pose};
    }

    static GradeTrack[] Map(TimeKeys keys,Func<TimeSelection,TimeSelection> mask,Func<GradientRepair,GradientRepair> repair)=>
        keys.Grades!.Select(track=>track with{
            Masks=track.Masks is {} list?new(list.ToDictionary(k=>k.Key,k=>mask(k.Value))):null,
            Repair=track.Repair is {} fix?repair(fix):null
        }).ToArray();

    internal static bool HasPose(TimeKeys keys)=>keys.Grades?.Any(t=>t.Repair?.Pose!=null||
        t.Masks?.Values.Any(m=>m.Pose!=null)==true)==true;
    internal static bool HasMapping(TimeKeys keys)=>keys.Grades?.Any(t=>t?.Repair?.Mapping!=null||
        t?.Masks?.Values.Any(m=>m?.Mapping!=null)==true)==true;

    internal static TimeKeys Store(TimeKeys keys)=>keys with{Version=TimeKeys.MaskPoseVersion,
        Grades=Map(keys,m=>m.Basis is {} original?original with{Mapping=m.Pose,Selection=m.Selection,Inverted=m.Inverted}:m,
            r=>r.Basis is {} source?source with{Mapping=r.Pose}:r)};

    internal static TimeKeys Load(TimeKeys keys,TimeClip clip,CancellationToken ct)
    {
        if(!HasMapping(keys)||keys.Grades==null||!GradeTrack.Valid(keys.Grades,clip.Count))
            throw new InvalidDataException("缺少栅格蒙版或变换信息");
        static void Check(RasterPose? pose)
        {
            if(pose!=null&&(!pose.Valid||pose.IsIdentity))throw new InvalidDataException("栅格蒙版变换参数无效");
        }
        // Check the dimensions, original payloads, budgets and clip identity
        // before allocating any destination from the file.
        var plain=keys.WithGrades(Map(keys,m=>{Check(m.Mapping);return m with{Mapping=null};},
            r=>{Check(r.Mapping);return r with{Mapping=null};}));
        TimeKeys.Validate(plain,clip);
        ct.ThrowIfCancellationRequested();
        var restored=Map(keys,
            m=>m.Mapping is {} p?Render(m with{Mapping=null},p,keys.Edge,ct,allowEmpty:true):m,
            r=>r.Mapping is {} p?Render(r with{Mapping=null},p,keys.Edge,ct,allowEmpty:true):r);
        return TimeKeys.Validate(plain.WithGrades(restored),clip);
    }
}
