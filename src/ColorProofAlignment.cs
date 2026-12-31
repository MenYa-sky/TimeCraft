namespace TimeCraft;

internal readonly record struct ColorProofMap(
    double OffsetX, double OffsetY, double XX, double XY, double YX, double YY, double Radial)
{
    internal static ColorProofMap Identity => new(0, 0, 1, 0, 0, 1, 0);

    // Coordinates use the image centre as the origin and a unit equal to its long edge.
    public (double X, double Y) ReferenceAt(double x, double y)
    {
        double r = Radial * (x * x + y * y);
        return (OffsetX + (XX + r) * x + XY * y, OffsetY + YX * x + (YY + r) * y);
    }

    internal bool Plausible => Math.Abs(OffsetX) <= .09 && Math.Abs(OffsetY) <= .09 &&
        XX is >= .84 and <= 1.16 && YY is >= .84 and <= 1.16 &&
        Math.Abs(XY) <= .10 && Math.Abs(YX) <= .10 && Math.Abs(Radial) <= .32;
}

internal sealed record ColorProofAlignment(
    ColorProofMap Map, int ControlPoints, int CandidatePoints, int CoveredGridCells,
    double MedianCorrelation, double MedianResidualPixels, double P95ResidualPixels);

internal static partial class ColorProof
{
    readonly record struct Match(double X, double Y, double RefX, double RefY, double Score);

