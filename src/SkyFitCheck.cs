namespace TimeCraft;

internal static class SkyFitCheck
{
    const int Width = 1620;
    const int Height = 1080;

    internal static void Check(Action<bool, string> check)
    {
        var truth = new SkyMap(1.024, .062, .035, -.027, 1.024, .047, .10, -.06);
        var clean = Field(truth, 45, false);
        var fit = SkyFit.Solve(clean, Width, Height, default);
        check(fit is { Inliers: 162, Regions: 9, Rms: < .6 } &&
            ProjectionError(fit.Map, truth) < .5, "天空投影拟合在九区含噪星点上恢复已知单应矩阵");

        var degraded = Field(truth, 915, true);
        var random = new Random(1927);
        for (int i = 0; i < 160; i++)
        {
            double x = .44 + .12 * random.NextDouble(), y = .43 + .12 * random.NextDouble();
            degraded.Add(new(x * Width, y * Height, (x - .05) * Width, (y + .075) * Height, 4));
        }
        fit = SkyFit.Solve(degraded, Width, Height, default);
        check(fit is { Inliers: >= 66, Regions: 6, Rms: < 1.35 } &&
            ProjectionError(fit.Map, truth) < 1.65, "天空投影拟合避开遮挡、随机错配和高密度错误星区");

        var sparse = clean.Where(p => p.Region is 0 or 2 or 7).GroupBy(p => p.Region)
            .SelectMany(group => group.Take(4)).ToList();
        sparse.AddRange(sparse.ToArray());
        sparse.Add(new(double.NaN, 0, 520, 20, 1));
        sparse.Add(new(42, 86, 100, double.PositiveInfinity, 2));
        sparse.Add(new(-14, 88, 420, 95, 5));
        fit = SkyFit.Solve(sparse, Width, Height, default);
        check(fit is { Inliers: 12, Regions: 3 } && ProjectionError(fit.Map, truth) < 2,
            "天空投影拟合可使用分散的三块星区，并剔除重复和超界点");
        check(SkyFit.Solve(sparse.Where(p => p.Region is 0 or 2).ToArray(), Width, Height, default) is null,
            "天空投影拟合拒绝两区支持");

        var concentrated = Enumerable.Range(0, 54).Select(i =>
            Point(truth, .47 + .009 * (i % 9), .47 + .011 * (i / 9), i % 6)).ToArray();
        check(SkyFit.Solve(concentrated, Width, Height, default) is null,
            "天空投影拟合拒绝区域编号分散但坐标集中的对应");

        var stripe = Enumerable.Range(0, 60).Select(i =>
        {
            double x = .12 + .012 * i;
            return Point(truth, x, .22 + .38 * x + (i % 3) * .00001, i / 10);
        }).ToArray();
        check(SkyFit.Solve(stripe, Width, Height, default) is null, "天空投影拟合拒绝近共线点集");

        var fold = new SkyMap(.7, 0, .04, 0, .45, .05, -1.6, 0);
        var pole = Enumerable.Range(0, 54).Select(i =>
            Point(fold, .13 + .12 * (i / 18) + .006 * (i % 3),
                .12 + .095 * (i % 18 / 3), i / 6)).ToArray();
        check(SkyFit.Solve(pole, Width, Height, default) is null, "天空投影拟合拒绝在画幅内穿过投影极点");

        var mirror = new SkyMap(-1, 0, 1, 0, 1, 0, 0, 0);
        check(SkyFit.Solve(Field(mirror, 5, false), Width, Height, default) is null,
            "天空投影拟合拒绝镜像所产生的姿态翻转");

        var confused = clean.Select(p => p with
        {
            U = random.NextDouble() * Width,
            V = random.NextDouble() * Height
        }).ToArray();
        check(SkyFit.Solve(confused, Width, Height, default) is null, "天空投影拟合拒绝随机星点错配");

        bool cancelled = false;
        try { SkyFit.Solve(clean, Width, Height, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "天空投影拟合支持取消");
    }

    static List<SkyPair> Field(SkyMap map, int seed, bool degraded)
    {
        var random = new Random(seed);
        var points = new List<SkyPair>();
        for (int r = 0; r < 9; r++)
        {
            for (int i = 0; i < 18; i++)
            {
                double x = .21 + .27 * (r % 3) + (random.NextDouble() - .5) * .12;
                double y = .21 + .27 * (r / 3) + (random.NextDouble() - .5) * .12;
                var p = Point(map, x, y, r);
                double dx = random.NextDouble() - .5, dy = random.NextDouble() - .5;
                if (degraded && (r is 2 or 6 || i % 4 == 1))
                {
                    points.Add(p with { U = random.NextDouble() * Width, V = random.NextDouble() * Height });
                    continue;
                }
                // Coherent residuals mimic mild edge distortion shared by nearby stars.
                if (degraded)
                {
                    dx += (x - .5) * (y - .5) * 8;
                    dy += (x - .5) * (x - .5) * 5;
                }
                points.Add(p with { U = p.U + dx, V = p.V + dy });
            }
        }
        return points;
    }

    static SkyPair Point(SkyMap map, double x, double y, int region)
    {
        var (u, v) = map.Project(x, y);
        return new(x * Width, y * Height, u * Width, v * Height, region);
    }

    static double ProjectionError(SkyMap map, SkyMap truth)
    {
        double maximum = 0;
        for (int i = 0; i < 9; i++)
        {
            double x = .15 + .35 * (i % 3), y = .15 + .35 * (i / 3);
            var (u, v) = map.Project(x, y);
            var (tu, tv) = truth.Project(x, y);
            maximum = Math.Max(maximum, double.Hypot((u - tu) * Width, (v - tv) * Height));
        }
        return maximum;
    }
}
