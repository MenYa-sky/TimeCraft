namespace TimeCraft;

internal static class MotionCoverageCheck
{
    internal static void Check(Action<bool, string> check)
    {
        CheckPairAndSeek(check);
        CheckComposition(check);
        CheckOriginal(check);
    }

    static TimeSelection Selection(int w, int h, byte[] pixels) =>
        new(w, h, new()) { Packed = TimeSelection.Compress(pixels) };

    static GradeTrack Track(int kind, int parent, SortedList<int, TimeSelection>? masks = null) =>
        new(Guid.NewGuid(), parent, kind, new() { [0] = GradePoint.Neutral }, Masks: masks) { Group = "运动组" };

    static GroupMotion Move(int w, int h, double dx, int last = 8) =>
        new(.5, .5, w, h, new() { [0] = new(.5, .5, 1, 0), [last] = new(.5 + dx, .5, 1, 0) });

    static ReadOnlySpan<byte> Plane(TimeCoverage coverage, int index) =>
        coverage.Planes.AsSpan(index * coverage.Width * coverage.Height, coverage.Width * coverage.Height);

    static byte[] Line(int w, int h, int x, byte value = 255)
    {
        var result = new byte[w * h];
        for (int y = 2; y < h - 2; y++)
            result[y * w + x] = value;
        return result;
    }

    static void CheckPairAndSeek(Action<bool, string> check)
    {
        const int w = 64, h = 20;
        var left = Selection(w, h, Line(w, h, 20));
        var right = Selection(w, h, Line(w, h, 42, 200));
        var track = Track(3, 0, new() { [0] = left, [8] = right }) with { Motion = Move(w, h, 8.0 / w) };
        var keys = TimeKeys.Create("motion-proxy").WithGrades([track]) with { Smooth = false };

        using var held = TimeCoverage.At(keys, 2);
        using var forward = TimeCoverage.At(keys, 6);
        using var rewind = TimeCoverage.At(keys, 2);
        check(held.Mix[0] == .25f && forward.Mix[0] == .75f
            && Plane(held, 0).SequenceEqual(Line(w, h, 22)) && Plane(held, 1).SequenceEqual(Line(w, h, 44, 200))
            && Plane(forward, 0).SequenceEqual(Line(w, h, 26)) && Plane(forward, 1).SequenceEqual(Line(w, h, 48, 200)),
            "组运动对局部选区两端同帧采样并保留原混合比例，重叠读取保留原覆盖");
        check(!ReferenceEquals(held.Planes, forward.Planes) && held.Planes.AsSpan().SequenceEqual(rewind.Planes),
            "反向跳帧能复现相同覆盖");

        using var smooth = TimeCoverage.At(keys with { Smooth = true }, 2);
        check(smooth.Mix[0] == .15625f
            && Plane(smooth, 0)[2 * w + 21] == 191 && Plane(smooth, 0)[2 * w + 22] == 64,
            "平滑曲线同时作用于组选区位置和独立选区混合");
    }

    static void CheckComposition(Action<bool, string> check)
    {
        const int w = 64, h = 20;
        var source = Selection(w, h, Line(w, h, 25));
        var halfPixel = new MaskTransform(.5, .5, .5 / w, 0, 1, 0);
        var prior = RasterPose.Identity.Then(halfPixel, w, h);
        var placed = RasterRecipe.Render(source, prior, null, default) with { Inverted = true };
        var track = Track(3, 0, new() { [0] = placed }) with { Motion = Move(w, h, 1.0 / w) };
        var keys = TimeKeys.Create("motion-compose").WithGrades([track]) with { Smooth = false };
        using var start = TimeCoverage.At(keys, 0);
        using var middle = TimeCoverage.At(keys, 4);
        using var repeated = TimeCoverage.At(keys, 4);
        var exact = Line(w, h, 26).Select(x => (byte)(255 - x)).ToArray();
        check(Plane(start, 0)[2 * w + 25] == 127 && Plane(start, 0)[2 * w + 26] == 127
            && Plane(middle, 0).SequenceEqual(exact) && Plane(middle, 1).SequenceEqual(exact),
            "半像素静态移动与半像素组运动合成一次采样，反选在采样后应用");
        check(ReferenceEquals(middle.Planes, repeated.Planes), "相同姿态复用已完成的双端覆盖");
    }

