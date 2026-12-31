using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed record GroupPose(
    [property: JsonRequired] double X, [property: JsonRequired] double Y,
    [property: JsonRequired] double Scale, [property: JsonRequired] double Degrees)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SkyWarp? Warp {get;init;}
    internal bool Valid => (Warp==null||Warp.Valid&&Warp.Inverse().Valid) && X is >= 0 and <= 1 && Y is >= 0 and <= 1
        && Scale is >= .1 and <= 8 && Degrees is >= -180 and <= 180;
}

// The fixed pivot and image dimensions refer to the unanimated member masks.
internal sealed record GroupMotion(
    [property: JsonRequired] double PivotX, [property: JsonRequired] double PivotY,
    [property: JsonRequired] int Width, [property: JsonRequired] int Height,
    SortedList<int, GroupPose> Keys)
{
    // Review is attached once per group by TimeKeys. Never recursively
    // serialize the archived motion or feed diagnostics to the renderer.
    [JsonIgnore]
    internal SavedTracking? Review {get;init;}

    readonly SortedList<int, GroupPose> poses = Keys == null ? new() : new(Keys);
    readonly SortedList<int, MotionEase>? eases;

    // Store and expose copies so concurrent render snapshots can share a motion.
    [JsonRequired]
    public SortedList<int, GroupPose> Keys
    {
        get => new(poses);
        init => poses = value == null ? new() : new(value);
    }

    // A curve belongs to its source key, including after that key moves to the end.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SortedList<int, MotionEase>? Eases
    {
        get => eases == null ? null : new(eases);
        init => eases = value is { Count: > 0 } ? new(value) : null;
    }

    internal IList<int> Frames => poses.Keys;
    internal bool HasProjection=>poses.Values.Any(p=>p?.Warp!=null);
    internal bool HasEasing => eases != null;

    internal MotionEase? EaseAt(int start) =>
        eases != null && eases.TryGetValue(start, out var ease) ? ease : null;

    internal SkyMap Affine(GroupPose pose)
    {
        var delta=new MaskTransform(PivotX,PivotY,pose.X-PivotX,pose.Y-PivotY,pose.Scale,pose.Degrees);
        return RasterPose.Identity.Then(delta,Width,Height).Matrix;
    }
    internal SkyWarp Placement(GroupPose pose)=>pose.Warp?.Then(Affine(pose))??SkyWarp.Plain(Affine(pose));
    internal RasterPose Map(int frame,bool smooth)=>Compose(null,frame,smooth);
    internal RasterPose Compose(RasterPose? prior,int frame,bool smooth)
    {
        var pose=At(frame,smooth);
        if(pose.Warp==null)return (prior??RasterPose.Identity).Then(TransformAt(frame,smooth),Width,Height);
        var m=Placement(pose);
        if(!m.Valid)throw new InvalidDataException("蒙版投影超出有效范围");
        if(prior==null||prior.IsIdentity)return RasterPose.Identity with{Optical=m};
        return RasterPose.Identity with{Optical=m,First=prior.Optical??SkyWarp.Plain(prior.Matrix)};
    }

    internal GroupPose At(int frame, bool smooth)
    {
        if (poses.Count == 0)
            return new(PivotX, PivotY, 1, 0);

        int lo = 0, hi = poses.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (poses.Keys[mid] < frame)
                lo = mid + 1;
            else
                hi = mid;
        }

        if (lo == poses.Count)
            return poses.Values[^1];
        if (lo == 0 || poses.Keys[lo] == frame)
            return poses.Values[lo];

        int first = poses.Keys[lo - 1], last = poses.Keys[lo];
        double t = (frame - (double)first) / (last - (double)first);
        if (EaseAt(first) is { } ease)
            t = ease.Map(t);
        else if (smooth)
            t = t * t * (3 - 2 * t);

        GroupPose a = poses.Values[lo - 1], b = poses.Values[lo];
        static double Lerp(double from, double to, double t) =>
            Math.Clamp(from + (to - from) * t, Math.Min(from, to), Math.Max(from, to));
        double scale = a.Scale == b.Scale ? a.Scale : Math.Clamp(
            Math.Exp(Lerp(Math.Log(a.Scale), Math.Log(b.Scale), t)),
            Math.Min(a.Scale, b.Scale), Math.Max(a.Scale, b.Scale));
        double turn = Math.IEEERemainder(b.Degrees - a.Degrees, 360);
        return new(Lerp(a.X, b.X, t), Lerp(a.Y, b.Y, t), scale,
            Math.IEEERemainder(a.Degrees + turn * t, 360)){Warp=SkyWarp.Blend(a.Warp,b.Warp,t)};
    }

    internal MaskTransform TransformAt(int frame, bool smooth)
    {
        var pose = At(frame, smooth);
        return new(PivotX, PivotY, pose.X - PivotX, pose.Y - PivotY, pose.Scale, pose.Degrees);
    }

    internal GroupMotion Set(int frame, GroupPose value)
    {
        if (frame < 0 || value?.Valid != true)
            throw new InvalidDataException("蒙版组关键帧或变换参数无效");
        if (poses.TryGetValue(frame, out var current) && current == value)
            return this;
        var next = Keys;
        next[frame] = value;
        return this with { Keys = next };
    }

    internal GroupMotion WithEase(int start, MotionEase? ease)
    {
        if (!poses.ContainsKey(start) || ease is { Valid: false })
            throw new InvalidDataException("蒙版组关键帧或缓动参数无效");
        if (EaseAt(start) == ease)
            return this;

        var next = Eases ?? new();
        if (ease == null)
            next.Remove(start);
        else
            next[start] = ease;
        return this with { Eases = next };
    }

    internal GroupMotion Relocate(int from, int to, bool copy)
    {
        if (to < 0 || !poses.TryGetValue(from, out var pose))
            throw new InvalidDataException("蒙版组关键帧无效");
        if (from == to && !copy)
            return this;
        if (poses.ContainsKey(to))
            throw new InvalidDataException("目标帧已有蒙版组关键帧");

        var next = Keys;
        var curves = Eases;
        if (!copy)
        {
            next.Remove(from);
            curves?.Remove(from);
        }
        next.Add(to, pose);
        if (EaseAt(from) is { } ease)
            curves![to] = ease;
        return this with { Keys = next, Eases = curves };
    }

    internal GroupMotion? Remove(int frame)
    {
        if (!poses.ContainsKey(frame))
            return this;
        if (poses.Count == 1)
            return null;
        var next = Keys;
        next.Remove(frame);
        var curves = Eases;
        curves?.Remove(frame);
        return this with { Keys = next, Eases = curves };
    }

    internal GroupMotion Copy() => this with { };

    internal bool Valid(int count) => Width > 0 && Height > 0
        && PivotX is >= 0 and <= 1 && PivotY is >= 0 and <= 1
        && poses.Count > 0 && poses.Count <= count
        && poses.All(key => key.Key >= 0 && key.Key < count && key.Value?.Valid == true)
        && (eases == null || eases.All(curve => poses.ContainsKey(curve.Key) && curve.Value?.Valid == true));

    internal bool Same(GroupMotion? other) => ReferenceEquals(this, other)
        || other != null && PivotX == other.PivotX && PivotY == other.PivotY
        && Width == other.Width && Height == other.Height && poses.SequenceEqual(other.poses)
        && (eases == null ? other.eases == null : other.eases != null && eases.SequenceEqual(other.eases));

    internal GroupPose Change(int frame, bool smooth, MaskTransform delta)
    {
        if (Width < 1 || Height < 1 || delta.X is not (>= 0 and <= 1) || delta.Y is not (>= 0 and <= 1)
            || !double.IsFinite(delta.Dx) || !double.IsFinite(delta.Dy)
            || !double.IsFinite(delta.Scale) || delta.Scale <= 0 || !double.IsFinite(delta.Degrees))
            throw new InvalidDataException("蒙版组变换参数无效");

        var current = At(frame, smooth);
        double aspect = (double)Width / Height;
        double angle = Math.IEEERemainder(delta.Degrees, 360);
        var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
        double dx = current.X - delta.X, dy = current.Y - delta.Y;
        // Compose around the drag pivot with the same pixel-space rotation as RasterPose.
        double x = current.X + delta.Dx + (delta.Scale * cos - 1) * dx - delta.Scale * sin * dy / aspect;
        double y = current.Y + delta.Dy + (delta.Scale * cos - 1) * dy + delta.Scale * sin * dx * aspect;
        var pose = new GroupPose(x, y, current.Scale * delta.Scale,
            Math.IEEERemainder(current.Degrees + angle, 360)){Warp=current.Warp};
        if (!pose.Valid)
            throw new InvalidDataException("蒙版组位置或缩放超出范围");
        return pose;
    }
}
