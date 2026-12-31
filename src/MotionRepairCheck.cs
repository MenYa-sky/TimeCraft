using System.Text.Json;

namespace TimeCraft;

internal static class MotionRepairCheck
{
    internal static void Check(Action<bool, string> check)
    {
        CheckFootprint(check);
        const int w = 64, h = 48;
        var ridge = Enumerable.Repeat(24, w).ToArray();
        var origin = new StackOrigin([], [], ridge, 0, [], []);
        var clip = new TimeClip("", "motion-repair", w, h, 1, 0, 1, 1, ridge, ["a","b","c"],
            new StackInput[3], null, origin);
        var sky = new byte[w * h];
        Array.Fill(sky, (byte)255, 0, w * 24);
        var edge = new EdgeSet(w, h, 0, 0, EdgePlane.Encode(sky, null));
        var source = new byte[w * h];
        for (int y = 3; y < 19; y++) source[y * w + 9] = 255;
        var basis = new TimeSelection(w, h, new()) { Packed = TimeSelection.Compress(source) };
        var prior = RasterPose.Identity.Then(new(.5, .5, .5 / w, 0, 1, 0), w, h);
        var placed = RasterRecipe.Render(basis, prior, edge, default);
        var opposite = new TimeSelection(w, h, new(), true) {
            Packed = TimeSelection.Compress(Enumerable.Repeat((byte)240, w * h).ToArray()) };
        var motion = new GroupMotion(.5, .5, w, h, new() {
            [0] = new(.5, .5, 1, 0), [2] = new(.5 + 16.0 / w, .5 + 16.0 / h, 1, 0) });
        var track = GradeTrack.Create(1, 3, 0, GradePoint.Neutral, 0) with {
            Group = "检查", Motion = motion, Masks = new() { [0] = placed, [2] = opposite } };
        var keys = (TimeKeys.Create(clip.Id) with { Edge = edge, Smooth = false }).WithGrades([track]);
        var strokes = new RepairStroke[] {
            new(1, 4, 15, [new(30.5, 17.5)]),
            new(1, 3, 0, [new(42.5, 26.5)]),
            new(2, 2, 0, [new(30.5, 17.5)]) };
        byte[] Render(TimeKeys value, int index = 1) => ProofMask.Render(clip, value, index, 5, w, h, default);
        TimeKeys Apply(TimeKeys value, RepairStroke[] edits) =>
            MaskRepair.Apply(clip, value, 1, 5, w, h, edits, _ => {}, default);
        TimeKeys RoundTrip(TimeKeys value) =>
            TimeKeys.ValidateStored(JsonSerializer.Deserialize<TimeKeys>(
                JsonSerializer.SerializeToUtf8Bytes(value.ForStorage())), clip);

        var draft = RepairDraft.Begin(clip, keys, 1, 5, w, h, Render(keys), default);
        var sequential = draft.Preview(w, h, strokes[..1], default).Current.Preview(w, h, strokes[1..], default);
        var changed = Apply(keys, strokes);
        var rendered = Render(changed);
        var edited = changed.Grades![0].Masks!;
        var left = edited[0].Basis!;
        var leftPixels = left.Detail!.Decode(w * h, edge.Project(left, default));
        check(rendered.AsSpan().SequenceEqual(draft.Preview(w, h, strokes, default).Display) &&
            rendered.AsSpan().SequenceEqual(sequential.Display) && rendered.AsSpan().SequenceEqual(Render(RoundTrip(changed))),
            "运动状态原片修正逐笔草稿、重放、应用与配方回读覆盖一致");
        check(edited[0].Pose == prior && left.Packed.AsSpan().SequenceEqual(basis.Packed!) &&
            leftPixels[3 * w + 9] == 255 && leftPixels[3 * w + 10] == 0 && edited[2].Inverted,
            "修正保留静态栅格姿态、源选区细线与相邻端点各自极性");
        check(rendered[26 * w + 42] == 0 && Render(changed, 0)[18 * w + 34] > 200 &&
            Render(keys, 0)[18 * w + 34] == 0 && leftPixels[18 * w + 34] == 255,
            "蒙版组修正写入基准位置，目标帧父层裁切不抹去源笔画");

        var gradient = GradeTrack.Create(1, 2, 0, GradePoint.Neutral with { Opacity = .65f }, 0) with
            { Group = track.Group, Motion = motion };
        var gradientKeys = keys.WithGrades([gradient]);
        var gradientDraft = RepairDraft.Begin(clip, gradientKeys, 1, 5, w, h, Render(gradientKeys), default);
        var gradientApplied = Apply(gradientKeys, strokes);
        var gradientRender = Render(gradientApplied);
        check(gradientRender.AsSpan().SequenceEqual(gradientDraft.Preview(w, h, strokes, default).Display) &&
            gradientRender.AsSpan().SequenceEqual(Render(RoundTrip(gradientApplied))) &&
            gradientRender[17 * w + 30] == 0 && gradientRender[26 * w + 42] == 0,
            "运动渐变修正使用原片渲染的保留、父层裁切和透明度");
    }

    static void CheckFootprint(Action<bool, string> check)
    {
        const int w = 64, h = 40, radius = 7, feather = 53;
        var pose = RasterPose.Identity.Then(new(.5, .5, .08, -.03, .7, 24), 32, 19);
        var stroke = new RepairStroke(1, radius, feather, [new(25.5, 13.5), new(41.5, 31.5)]);
        var plane = new byte[w * h];
        stroke.Apply(plane, w, h, default, pose: pose);
        bool matches = true;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var p = pose.Project((x + .5) / w, (y + .5) / h);
            double dx = p.X * w - 25.5, dy = p.Y * h - 13.5;
            double t = Math.Clamp((dx * 16 + dy * 18) / (16 * 16 + 18 * 18), 0, 1);
            double distance = double.Hypot(dx - 16 * t, dy - 18 * t);
            int expected = (int)(Math.Clamp((radius - distance) / (radius * feather / 100d), 0, 1) * 255 + .5);
            matches &= plane[y * w + x] == expected;
        }
        check(matches && plane.AsSpan().IndexOfAnyExcept((byte)0) >= 0, "旋转缩放后依据目标像素距离计算原片笔画与羽化");

        var guided = stroke with { Stamp = new(25, 16, 2, 1, [200, 100], false) };
        var shift = RasterPose.Identity.Then(new(.5, .5, 8.0 / w, 2.0 / h, 1, 0), w, h);
        Array.Clear(plane);
        guided.Apply(plane, w, h, default, pose: shift);
        check(plane[14 * w + 17] == 200 && plane[14 * w + 18] == 100 &&
            plane[16 * w + 25] == 0 && plane.Sum(p => (int)p) == 300,
            "原片智能引导覆盖随画面到基准的变换定位");
    }
}
