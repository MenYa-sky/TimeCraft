namespace TimeCraft;

internal sealed class PointMatcher
{
    const int PatchRadius = 7;
    const int PatchSize = 2 * PatchRadius + 1;
    const int SparseRadius = 6;
    const int MaxRadius = 28;
    const int MaxGrid = 2 * MaxRadius + 1;
    const int MaxWarp = 2 * (MaxRadius + PatchRadius + 1) + 1;
    const int Tiles = 4;
    const int PointsPerTile = 2;
    const double InlierDistance = 1.45;

    readonly int width, height;
    readonly TargetBox box;
    readonly Feature[] features;
    readonly float[] warped = new float[MaxWarp * MaxWarp];
    readonly double[] scores = new double[MaxGrid * MaxGrid];

    Pose last = new(1, 0, 0, 0);
    Pose velocity;
    int missing;

    internal (double X, double Y)[] Points { get; }

    internal PointMatcher(Frame reference, TargetBox box)
    {
        width = reference.Width;
        height = reference.Height;
        this.box = box;
        if (box.Width is < 64 or > 640 || box.Height is < 64 or > 640 || !box.Contains(0, 0, width, height))
            throw new InvalidDataException("请在画面内框选目标，宽和高各为 64 至 640 个代理像素。");

        features = SelectFeatures(reference);
        if (features.Length < 4 || !Spread(features.Select(p => (p.U, p.V))))
            throw new InvalidDataException("框内可辨识的细节过少或过于集中。请框选有分散清晰细节的区域。");
        Points = features.Select(p => (p.U + box.Cx, p.V + box.Cy)).ToArray();
    }

    internal SimilarityHit? Next(Frame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width != width || frame.Height != height)
            return Lost();

        int elapsed = missing + 1;
        int lookAhead = Math.Min(2, elapsed);
        Pose predicted = new(last.A + velocity.A * lookAhead, last.B + velocity.B * lookAhead,
            last.Dx + velocity.Dx * lookAhead, last.Dy + velocity.Dy * lookAhead);
        if (!predicted.Valid) predicted = last;

        Estimate? estimate = Measure(frame, predicted, 6, ct);
        if (estimate is null)
        {
            predicted = last;
            estimate = Measure(frame, predicted, Math.Min(MaxRadius, 18 + 4 * missing), ct);
        }
        if (estimate is not { } result)
            return Lost();

        // Resample towards the estimated orientation after a larger change in patch shape.
        Pose fit = result.Pose;
        if (DistanceSquared(fit.A - predicted.A, fit.B - predicted.B) > .012 * .012 &&
            Measure(frame, fit, 3, ct) is { } refined &&
            refined.Inliers >= result.Inliers && refined.Rms <= result.Rms + .05)
            result = refined;

