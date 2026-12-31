namespace TimeCraft;

internal sealed class WideMatcher
{
    const int MaxPerRegion = 28;
    const int GridSize = 16;
    const int VelocitySpan = 24;
    const double VoteSize = 6;

    readonly record struct Anchor(Star Star, int Region);
    readonly record struct Match(int Id, int Detection, double Score, double Distance);
    readonly record struct Sample(int Frame, SkyMap Map);
    readonly record struct Offset(double X, double Y);
    readonly record struct Vote(int Count, int Regions);
    sealed record Measurement(SkyFit Fit, Match[] Matches,SkyPair[] Pairs);

    readonly Anchor[] anchors;
    readonly Offset[] residuals;
    readonly List<Sample> history = [new(0, SkyMap.Identity)];
    readonly (double X, double Y)[] checks;
    readonly int width, height;
    readonly double lens;
    internal SkyPair[] LastPairs {get;private set;}=[];
    int frame;

    internal (double X, double Y)[] Points => anchors.Select(a => (a.Star.X, a.Star.Y)).ToArray();

    internal WideMatcher(StarField reference, TargetBox box,double lens=0)
    {
        this.lens=lens;
        width = reference.Width;
        height = reference.Height;
        if (width <= 0 || height <= 0 || box.Width <= 0 || box.Height <= 0 || !box.Contains(0, 0, width, height))
            throw new InvalidDataException("广域星空选框或跟踪画幅无效");

        int columns = box.Width >= 2 * box.Height ? 5 : 4;
        var regions = Enumerable.Range(0, 3 * columns).Select(_ => new List<Star>()).ToArray();
        foreach (var star in reference.Stars.Where(Valid).OrderByDescending(s => s.Flux))
        {
            double x = (star.X - box.X) / box.Width, y = (star.Y - box.Y) / box.Height;
            if (x < 0 || x >= 1 || y < 0 || y >= 1) continue;
            int col = (int)(x * columns), row = (int)(y * 3);
            var region = regions[row * columns + col];
            if (region.All(s => Squared(s.X - star.X, s.Y - star.Y) >= 36)) region.Add(star);
        }

        // Reserve one strong candidate in each small tile before using the
        // remaining quota. A bright cluster cannot fill the whole region.
        var selected = new List<Anchor>();
        for (int i = 0; i < regions.Length; i++)
        {
            int Tile(Star s)
            {
                double u = (s.X - box.X) / box.Width * columns - i % columns;
                double v = (s.Y - box.Y) / box.Height * 3 - i / columns;
                return (int)(u * 4) + 4 * (int)(v * 4);
            }
            var stars = regions[i];
            var spread = stars.DistinctBy(Tile).ToArray();
            selected.AddRange(spread.Concat(stars.Except(spread)).Take(MaxPerRegion).Select(s => new Anchor(s, i)));
        }
        anchors = selected.ToArray();
        if (anchors.Length < 12 || regions.Count(r => r.Count >= 2) < 3)
            throw new InvalidDataException("请扩大选框，在至少 3 个区域包含共 12 颗分散的亮星，并避开地景和云层");
        residuals = new Offset[anchors.Length];
        checks = (from y in new[] { (double)box.Y, box.Cy, box.Y + (double)box.Height }
                  from x in new[] { (double)box.X, box.Cx, box.X + (double)box.Width }
                  select (x, y)).ToArray();
    }

