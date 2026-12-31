namespace TimeCraft;

internal sealed record TrackingQuality(int Frame, double Confidence, bool Warning, string Reason)
{
    const string Stable = "匹配稳定";
    const string Jump = "单帧运动突跳";

    internal static TrackingQuality[] Evaluate(TargetTrack track, GroupMotion motion)
    {
        int first = track.First, count = track.Last - first + 1;
        var result = new TrackingQuality[count];
        var measured = new Projection?[count];
        var applied = new Projection[count];
        var box = track.Box;
        bool wide = track.Mode == TargetMode.Wide;

        for (int i = 0; i < count; i++)
        {
            int frame = first + i;
            var pose = motion.At(frame, track.Smooth);
            if (wide)
                applied[i] = new(0, 0, 0, 0, track.FrameWarp(pose));
            else
            {
                var (x, y, scale, degrees) = track.Project(pose);
                applied[i] = Projection.Similarity(x, y, scale, degrees);
            }

            if (frame == track.Anchor)
            {
                measured[i] = Projection.Similarity(box.Cx, box.Cy, 1, 0);
                result[i] = new(frame, 1, false, "参考帧");
            }
            else if (track.Excluded.Contains(frame))
                result[i] = new(frame, .10, true, "异常匹配已剔除");
            else if (wide && track.Fits.TryGetValue(frame, out var fit))
            {
                var warp = new SkyWarp(fit.Map, track.Lens, (double)track.Width / track.Height,
                    SkyMap.Identity, SkyMap.Identity);
                measured[i] = new Projection(0, 0, 0, 0, warp);
                result[i] = WideQuality(frame, fit, track.Points.Length);
            }
            else if (!wide && track.Matches.TryGetValue(frame, out var hit))
            {
                measured[i] = Projection.Similarity(box.Cx + hit.Dx, box.Cy + hit.Dy, hit.Scale, hit.Degrees);
                result[i] = SimilarityQuality(frame, hit, track.Mode, track.Points.Length);
            }
            else
                result[i] = new(frame, .15, true, "缺少观测，已插补");
        }

        // A gradual drift may never trip the single-frame jump gate.
        for (int i = 0; i < count; i++)
        {
            if (first + i == track.Anchor || measured[i] is not { } raw || result[i].Warning) continue;
            double distance = 0;
            for (int j = 0; j < 9; j++)
            {
                double x = (j % 3 - 1) * box.Width * .4, y = (j / 3 - 1) * box.Height * .4;
                var a = raw.Point(x, y, track);
                var b = applied[i].Point(x, y, track);
                distance = Math.Max(distance, double.Hypot(a.X - b.X, a.Y - b.Y));
            }
            if (distance > (wide ? 3.5 : 2.5))
                result[i] = new(first + i, Math.Min(.30, result[i].Confidence), true, "轨迹偏离观测");
        }

        // Matchers and path smoothing can hide different errors. Check both,
        // using the box extent to expose an isolated turn or change of scale.
        double floor = wide ? 3.5 : 1.75;
        for (int i = 1; i < count - 1; i++)
        {
            if (first + i == track.Anchor || measured[i] is not { } current) continue;
            bool rawJump = measured[i - 1] is { } left && measured[i + 1] is { } right
                && HasJump(left, current, right, track, floor);
            if (rawJump || HasJump(applied[i - 1], applied[i], applied[i + 1], track, floor))
                result[i] = new(first + i, Math.Min(.20, result[i].Confidence), true, Jump);
        }
        return result;
    }

    static TrackingQuality SimilarityQuality(int frame, SimilarityHit hit, TargetMode mode, int points)
    {
        double confidence = Unit(hit.Confidence);
        if (mode == TargetMode.Translation)
        {
            bool low = confidence < .50;
            return new(frame, confidence, low, low ? "纹理匹配偏弱" : Stable);
        }

        bool stars = mode == TargetMode.Stars;
        double goodRms = stars ? .8 : .45, highRms = stars ? 3.5 : 1.15;
        double coverage = Unit(hit.Inliers / Math.Max(stars ? 8 : 6, points * .55));
        double residual = ResidualScore(hit.Rms, goodRms, highRms);
        double score = confidence * (.65 + .35 * coverage) * (.55 + .45 * residual);

        string? warning = null;
        if (hit.Inliers < Math.Max(stars ? 6 : 5, points * .23))
            warning = stars ? "匹配星点偏少" : "匹配特征点偏少";
        else if (residual < .30)
            warning = "拟合残差偏大";
        else if (confidence < (stars ? .38 : .35) || score < .32)
            warning = "匹配置信度偏低";
        return new(frame, score, warning != null, warning ?? Stable);
    }

    static TrackingQuality WideQuality(int frame, SkyFit fit, int points)
    {
        double coverage = Unit(fit.Inliers / Math.Max(24, points * .95));
        double regions = Unit(fit.Regions / 6.0);
        // Wide fits report in rectified coordinates and naturally have a
        // larger residual than a local texture fit.
        double residual = ResidualScore(fit.Rms, .15, 5.0);
        double score = .40 * coverage + .32 * regions + .28 * residual;

        string? warning = null;
        if (fit.Regions < 4)
            warning = "跨区匹配不足";
        else if (fit.Inliers < Math.Max(18, points * .18))
            warning = "匹配星点偏少";
        else if (residual < .30)
            warning = "拟合残差偏大";
        return new(frame, score, warning != null, warning ?? Stable);
    }

