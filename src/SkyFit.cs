namespace TimeCraft;

internal readonly record struct SkyPair(double X, double Y, double U, double V, int Region);

internal sealed record SkyFit(SkyMap Map, int Inliers, int Regions, double Rms)
{
    const int MinimumInliers = 12;
    const int MinimumRegions = 3;
    const int MaximumTrials = 640;

    internal static SkyFit? Solve(IReadOnlyList<SkyPair> pairs, int width, int height, CancellationToken ct, bool rectified=false)
    {
        ct.ThrowIfCancellationRequested();
        if (width < 2 || height < 2 || pairs.Count < MinimumInliers) return null;
        return new Search(pairs, width, height, ct,rectified).Run();
    }

    readonly record struct Observation(double X, double Y, double U, double V, int Region, int Source, int Target);
    readonly record struct Consensus(int Count, int Regions, double Mass, double Score, double Rms);

    sealed class Search
    {
        readonly int width, height;
        readonly double gateSquared, availableMass;
        readonly CancellationToken ct;
        readonly Observation[] observations;
        readonly int[][] regions;
        readonly double[] residuals;
        readonly int[] inliersByRegion, sourceBest, targetBest;
        readonly bool repeatedStars;

        internal Search(IReadOnlyList<SkyPair> pairs, int width, int height, CancellationToken ct, bool rectified=false)
        {
            this.width = width;
            this.height = height;
            this.ct = ct;
            double gate = rectified?7:Math.Clamp(Math.Max(width, height) * .002, 3.25, 5);
            gateSquared = gate * gate;

            var distinct = new HashSet<(double X, double Y, double U, double V)>();
            var sources = new Dictionary<(double X, double Y), int>();
            var targets = new Dictionary<(double X, double Y), int>();
            var ids = new Dictionary<int, int>();
            var grouped = new List<List<int>>();
            var points = new List<Observation>();
            for (int i = 0; i < pairs.Count; i++)
            {
                if (i % 128 == 0) ct.ThrowIfCancellationRequested();
                var p = pairs[i];
                if(rectified && !(Math.Abs(p.X)<width*3&&Math.Abs(p.U)<width*3&&Math.Abs(p.Y)<height*3&&Math.Abs(p.V)<height*3))continue;
                if (!rectified&&!(p.X >= 0 && p.X < width && p.Y >= 0 && p.Y < height &&
                    p.U >= 0 && p.U < width && p.V >= 0 && p.V < height)) continue;
                if (!distinct.Add((p.X, p.Y, p.U, p.V))) continue;
                if (!ids.TryGetValue(p.Region, out int region))
                {
                    region = grouped.Count;
                    ids.Add(p.Region, region);
                    grouped.Add(new());
                }
                grouped[region].Add(points.Count);
                points.Add(new(p.X / width, p.Y / height, p.U / width, p.V / height, region,
                    Id(sources, (p.X, p.Y)), Id(targets, (p.U, p.V))));
            }

            observations = points.ToArray();
            // A region needs at least three distinct matches to contribute to the fit.
            regions = grouped.Select(group => group.ToArray()).ToArray();
            availableMass = regions.Sum(region => region.Length < 3 ? 0 : Math.Min(12, region.Length));
            residuals = new double[observations.Length];
            inliersByRegion = new int[regions.Length];
            repeatedStars = sources.Count != observations.Length || targets.Count != observations.Length;
            sourceBest = repeatedStars ? new int[sources.Count] : [];
            targetBest = repeatedStars ? new int[targets.Count] : [];
        }

        static int Id(Dictionary<(double X, double Y), int> ids, (double X, double Y) point)
        {
            if (ids.TryGetValue(point, out int id)) return id;
            id = ids.Count;
            ids.Add(point, id);
            return id;
        }