    internal SkyFit? Next(StarField field, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (field.Width != width || field.Height != height) throw new InvalidDataException("广域星空跟踪画幅发生变化");

        int next = frame + 1;
        int elapsed = next - history[^1].Frame;
        if (field.Stars.Length < 12)
        {
            frame = next;
            return null;
        }

        var grid = new DetectionGrid(field);
        var predictions = new Offset[anchors.Length];
        for (int i = 0; i < anchors.Length; i++)
        {
            var p = Predict(anchors[i].Star.X, anchors[i].Star.Y, elapsed);
            predictions[i] = new(p.X + residuals[i].X, p.Y + residuals[i].Y);
        }
        var shape = checks.Select(p => Predict(p.X, p.Y, elapsed)).ToArray();
        double radius = elapsed == 1 ? (history.Count == 1 ? 5 : 3.2) : Math.Min(4.6, 3.6 + elapsed * .1);
        var hit = Measure(grid, predictions, shape, default, radius, elapsed, false, ct);
        if (hit is null)
        {
            double extent = Math.Clamp(9 + 1.15 * elapsed, 12, 112);
            var consensus = FindOffsets(grid, predictions, extent, ct);
            foreach (var shift in consensus)
            {
                var candidate = Measure(grid, predictions, shape, shift, Math.Min(6, 4.55 + .025 * elapsed), elapsed, true, ct);
                if (candidate is null) continue;
                if (hit is not null &&
                    Math.Min(hit.Fit.Inliers, candidate.Fit.Inliers) >= .8 * Math.Max(hit.Fit.Inliers, candidate.Fit.Inliers) &&
                    Disagree(hit.Fit.Map, candidate.Fit.Map))
                {
                    // Two incompatible solutions with similar support are ambiguous.
                    hit = null;
                    break;
                }
                if (hit is null || candidate.Fit.Inliers > hit.Fit.Inliers) hit = candidate;
            }
        }
        ct.ThrowIfCancellationRequested();
        frame = next;
        if (hit is null) return null;

        LastPairs=hit.Pairs;
        UpdateResiduals(grid, hit, elapsed);
        history.Add(new(frame, hit.Fit.Map));
        // The slope is measured over multiple frames to reduce centroid noise.
        // Keeping accepted times preserves the extrapolation when cloud frames are missing.
        while (history.Count > 2 && history[1].Frame <= frame - VelocitySpan) history.RemoveAt(0);
        return hit.Fit;
    }

    internal SkyFit? Refit(StarField field, SkyMap prediction, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (field.Width != width || field.Height != height) throw new InvalidDataException("广域星空跟踪画幅发生变化");
        if (field.Stars.Length < 12 || !prediction.Valid) return null;

        const double searchRadius = 4.8;
        var grid = new DetectionGrid(field);
        Offset[] PredictStars(SkyMap map) => anchors.Select(a => Project(map, a.Star.X, a.Star.Y)).ToArray();

        (SkyFit Fit, int Support)? Try(SkyMap map, Offset[] predictions)
        {
            var shape = checks.Select(p => Project(map, p.X, p.Y)).ToArray();
            var candidate = Measure(grid, predictions, shape, default, searchRadius, 1, true, ct);
            if (candidate is null || !candidate.Fit.Map.Valid || !candidate.Fit.Map.Inverse().Valid) return null;

            // Require independent support at the measured positions in the original image.
            // Distances in rectified coordinates vary with the location in the image.
            Span<int> regions = stackalloc int[15];
            regions.Clear();
            int support = 0;
            foreach (var pair in candidate.Pairs)
            {
                var p = Project(candidate.Fit.Map, pair.X, pair.Y);
                if (!(Squared(p.X - pair.U, p.Y - pair.V) <= 2.5 * 2.5)) continue;
                regions[pair.Region]++;
                support++;
            }
            int covered = 0;
            foreach (int count in regions)
                if (count >= 3) covered++;
            return covered >= 3 && support >= Math.Max(12, (candidate.Pairs.Length + 1) / 2)
                ? (candidate.Fit, support) : null;
        }

        var initial = PredictStars(prediction);
        var direct = Try(prediction, initial);
        int visible = initial.Count(p => p.X >= 0 && p.X < width && p.Y >= 0 && p.Y < height);
        if (direct is { } solid && solid.Support >= Math.Max(24, visible / 4)) return solid.Fit;

        var candidates = new List<(SkyFit Fit, int Support)>();
        if (direct is { } nearby) candidates.Add(nearby);
        var center = Project(prediction, checks[4].X, checks[4].Y);
        double aspect = (double)width / height;
        var origin = SkyLens.Rectify(center.X / width, center.Y / height, lens, aspect);
        foreach (var shift in FindOffsets(grid, initial, 72, ct))
        {
            if (shift == default) continue;
            // A correction measured in image pixels is a different displacement
            // at each location under the lens model. Translate the prediction
            // in rectified coordinates using the displacement at the box centre.
            var moved = SkyLens.Rectify((center.X + shift.X) / width, (center.Y + shift.Y) / height, lens, aspect);
            var corrected = prediction.Then(new SkyMap(1, 0, moved.X - origin.X, 0, 1, moved.Y - origin.Y, 0, 0));
            if (corrected.Valid && Try(corrected, PredictStars(corrected)) is { } hit) candidates.Add(hit);
        }
        if (candidates.Count == 0) return null;
        var best = candidates.MaxBy(c => c.Support);
        return candidates.Any(c => c.Support >= .8 * best.Support && Disagree(c.Fit.Map, best.Fit.Map))
            ? null : best.Fit;
    }