    static (ColorProofAlignment? Alignment, string Message) Align(Frame current, Frame reference, CancellationToken ct)
    {
        int edge = Math.Min(Math.Min(LongEdge(current), LongEdge(reference)), 480);
        if (edge < 80 || Math.Min(Math.Min(current.Width, current.Height), Math.Min(reference.Width, reference.Height)) < 44)
            return (null, "图像尺寸不足，无法核验配准");
        var a = new RegistrationPlane(current, edge, ct);
        var b = new RegistrationPlane(reference, edge, ct);
        int radius = Math.Clamp((int)Math.Round(edge * .059), 5, 30);
        var matches = new List<Match>();
        const int gridCols = 11, gridRows = 9;
        for (int j = 0; j < gridRows; j++)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < gridCols; i++)
            {
                int x = (int)Math.Round((a.Width - 1) * (.09 + .82 * i / (gridCols - 1)));
                int y = (int)Math.Round((a.Height - 1) * (.09 + .82 * j / (gridRows - 1)));
                if (Locate(a, b, x, y, ColorProofMap.Identity, radius, 2, .61, .030) is { } hit)
                    matches.Add(hit);
            }
        }
        var preliminary = RobustMap(matches, a, 2.5, .45, ct);
        if (preliminary == null)
            return (null, "两图缺少分布一致的纹理对应点，无法核验配准");

        int fineEdge = Math.Min(Math.Min(LongEdge(current), LongEdge(reference)), 1040);
        var fineA = fineEdge == edge ? a : new RegistrationPlane(current, fineEdge, ct);
        var fineB = fineEdge == edge ? b : new RegistrationPlane(reference, fineEdge, ct);
        var refined = new List<Match>();
        int search = Math.Clamp((int)Math.Round(fineEdge * .006), 4, 8);
        // Only revisit verifiable coarse matches. This keeps the fine search from
        // making a second unrelated feature appear to confirm the coarse model.
        foreach (var hit in preliminary.Value.Inliers)
        {
            ct.ThrowIfCancellationRequested();
            int x = (int)Math.Round(fineA.PixelX(hit.X));
            int y = (int)Math.Round(fineA.PixelY(hit.Y));
            if (Locate(fineA, fineB, x, y, preliminary.Value.Map, search, 3, .66, .012) is { } found)
                refined.Add(found);
        }
        var fit = RobustMap(refined, fineA, 1.65, .62, ct);
        if (fit == null || fit.Value.Inliers.Length < .40 * preliminary.Value.Inliers.Length)
            return (null, "细化配准缺少稳定对应点，无法可靠比较颜色");

        var (map, inliers, cells) = fit.Value;
        var error = inliers.Select(hit => Math.Sqrt(ResidualSquared(map, hit)) * LongEdge(current))
            .OrderBy(value => value).ToArray();
        double correlation = Median(inliers.Select(hit => hit.Score));
        if (correlation < .69)
            return (null, "对应点纹理相似度偏低，无法可靠比较颜色");
        return (new(map, inliers.Length, matches.Count, cells, correlation, Quantile(error, .5), Quantile(error, .95)),
            "已核验同一画面内的纹理对应关系");
    }

    static Match? Locate(RegistrationPlane a, RegistrationPlane b, int x, int y, ColorProofMap map,
        int search, int step, double minScore, double minMargin)
    {
        int sideSamples = step == 3 ? 13 : 9;
        int count = sideSamples * sideSamples, border = sideSamples / 2 * step;
        if (x < border + 1 || y < border + 1 || x >= a.Width - border - 1 || y >= a.Height - border - 1)
            return null;
        var (expectedX, expectedY) = map.ReferenceAt(a.NormX(x), a.NormY(y));
        int centerX = (int)Math.Round(b.PixelX(expectedX)), centerY = (int)Math.Round(b.PixelY(expectedY));
        int left = Math.Max(border + 1, centerX - search), right = Math.Min(b.Width - border - 2, centerX + search);
        int top = Math.Max(border + 1, centerY - search), bottom = Math.Min(b.Height - border - 2, centerY + search);
        if (right - left < 2 || bottom - top < 2) return null;

        Span<float> template = stackalloc float[count];
        float sum = 0;
        int n = 0;
        for (int dy = -border; dy <= border; dy += step)
        {
            int row = (y + dy) * a.Width + x;
            for (int dx = -border; dx <= border; dx += step)
            {
                float sample = a.Feature[row + dx];
                if (!float.IsFinite(sample)) return null;
                template[n++] = sample;
                sum += sample;
            }
        }
        float mean = sum / count, norm = 0;
        for (int i = 0; i < template.Length; i++)
        {
            template[i] -= mean;
            norm += template[i] * template[i];
        }
        if (norm < count * .00000016f) return null;

        int width = right - left + 1;
        Span<float> scores = stackalloc float[width * (bottom - top + 1)];
        float peak = -1;
        int bestX = left, bestY = top;
        for (int j = top; j <= bottom; j++)
        for (int i = left; i <= right; i++)
        {
            float total = 0, squares = 0, dot = 0;
            int k = 0;
            for (int dy = -border; dy <= border; dy += step)
            {
                int row = (j + dy) * b.Width + i;
                for (int dx = -border; dx <= border; dx += step)
                {
                    float value = b.Feature[row + dx];
                    total += value;
                    squares += value * value;
                    dot += value * template[k++];
                }
            }
            float variance = squares - total * total / count;
            float score = variance >= count * .00000004f ? dot / MathF.Sqrt(norm * variance) : -1;
            scores[(j - top) * width + i - left] = score;
            if (score > peak) (peak, bestX, bestY) = (score, i, j);
        }
        if (peak < minScore || bestX == left || bestX == right || bestY == top || bestY == bottom)
            return null;

        // Ignore the peak's immediate neighbourhood when checking for duplicate features.
        for (int j = top; j <= bottom; j++)
        for (int i = left; i <= right; i++)
        {
            if (Math.Abs(i - bestX) <= 4 && Math.Abs(j - bestY) <= 4) continue;
            if (scores[(j - top) * width + i - left] >= peak - minMargin) return null;
        }

        int best = (bestY - top) * width + bestX - left;
        double dxFine = PeakOffset(scores[best - 1], peak, scores[best + 1]);
        double dyFine = PeakOffset(scores[best - width], peak, scores[best + width]);
        return new(a.NormX(x), a.NormY(y), b.NormX(bestX + dxFine), b.NormY(bestY + dyFine), peak);
    }

    static double PeakOffset(float before, float peak, float after)
    {
        double curve = 2d * peak - before - after;
        return curve > .00001 && before > -.99 && after > -.99
            ? Math.Clamp(.5 * (after - before) / curve, -.5, .5) : 0;
    }

    static (ColorProofMap Map, Match[] Inliers, int Cells)? RobustMap(
        List<Match> matches, RegistrationPlane a, double maxError, double requiredFraction, CancellationToken ct)
    {
        int required = Math.Max(7, (int)Math.Ceiling(matches.Count * requiredFraction));
        if (matches.Count < required) return null;
        double tolerance = maxError / a.Edge;
        double threshold = tolerance * tolerance;
        var random = new Random(17261);
        var sample = new Match[4];
        ColorProofMap best = ColorProofMap.Identity;
        double bestScore = -1;
        for (int attempt = 0; attempt < 220; attempt++)
        {
            if ((attempt & 31) == 0) ct.ThrowIfCancellationRequested();
            for (int i = 0; i < sample.Length; i++)
                sample[i] = matches[random.Next(matches.Count)];
            var candidate = attempt == 0 ? Fit(matches, false) : Fit(sample, attempt % 3 == 0);
            if (candidate is not { Plausible: true } map) continue;
            double score = 0;
            foreach (var hit in matches)
            {
                double error = ResidualSquared(map, hit);
                if (error <= threshold) score += 1 + .20 * hit.Score - .20 * error / threshold;
            }
            if (score > bestScore) (bestScore, best) = (score, map);
        }
        if (bestScore < 0) return null;
        var inliers = matches.Where(hit => ResidualSquared(best, hit) <= threshold).ToArray();
        if (inliers.Length < required) return null;

        // Permit a single radial term only when a spatially spread sample shows
        // a useful improvement over the affine fit.
        var affine = Fit(inliers, false);
        if (affine is not { Plausible: true }) return null;
        best = affine.Value;
        if (inliers.Length >= 12 && GridCells(inliers, a) >= 6)
        {
            var radial = Fit(inliers, true);
            if (radial is { Plausible: true } candidate &&
                Median(inliers.Select(hit => ResidualSquared(candidate, hit))) <
                .73 * Median(inliers.Select(hit => ResidualSquared(best, hit))))
                best = candidate;
        }
        inliers = matches.Where(hit => ResidualSquared(best, hit) <= threshold).ToArray();
        var refit = Fit(inliers, best.Radial != 0);
        if (refit is { Plausible: true } fitted) best = fitted;
        inliers = matches.Where(hit => ResidualSquared(best, hit) <= threshold).ToArray();
        int cells = GridCells(inliers, a);
        if (inliers.Length < required || cells < 4 ||
            inliers.Max(hit => hit.X) - inliers.Min(hit => hit.X) < .37 * a.Width / a.Edge ||
            inliers.Max(hit => hit.Y) - inliers.Min(hit => hit.Y) < .32 * a.Height / a.Edge)
            return null;
        return (best, inliers, cells);
    }

    static int GridCells(IEnumerable<Match> matches, RegistrationPlane a)
    {
        var cells = new HashSet<int>();
        foreach (var hit in matches)
        {
            int x = Math.Clamp((int)(3 * a.PixelX(hit.X) / a.Width), 0, 2);
            int y = Math.Clamp((int)(3 * a.PixelY(hit.Y) / a.Height), 0, 2);
            cells.Add(3 * y + x);
        }
        return cells.Count;
    }

    static ColorProofMap? Fit(IReadOnlyList<Match> points, bool radial)
    {
        int n = radial ? 7 : 6;
        var rows = new double[n, n + 1];
        Span<double> xRow = stackalloc double[7];
        Span<double> yRow = stackalloc double[7];
        xRow.Clear();
        yRow.Clear();
        foreach (var hit in points)
        {
            double r2 = hit.X * hit.X + hit.Y * hit.Y;
            xRow[0] = 1; xRow[2] = hit.X; xRow[3] = hit.Y; xRow[6] = hit.X * r2;
            yRow[1] = 1; yRow[4] = hit.X; yRow[5] = hit.Y; yRow[6] = hit.Y * r2;
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++)
                    rows[i, j] += xRow[i] * xRow[j] + yRow[i] * yRow[j];
                rows[i, n] += xRow[i] * hit.RefX + yRow[i] * hit.RefY;
            }
        }
        for (int i = 0; i < n; i++)
        {
            int pivot = i;
            for (int j = i + 1; j < n; j++)
                if (Math.Abs(rows[j, i]) > Math.Abs(rows[pivot, i])) pivot = j;
            if (Math.Abs(rows[pivot, i]) < 1e-9) return null;
            for (int j = i; j <= n; j++) (rows[i, j], rows[pivot, j]) = (rows[pivot, j], rows[i, j]);
            double weight = rows[i, i];
            for (int j = i; j <= n; j++) rows[i, j] /= weight;
            for (int k = 0; k < n; k++)
            {
                if (k == i) continue;
                double factor = rows[k, i];
                for (int j = i; j <= n; j++) rows[k, j] -= factor * rows[i, j];
            }
        }
        return new(rows[0, n], rows[1, n], rows[2, n], rows[3, n], rows[4, n], rows[5, n], radial ? rows[6, n] : 0);
    }

    static double ResidualSquared(ColorProofMap map, Match hit)
    {
        var (x, y) = map.ReferenceAt(hit.X, hit.Y);
        return (x - hit.RefX) * (x - hit.RefX) + (y - hit.RefY) * (y - hit.RefY);
    }

    sealed class RegistrationPlane
    {
        public float[] Feature { get; }
        public int Width { get; }
        public int Height { get; }
        public int Edge { get; }
        public double NormX(double x) => (x - (Width - 1) * .5) / Edge;
        public double NormY(double y) => (y - (Height - 1) * .5) / Edge;
        public double PixelX(double x) => x * Edge + (Width - 1) * .5;
        public double PixelY(double y) => y * Edge + (Height - 1) * .5;

        public RegistrationPlane(Frame frame, int edge, CancellationToken ct)
        {
            Edge = edge;
            (Width, Height) = FitSize(frame, edge);
            var luma = new float[Width * Height];
            float scaleX = (float)frame.Width / Width, scaleY = (float)frame.Height / Height;
            for (int y = 0; y < Height; y++)
            {
                if ((y & 15) == 0) ct.ThrowIfCancellationRequested();
                for (int x = 0; x < Width; x++)
                {
                    float sx = (x + .5f) * scaleX - .5f, sy = (y + .5f) * scaleY - .5f;
                    if (scaleX > 1.3f || scaleY > 1.3f)
                    {
                        float dx = .28f * scaleX, dy = .28f * scaleY;
                        luma[y * Width + x] = (RegistrationLuma(sx - dx, sy - dy) + RegistrationLuma(sx + dx, sy - dy) +
                            RegistrationLuma(sx - dx, sy + dy) + RegistrationLuma(sx + dx, sy + dy)) * .25f;
                    }
                    else luma[y * Width + x] = RegistrationLuma(sx, sy);
                }
            }

            float RegistrationLuma(float x, float y)
            {
                var value = Sample(frame, Math.Clamp(x, 0, frame.Width - 1), Math.Clamp(y, 0, frame.Height - 1));
                return value.Opaque ? (float)((.2126 * value.R + .7152 * value.G + .0722 * value.B) / 255) : float.NaN;
            }

            // Remove broad tonal differences only from the feature plane. Report
            // and visual comparison use the input colour codes.
            Feature = new float[luma.Length];
            Array.Fill(Feature, float.NaN);
            int spacing = edge >= 700 ? 2 : 1;
            int outerRadius = 2 * spacing, vertical = Width * spacing;
            for (int y = outerRadius; y < Height - outerRadius; y++)
            {
                if ((y & 31) == 0) ct.ThrowIfCancellationRequested();
                for (int x = outerRadius; x < Width - outerRadius; x++)
                {
                    int i = y * Width + x;
                    float inner = (4 * luma[i] + luma[i - spacing] + luma[i + spacing] + luma[i - vertical] + luma[i + vertical]) / 8;
                    float outer = (luma[i - outerRadius] + luma[i + outerRadius] + luma[i - 2 * vertical] + luma[i + 2 * vertical] +
                        luma[i - vertical - spacing] + luma[i - vertical + spacing] +
                        luma[i + vertical - spacing] + luma[i + vertical + spacing]) / 8;
                    Feature[i] = inner - outer;
                }
            }
        }
    }
}
