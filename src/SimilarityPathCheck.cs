using System.Collections;

namespace TimeCraft;

internal static class SimilarityPathCheck
{
    const double Radius = 110;

    internal static void Check(Action<bool, string> check)
    {
        TrackObservation[] truth = Enumerable.Range(0, 1200).Select(i => new TrackObservation(
            12 + i, .18 * i + 10 * Math.Sin(.016 * i), -.07 * i + 7 * (Math.Cos(.012 * i) - 1), 1,
            Math.Exp(.00013 * i + .027 * Math.Sin(.013 * i)), .21 * i + .9 * Math.Sin(.014 * i))).ToArray();
        TrackObservation[] observed = truth.Select((p, i) =>
        {
            double jitter = i is 0 or 1199 ? 0 : 1;
            return p with
            {
                Dx = p.Dx + jitter * .037 * (i % 5 - 2),
                Dy = p.Dy + jitter * .029 * (i % 7 - 3),
                Scale = p.Scale * Math.Exp(jitter * .00014 * (i % 7 - 3)),
                Degrees = Math.IEEERemainder(p.Degrees + jitter * .023 * (i % 5 - 2), 360)
            };
        }).ToArray();

        var path = SimilarityPath.Build(observed, Radius, default);
        check(path.Keys.Length < truth.Length / 4 && path.End == truth[^1].Frame
            && path.Bridged == 0 && path.Rejected == 0, "1200 帧相似运动稀疏压缩并保留完整有效范围");
        check(path.Keys[0] == truth[0] && PoseError(path.Keys[^1], truth[^1]) < 1e-9
            && path.Keys[^1].Scale == observed[^1].Scale && path.Keys[^1].Degrees > 180
            && path.Keys.Zip(path.Keys.Skip(1)).All(pair => Math.Abs(pair.First.Degrees - pair.Second.Degrees) < 180),
            "跨越 180° 时解包旋转，保留起始锚点和最终可靠姿态");

        var fitted = Errors(path, truth);
        double measurementRms = Math.Sqrt(observed.Zip(truth).Average(pair =>
            Math.Pow(PoseError(pair.First, pair.Second), 2)));
        check(fitted.Maximum < .5 && fitted.Rms < measurementRms && Errors(path, observed).Maximum <= .45000001,
            $"线性组键重建降噪，组外缘最大误差 {fitted.Maximum:F3} 像素");

        TrackObservation[] reverse = observed.Select(p => p with { Frame = 1700 - p.Frame }).ToArray();
        TrackObservation[] reverseTruth = truth.Select(p => p with { Frame = 1700 - p.Frame }).ToArray();
        var reversePath = SimilarityPath.Build(reverse, Radius, default);
        check(reversePath.End == reverse[^1].Frame && reversePath.Bridged == path.Bridged
            && reversePath.Rejected == path.Rejected
            && reversePath.Keys.Select(p => p with { Frame = 1700 - p.Frame }).SequenceEqual(path.Keys)
            && Math.Abs(Errors(reversePath, reverseTruth).Maximum - fitted.Maximum) < 1e-9,
            "倒向使用相同稳定及压缩路径，排序后的组关键帧保持同等误差");

        TrackObservation[] linear = Enumerable.Range(0, 160).Select(i =>
            new TrackObservation(i, .35 * i, -.17 * i, 1, Math.Exp(.001 * i), .26 * i)).ToArray();
        TrackObservation[] damaged = (TrackObservation[])linear.Clone();
        damaged[51] = damaged[51] with { Dx = damaged[51].Dx + 13 };
        damaged[62] = damaged[62] with { Scale = damaged[62].Scale * 1.07 };
        damaged[73] = damaged[73] with { Degrees = damaged[73].Degrees + 17 };
        for (int i = 90; i <= 92; i++) damaged[i] = damaged[i] with { Confidence = 0, Scale = double.NaN };
        for (int i = 156; i < damaged.Length; i++) damaged[i] = damaged[i] with { Confidence = 0 };
        var recovered = SimilarityPath.Build(damaged, Radius, default);
        check(recovered.Rejected == 3 && recovered.Bridged == 6 && recovered.End == 155
            && Errors(recovered, linear[..156]).Maximum < 1e-9,
            "剔除孤立位移、尺度和旋转突跳，补齐三帧遮挡并截断失配尾端");

        damaged[93] = damaged[93] with { Scale = 0 };
        var stopped = SimilarityPath.Build(damaged, Radius, default);
        check(stopped.End == 89 && stopped.Rejected == 3 && stopped.Bridged == 3
            && stopped.Keys[^1] == linear[89] && Errors(stopped, linear[..90]).Maximum < 1e-9,
            "四帧连续失配后停止，后续观测不跨长缺口续接");

        TrackObservation[] step = linear.Select(p => p.Frame < 80 ? p : p with
        {
            Dx = p.Dx + 13,
            Scale = p.Scale * 1.07,
            Degrees = p.Degrees + 17
        }).ToArray();
        var stepPath = SimilarityPath.Build(step, Radius, default);
        check(stepPath.Rejected == 0 && stepPath.End == step[^1].Frame
            && Errors(stepPath, step).Maximum <= .45000001, "连续观测支持的真实姿态变化得到保留");

        TrackObservation origin = new(0, 0, 0, 1);
        TrackObservation[] still = Enumerable.Range(0, 320).Select(i => i is 0 or 319
            ? origin with { Frame = i }
            : new TrackObservation(i, .027 * (i % 5 - 2), .031 * (i % 7 - 3), 1,
                Math.Exp(.00015 * (i % 5 - 2)), .021 * (i % 7 - 3))).ToArray();
        var stationary = SimilarityPath.Build(still, Radius, default);
        check(stationary.Keys.SequenceEqual(new[] { still[0], still[^1] }) && stationary.End == 319
            && stationary.Rejected == 0, "静止组的位移、缩放和角度微抖保持为固定姿态");
        still[^1] = still[^1] with { Dx = .08, Scale = 1.0001, Degrees = .015 };
        var held = SimilarityPath.Build(still, Radius, default);
        check(held.Keys.Length == 3 && held.Keys[1] == (origin with { Frame = 318 }) && held.Keys[^1] == still[^1],
            "静止段锁住中间姿态并保留有微小偏差的可靠末帧");

        var anchorOnly = SimilarityPath.Build([origin, new(1, 0, 0, 0)], Radius, default);
        check(anchorOnly.Keys.SequenceEqual(new[] { origin }) && anchorOnly.End == origin.Frame
            && anchorOnly.Bridged == 0 && anchorOnly.Rejected == 0, "失配方向只保留起始锚点");

        using var cancellation = new CancellationTokenSource();
        bool cancelled = false;
        try { SimilarityPath.Build(new CancelOnRead(observed, cancellation), Radius, cancellation.Token); }
        catch (OperationCanceledException ex) { cancelled = ex.CancellationToken == cancellation.Token; }
        check(cancelled && cancellation.IsCancellationRequested, "读取长相似轨迹途中响应取消");
    }

