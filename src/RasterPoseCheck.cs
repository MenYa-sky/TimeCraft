using System.Text.Json;

namespace TimeCraft;

internal static class RasterPoseCheck
{
    internal static void Check(Action<bool, string> check)
    {
        const int w = 64, h = 20;
        var line = new byte[w * h];
        for (int y = 2; y < 18; y++)
            line[y * w + 25] = 255;

        var step = new MaskTransform(.5, .5, .1 / w, 0, 1, 0);
        var accumulated = RasterPose.Identity;
        for (int i = 0; i < 100; i++)
            accumulated = accumulated.Then(step, w, h);
        var moved = accumulated.Warp(line, w, h, 0, default);
        var oneStep = RasterPose.Identity.Then(step with { Dx = 10.0 / w }, w, h);
        check(moved.AsSpan().SequenceEqual(oneStep.Warp(line, w, h, 0, default))
            && moved.Count(v => v == 255) == 16 && moved[2 * w + 35] == 255,
            "100 subpixel moves match one 10-pixel move and preserve the original thin line");

        var offscreenShift = step with { Dx = 1 };
        var offscreen = RasterPose.Identity.Then(offscreenShift, w, h);
        check(offscreen.Warp(line, w, h, 0, default).All(p => p == 0)
            && offscreen.Then(offscreenShift with { Dx = -1 }, w, h)
                .Warp(line, w, h, 0, default).AsSpan().SequenceEqual(line),
            "coverage cropped by an intermediate pose reappears when the source returns");

        for (int i = 0; i < 100; i++)
            accumulated = accumulated.Then(step with { Dx = -step.Dx }, w, h);
        var similarity = new MaskTransform(.2, .7, 0, 0, 1.37, 28);
        var restored = accumulated.Then(similarity, w, h)
            .Then(similarity with { Scale = 1 / similarity.Scale, Degrees = -similarity.Degrees }, w, h);
        check(accumulated.IsIdentity && restored.IsIdentity
            && restored.Warp(line, w, h, 0, default).AsSpan().SequenceEqual(line),
            "inverse translations, rotation and scale restore the exact source coverage");

        var half = RasterPose.Identity.Then(step with { Dx = .5 / w }, w, h);
        var painted = half.Warp(line, w, h, 0, default);
        check(painted[2 * w + 25] == 128 && painted[2 * w + 26] == 128 && painted.Count(v => v != 0) == 32,
            "a half-pixel translation rounds bilinear coverage once");
        var keep = Enumerable.Repeat((byte)255, w * h).ToArray();
        keep[2 * w] = 55;
        var retained = half.Warp(keep, w, h, 255, default);
        check(retained[2 * w] == 155 && retained[2 * w + 1] == 155 && retained.Count(v => v != 255) == 2,
            "bilinear gradient retention samples a neutral 255 outside the source");

        CheckRectangularRotation(check);
        CheckMinification(check);

        var pose = half.Then(similarity, w, h);
        var options = new JsonSerializerOptions { RespectRequiredConstructorParameters = true };
        var reopened = JsonSerializer.Deserialize<RasterPose>(JsonSerializer.Serialize(pose, options), options);
        check(reopened is { Valid: true } && reopened == pose
            && reopened.Warp(line, w, h, 0, default).AsSpan().SequenceEqual(pose.Warp(line, w, h, 0, default)),
            "raster pose JSON reconstructs all double-precision coefficients and coverage");
    }

    static void CheckRectangularRotation(Action<bool, string> check)
    {
        const int w = 12, h = 8;
        var source = new byte[w * h];
        var expected = new byte[w * h];
        for (int i = 0; i < 4; i++)
        {
            source[(2 + i) * w + 7] = 255;
            expected[5 * w + 4 + i] = 255;
        }

        var rotation = new MaskTransform(.5, .5, 0, 0, 1, 90);
        var pose = RasterPose.Identity.Then(rotation, 5 * w, 5 * h);
        check(pose.Warp(source, w, h, 0, default).AsSpan().SequenceEqual(expected)
            && pose.Then(rotation with { Degrees = -90 }, w, h).IsIdentity,
            "clockwise rotation preserves a thin line and rectangular pixel geometry at proxy size");
    }

    static void CheckMinification(Action<bool, string> check)
    {
        const int w = 24, h = 16;
        var thin = new byte[w * h];
        for (int y = 0; y < h; y++)
            thin[y * w + 10] = 255;
        var pose = RasterPose.Identity.Then(new MaskTransform(.5, .5, 0, 0, .25, 0), w, h);
        var coverage = pose.Warp(thin, w, h, 0, default);
        check(coverage.Count(v => v != 0) == 4 && Enumerable.Range(6, 4).All(y => coverage[y * w + 11] == 64),
            "quarter-size coverage averages a thin line that falls between sampling centres");

        var checkerboard = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                checkerboard[y * w + x] = (x + y) % 2 == 0 ? (byte)0 : (byte)255;
        var retained = pose.Warp(checkerboard, w, h, 255, default);
        check(retained.Count(v => v == 128) == 24 && retained.Count(v => v == 255) == w * h - 24,
            "minification averages a high-frequency pattern and preserves neutral padding");
    }
}
