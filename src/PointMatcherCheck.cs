namespace TimeCraft;

internal static class PointMatcherCheck
{
    const int Width = 272;
    const int Height = 208;
    const int SequenceLength = 600;
    static readonly TargetBox Box = new(73, 51, 126, 104);
    static readonly float[] Texture = Surface();

    internal static void Check(Action<bool, string> check)
    {
        byte[] pixels = new byte[Width * Height * 4];
        var frame = new Frame(pixels, Width, Height, Width, Height, "point-matcher-check", 0);
        var still = new Transform(0, 0, 1, 0);
        Draw(pixels, still);
        var matcher = new PointMatcher(frame, Box);
        var points = matcher.Points;
        check(points.Length is >= 4 and <= 32 &&
            points.All(p => p.X >= Box.X && p.X < Box.X + Box.Width && p.Y >= Box.Y && p.Y < Box.Y + Box.Height) &&
            points.Max(p => p.X) - points.Min(p => p.X) > Box.Width * .5 &&
            points.Max(p => p.Y) - points.Min(p => p.Y) > Box.Height * .5,
            $"框内首帧特征共 {points.Length} 个，覆盖多个区域");
        check(Near(matcher.Next(frame, default), still, .05, .05, .001), "同一帧匹配为零位移、零角度和单位缩放");

        int valid = 0;
        double sum = 0, maxShift = 0, maxAngle = 0, maxScale = 0;
        bool quality = true;
        for (int i = 1; i <= SequenceLength; i++)
        {
            var motion = new Transform(.058 * i + 3 * Math.Sin(i * .06), 10 * Math.Sin(i * .025),
                1 + .14 * Math.Sin(i * .013), 25 * Math.Sin(i * .01));
            Draw(pixels, motion, .9 + .17 * Math.Cos(i * .074), 11 * Math.Sin(i * .093));
            if (matcher.Next(frame, default) is not { } hit) continue;

            valid++;
            double shift = Math.Sqrt(Math.Pow(hit.Dx - motion.X, 2) + Math.Pow(hit.Dy - motion.Y, 2));
            sum += shift * shift;
            maxShift = Math.Max(maxShift, shift);
            maxAngle = Math.Max(maxAngle, Math.Abs(hit.Degrees - motion.Degrees));
            maxScale = Math.Max(maxScale, Math.Abs(hit.Scale - motion.Scale));
            quality &= hit.Inliers is >= 4 and <= 32 && hit.Confidence is >= 0 and <= 1 && hit.Rms is >= 0 and <= 1.45;
        }
        double rms = valid == 0 ? double.PositiveInfinity : Math.Sqrt(sum / valid);
        check(valid >= SequenceLength - 3 && rms < .25 && maxShift < .65 && maxAngle < .5 && maxScale < .012 && quality,
            $"600 帧平移、旋转、等比缩放和亮度干扰，有效 {valid}/{SequenceLength}，位移 RMS {rms:F3}、最大 {maxShift:F3} 像素，角度最大误差 {maxAngle:F3}°，缩放最大误差 {maxScale:F4}");

        Draw(pixels, still);
        matcher = new PointMatcher(frame, Box);
        var first = new Transform(8.5, -5.2, 1.06, 7.5);
        Draw(pixels, first);
        check(Near(matcher.Next(frame, default), first, .42, .55, .012),
            "首帧跳动时恢复平移、顺时针旋转和等比缩放");

        var covered = new Transform(10.3, -6.7, 1.075, 8.6);
        Draw(pixels, covered, .87, 12, occluded: true);
        check(Near(matcher.Next(frame, default), covered, .5, .6, .014),
            "局部遮挡和错位纹理下仍由一致特征估计变换");

        Array.Fill(pixels, (byte)103);
        bool lost = matcher.Next(frame, default) is null;
        lost &= matcher.Next(frame, default) is null;
        lost &= matcher.Next(frame, default) is null;
        var recovered = new Transform(15.8, -9.9, 1.1, 11.3);
        Draw(pixels, recovered, 1.18, -9);
        check(lost && Near(matcher.Next(frame, default), recovered, .4, .5, .011),
            "连续全遮挡报告失配，恢复后相对最初参考定位");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool cancelled = false;
        try
        {
            matcher.Next(frame, cancellation.Token);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token)
        {
            cancelled = true;
        }

        var afterCancellation = new Transform(16.1, -9.4, 1.096, 10.7);
        Draw(pixels, afterCancellation);
        check(cancelled && Near(matcher.Next(frame, default), afterCancellation, .4, .5, .011),
            "取消传递原令牌，后续仍可正常使用现有跟踪状态");

        Draw(pixels, still);
        var small = new TargetBox(105, 65, 64, 64);
        check(!Rejects(frame, small) && Rejects(frame, small with { Width = 63 }) &&
            Rejects(frame, small with { Height = 641 }) && Rejects(frame, small with { X = -1 }),
            "接受 64 像素下限并拒绝尺寸越界或移出画面的框");
        Array.Fill(pixels, (byte)103);
        check(Rejects(frame, Box), "拒绝低纹理框");

        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                SetPixel(pixels, x, y, (byte)(94 + 37 * Math.Sin(x * Math.PI / 4) + 31 * Math.Cos(y * Math.PI / 4)));
        check(Rejects(frame, Box), "拒绝由完全重复纹理组成的歧义参考框");
    }

