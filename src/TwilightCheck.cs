using System;
using System.Diagnostics;
using System.Linq;

namespace TimeCraft;

internal static class TwilightCheck
{
    internal static void Run(Action<bool, string> check)
    {
        const int frames = 241;
        foreach (bool dawn in new[] { false, true })
        {
            var trend = new float[frames];
            var metered = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                double time = (double)i / (frames - 1);
                double curve = .15 * time + .85 * time * time * (3 - 2 * time);
                trend[i] = (float)(dawn ? -11 + 8.4 * curve : -2.6 - 8.4 * curve);
                metered[i] = trend[i] + (i % 2 == 0 ? .04f : -.04f) + .009f * (float)Math.Sin(i * 2.31);
            }

            var correction = Twilight.Fit(metered, new bool[frames], 18, 100);
            var result = Apply(metered, correction);
            double inputError = Rms(metered, trend);
            double outputError = Rms(result, trend);
            double rangeError = Math.Abs((result[^1] - result[0]) - (trend[^1] - trend[0]));
            string direction = dawn ? "夜转日" : "日转夜";
            check(outputError < .35 * inputError && rangeError < .03,
                $"{direction}：闪烁 RMS {inputError:F4} → {outputError:F4} EV，首末跨度误差 {rangeError:F4} EV");
            double endpointError = Math.Max(Math.Abs(result[0] - trend[0]), Math.Abs(result[^1] - trend[^1]));
            check(endpointError < .035, $"{direction}：首末偏差 ≤ {endpointError:F4} EV");

            // Counter-trend changes are typical when adjusting shutter speed
            // or ISO during a lighting transition.
            float directionOfExposure = dawn ? -1 : 1;
            (int Frame, float Jump)[] steps =
                [(52, directionOfExposure / 3), (115, 2 * directionOfExposure / 3), (188, -directionOfExposure / 3)];
            var stepped = trend.Select((value, i) =>
                value + steps.Where(step => i >= step.Frame).Sum(step => step.Jump) +
                .007f * (float)Math.Sin(i * 1.3)).ToArray();
            var candidates = Twilight.ExposureSteps(stepped);
            var eased = Apply(stepped, Twilight.Fit(stepped, new bool[frames], 12, 100));
            check(candidates.Count(value => value) == steps.Length && steps.All(step => candidates[step.Frame]),
                $"{direction}：识别 {candidates.Count(value => value)}/{steps.Length} 个相机曝光阶跃");
            double ratio = steps.Max(step => Math.Abs((eased[step.Frame] - eased[step.Frame - 1]) -
                (trend[step.Frame] - trend[step.Frame - 1])) / Math.Abs(step.Jump));
            double outsideRamps = Enumerable.Range(0, frames)
                .Where(i => steps.All(step => Math.Abs(step.Frame - i) > 14))
                .Max(i => Math.Abs(eased[i] - stepped[i]));
            check(ratio < .11 && outsideRamps < .016,
                $"{direction}：切换处剩余最大阶跃 {ratio:P1}，过渡外最大改动 {outsideRamps:F4} EV");
        }

        var closeSteps = Enumerable.Range(0, 90).Select(i =>
            -5f + (i >= 40 ? .32f : 0) + (i >= 44 ? .32f : 0)).ToArray();
        var closeEase = Apply(closeSteps, Twilight.Fit(closeSteps, new bool[closeSteps.Length], 10, 100));
        var changes = closeEase.Skip(1).Zip(closeEase).Select(pair => pair.First - pair.Second).ToArray();
        check(Twilight.ExposureSteps(closeSteps).Count(value => value) == 2 &&
            changes.Max() < .10f && changes.Min() >= -.00001f &&
            closeEase[0] == closeSteps[0] && closeEase[^1] == closeSteps[^1],
            $"四帧间隔同向曝光阶跃，过渡最大帧差 {changes.Max():F4} EV，首末无过冲");

        var fixedStep = Enumerable.Range(0, 30).Select(i => i < 15 ? -5f : -4.6f).ToArray();
        var shortEase = Apply(fixedStep, Twilight.Fit(fixedStep, new bool[fixedStep.Length], 2, 100));
        check(shortEase[15] - shortEase[14] < .20f &&
            shortEase.Skip(1).Zip(shortEase).All(pair => pair.First >= pair.Second),
            "最小半径使阶跃峰值减半且保持过渡单调");
        var quadratic = Enumerable.Range(0, 80).Select(i => -9 + .01f * i + .0009f * i * i).ToArray();
        float drift = Twilight.Fit(quadratic, new bool[quadratic.Length], 30, 100).Max(Math.Abs);
        check(drift < .00001f, $"清洁自然加速坡道最大改动 {drift:F7} EV");

        var noisy = Enumerable.Range(0, 300).Select(i => -5 + .012f * (float)Math.Sin(i * 1.98)).ToArray();
        var flat = Enumerable.Repeat(-5f, noisy.Length).ToArray();
        var denoised = Apply(noisy, Twilight.Fit(noisy, new bool[noisy.Length], 8, 100));
        check(Rms(denoised, flat) < .45 * Rms(noisy, flat) && !Twilight.ExposureSteps(noisy).Any(value => value),
            $"微弱噪声 RMS {Rms(noisy, flat):F4} → {Rms(denoised, flat):F4} EV，无误判曝光阶跃");

