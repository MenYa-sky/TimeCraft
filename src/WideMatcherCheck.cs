namespace TimeCraft;

internal static class WideMatcherCheck
{
    const int Width = 1620;
    const int Height = 1080;
    static readonly TargetBox Box = new(350, 180, 900, 420);

    internal static void Check(Action<bool, string> check)
    {
        var random = new Random(138);
        var catalogue = Enumerable.Range(0, 1700).Select(_ => new Star(
            Width * random.NextDouble(), Height * random.NextDouble(), 25 + 280 * random.NextDouble())).ToArray();
        var reference = new StarField(Width, Height, catalogue);
        var matcher = new WideMatcher(reference, Box);
        var points = matcher.Points;
        int Region(double x, double y) => (int)((x - Box.X) * 5 / Box.Width) + 5 * (int)((y - Box.Y) * 3 / Box.Height);
        var spread = points.GroupBy(p => Region(p.X, p.Y)).ToArray();
        check(spread.Length == 15 && spread.All(g => g.Count() is >= 10 and <= 40) &&
            points.All(p => p.X >= Box.X && p.X < Box.X + Box.Width && p.Y >= Box.Y && p.Y < Box.Y + Box.Height),
            $"广域选框覆盖 {spread.Length} 区，选中 {points.Length} 颗固定参考星");
        check(matcher.Next(reference, default) is { } initial && Error(initial.Map, SkyMap.Identity) < .05,
            "参考星场的单位投影");

        foreach (int direction in new[] { -1, 1 })
        {
            matcher = new WideMatcher(reference, Box);
            int measured = 0, missing = 0;
            double maximum = 0, resumption = double.PositiveInfinity;
            for (int frame = 1; frame <= 600; frame++)
            {
                bool cloud = frame is >= 25 and <= 84;
                var truth = Truth(frame, direction);
                var stars = new List<Star>();
                double darkness = .55 + .35 * Math.Cos(frame * .035);
                if (!cloud)
                    for (int i = 0; i < catalogue.Length; i++)
                    {
                        var star = catalogue[i];
                        var p = truth.Project(star.X / Width, star.Y / Height);
                        double x = p.X * Width, y = p.Y * Height;
                        if (x < 1 || x >= Width - 1 || y < 1 || y >= Height - 1 ||
                            (frame is >= 85 and <= 101 && star.X < Box.Cx && star.Y < Box.Cy) ||
                            (i * 17 + frame) % 13 == 0) continue;
                        stars.Add(new(x + Noise(random), y + Noise(random), star.Flux * (darkness + .65)));
                    }
                for (int i = 0; i < (cloud ? frame % 2 == 0 ? 280 : 0 : 140); i++)
                    stars.Add(new(random.NextDouble() * Width, random.NextDouble() * Height, 12 + random.NextDouble() * 400));

                var fit = matcher.Next(new(Width, Height, stars.ToArray()), default);
                if (cloud && fit is null) missing++;
                if (cloud || fit is null) continue;
                double error = Error(fit.Map, truth);
                maximum = Math.Max(maximum, error);
                if (frame == 85) resumption = error;
                if (fit.Inliers >= 12 && fit.Regions >= 3) measured++;
            }
            string label = direction < 0 ? "反向" : "正向";
            check(missing == 60, $"{label}云遮挡帧 {missing}/60 返回失配");
            check(resumption < 1.2, $"{label}云后首帧重定位误差 {resumption:F3} 像素");
            check(measured == 540 && maximum < 1.2 && matcher.Points.SequenceEqual(points),
                $"{label} 600 帧透视、亮度变化、杂点和局部云遮挡，实测 {measured}/540，最大误差 {maximum:F3} 像素");
        }

        using var source = new CancellationTokenSource();
        source.Cancel();
        bool cancelled = false;
        try { matcher.Next(reference, source.Token); }
        catch (OperationCanceledException error) when (error.CancellationToken == source.Token) { cancelled = true; }
        check(cancelled, "广域星空匹配响应取消");
    }

    static double Noise(Random random) => (random.NextDouble() - .5) * .28;

    static SkyMap Truth(int frame, int direction)
    {
        double f = direction * frame;
        double angle = .00012 * f;
        double a = Math.Cos(angle), b = Math.Sin(angle);
        double shiftX = (.36 * f + (frame >= 85 ? 24 * direction : 0)) / Width;
        double shiftY = (.18 * f - (frame >= 85 ? 16 * direction : 0)) / Height;
        return new(a, -b * Height / Width, shiftX + .5 - .5 * (a - b * Height / Width),
            b * Width / Height, a, shiftY + .5 - .5 * (a + b * Width / Height), .000045 * f, -.000031 * f);
    }

    static double Error(SkyMap estimate, SkyMap truth)
    {
        double worst = 0;
        foreach (double y in new[] { (double)Box.Y / Height, Box.Cy / Height, (double)(Box.Y + Box.Height) / Height })
            foreach (double x in new[] { (double)Box.X / Width, Box.Cx / Width, (double)(Box.X + Box.Width) / Width })
            {
                var a = estimate.Project(x, y);
                var b = truth.Project(x, y);
                worst = Math.Max(worst, double.Hypot((a.X - b.X) * Width, (a.Y - b.Y) * Height));
            }
        return worst;
    }
}
