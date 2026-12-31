namespace TimeCraft;

internal static class WideRefit
{
    internal static async Task<Dictionary<int, SkyFit>> Measure(TargetTrack track, StarField reference,
        Func<int, Task<StarField>> read, int first, int last, Action<int, int, int> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (first < 0 || last < first) throw new ArgumentOutOfRangeException(nameof(first), "重跟踪区间无效");
        if (track.WideKeys is not { } path || reference.Width != track.Width || reference.Height != track.Height)
            throw new InvalidDataException("缺少原广域星空轨迹或参考画幅发生变化");

        var fits = new Dictionary<int, SkyFit>();
        int count = checked(last - first + 1);
        int total = count - (track.Anchor >= first && track.Anchor <= last ? 1 : 0);
        if (total == 0) return fits;

        var matcher = new WideMatcher(reference, track.Box, track.Lens);
        int done = 0;
        for (int offset = 0; offset < count; offset++)
        {
            ct.ThrowIfCancellationRequested();
            int frame = first + offset;
            if (frame == track.Anchor) continue;
            if (path.At(frame, false).Warp is { } prior)
            {
                var field = await read(frame).ConfigureAwait(false);
                if (matcher.Refit(field, prior.Map, ct) is { } fit)
                    fits.Add(frame, fit);
            }
            progress(++done, total, frame);
        }
        ct.ThrowIfCancellationRequested();
        return fits;
    }

    internal static void Check(Action<bool, string> check)
    {
        const int width = 1620, height = 1080, anchor = 400;
        const double lens = -1.65;
        const double aspect = (double)width / height;
        var box = new TargetBox(340, 170, 920, 420);
        var random = new Random(3908);
        var stars = Enumerable.Range(0, 900)
            .Select(_ => new Star(width * random.NextDouble(), height * random.NextDouble(), 25 + 250 * random.NextDouble()))
            .ToArray();
        var reference = new StarField(width, height, stars);

        static SkyMap Prediction(int frame)
        {
            double t = frame - anchor;
            return new(1 + .000055 * t, .00004 * t, .00019 * t, -.000025 * t,
                1 - .000014 * t, .00010 * t, .000036 * t, -.000030 * t);
        }

        static SkyMap Truth(int frame)
        {
            var prediction = Prediction(frame);
            if (frame is < 801 or > 804) return prediction;
            return prediction.Then(new SkyMap(1, 0, 33d / width, 0, 1, -24d / height, 0, 0));
        }

        var original = new GroupMotion(.47, .39, width, height, new() { [anchor] = new(.51, .41, 1.12, 7) });
        var start = original.At(anchor, true);
        var pre = original.Placement(start).Flat;
        GroupPose Pose(int frame) => new SkyWarp(Prediction(frame), lens, aspect, pre, SkyMap.Identity).Pose(original);
        var keys = new SortedList<int, GroupPose> { [0] = Pose(0), [anchor] = Pose(anchor), [850] = Pose(850) };
        var motion = original with { Keys = keys };
        var track = new TargetTrack(anchor, box, width, height, original, true,
            [new(0, 0, 0, 1), new(anchor, 0, 0, 1), new(850, 0, 0, 1)], 0, 0, 0, 850)
        {
            Mode = TargetMode.Wide, WideKeys = motion, Lens = lens,
            Fits = new() { [800] = new(Prediction(800), 30, 4, 1) }
        };

        var reads = new List<int>();
        Task<StarField> Read(int frame)
        {
            reads.Add(frame);
            var map = Truth(frame);
            if (frame == 802) return Task.FromResult(reference with { Stars = [] });
            if (frame == 803)
            {
                var clutter = Enumerable.Range(0, 280)
                    .Select(_ => new Star(width * random.NextDouble(), height * random.NextDouble(), 25 + 250 * random.NextDouble()))
                    .ToArray();
                return Task.FromResult(reference with { Stars = clutter });
            }

            var detections = new List<Star>();
            for (int i = 0; i < stars.Length; i++)
            {
                var star = stars[i];
                if ((i + frame) % 11 == 0 || frame == 804 && star.X < box.Cx && star.Y < box.Cy) continue;
                var p = SkyLens.Project(map, star.X / width, star.Y / height, lens, aspect);
                double x = p.X * width + .16 * (random.NextDouble() - .5);
                double y = p.Y * height + .16 * (random.NextDouble() - .5);
                if (x >= 0 && x < width && y >= 0 && y < height)
                    detections.Add(new(x, y, .82 * star.Flux));
            }
            return Task.FromResult(reference with { Stars = detections.ToArray() });
        }

        var progress = new List<(int Done, int Total, int Frame)>();
        void Progress(int done, int total, int frame) => progress.Add((done, total, frame));
        var hits = Measure(track, reference, Read, 800, 805, Progress, default).GetAwaiter().GetResult();
        check(reads.SequenceEqual(Enumerable.Range(800, 6)) &&
            progress.SequenceEqual(Enumerable.Range(800, 6).Select(i => (i - 799, 6, i))),
            "广域重跟踪只读闭区间，失配帧仍计入进度");
        check(hits.Keys.Order().SequenceEqual(new[] { 800, 801, 804, 805 }),
            "广域重跟踪跳过空星场与杂点帧，恢复漂移和局部遮挡后的可见帧");

        double Error(int frame, SkyMap map)
        {
            double worst = 0;
            for (int n = 0; n < 9; n++)
            {
                double x = (box.X + box.Width * (n % 3) * .5) / width;
                double y = (box.Y + box.Height * (n / 3) * .5) / height;
                var a = SkyLens.Project(map, x, y, lens, aspect);
                var b = SkyLens.Project(Truth(frame), x, y, lens, aspect);
                worst = Math.Max(worst, double.Hypot((a.X - b.X) * width, (a.Y - b.Y) * height));
            }
            return worst;
        }
        double error = hits.Count == 0 ? double.PositiveInfinity : hits.Max(p => Error(p.Key, p.Value.Map));
        check(hits.Count == 4 && error < .6,
            $"广域重跟踪相对原参考帧的九点最大误差 {error:F3} 像素");
        reads.Clear();
        progress.Clear();
        hits = Measure(track, reference, Read, anchor - 1, anchor + 1, Progress, default).GetAwaiter().GetResult();
        check(reads.SequenceEqual(new[] { anchor - 1, anchor + 1 }) && hits.Count == 2 &&
            progress.SequenceEqual(new[] { (1, 2, anchor - 1), (2, 2, anchor + 1) }),
            "广域重跟踪保留原参考帧，报告两侧非参考帧进度");
        check(track.Fits.Count == 1 && track.Fits[800].Map == Prediction(800) && motion.Keys.SequenceEqual(keys),
            "广域重跟踪保留原轨迹和拟合记录");

        using var cancel = new CancellationTokenSource();
        reads.Clear();
        bool cancelled = false;
        try
        {
            Task<StarField> Stop(int frame)
            {
                cancel.Cancel();
                return Read(frame);
            }
            Measure(track, reference, Stop, 800, 805, Progress, cancel.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException cancellation) when (cancellation.CancellationToken == cancel.Token) { cancelled = true; }
        check(cancelled && reads.SequenceEqual(new[] { 800 }), "广域重跟踪在读取中取消后停止处理后续帧");
    }
}