    static bool Near(SimilarityHit? result, Transform desired, double pixels, double angle, double scale) =>
        result is { } hit && Math.Sqrt(Math.Pow(hit.Dx - desired.X, 2) + Math.Pow(hit.Dy - desired.Y, 2)) < pixels &&
        Math.Abs(hit.Degrees - desired.Degrees) < angle && Math.Abs(hit.Scale - desired.Scale) < scale;

    static bool Rejects(Frame frame, TargetBox box)
    {
        try
        {
            _ = new PointMatcher(frame, box);
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    static float[] Surface()
    {
        var result = new float[Width * Height];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                double u = x - Box.Cx, v = y - Box.Cy;
                result[y * Width + x] = (float)(119 + 22 * Math.Sin(.41 * u + .003 * v * v)
                    + 17 * Math.Cos(.31 * v - .0024 * u * u) + 13 * Math.Sin(.23 * u + .29 * v)
                    + 14 * Math.Cos(.48 * u - .31 * v + .0019 * u * v)
                    + 11 * Math.Sin(.08 * u + .15 * v + .0014 * u * u));
            }
        return result;
    }

    static void Draw(byte[] pixels, Transform motion, double gain = 1, double offset = 0, bool occluded = false)
    {
        double radians = motion.Degrees * Math.PI / 180;
        double a = Math.Cos(radians) / motion.Scale, b = Math.Sin(radians) / motion.Scale;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                double u = x - Box.Cx - motion.X, v = y - Box.Cy - motion.Y;
                double sourceX = Box.Cx + a * u + b * v, sourceY = Box.Cy - b * u + a * v;
                if (occluded && u < -19)
                {
                    sourceX += 11;
                    sourceY -= 13;
                }
                int value = (int)Math.Round(gain * Sample(sourceX, sourceY) + offset);
                SetPixel(pixels, x, y, (byte)Math.Clamp(value, 0, 255));
            }
    }

    static double Sample(double x, double y)
    {
        if (x < 0 || y < 0 || x >= Width - 1 || y >= Height - 1) return 119;
        int left = (int)x, top = (int)y;
        double fx = x - left, fy = y - top;
        int index = top * Width + left;
        double a = Texture[index] * (1 - fx) + Texture[index + 1] * fx;
        double b = Texture[index + Width] * (1 - fx) + Texture[index + Width + 1] * fx;
        return a * (1 - fy) + b * fy;
    }

    static void SetPixel(byte[] pixels, int x, int y, byte value)
    {
        int i = (y * Width + x) * 4;
        pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
        pixels[i + 3] = 255;
    }

    readonly record struct Transform(double X, double Y, double Scale, double Degrees);
}