    static void CheckOriginal(Action<bool, string> check)
    {
        const int w = 16, h = 12, ow = 2 * w, oh = 2 * h;
        int count = ow * oh;
        var sky = new byte[count];
        Array.Fill(sky, (byte)255, 0, 2 * ow);
        var edge = new EdgeSet(ow, oh, 2, 0, EdgePlane.Encode(sky, null));
        var fine = Line(ow, oh, 7);
        var selection = Selection(w, h, new byte[w * h]);
        selection = selection with { Detail = EdgePlane.Encode(fine.ToArray(), edge.Project(selection, default)) };
        var solid = Enumerable.Repeat((byte)255, count).ToArray();
        solid[4 * ow + 7] = 55;
        var repair = new GradientRepair(EdgePlane.Encode(fine, null), EdgePlane.Encode(solid, null));
        var track = Track(3, 1, new() { [0] = selection }) with { Motion = Move(ow, oh, 4.0 / ow) };
        var fix = Track(1, 2) with { Repair = repair, Motion = track.Motion };
        var keys = TimeKeys.Create("motion-original").WithGrades([track, fix]) with { Edge = edge, Smooth = false };
        var window = new TimeCoverage.Window();
        using var origin = TimeCoverage.At(keys, 0, true, window);
        using var changed = TimeCoverage.At(keys, 8, true, window);
        using var preview = TimeCoverage.At(keys, 8, pw: w, ph: h);
        var expected = Line(ow, oh, 11);
        check(Plane(origin, 0).SequenceEqual(fine) && Plane(changed, 0).SequenceEqual(expected)
            && Plane(changed, 1).SequenceEqual(expected) && Plane(changed, 2).SequenceEqual(expected),
            "原片选区细节与修正添加平面保持单像素宽度，交给渲染器按父层裁切");
        check(Plane(changed, 3)[4 * ow + 11] == 55 && Plane(changed, 3)[4 * ow] == 255
            && Plane(preview, 0).SequenceEqual(edge.Reduce(expected, w, h))
            && Plane(preview, 2).SequenceEqual(Plane(preview, 0)),
            "渐变保留平面从 255 外部采样，代理从未裁切源降采样");

        var motion = new GroupMotion(.5, .5, ow, oh, new() { [0] = new(.5, .5, 1, 0), [8] = new(.5, .5, .5, 40) });
        var rotatedKeys = keys.WithGrades([track with { Motion = motion }, fix with { Motion = motion }]);
        using var rotated = TimeCoverage.At(rotatedKeys, 4, true, window);
        var pose = RasterPose.Identity.Then(new MaskTransform(.5, .5, 0, 0, Math.Sqrt(.5), 20), ow, oh);
        check(Plane(rotated, 0).SequenceEqual(pose.Warp(fine, ow, oh, 0, default))
            && Plane(rotated, 3).SequenceEqual(pose.Warp(solid, ow, oh, 255, default)),
            "跨配方复用原片窗口时按新角度和尺度重采样两种填充值");

        var staticShift = RasterPose.Identity.Then(new MaskTransform(.5, .5, .5 / ow, 0, 1, 0), ow, oh);
        var staticRepair = RasterRecipe.Render(repair, staticShift, edge, default);
        var repairedKeys = keys.WithGrades([fix with { Repair = staticRepair, Motion = Move(ow, oh, 1.0 / ow) }]);
        using var composed = TimeCoverage.At(repairedKeys, 4, true, window);
        check(Plane(composed, 0).SequenceEqual(Line(ow, oh, 8))
            && Plane(composed, 1)[4 * ow + 8] == 55 && Plane(composed, 1)[4 * ow + 7] == 255,
            "两张渐变修正平面从静态变换之前的源数据一次采样");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool observed = false;
        try
        {
            using var ignored = TimeCoverage.At(keys, 4, true, window, ct: cancelled.Token);
        }
        catch (OperationCanceledException)
        {
            observed = true;
        }
        using var restored = TimeCoverage.At(keys, 0, true, window);
        check(observed && origin.Planes.AsSpan().SequenceEqual(restored.Planes), "取消后可重新读取原片窗口");
    }
}
