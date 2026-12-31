using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed partial record TrackingArchive
{
    internal readonly record struct Position([property: JsonRequired] double X, [property: JsonRequired] double Y)
    {
        internal (double X, double Y) Coordinates => (X, Y);
        internal bool Finite => double.IsFinite(X) && double.IsFinite(Y);
    }

    [JsonRequired] public required string Sequence { get; init; }
    [JsonRequired] public required int Count { get; init; }
    [JsonRequired] public required int Anchor { get; init; }
    [JsonRequired] public required TargetMode Mode { get; init; }
    [JsonRequired] public required TargetBox Box { get; init; }
    [JsonRequired] public required int Width { get; init; }
    [JsonRequired] public required int Height { get; init; }
    [JsonRequired] public required bool Smooth { get; init; }
    [JsonRequired] public required GroupMotion Original { get; init; }
    [JsonRequired] public required TrackObservation[] Samples { get; init; }
    [JsonRequired] public required int RequestedFirst { get; init; }
    [JsonRequired] public required int RequestedLast { get; init; }
    [JsonRequired] public required int Rejected { get; init; }
    [JsonRequired] public required int Bridged { get; init; }
    [JsonRequired] public required int Recovered { get; init; }
    [JsonRequired] public required double Lens { get; init; }
    [JsonRequired] public required int[] Excluded { get; init; }
    [JsonRequired] public required Position[] Points { get; init; }
    [JsonRequired] public required Dictionary<int, SimilarityHit> Matches { get; init; }
    [JsonRequired] public required Dictionary<int, SkyFit> Fits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public GroupMotion? WideKeys { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public GroupMotion? Refined { get; init; }

    [JsonRequired] public required Dictionary<int, Position> Fixes { get; init; }
    [JsonRequired] public required TrackingQuality[] Quality { get; init; }
    [JsonRequired] public required int First { get; init; }
    [JsonRequired] public required int Last { get; init; }
    [JsonRequired] public required int Showing { get; init; }

    internal static TrackingArchive Capture(TargetTrack track, IReadOnlyDictionary<int, (double X, double Y)> fixes,
        TrackingQuality[] quality, int first, int last, int showing, int count, string sequence) => new()
    {
        Sequence = sequence, Count = count, Anchor = track.Anchor, Mode = track.Mode, Box = track.Box,
        Width = track.Width, Height = track.Height, Smooth = track.Smooth, Original = Snapshot(track.Original),
        Samples = [.. track.Samples], RequestedFirst = track.RequestedFirst, RequestedLast = track.RequestedLast,
        Rejected = track.Rejected, Bridged = track.Bridged, Recovered = track.Recovered, Lens = track.Lens,
        Excluded = track.Excluded.Order().ToArray(), Points = track.Points.Select(p => new Position(p.X, p.Y)).ToArray(),
        Matches = new(track.Matches), Fits = new(track.Fits),
        WideKeys = track.WideKeys is { } wide ? Snapshot(wide) : null,
        Refined = track.Refined is { } refined ? Snapshot(refined) : null,
        Fixes = fixes.ToDictionary(p => p.Key, p => new Position(p.Value.X, p.Value.Y)),
        Quality = [.. quality], First = first, Last = last, Showing = showing
    };

    // Start from the motion values so a group's own review cannot be nested in this snapshot.
    static GroupMotion Snapshot(GroupMotion motion) =>
        new(motion.PivotX, motion.PivotY, motion.Width, motion.Height, motion.Keys) { Eases = motion.Eases };

    internal (TargetTrack Track, Dictionary<int, (double X, double Y)> Fixes, TrackingQuality[] Quality,
        int First, int Last, int Showing) Restore(GroupMotion applied, int count, string sequence)
    {
        if (count < 2 || Count != count || string.IsNullOrWhiteSpace(Sequence) ||
            !string.Equals(Sequence, sequence, StringComparison.Ordinal))
            throw new InvalidDataException("跟踪复核存档与当前图像序列不符");

        if (!Enum.IsDefined(Mode) || Width <= 0 || Height <= 0 || !Box.Allowed(Mode) ||
            Box.X < 0 || Box.X > Width || Box.Y < 0 || Box.Y > Height ||
            Box.Width > Width - Box.X || Box.Height > Height - Box.Y ||
            !ValidMotion(Original, true) || !ValidMotion(applied) ||
            (WideKeys != null && !ValidMotion(WideKeys)) || (Refined != null && !ValidMotion(Refined)))
            throw new InvalidDataException("跟踪参考画幅、选框或组动画无效");

        if (RequestedFirst < 0 || RequestedLast >= count || RequestedFirst > Anchor || Anchor > RequestedLast ||
            Samples is not { Length: >= 2 } || Samples[0].Frame < RequestedFirst || Samples[^1].Frame > RequestedLast ||
            Bridged < 0 || Bridged >= count || Rejected < 0 || Rejected >= count || Recovered < 0 || Recovered >= count)
            throw new InvalidDataException("跟踪采样区间无效");
        int start = Samples[0].Frame, end = Samples[^1].Frame, previous = -1;
        bool hasAnchor = false;
        foreach (var sample in Samples)
        {
            if (sample.Frame <= previous || !ValidOffset(sample.Dx, sample.Dy, sample.Scale, sample.Degrees) ||
                sample.Confidence is not (>= 0 and <= 1))
                throw new InvalidDataException("跟踪采样数据无效");
            if (sample.Frame == Anchor)
                hasAnchor = sample is { Dx: 0, Dy: 0, Scale: 1, Degrees: 0, Confidence: 1 };
            previous = sample.Frame;
        }
        if (!hasAnchor || First < start || Last > end || First > Last || Showing < start || Showing > end)
            throw new InvalidDataException("跟踪参考帧或复核区间无效");

        if (Excluded == null || Points == null || Matches == null || Fits == null ||
            Excluded.Any(f => !Requested(f)) || Excluded.Distinct().Count() != Excluded.Length ||
            Points.Any(p => !p.Finite || p.X < Box.X || p.X > Box.X + Box.Width ||
                p.Y < Box.Y || p.Y > Box.Y + Box.Height) ||
            Matches.Any(p => !Requested(p.Key) || !ValidMatch(p.Value)) ||
            Fits.Any(p => !Requested(p.Key) || p.Key == Anchor || !ValidFit(p.Value)))
            throw new InvalidDataException("跟踪原始检测或拟合数据无效");

        if (Mode == TargetMode.Wide)
        {
            if (WideKeys == null || Lens is not (>= -2.6 and <= 0) || Matches.Count != 0 ||
                WideKeys.At(start, false).Warp == null || WideKeys.At(end, false).Warp == null ||
                WideKeys.At(Anchor, false).Warp == null || (Refined != null && !WideKeys.Same(Refined)))
                throw new InvalidDataException("广域星空轨迹或镜头参数无效");
        }
        else if (WideKeys != null || Lens != 0 || Recovered != 0 || Fits.Count != 0)
            throw new InvalidDataException("跟踪方式与原始观测不符");

        if (Fixes == null || Fixes.Any(p => p.Key < start || p.Key > end || p.Key == Anchor || !p.Value.Finite))
            throw new InvalidDataException("人工锚点无效");
        if (Quality == null || Quality.Length != end - start + 1)
            throw new InvalidDataException("跟踪置信度未覆盖可靠跟踪区间");

        var track = new TargetTrack(Anchor, Box, Width, Height, Snapshot(Original), Smooth, [.. Samples],
            Bridged, Rejected, RequestedFirst, RequestedLast)
        {
            Mode = Mode, Lens = Lens, Recovered = Recovered, Excluded = new(Excluded),
            Points = Points.Select(p => p.Coordinates).ToArray(), Matches = new(Matches), Fits = new(Fits),
            WideKeys = WideKeys is { } wide ? Snapshot(wide) : null,
            Refined = Refined is { } refined ? Snapshot(refined) : null
        };
        var fixes = Fixes.ToDictionary(p => p.Key, p => p.Value.Coordinates);
        var composed = track.Compose(fixes);
        if (!composed.Same(applied))
            throw new InvalidDataException("跟踪复核存档与已应用的组动画不符");

        // Compare against the numeric observations without rereading any frames.
        var expected = TrackingQuality.Evaluate(track, composed);
        for (int i = 0; i < expected.Length; i++)
        {
            var saved = Quality[i];
            var current = expected[i];
            if (saved == null || saved.Frame != current.Frame || saved.Confidence is not (>= 0 and <= 1) ||
                Math.Abs(saved.Confidence - current.Confidence) > 1e-12 ||
                saved.Warning != current.Warning || saved.Reason != current.Reason)
                throw new InvalidDataException("跟踪置信度或预警与保存的观测不符");
        }
        return (track, fixes, [.. Quality], First, Last, Showing);

        bool Requested(int frame) => frame >= RequestedFirst && frame <= RequestedLast;

        bool ValidMotion(GroupMotion? motion, bool allowEmpty = false) =>
            motion != null && motion.Width == Width && motion.Height == Height &&
            motion.PivotX is >= 0 and <= 1 && motion.PivotY is >= 0 and <= 1 &&
            (ReferenceEquals(motion, Original) || (motion.PivotX == Original.PivotX && motion.PivotY == Original.PivotY)) &&
            (motion.Frames.Count == 0 ? allowEmpty && !motion.HasEasing : motion.Valid(count)) &&
            motion.Keys.Values.All(p => p.Warp == null || double.IsFinite(p.Warp.Aspect) && p.Warp.Aspect > 0);
    }

    static bool ValidOffset(double dx, double dy, double scale, double degrees) =>
        double.IsFinite(dx) && double.IsFinite(dy) && double.IsFinite(scale) && scale > 0 && double.IsFinite(degrees);

    static bool ValidMatch(SimilarityHit hit) => ValidOffset(hit.Dx, hit.Dy, hit.Scale, hit.Degrees) &&
        hit.Confidence is > 0 and <= 1 && hit.Inliers > 0 && double.IsFinite(hit.Rms) && hit.Rms >= 0;

    static bool ValidFit(SkyFit? fit) => fit is { Inliers: >= 12, Regions: >= 3 } && fit.Regions <= fit.Inliers / 3 &&
        double.IsFinite(fit.Rms) && fit.Rms >= 0 && fit.Map.Valid && fit.Map.Inverse().Valid;
}