        ct.ThrowIfCancellationRequested();
        fit = result.Pose;
        velocity = new(Math.Clamp((fit.A - last.A) / elapsed, -.12, .12),
            Math.Clamp((fit.B - last.B) / elapsed, -.12, .12),
            Math.Clamp((fit.Dx - last.Dx) / elapsed, -14, 14),
            Math.Clamp((fit.Dy - last.Dy) / elapsed, -14, 14));
        last = fit;
        missing = 0;
        return new SimilarityHit(fit.Dx, fit.Dy, Math.Sqrt(fit.ScaleSquared),
            Math.Atan2(fit.B, fit.A) * (180 / Math.PI), result.Confidence, result.Inliers, result.Rms);
    }

    SimilarityHit? Lost()
    {
        missing = Math.Min(3, missing + 1);
        return null;
    }

    Feature[] SelectFeatures(Frame frame)
    {
        int w = box.Width, h = box.Height;
        var gray = new float[w * h];
        var strength = new float[gray.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                gray[y * w + x] = Luma(frame.Bgra, (box.Y + y) * width + box.X + x);

        // Measure contrast along the weaker gradient axis to favor corners over straight edges.
        for (int y = PatchRadius; y < h - PatchRadius; y++)
            for (int x = PatchRadius; x < w - PatchRadius; x++)
            {
                double xx = 0, xy = 0, yy = 0;
                for (int j = -2; j <= 2; j += 2)
                    for (int i = -2; i <= 2; i += 2)
                    {
                        int p = (y + j) * w + x + i;
                        double gx = gray[p + 1] - gray[p - 1];
                        double gy = gray[p + w] - gray[p - w];
                        xx += gx * gx;
                        xy += gx * gy;
                        yy += gy * gy;
                    }
                strength[y * w + x] = (float)((xx + yy - Math.Sqrt(DistanceSquared(xx - yy, 2 * xy))) / 18);
            }

        var candidates = new List<(int X, int Y, float Strength)>();
        for (int y = PatchRadius; y < h - PatchRadius; y++)
            for (int x = PatchRadius; x < w - PatchRadius; x++)
            {
                float score = strength[y * w + x];
                if (score >= 16 && IsPeak(strength, w, x, y, score))
                    candidates.Add((x, y, score));
            }
        candidates.Sort((a, b) => b.Strength.CompareTo(a.Strength));

        var selected = new List<Feature>(Tiles * Tiles * PointsPerTile);
        var tileCounts = new int[Tiles * Tiles];
        double spacing = Math.Max(9, Math.Min(w, h) * .08);
        foreach (var (x, y, _) in candidates)
        {
            int tile = y * Tiles / h * Tiles + x * Tiles / w;
            if (tileCounts[tile] == PointsPerTile) continue;
            double u = x - w * .5, v = y - h * .5;
            if (selected.Any(p => DistanceSquared(u - p.U, v - p.V) < spacing * spacing)) continue;

            Kernel sparse = new(gray, w, x, y, SparseRadius, 2);
            if (sparse.Energy < 25 * sparse.Values.Length || !Distinct(gray, w, h, x, y, sparse)) continue;
            Kernel dense = new(gray, w, x, y, PatchRadius, 1);
            selected.Add(new(u, v, sparse, dense));
            tileCounts[tile]++;
            if (selected.Count == Tiles * Tiles * PointsPerTile) break;
        }
        return selected.ToArray();
    }

    static bool IsPeak(float[] values, int width, int x, int y, float score)
    {
        for (int offset = -1; offset <= 1; offset++)
        {
            int center = (y + offset) * width + x;
            if (values[center - 1] > score || values[center] > score || values[center + 1] > score)
                return false;
        }
        return true;
    }

    static bool Distinct(float[] gray, int w, int h, int x, int y, Kernel patch)
    {
        for (int j = Math.Max(SparseRadius, y - 12); j <= Math.Min(h - SparseRadius - 1, y + 12); j++)
            for (int i = Math.Max(SparseRadius, x - 12); i <= Math.Min(w - SparseRadius - 1, x + 12); i++)
                if ((Math.Abs(i - x) > 3 || Math.Abs(j - y) > 3) && patch.Score(gray, w, i, j) > .965)
                    return false;
        return true;
    }

    Estimate? Measure(Frame frame, Pose prediction, int radius, CancellationToken ct)
    {
        var matches = new List<Match>(features.Length);
        foreach (Feature feature in features)
        {
            ct.ThrowIfCancellationRequested();
            if (Locate(frame, prediction, feature, radius) is { } match)
                matches.Add(match);
        }
        ct.ThrowIfCancellationRequested();
        return RobustFit(matches, ct);
    }

    Match? Locate(Frame frame, Pose prediction, Feature feature, int radius)
    {
        int center = radius + PatchRadius + 1;
        int size = 2 * center + 1;
        var (baseX, baseY) = prediction.Apply(feature.U, feature.V);
        baseX += box.Cx;
        baseY += box.Cy;
        for (int j = -center; j <= center; j++)
        {
            double rowX = baseX - prediction.B * j;
            double rowY = baseY + prediction.A * j;
            int offset = (j + center) * size + center;
            for (int i = -center; i <= center; i++)
                warped[offset + i] = Sample(frame.Bgra, rowX + prediction.A * i, rowY + prediction.B * i);
        }

        int step = radius > 6 ? 2 : 1;
        int columns = 2 * radius / step + 1;
        for (int y = 0; y < columns; y++)
            for (int x = 0; x < columns; x++)
                scores[y * columns + x] = feature.Sparse.Score(warped, size,
                    center + x * step - radius, center + y * step - radius);

        Span<Peak> peaks = stackalloc Peak[6];
        int count = 0;
        for (int y = 0; y < columns; y++)
            for (int x = 0; x < columns; x++)
            {
                double score = scores[y * columns + x];
                if (score < .54 || (count == peaks.Length && score <= peaks[^1].Score)) continue;
                if (!SparsePeak(x, y, columns, score)) continue;
                int index = Math.Min(count, peaks.Length - 1);
                while (index > 0 && score > peaks[index - 1].Score)
                {
                    peaks[index] = peaks[index - 1];
                    index--;
                }
                peaks[index] = new(x * step - radius, y * step - radius, score);
                count = Math.Min(peaks.Length, count + 1);
            }

        if (count == 0) return null;
        double Dense(int x, int y) => feature.Dense.Score(warped, size, center + x, center + y);
        Peak best = new(0, 0, -1);
        for (int k = 0; k < count; k++)
        {
            var p = peaks[k];
            Peak refined = new(0, 0, -1);
            for (int y = Math.Max(-radius, p.Y - step); y <= Math.Min(radius, p.Y + step); y++)
                for (int x = Math.Max(-radius, p.X - step); x <= Math.Min(radius, p.X + step); x++)
                {
                    double score = Dense(x, y);
                    if (score > refined.Score) refined = new(x, y, score);
                }
            peaks[k] = refined;
            if (refined.Score > best.Score) best = refined;
        }

        if (best.Score < .76) return null;
        double runnerUp = -1;
        foreach (Peak p in peaks[..count])
            if (Math.Abs(p.X - best.X) > 2 || Math.Abs(p.Y - best.Y) > 2)
                runnerUp = Math.Max(runnerUp, p.Score);
        double gap = best.Score - runnerUp;
        if (gap < .045) return null;

        var (subX, subY) = best.Score > .999999 ? (0d, 0d) : Refine(best, Dense);
        if (!double.IsFinite(subX)) return null;
        var (targetX, targetY) = prediction.Apply(feature.U + best.X + subX, feature.V + best.Y + subY);
        double quality = best.Score * Math.Min(1, gap / .12);
        return new Match(feature.U, feature.V, targetX, targetY, quality);
    }

    bool SparsePeak(int x, int y, int size, double score)
    {
        for (int j = Math.Max(0, y - 1); j <= Math.Min(size - 1, y + 1); j++)
            for (int i = Math.Max(0, x - 1); i <= Math.Min(size - 1, x + 1); i++)
                if (scores[j * size + i] > score)
                    return false;
        return true;
    }

    static (double X, double Y) Refine(Peak peak, Func<int, int, double> dense)
    {
        int x = peak.X, y = peak.Y;
        double left = dense(x - 1, y), right = dense(x + 1, y);
        double top = dense(x, y - 1), bottom = dense(x, y + 1);
        double tl = dense(x - 1, y - 1), tr = dense(x + 1, y - 1);
        double bl = dense(x - 1, y + 1), br = dense(x + 1, y + 1);
        if (left < -.99 || right < -.99 || top < -.99 || bottom < -.99)
            return (0, 0);
        double highest = Math.Max(Math.Max(left, right), Math.Max(top, bottom));
        if (Math.Max(highest, Math.Max(Math.Max(tl, tr), Math.Max(bl, br))) > peak.Score + .015)
            return (double.NaN, double.NaN);
        double dx = (right - left) / 2, dy = (bottom - top) / 2;
        double xx = left + right - 2 * peak.Score, yy = top + bottom - 2 * peak.Score;
        double xy = (tl + br - tr - bl) / 4;
        double determinant = xx * yy - xy * xy;
        if (xx < -1e-5 && yy < -1e-5 && determinant > 1e-8 &&
            Math.Min(Math.Min(tl, tr), Math.Min(bl, br)) > -.99)
            return (Math.Clamp((xy * dy - yy * dx) / determinant, -.5, .5),
                Math.Clamp((xy * dx - xx * dy) / determinant, -.5, .5));
        return (xx < -1e-5 ? Math.Clamp(-dx / xx, -.5, .5) : 0,
            yy < -1e-5 ? Math.Clamp(-dy / yy, -.5, .5) : 0);
    }

    Estimate? RobustFit(List<Match> matches, CancellationToken ct)
    {
        int minimum = Math.Max(Math.Max(4, (features.Length + 5) / 6), (matches.Count + 1) / 2);
        if (matches.Count < minimum) return null;
        Pose best = default;
        int bestCount = 0;
        double bestError = double.PositiveInfinity;
        double minBaseline = Math.Min(box.Width, box.Height) * .20;
        double tolerance = InlierDistance * InlierDistance;

        // Every distinct pair proposes a similarity. Consensus is measured in current-frame pixels.
        for (int i = 0; i < matches.Count - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            Match p = matches[i];
            for (int j = i + 1; j < matches.Count; j++)
            {
                Match q = matches[j];
                double u = q.U - p.U, v = q.V - p.V, x = q.X - p.X, y = q.Y - p.Y;
                double denominator = DistanceSquared(u, v);
                if (denominator < minBaseline * minBaseline) continue;
                double a = (u * x + v * y) / denominator, b = (u * y - v * x) / denominator;
                Pose model = new(a, b, p.X - a * p.U + b * p.V, p.Y - b * p.U - a * p.V);
                if (!model.Valid) continue;
                int count = 0;
                double error = 0;
                foreach (Match match in matches)
                {
                    double residual = Residual(model, match);
                    if (residual > tolerance) continue;
                    count++;
                    error += residual;
                }
                if (count > bestCount || (count == bestCount && error < bestError))
                {
                    bestCount = count;
                    bestError = error;
                    best = model;
                }
            }
        }
        if (bestCount < minimum) return null;

        for (int pass = 0; pass < 2; pass++)
        {
            var support = matches.Where(m => Residual(best, m) <= tolerance).ToArray();
            if (support.Length < minimum || !Spread(support.Select(m => (m.U, m.V)))) return null;
            best = LeastSquares(support);
            if (!best.Valid) return null;
        }
        var inliers = matches.Where(m => Residual(best, m) <= tolerance).ToArray();
        if (inliers.Length < minimum || !Spread(inliers.Select(m => (m.U, m.V)))) return null;
        best = LeastSquares(inliers);
        double rms = Math.Sqrt(inliers.Average(m => Residual(best, m)));
        double confidence = inliers.Average(m => m.Quality) * Math.Sqrt(inliers.Length / (double)features.Length)
            * (1 - .4 * Math.Min(1, rms / InlierDistance));
        return new(best, Math.Clamp(confidence, 0, 1), inliers.Length, rms);
    }

    bool Spread(IEnumerable<(double U, double V)> positions)
    {
        double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
        double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
        foreach (var (u, v) in positions)
        {
            minU = Math.Min(u, minU);
            maxU = Math.Max(u, maxU);
            minV = Math.Min(v, minV);
            maxV = Math.Max(v, maxV);
        }
        return DistanceSquared((maxU - minU) / box.Width, (maxV - minV) / box.Height) >= .34 * .34;
    }

    static Pose LeastSquares(Match[] support)
    {
        double u = support.Average(m => m.U), v = support.Average(m => m.V);
        double x = support.Average(m => m.X), y = support.Average(m => m.Y);
        double numeratorA = 0, numeratorB = 0, denominator = 0;
        foreach (Match match in support)
        {
            double du = match.U - u, dv = match.V - v, dx = match.X - x, dy = match.Y - y;
            numeratorA += dx * du + dy * dv;
            numeratorB += dy * du - dx * dv;
            denominator += DistanceSquared(du, dv);
        }
        double a = numeratorA / denominator, b = numeratorB / denominator;
        return new(a, b, x - a * u + b * v, y - b * u - a * v);
    }

    static double Residual(Pose pose, Match match)
    {
        var (x, y) = pose.Apply(match.U, match.V);
        return DistanceSquared(x - match.X, y - match.Y);
    }

    float Sample(byte[] bgra, double x, double y)
    {
        if (x < 0 || y < 0 || x >= width - 1 || y >= height - 1) return -1;
        int left = (int)x, top = (int)y;
        int pixel = top * width + left;
        double fx = x - left, fy = y - top;
        double a = Luma(bgra, pixel) * (1 - fx) + Luma(bgra, pixel + 1) * fx;
        double b = Luma(bgra, pixel + width) * (1 - fx) + Luma(bgra, pixel + width + 1) * fx;
        return (float)(a * (1 - fy) + b * fy);
    }

    static int Luma(byte[] bgra, int pixel)
    {
        int i = pixel * 4;
        return (29 * bgra[i] + 150 * bgra[i + 1] + 77 * bgra[i + 2] + 128) >> 8;
    }

    static double DistanceSquared(double x, double y) => x * x + y * y;

    readonly record struct Pose(double A, double B, double Dx, double Dy)
    {
        internal double ScaleSquared => DistanceSquared(A, B);
        internal bool Valid => ScaleSquared is >= .09 and <= 12.25;
        internal (double X, double Y) Apply(double u, double v) => (Dx + A * u - B * v, Dy + B * u + A * v);
    }

    sealed record Feature(double U, double V, Kernel Sparse, Kernel Dense);
    readonly record struct Peak(int X, int Y, double Score);
    readonly record struct Match(double U, double V, double X, double Y, double Quality);
    readonly record struct Estimate(Pose Pose, double Confidence, int Inliers, double Rms);

    sealed class Kernel
    {
        readonly int radius, step;
        internal readonly float[] Values;
        internal readonly double Energy;

        internal Kernel(float[] gray, int stride, int x, int y, int radius, int step)
        {
            this.radius = radius;
            this.step = step;
            int side = 2 * radius / step + 1;
            Values = new float[side * side];
            int index = 0;
            float sum = 0;
            for (int row = y - radius; row <= y + radius; row += step)
                for (int col = x - radius; col <= x + radius; col += step)
                {
                    float value = gray[row * stride + col];
                    Values[index++] = value;
                    sum += value;
                }
            float mean = sum / Values.Length;
            for (int i = 0; i < Values.Length; i++)
            {
                Values[i] -= mean;
                Energy += Values[i] * Values[i];
            }
        }

        internal double Score(float[] gray, int stride, int x, int y)
        {
            float sum = 0, squares = 0, dot = 0;
            int index = 0;
            int first = (y - radius) * stride + x - radius;
            int last = first + 2 * radius * stride;
            for (int row = first; row <= last; row += step * stride)
                for (int pixel = row; pixel <= row + 2 * radius; pixel += step)
                {
                    float value = gray[pixel];
                    if (value < 0) return -1;
                    sum += value;
                    squares += value * value;
                    dot += value * Values[index++];
                }
            double variance = squares - sum * (double)sum / index;
            return variance < 9 * index || Energy <= 0 ? -1 : dot / Math.Sqrt(Energy * variance);
        }
    }
}
