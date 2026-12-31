using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeCraft;

internal static class MotionEaseCheck
{
    internal static void Check(Action<bool, string> check)
    {
        var ease = new MotionEase(0, 0, 0, 1);
        check(ease.Valid && Near(ease.Map(.125), .5) && ease.Map(0) == 0 && ease.Map(1) == 1,
            "贝塞尔缓动反查时间坐标并保持精确端点");
        check(!new MotionEase(-.01, 0, .5, 1).Valid && !new MotionEase(0, 0, 1, 1.01).Valid
            && !new MotionEase(0, double.NaN, .5, 1).Valid
            && !new MotionEase(0, 0, double.PositiveInfinity, 1).Valid,
            "缓动拒绝越界、无穷和 NaN 控制点");

        var crossed = new MotionEase(1, 0, 0, 1);
        double previous = 0;
        bool monotonic = true, presets = true;
        for (int i = 0; i <= 1200; i++)
        {
            double t = i / 1200d;
            double value = crossed.Map(t);
            monotonic &= value >= previous && value <= 1;
            presets &= MotionEase.Linear.Map(t) == t && Near(MotionEase.Smooth.Map(t), t * t * (3 - 2 * t));
            previous = value;
        }
        check(monotonic && Near(crossed.Map(.5), .5), "交叉控制点和零斜率下保持单调");
        check(presets && MotionEase.SlowStart.Map(.25) < .25 && MotionEase.SlowEnd.Map(.25) > .25,
            "贝塞尔预设符合线性、平滑、缓入和缓出行为");

        var start = new GroupPose(.25, .25, .25, 170);
        var end = new GroupPose(.75, .50, 4, -170);
        var original = new GroupMotion(.4, .6, 800, 600, new() { [4] = start, [12] = end, [20] = start });
        var motion = original.WithEase(4, ease);
        var middle = motion.At(5, false);
        check(motion.HasEasing && motion.EaseAt(4) == ease && motion.EaseAt(5) == null && !original.HasEasing
            && middle == motion.At(5, true) && Near(middle.X, .5) && Near(middle.Y, .375)
            && Near(middle.Scale, 1) && Near(middle.Degrees, 180),
            "每段缓动覆盖默认平滑并统一驱动位置、对数缩放和最短角度");
        check(motion.At(0, true) == start && motion.At(4, false) == start && motion.At(12, true) == end
            && motion.At(22, false) == start && motion.At(14, true) == original.At(14, true)
            && motion.At(14, false) == original.At(14, false),
            "未设置缓动的其他段继续跟随默认且保留精确姿态键");
        check(original.Same(motion.WithEase(4, null)) && !motion.Same(original)
            && motion.Same(motion.Copy()) && motion.Set(4, end).EaseAt(4) == ease
            && Rejects(() => original.WithEase(9, ease))
            && Rejects(() => original.WithEase(4, new(0, -1, 1, 1))),
            "设置、清除、比较和编辑姿态保留关键帧曲线语义");

        var moved = motion.Relocate(4, 6, false);
        var copied = motion.Relocate(4, 8, true);
        var last = motion.Relocate(4, 22, false);
        var appended = last.Set(30, end);
        check(moved.Frames.SequenceEqual(new[] { 6, 12, 20 }) && moved.EaseAt(6) == ease
            && moved.EaseAt(4) == null && moved.At(6, false) == start
            && copied.Frames.SequenceEqual(new[] { 4, 8, 12, 20 }) && copied.At(8, false) == start
            && copied.EaseAt(4) == ease && copied.EaseAt(8) == ease && motion.EaseAt(8) == null,
            "拖动和复制重定位保留源姿态与缓动且不改写旧快照");
        check(last.Valid(31) && last.EaseAt(22) == ease && last.At(23, false) == start
            && Near(appended.At(23, false).X, .5) && last.Remove(22)?.HasEasing == false
            && copied.Remove(8)?.Same(motion) == true && copied.Remove(4)?.EaseAt(8) == ease,
            "移到末端的缓动随键保留，追加后生效且随对应关键帧删除");
        check(Rejects(() => motion.Relocate(4, 12, true)) && Rejects(() => motion.Relocate(4, 12, false))
            && Rejects(() => motion.Relocate(4, 4, true)) && Rejects(() => motion.Relocate(4, -1, false))
            && Rejects(() => motion.Relocate(3, 6, true)) && ReferenceEquals(motion.Relocate(4, 4, false), motion),
            "复制和移动拒绝覆盖其他键及无效帧号");

        var options = new JsonSerializerOptions
        {
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var json = JsonSerializer.Serialize(motion, options);
        var legacy = JsonSerializer.Serialize(original, options);
        var reopened = JsonSerializer.Deserialize<GroupMotion>(json, options);
        check(motion.Same(reopened) && reopened?.Valid(21) == true
            && reopened.At(5, true) == middle && json.Contains("\"Eases\"", StringComparison.Ordinal),
            "缓动 JSON 双精度回读并保持渲染进度");
        check(!legacy.Contains("\"Eases\"", StringComparison.Ordinal)
            && original.Same(JsonSerializer.Deserialize<GroupMotion>(legacy, options))
            && legacy == JsonSerializer.Serialize(motion.WithEase(4, null), options),
            "无缓动时 JSON 省略字段并兼容旧组动画");
        var backing = motion.Eases!;
        var detached = motion with { Eases = backing };
        backing[9] = ease;
        check(detached.Same(motion) && !(motion with { Eases = backing }).Valid(21)
            && !(motion with { Eases = new() { [4] = null! } }).Valid(21),
            "缓动字典独立复制并拒绝悬空或空曲线");

        var malformed = json.Replace("\"X1\":0,", "", StringComparison.Ordinal);
        bool rejected = false;
        try { JsonSerializer.Deserialize<GroupMotion>(malformed, options); }
        catch (JsonException) { rejected = true; }
        check(malformed != json && rejected, "缓动 JSON 缺少控制坐标时拒绝载入");
    }

    static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-12;

    static bool Rejects(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return true; }
        return false;
    }
}