    static double Unit(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
    static double ResidualScore(double rms, double good, double high) => rms >= 0 && double.IsFinite(rms)
        ? 1 - Unit((rms - good) / (high - good)) : 0;

    readonly record struct Projection(double X, double Y, double A, double B, SkyWarp? Warp)
    {
        internal static Projection Similarity(double x, double y, double scale, double degrees)
        {
            var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
            return new(x, y, scale * cos, scale * sin, null);
        }

        internal (double X, double Y) Point(double x, double y, TargetTrack track)
        {
            if (Warp is { } warp)
            {
                var point = warp.Project((track.Box.Cx + x) / track.Width, (track.Box.Cy + y) / track.Height);
                return (point.X * track.Width, point.Y * track.Height);
            }
            return (X + A * x - B * y, Y + B * x + A * y);
        }
    }

    static bool HasJump(Projection left, Projection center, Projection right, TargetTrack track, double floor)
    {
        if (JumpAt(0, 0)) return true;
        if (track.Mode == TargetMode.Translation) return false;
        double x = track.Box.Width * .5, y = track.Box.Height * .5;
        return JumpAt(-x, -y) || JumpAt(x, -y) || JumpAt(-x, y) || JumpAt(x, y);

        bool JumpAt(double x, double y)
        {
            var a = left.Point(x, y, track);
            var b = center.Point(x, y, track);
            var c = right.Point(x, y, track);
            double speed = double.Hypot(c.X - a.X, c.Y - a.Y) * .5;
            double error = double.Hypot(b.X - (a.X + c.X) * .5, b.Y - (a.Y + c.Y) * .5);
            if (!(error > floor + .65 * speed)) return false;

            // A real speed change generally keeps at least one leg on the
            // overall path. Require both legs to depart from it.
            double incoming = double.Hypot(b.X - a.X, b.Y - a.Y);
            double outgoing = double.Hypot(c.X - b.X, c.Y - b.Y);
            return Math.Min(incoming, outgoing) > 1.35 * speed + .5 * floor;
        }
    }

    internal static void Check(Action<bool, string> check)
    {
        const int first = 10, count = 1200, last = first + count - 1, anchor = 610;
        const int gap = 240, rawJump = 350, previewJump = 440, excluded = 710, weak = 900, noisy = 950;
        var original = new GroupMotion(.5, .5, 1280, 852, new() { [anchor] = new(.5, .5, 1, 0) });
        double Offset(int frame) => (frame - anchor) * .1;
        GroupPose Pose(int frame) => new(.5 + (Offset(frame) + (frame == previewJump ? 12 : 0)) / original.Width, .5, 1, 0);
        var motion = original with
        {
            Keys = new()
            {
                [first] = Pose(first), [previewJump - 1] = Pose(previewJump - 1),
                [previewJump] = Pose(previewJump), [previewJump + 1] = Pose(previewJump + 1), [last] = Pose(last)
            }
        };

        foreach (TargetMode mode in Enum.GetValues<TargetMode>())
        {
            bool wide = mode == TargetMode.Wide;
            bool translation = mode == TargetMode.Translation;
            var track = new TargetTrack(anchor, new(200, 100, 320, 160), original.Width, original.Height,
                original, false, [new(first, 0, 0, 1), new(anchor, 0, 0, 1), new(last, 0, 0, 1)], 1, 1, first, last)
            {
                Mode = mode,
                Points = new (double X, double Y)[wide ? 240 : 20],
                Excluded = [excluded]
            };
            for (int frame = first; frame <= last; frame++)
            {
                if (frame is gap or anchor) continue;
                double dx = Offset(frame) + (frame == rawJump ? 14 : 0);
                if (wide)
                    track.Fits[frame] = new(SkyMap.Identity with { C = dx / original.Width },
                        160, frame == weak ? 3 : 8, frame == noisy ? 4.8 : 2.9);
                else
                    track.Matches[frame] = new(dx, 0, 1, 0, frame == weak ? .24 : .92,
                        translation ? 1 : frame == weak ? 4 : 18, frame == noisy ? 4.8 : .25);
            }
            var quality = Evaluate(track, motion);
            TrackingQuality At(int frame) => quality[frame - first];
            check(quality.Length == count && quality[0].Frame == first && quality[^1].Frame == last &&
                quality.All(value => value.Confidence is >= 0 and <= 1) &&
                At(anchor) is { Confidence: 1, Warning: false } &&
                !At(first).Warning && !At(last).Warning, $"{mode} 质量覆盖 1200 帧及双向参考帧");
            check(At(gap).Warning && At(gap).Reason.Contains("插补") &&
                At(excluded).Warning && At(excluded).Reason.Contains("剔除") && At(weak).Warning &&
                At(weak).Confidence < At(weak - 1).Confidence &&
                (translation ? !At(noisy).Warning : At(noisy).Warning && At(noisy).Reason.Contains("残差")),
                $"{mode} 标注插补、自动排除和弱匹配");
            check(At(rawJump).Reason == Jump && At(previewJump).Reason == Jump &&
                !At(rawJump - 1).Warning && !At(rawJump + 1).Warning &&
                !At(previewJump - 1).Warning && !At(previewJump + 1).Warning,
                $"{mode} 标注单帧假位移并保留两侧稳定帧");
        }
    }
}