        var repeated = Enumerable.Range(0, 160).Select(i => -5 + (i % 2 == 0 ? .12f : -.12f)).ToArray();
        var periodic = Apply(repeated, Twilight.Fit(repeated, new bool[repeated.Length], 10, 100));
        check(Rms(periodic, Enumerable.Repeat(-5f, repeated.Length).ToArray()) < .032 &&
            !Twilight.ExposureSteps(repeated).Any(value => value), "交替曝光可以去闪且不会当作持续曝光阶跃");

        var scene = Enumerable.Range(0, 120).Select(i => -6 + .007f * i + (i >= 50 ? 2.4f : 0)).ToArray();
        var sceneCorrection = Twilight.Fit(scene, new bool[scene.Length], 16, 100);
        check(sceneCorrection.Max(Math.Abs) < .00001f && !Twilight.ExposureSteps(scene).Any(value => value),
            "2.4 EV 的真实突变保持原样");

        var rapid = Enumerable.Range(0, 120).Select(i => -7 + .30f * Math.Clamp(i - 45, 0, 5)).ToArray();
        var rapidResult = Apply(rapid, Twilight.Fit(rapid, new bool[rapid.Length], 18, 100));
        float rapidError = rapidResult.Zip(rapid).Max(pair => Math.Abs(pair.First - pair.Second));
        check(rapidError < .09f && !Twilight.ExposureSteps(rapid).Any(value => value),
            $"五帧快速场景变化最大改动 {rapidError:F4} EV");

        var flashes = Enumerable.Range(0, 120).Select(i => -7 + .015f * i).ToArray();
        flashes[37] += .48f;
        flashes[65] += 2.2f;
        flashes[86] -= .42f;
        flashes[87] -= .42f;
        var flashCorrection = Twilight.Fit(flashes, new bool[flashes.Length], 15, 100);
        float flashError = flashCorrection.Max(Math.Abs);
        check(flashError < .00001f && !Twilight.ExposureSteps(flashes).Any(value => value),
            $"一至两帧短闪、亮线和短遮挡最大改动 {flashError:F7} EV");

        var guarded = Enumerable.Range(0, 95).Select(i => -8 + i * .018f + (i % 2 == 0 ? .03f : -.03f)).ToArray();
        bool[] locked = new bool[guarded.Length];
        locked[40] = locked[41] = locked[42] = true;
        float[] original = Twilight.Fit(guarded, locked, 11, 100);
        guarded[40] = -16;
        guarded[41] = 2;
        guarded[42] = -1;
        float[] changed = Twilight.Fit(guarded, locked, 11, 100);
        check(original.SequenceEqual(changed) && changed[40] == 0 && changed[41] == 0 && changed[42] == 0,
            "受保护帧补偿为零，其强度不影响相邻帧");

        var strengths = Twilight.Fit(guarded, locked, 11, 50);
        check(strengths.Zip(changed).All(pair => pair.First == pair.Second * .5f) &&
            Twilight.Fit(guarded, locked, 11, 0).All(value => value == 0),
            "0%、50%、100% 强度一致缩放");

        check(Twilight.Fit([-5], [true], 2, 100).SequenceEqual(new[] { 0f }) &&
            Twilight.Fit([-5, -3], [false, false], 30, 100).All(value => value == 0) &&
            Twilight.Fit([-5, float.NaN, -8], [false, false, false], 2, 100).All(value => value == 0),
            "单帧、双帧与无有效测光帧安全处理");

        const int largeSize = 100_000;
        var large = new float[largeSize];
        var largeLocks = new bool[largeSize];
        for (int i = 0; i < largeSize; i++)
        {
            large[i] = -8 + 3 * (float)Math.Sin(i / 12_000d) + (i % 2 == 0 ? .031f : -.031f);
            largeLocks[i] = i % 1109 == 0;
        }
        large[500] = 2;
        large[501] = -16;
        var clock = Stopwatch.StartNew();
        var first = Twilight.Fit(large, largeLocks, 30, 100);
        clock.Stop();
        var second = Twilight.Fit(large, largeLocks, 30, 100);
        check(first.SequenceEqual(second) && first.All(value => value is >= -.5f and <= .5f) &&
            Enumerable.Range(0, largeSize).All(i => !largeLocks[i] || first[i] == 0),
            $"十万帧、最大半径、极值输入，运行 {clock.ElapsedMilliseconds} ms，补偿有界且两次一致");
    }

    static double Rms(float[] metered, float[] trend) =>
        Math.Sqrt(metered.Zip(trend).Average(pair => Math.Pow(pair.First - pair.Second, 2)));

    static float[] Apply(float[] levels, float[] correction) =>
        levels.Zip(correction).Select(pair => pair.First + pair.Second).ToArray();
}
