using System.Collections;

namespace TimeCraft;

internal static class StablePathCheck
{
    internal static void Check(Action<bool, string> check)
    {
        var line = Enumerable.Range(0, 1200).Select(i =>
        {
            double jitterX = i is 0 or 1199 ? 0 : .045 * (i % 5 - 2);
            double jitterY = i is 0 or 1199 ? 0 : .035 * (i % 7 - 3);
            return new TrackObservation(12 + i, .135 * i + jitterX, -.071 * i + jitterY, 1);
        }).ToArray();
        var longPath = StablePath.Build(line, default);
        check(longPath.Keys.Length <= 8 && longPath.Keys[0] == line[0] && longPath.Keys[^1] == line[^1]
            && longPath.End == line[^1].Frame && longPath.Bridged == 0 && longPath.Rejected == 0,
            "1200 帧轻微抖动的直线轨迹压缩后保留首末可靠帧");

        var curve = Enumerable.Range(0, 480).Select(i => new TrackObservation(i,
            12 * Math.Sin(i * .021) + .12 * (i % 3 - (i == 0 ? 0 : 1)),
            7 * (Math.Cos(i * .017) - 1) + .12 * (i % 4 - (i == 0 ? 0 : 1)), 1)).ToArray();
        var curvePath = StablePath.Build(curve, default);
        check(curvePath.Keys.Length < curve.Length / 3 && MaximumError(curvePath, curve) <= .56,
            "曲线稀疏重建对有效匹配的二维误差保持在 0.56 像素以内");

        var reverse = curve.Select(sample => sample with { Frame = 700 - sample.Frame }).ToArray();
        var reversePath = StablePath.Build(reverse, default);
        check(reversePath.End == reverse[^1].Frame && reversePath.Keys[0] == reverse[0]
            && reversePath.Keys[^1] == reverse[^1] && reversePath.Keys.Select(key => key with { Frame = 700 - key.Frame })
                .SequenceEqual(curvePath.Keys) && MaximumError(reversePath, reverse) <= .56,
            "逆向轨迹使用同一像素精度和关键帧压缩规则");

        var baseline = Enumerable.Range(0, 140).Select(i => new TrackObservation(i, .4 * i, -.2 * i, 1)).ToArray();
        var spike = (TrackObservation[])baseline.Clone();
        spike[90] = spike[90] with { Dx = 90, Dy = -50 };
        var spikePath = StablePath.Build(spike, default);
        check(spikePath.Rejected == 1 && spikePath.Bridged == 1 && MaximumError(spikePath, baseline) < 1e-9,
            "剔除单帧突跳并按可靠的两端恢复位移");

        var step = baseline.Select(sample => sample.Frame < 90 ? sample : sample with { Dx = sample.Dx + 12 }).ToArray();
        var stepPath = StablePath.Build(step, default);
        check(stepPath.Rejected == 0 && MaximumError(stepPath, step) <= .56,
            "后续匹配一致时保留持续的位置变化");

        var still = Enumerable.Range(0, 320).Select(i =>
            new TrackObservation(i, .052 * (i % 7 - (i == 0 ? 0 : 3)),
                .061 * (i % 5 - (i == 0 ? 0 : 2)), 1)).ToArray();
        var stillPath = StablePath.Build(still, default);
        check(stillPath.Keys.Length == 2 && stillPath.Keys.All(key => key.Dx == 0 && key.Dy == 0)
            && stillPath.End == 319, "静止目标的小幅匹配抖动归零并保留有效终点");

        var missing = (TrackObservation[])baseline.Clone();
        for (int i = 5; i <= 7; i++) missing[i] = missing[i] with { Dx = double.NaN, Confidence = 0 };
        for (int i = 136; i <= 139; i++) missing[i] = missing[i] with { Confidence = 0 };
        var shortGap = StablePath.Build(missing, default);
        check(shortGap.End == 135 && shortGap.Bridged == StablePath.MaxGap && shortGap.Rejected == 0
            && MaximumError(shortGap, baseline[..136]) < 1e-9, "插值补齐三帧内部缺口，失配尾端截止");

        missing[8] = missing[8] with { Confidence = 0 };
        var longGap = StablePath.Build(missing, default);
        check(longGap.End == 4 && longGap.Bridged == 0 && longGap.Keys[^1] == baseline[4],
            "四帧连续失配后截止，后续匹配不跨长缺口接续");

        var anchorOnly = StablePath.Build([baseline[0], baseline[1] with { Confidence = 0 }], default);
        check(anchorOnly.Keys.Length == 1 && anchorOnly.Keys[0] == baseline[0] && anchorOnly.End == 0
            && anchorOnly.Bridged == 0 && anchorOnly.Rejected == 0, "没有可靠匹配时仅返回跟踪锚点");

        using var cancellation = new CancellationTokenSource();
        var cancellable = new CancelOnRead(line, cancellation);
        bool cancelled = false;
        try { StablePath.Build(cancellable, cancellation.Token); }
        catch (OperationCanceledException ex) { cancelled = ex.CancellationToken == cancellation.Token; }
        check(cancelled && cancellation.IsCancellationRequested, "读取长轨迹途中响应跟踪取消");
    }

    static double MaximumError(StablePath path, TrackObservation[] observations)
    {
        if (path.Keys.Length < 2 || path.Keys[0].Frame != observations[0].Frame
            || path.Keys[^1].Frame != observations[^1].Frame)
            return double.PositiveInfinity;
        double direction = observations[^1].Frame > observations[0].Frame ? 1 : -1;
        double maximum = 0;
        int segment = 0;
        foreach (TrackObservation sample in observations)
        {
            while ((sample.Frame - (double)path.Keys[segment + 1].Frame) * direction > 0) segment++;
            TrackObservation from = path.Keys[segment], to = path.Keys[segment + 1];
            double t = (sample.Frame - (double)from.Frame) / (to.Frame - (double)from.Frame);
            double dx = from.Dx + (to.Dx - from.Dx) * t - sample.Dx;
            double dy = from.Dy + (to.Dy - from.Dy) * t - sample.Dy;
            maximum = Math.Max(maximum, Math.Sqrt(dx * dx + dy * dy));
        }
        return maximum;
    }

    sealed class CancelOnRead(TrackObservation[] observations, CancellationTokenSource cancellation)
        : IReadOnlyList<TrackObservation>
    {
        public int Count => observations.Length;

        public TrackObservation this[int index]
        {
            get
            {
                if (index == 64) cancellation.Cancel();
                return observations[index];
            }
        }

        public IEnumerator<TrackObservation> GetEnumerator() => ((IEnumerable<TrackObservation>)observations).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