    static (double Maximum, double Rms) Errors(SimilarityPath path, TrackObservation[] reference)
    {
        const int width = 1280, height = 852;
        if (path.Keys[0].Frame != reference[0].Frame || path.Keys[^1].Frame != reference[^1].Frame)
            return (double.PositiveInfinity, double.PositiveInfinity);

        var keys = new SortedList<int, GroupPose>();
        foreach (TrackObservation p in path.Keys)
            keys.Add(p.Frame, new(.5 + p.Dx / width, .5 + p.Dy / height, p.Scale, Math.IEEERemainder(p.Degrees, 360)));
        var curves = new SortedList<int, MotionEase>();
        for (int i = 0; i < keys.Count - 1; i++)
            curves.Add(keys.Keys[i], MotionEase.Linear);
        var motion = new GroupMotion(.5, .5, width, height, keys) { Eases = curves };
        double maximum = 0, squares = 0;
        foreach (TrackObservation p in reference)
        {
            GroupPose rendered = motion.At(p.Frame, true);
            var recovered = new TrackObservation(p.Frame, (rendered.X - .5) * width, (rendered.Y - .5) * height,
                1, rendered.Scale, rendered.Degrees);
            double error = PoseError(recovered, p);
            maximum = Math.Max(maximum, error);
            squares += error * error;
        }
        return (maximum, Math.Sqrt(squares / reference.Length));
    }

    static double PoseError(TrackObservation actual, TrackObservation expected)
    {
        double a = actual.Degrees * Math.PI / 180, b = expected.Degrees * Math.PI / 180;
        double cos = actual.Scale * Math.Cos(a) - expected.Scale * Math.Cos(b);
        double sin = actual.Scale * Math.Sin(a) - expected.Scale * Math.Sin(b);
        return double.Hypot(actual.Dx - expected.Dx, actual.Dy - expected.Dy) + Radius * double.Hypot(cos, sin);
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