    Offset Project(SkyMap map, double x, double y)
    {
        var p = SkyLens.Project(map,x / width, y / height,lens,(double)width/height);
        return new(p.X * width, p.Y * height);
    }

    Offset Predict(double x, double y, int elapsed)
    {
        var latest = history[^1];
        var p = Project(latest.Map, x, y);
        if (history.Count < 2) return p;
        var first = history[0];
        var q = Project(first.Map, x, y);
        double dt = (double)elapsed / (latest.Frame - first.Frame);
        return new(p.X + (p.X - q.X) * dt, p.Y + (p.Y - q.Y) * dt);
    }

    Measurement? Measure(DetectionGrid grid, Offset[] predictions, Offset[] shape, Offset shift,
        double radius, int elapsed, bool recovering, CancellationToken ct)
    {
        var matches = new List<Match>();
        for (int i = 0; i < anchors.Length; i++)
        {
            if (i % 16 == 0) ct.ThrowIfCancellationRequested();
            var p = predictions[i];
            double x = p.X + shift.X, y = p.Y + shift.Y;
            var star = anchors[i].Star;
            int closest = -1;
            double best = double.PositiveInfinity, second = double.PositiveInfinity, distance = 0;
            foreach (int j in grid.Around(x, y, radius))
            {
                var s = grid.Stars[j];
                double d2 = Squared(s.X - x, s.Y - y);
                if (d2 > radius * radius || !ComparableFlux(star, s)) continue;
                double ratio = Math.Log(s.Flux / star.Flux);
                double score = d2 + .8 * ratio * ratio;
                if (score < best)
                {
                    second = best;
                    best = score;
                    closest = j;
                    distance = Math.Sqrt(d2);
                }
                else if (score < second) second = score;
            }
            if (closest >= 0 && second > best * 1.22 + .35) matches.Add(new(i, closest, best, distance));
        }
        if (matches.Count < 12) return null;
        var unique = matches.OrderBy(m => m.Score).DistinctBy(m => m.Detection).ToArray();
        var pairs = new SkyPair[unique.Length];
        for (int i = 0; i < unique.Length; i++)
        {
            var m = unique[i];
            var a = anchors[m.Id];
            var s = grid.Stars[m.Detection];
            pairs[i] = new(a.Star.X, a.Star.Y, s.X, s.Y, a.Region);
        }
        if (unique.Length < 12 || CountRegions(pairs) < 3) return null;
        var fit = SkyFit.Solve(SkyLens.Pairs(pairs,width,height,lens), width, height, ct,lens!=0);
        int floor = elapsed > 3 && anchors.Length >= 64 ? 15 : 12;
        int minimum = recovering ? Math.Max(floor, (int)Math.Ceiling(.45 * unique.Length)) : floor;
        if (fit is null || fit.Inliers < minimum || fit.Regions < 3) return null;

        // The recovered centre can move within the search envelope. The
        // rest of the box must follow approximately the same correction.
        double tolerance = (lens!=0?4:0)+radius + Math.Min(9, .12 * elapsed);
        for (int i = 0; i < checks.Length; i++)
        {
            var p = Project(fit.Map, checks[i].X, checks[i].Y);
            if (!(Squared(p.X - shape[i].X - shift.X, p.Y - shape[i].Y - shift.Y) <= tolerance * tolerance)) return null;
        }
        return new(fit, unique,pairs);
    }

    bool Disagree(SkyMap a, SkyMap b)
    {
        foreach (var (x, y) in checks)
        {
            var p = Project(a, x, y);
            var q = Project(b, x, y);
            if (Squared(p.X - q.X, p.Y - q.Y) > 36) return true;
        }
        return false;
    }

    static int CountRegions(SkyPair[] pairs)
    {
        uint mask = 0;
        foreach (var p in pairs) mask |= 1u << p.Region;
        return System.Numerics.BitOperations.PopCount(mask);
    }

