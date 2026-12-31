using System.Text.Json;

namespace TimeCraft;

internal static class GroupMotionCheck
{
    internal static void Check(Action<bool, string> check)
    {
        var a = new GroupPose(.25, .25, .25, 170);
        var b = new GroupPose(.75, .5, 4, -170);
        var keys = new SortedList<int, GroupPose> { [4] = a, [12] = b };
        var motion = new GroupMotion(.4, .6, 8280, 5512, keys);
        check(motion.Valid(13) && !motion.Valid(12), "组运动校验包含全序列帧号");
        check(motion.At(0, false) == a && motion.At(4, true) == a && motion.At(12, false) == b
            && motion.At(20, true) == b, "组运动关键帧与区间外端点保持");

        var mid = motion.At(8, false);
        check(Near(mid.X, .5) && Near(mid.Y, .375) && Near(mid.Scale, 1) && Near(mid.Degrees, 180),
            "组运动线性平移、等比缩放和跨角度接缝");
        var late = motion.At(10, false);
        check(Near(late.Degrees, -175) && Near(late.Scale, 2), "组运动沿最短弧继续穿过接缝");
        var early = motion.At(6, true);
        check(Near(early.X, .328125) && Near(early.Y, .2890625)
            && Near(early.Scale, .25 * Math.Pow(16, .15625)) && Near(early.Degrees, 173.125),
            "组运动对位置、对数缩放和角度应用平滑过渡");
        var reverse = motion.Set(4, b).Set(12, a);
        check(Near(reverse.At(6, false).Degrees, -175) && Near(reverse.At(10, false).Degrees, 175),
            "组运动反向跨越角度接缝");

        var map = RasterPose.Identity.Then(motion.TransformAt(8, false), motion.Width, motion.Height);
        check(Near(map.M11 * motion.PivotX + map.M12 * motion.PivotY + map.OffsetX, mid.X)
            && Near(map.M21 * motion.PivotX + map.M22 * motion.PivotY + map.OffsetY, mid.Y),
            "组运动把固定组心映到当前组心");
        var empty = new GroupMotion(motion.PivotX, motion.PivotY, motion.Width, motion.Height, new());
        check(!empty.Valid(13) && empty.TransformAt(0, false) == new MaskTransform(.4, .6, 0, 0, 1, 0),
            "首次编辑前的组运动为单位变换");

        var delta = new MaskTransform(mid.X, mid.Y, .5 / motion.Width, -.25 / motion.Height, .8, 30);
        var changed = motion.Change(8, false, delta);
        check(Near(changed.X, mid.X + delta.Dx) && Near(changed.Y, mid.Y + delta.Dy)
            && Near(changed.Scale, .8) && Near(changed.Degrees, -150),
            "组手柄编辑保留亚像素移动并累加尺寸和旋转");
        var turn = new MaskTransform(.4, .375, 0, 0, 1, 90);
        var turned = motion.Change(8, false, turn);
        check(Near(turned.X, .4) && Near(turned.Y, .375 + .1 * motion.Width / motion.Height),
            "组心绕另一支点按主画幅像素比例旋转");
        check(Rejects(() => motion.Change(8, false, delta with { Dx = 1 }))
            && Rejects(() => motion.Change(8, false, delta with { Scale = .01 }))
            && Rejects(() => motion.Change(8, false, delta with { Scale = 9 }))
            && Rejects(() => motion.Change(8, false, delta with { Degrees = double.NaN }))
            && Rejects(() => motion.Set(-1, a))
            && Rejects(() => motion.Set(8, a with { Degrees = 181 })),
            "组运动拒绝帧号、位置、缩放和旋转越界");

        keys.Clear();
        var exposed = motion.Keys;
        exposed.Remove(12);
        var edited = motion.Set(8, changed);
        var removed = edited.Remove(8);
        check(motion.Keys.Count == 2 && edited.At(8, true) == changed
            && edited.At(12, true) == b && motion.Same(removed) && !motion.Same(edited)
            && motion.Remove(4)?.Remove(12) == null,
            "组运动增删及外部列表变更不改写原快照");
        var copy = motion.Copy();
        check(!ReferenceEquals(copy, motion) && motion.Same(copy) && !motion.Same(copy with { Width = 8000 }),
            "组运动副本的内容比较包含固定画幅");

        var options = new JsonSerializerOptions { RespectRequiredConstructorParameters = true };
        var reopened = JsonSerializer.Deserialize<GroupMotion>(JsonSerializer.Serialize(edited, options), options);
        check(motion.Same(reopened?.Remove(8)) && edited.Same(reopened) && reopened?.Valid(13) == true,
            "组运动 JSON 保存及读回双精度关键帧");
        var invalid = new GroupMotion(.4, .6, 8280, 5512, new() { [4] = null! });
        check(!invalid.Valid(13) && !(motion with { PivotX = double.NaN }).Valid(13)
            && !(motion with { Height = 0 }).Valid(13), "组运动校验拒绝损坏的关键帧、组心及画幅");
    }

    static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-12;

    static bool Rejects(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return true; }
        return false;
    }
}