        internal SkyFit? Run()
        {
            if (observations.Length < MinimumInliers) return null;
            int[] usableRegions = Enumerable.Range(0, regions.Length).Where(i => regions[i].Length >= 3).ToArray();
            if (usableRegions.Length < MinimumRegions) return null;

            SkyMap bestMap = default;
            Consensus best = default;

            void Consider(SkyMap candidate)
            {
                var consensus = Measure(candidate);
                if (consensus.Count == 0 || consensus.Score < best.Score * .9) return;
                for (int iteration = 0; iteration < 3; iteration++)
                {
                    if (consensus.Score > best.Score)
                    {
                        best = consensus;
                        bestMap = candidate;
                    }
                    if (Fit([], candidate) is not { } refined) break;
                    candidate = refined;
                    consensus = Measure(candidate);
                    if (consensus.Count == 0) break;
                }
                if (consensus.Score > best.Score)
                {
                    best = consensus;
                    bestMap = candidate;
                }
            }

            // Clean frame-to-frame matches normally need only the full fit and the robust refit.
            if (Fit([], null) is { } initial) Consider(initial);
            if (best.Mass < .85 * availableMass || best.Regions < .8 * usableRegions.Length ||
                best.Rms > .42 * Math.Sqrt(gateSquared))
            {
                var random = new Random(5419);
                Span<int> sample = stackalloc int[4];
                Span<int> chosen = stackalloc int[4];
                int trials = MaximumTrials;
                for (int trial = 0; trial < trials; trial++)
                {
                    if (trial % 8 == 0) ct.ThrowIfCancellationRequested();
                    chosen[0] = random.Next(usableRegions.Length);
                    do chosen[1] = random.Next(usableRegions.Length); while (chosen[1] == chosen[0]);
                    do chosen[2] = random.Next(usableRegions.Length); while (chosen[..2].Contains(chosen[2]));

                    for (int j = 0; j < 3; j++)
                    {
                        var region = regions[usableRegions[chosen[j]]];
                        sample[j] = region[random.Next(region.Length)];
                    }
                    if (usableRegions.Length > 3 && trial % 2 == 0)
                    {
                        do chosen[3] = random.Next(usableRegions.Length); while (chosen[..3].Contains(chosen[3]));
                        var region = regions[usableRegions[chosen[3]]];
                        sample[3] = region[random.Next(region.Length)];
                    }
                    else
                    {
                        int duplicateRegion = random.Next(3);
                        var region = regions[usableRegions[chosen[duplicateRegion]]];
                        do sample[3] = region[random.Next(region.Length)]; while (sample[3] == sample[duplicateRegion]);
                    }

                    if (Fit(sample, null) is not { } candidate) continue;
                    double previousMass = best.Mass;
                    Consider(candidate);
                    if (best.Mass > previousMass && best.Mass >= .45 * availableMass)
                    {
                        double clean = Math.Min(.98, best.Mass / availableMass);
                        int confidenceTrials = (int)Math.Ceiling(Math.Log(.001) / Math.Log(1 - Math.Pow(clean, 4)));
                        trials = Math.Clamp(confidenceTrials, 80, MaximumTrials);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            return best.Count == 0 ? null : new(bestMap, best.Count, best.Regions, best.Rms);
        }

        Consensus Measure(SkyMap map)
        {
            Array.Clear(inliersByRegion);
            if (repeatedStars)
            {
                Array.Fill(sourceBest, -1);
                Array.Fill(targetBest, -1);
            }
            for (int i = 0; i < observations.Length; i++)
            {
                var p = observations[i];
                var (u, v) = map.Project(p.X, p.Y);
                double dx = (u - p.U) * width, dy = (v - p.V) * height;
                double error = dx * dx + dy * dy;
                residuals[i] = error < gateSquared ? error : double.PositiveInfinity;
                if (error >= gateSquared) continue;
                if (repeatedStars)
                {
                    if (sourceBest[p.Source] < 0 || error < residuals[sourceBest[p.Source]]) sourceBest[p.Source] = i;
                    if (targetBest[p.Target] < 0 || error < residuals[targetBest[p.Target]]) targetBest[p.Target] = i;
                }
                else inliersByRegion[p.Region]++;
            }
            if (repeatedStars)
            {
                for (int i = 0; i < observations.Length; i++)
                {
                    var p = observations[i];
                    if (sourceBest[p.Source] == i && targetBest[p.Target] == i) inliersByRegion[p.Region]++;
                    else residuals[i] = double.PositiveInfinity;
                }
            }

            int count = 0, covered = 0;
            double mass = 0;
            for (int r = 0; r < regions.Length; r++)
            {
                // Three isolated coincidences in a full region carry little evidence.
                int hits = inliersByRegion[r];
                if (hits < Math.Max(3, (regions[r].Length + 5) / 6))
                {
                    inliersByRegion[r] = 0;
                    continue;
                }
                count += hits;
                covered++;
                mass += hits * RegionWeight(regions[r].Length);
            }
            if (count < MinimumInliers || covered < MinimumRegions || mass < availableMass * .18) return default;

            var source = new Spread();
            var target = new Spread();
            double sum = 0, weightedError = 0;
            for (int i = 0; i < observations.Length; i++)
            {
                var p = observations[i];
                int hits = inliersByRegion[p.Region];
                double error = residuals[i];
                if (hits == 0 || error >= gateSquared) continue;
                double weight = 1.0 / hits;
                source.Add(p.X, p.Y, weight);
                target.Add(p.U, p.V, weight);
                sum += error;
                weightedError += error * RegionWeight(regions[p.Region].Length);
            }
            if (!source.Distributed || !target.Distributed) return default;
            double score = 5 * covered + mass - .5 * weightedError / gateSquared;
            return new(count, covered, mass, score, Math.Sqrt(sum / count));
        }

        static double RegionWeight(int count) => Math.Min(1, 12.0 / count);

        SkyMap? Fit(ReadOnlySpan<int> sample, SkyMap? seed)
        {
            // Coordinates centred on the image reduce correlation among the projective coefficients.
            // Augmented normal equations keep the small system allocation-free.
            Span<double> equations = stackalloc double[8 * 9];
            equations.Clear();
            Span<double> horizontal = stackalloc double[9];
            Span<double> vertical = stackalloc double[9];
            horizontal.Clear();
            vertical.Clear();
            int count = sample.IsEmpty ? observations.Length : sample.Length;
            for (int j = 0; j < count; j++)
            {
                int i = sample.IsEmpty ? j : sample[j];
                var p = observations[i];
                double weight = 1;
                if (sample.IsEmpty)
                {
                    if (seed is { } map)
                    {
                        if (inliersByRegion[p.Region] == 0 || residuals[i] >= gateSquared) continue;
                        double den = 1 + map.G * p.X + map.H * p.Y;
                        weight = RegionWeight(inliersByRegion[p.Region]) /
                            (den * den * (1 + 3 * residuals[i] / gateSquared));
                    }
                    else
                    {
                        if (regions[p.Region].Length < 3) continue;
                        weight = RegionWeight(regions[p.Region].Length);
                    }
                }
                double x = 2 * p.X - 1, y = 2 * p.Y - 1;
                double u = 2 * p.U - 1, v = 2 * p.V - 1;
                horizontal[0] = vertical[3] = x;
                horizontal[1] = vertical[4] = y;
                horizontal[2] = vertical[5] = 1;
                horizontal[6] = -u * x;
                horizontal[7] = -u * y;
                horizontal[8] = u;
                vertical[6] = -v * x;
                vertical[7] = -v * y;
                vertical[8] = v;
                AddRow(equations, horizontal, weight);
                AddRow(equations, vertical, weight);
            }

            for (int i = 0; i < 8; i++)
                for (int j = 0; j < i; j++)
                    equations[9 * i + j] = equations[9 * j + i];

            Span<double> q = stackalloc double[8];
            if (!Eliminate(equations, q)) return null;
            double normalizer = 1 - q[6] - q[7];
            if (Math.Abs(normalizer) < 1e-8) return null;
            var result = new SkyMap(
                (q[0] + q[6]) / normalizer, (q[1] + q[7]) / normalizer,
                .5 * (1 + q[2] - q[0] - q[1] - q[6] - q[7]) / normalizer,
                (q[3] + q[6]) / normalizer, (q[4] + q[7]) / normalizer,
                .5 * (1 + q[5] - q[3] - q[4] - q[6] - q[7]) / normalizer,
                2 * q[6] / normalizer, 2 * q[7] / normalizer);
            return Valid(result) ? result : null;
        }

        bool Valid(SkyMap map)
        {
            for (int i = 0; i < 4; i++)
            {
                double x = i % 2, y = i / 2;
                double den = 1 + map.G * x + map.H * y;
                if (!(den >= .12 && den <= 7)) return false;
                var (u, v) = map.Project(x, y);
                double a = (map.A - u * map.G) / den;
                double b = (map.B - u * map.H) / den * width / height;
                double c = (map.D - v * map.G) / den * height / width;
                double d = (map.E - v * map.H) / den;
                double area = a * d - b * c;
                if (!(area >= .015 && area <= 160 && a * a + b * b + c * c + d * d <= 22 * area)) return false;
            }
            return true;
        }
    }

    // The covariance determinant over its trace bounds the weaker spatial axis.
    struct Spread
    {
        double mass, x, y, xx, xy, yy;

        internal void Add(double u, double v, double weight)
        {
            mass += weight;
            x += weight * u;
            y += weight * v;
            xx += weight * u * u;
            xy += weight * u * v;
            yy += weight * v * v;
        }

        internal readonly bool Distributed
        {
            get
            {
                double vx = xx / mass - x / mass * (x / mass);
                double vy = yy / mass - y / mass * (y / mass);
                double cov = xy / mass - x / mass * (y / mass);
                return vx + vy > 0 && vx * vy - cov * cov > .0016 * (vx + vy);
            }
        }
    }

    static void AddRow(Span<double> equations, ReadOnlySpan<double> row, double weight)
    {
        for (int i = 0; i < 8; i++)
        {
            double w = row[i] * weight;
            if (w == 0) continue;
            for (int j = i; j < 9; j++) equations[9 * i + j] += w * row[j];
        }
    }

    static bool Eliminate(Span<double> equations, Span<double> result)
    {
        double largest = 0;
        for (int i = 0; i < 8; i++) largest = Math.Max(largest, Math.Abs(equations[9 * i + i]));
        double tolerance = largest * 1e-9;
        for (int i = 0; i < 8; i++)
        {
            int pivot = i;
            for (int j = i + 1; j < 8; j++)
                if (Math.Abs(equations[9 * j + i]) > Math.Abs(equations[9 * pivot + i])) pivot = j;
            if (!(Math.Abs(equations[9 * pivot + i]) > tolerance)) return false;
            if (pivot != i)
            {
                for (int k = i; k < 9; k++)
                {
                    double swap = equations[9 * i + k];
                    equations[9 * i + k] = equations[9 * pivot + k];
                    equations[9 * pivot + k] = swap;
                }
            }
            for (int j = i + 1; j < 8; j++)
            {
                double factor = equations[9 * j + i] / equations[9 * i + i];
                for (int k = i + 1; k < 9; k++) equations[9 * j + k] -= factor * equations[9 * i + k];
            }
        }

        for (int i = 7; i >= 0; i--)
        {
            double rhs = equations[9 * i + 8];
            for (int j = i + 1; j < 8; j++) rhs -= equations[9 * i + j] * result[j];
            result[i] = rhs / equations[9 * i + i];
        }
        return true;
    }
}