    Offset[] FindOffsets(DetectionGrid grid, Offset[] predictions, double radius, CancellationToken ct)
    {
        var votes = new Dictionary<(int X, int Y), Vote>();
        var bins = new HashSet<(int X, int Y)>();
        for (int i = 0; i < anchors.Length; i++)
        {
            if (i % 8 == 0) ct.ThrowIfCancellationRequested();
            bins.Clear();
            var a = anchors[i];
            var p = predictions[i];
            foreach (int j in grid.Around(p.X, p.Y, radius))
            {
                var s = grid.Stars[j];
                double x = s.X - p.X, y = s.Y - p.Y;
                if (Squared(x, y) > radius * radius || !ComparableFlux(a.Star, s)) continue;
                int left = (int)Math.Floor(x / VoteSize), top = (int)Math.Floor(y / VoteSize);
                // Overlap the bins to retain votes on boundaries.
                for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                        bins.Add((left + dx, top + dy));
            }
            foreach (var bin in bins)
            {
                votes.TryGetValue(bin, out var v);
                votes[bin] = new(v.Count + 1, v.Regions | (1 << a.Region));
            }
        }

        var results = new List<Offset>();
        foreach (var (bin, _) in votes.Where(p => p.Value.Count >= 7 &&
                     System.Numerics.BitOperations.PopCount((uint)p.Value.Regions) >= 3)
                 .OrderByDescending(p => p.Value.Count).ThenBy(p => Squared(p.Key.X, p.Key.Y)))
        {
            var offset = new Offset(bin.X * VoteSize, bin.Y * VoteSize);
            results.Add(offset);
            if (results.Count == 12) break;
        }
        return results.ToArray();
    }

    void UpdateResiduals(DetectionGrid grid, Measurement hit, int elapsed)
    {
        double limit = Math.Clamp(2.8 * hit.Fit.Rms, 2.5, 7);
        foreach (var m in hit.Matches)
        {
            var a = anchors[m.Id].Star;
            var s = grid.Stars[m.Detection];
            var p = Project(hit.Fit.Map, a.X, a.Y);
            double x = s.X - p.X, y = s.Y - p.Y;
            var old = residuals[m.Id];
            bool closeToModel = Squared(x, y) <= limit * limit;
            // A previously followed star can drift outside the global
            // projective fit because of lens distortion. Follow it locally
            // only while the consecutive measured positions remain close.
            bool consistentDrift = elapsed == 1 && m.Distance <= 1.35 &&
                Squared(x - old.X, y - old.Y) < 9 && Squared(x, y) < 24 * 24;
            if (!closeToModel && !consistentDrift) continue;
            residuals[m.Id] = new(.65 * old.X + .35 * x, .65 * old.Y + .35 * y);
        }
    }

    static bool Valid(Star s) => double.IsFinite(s.X) && double.IsFinite(s.Y) && double.IsFinite(s.Flux) && s.Flux > 0;
    static bool ComparableFlux(Star a, Star b) => b.Flux >= a.Flux * .13 && b.Flux <= a.Flux * 7.5;
    static double Squared(double x, double y) => x * x + y * y;

    sealed class DetectionGrid
    {
        readonly List<int>?[] cells;
        readonly int columns, rows;
        internal Star[] Stars { get; }

        internal DetectionGrid(StarField field)
        {
            Stars = field.Stars;
            columns = (field.Width + GridSize - 1) / GridSize;
            rows = (field.Height + GridSize - 1) / GridSize;
            cells = new List<int>?[columns * rows];
            for (int i = 0; i < Stars.Length; i++)
            {
                var s = Stars[i];
                if (!Valid(s) || s.X < 0 || s.X >= field.Width || s.Y < 0 || s.Y >= field.Height) continue;
                int index = (int)(s.Y / GridSize) * columns + (int)(s.X / GridSize);
                (cells[index] ??= []).Add(i);
            }
        }

        internal IEnumerable<int> Around(double x, double y, double radius)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y)) yield break;
            int left = Math.Clamp((int)Math.Floor((x - radius) / GridSize), 0, columns);
            int right = Math.Clamp((int)Math.Floor((x + radius) / GridSize), -1, columns - 1);
            int top = Math.Clamp((int)Math.Floor((y - radius) / GridSize), 0, rows);
            int bottom = Math.Clamp((int)Math.Floor((y + radius) / GridSize), -1, rows - 1);
            for (int row = top; row <= bottom; row++)
                for (int col = left; col <= right; col++)
                    if (cells[row * columns + col] is { } found)
                        foreach (int i in found) yield return i;
        }
    }
}
