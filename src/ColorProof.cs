namespace TimeCraft;

internal readonly record struct ColorProofChannel(double Red, double Green, double Blue);
internal readonly record struct ColorProofPercentiles(double Median, double P95);
internal sealed record ColorProofLevels(
    double MeanLStar, double MedianLStar, double ShadowClipPercent, double HighlightClipPercent,
    ColorProofChannel ShadowClipByChannel, ColorProofChannel HighlightClipByChannel);
internal sealed record ColorProofMetrics(
    int Pixels, ColorProofLevels Current, ColorProofLevels Reference, ColorProofChannel ChannelBias,
    ColorProofPercentiles DeltaE76, ColorProofPercentiles AbsoluteDeltaL, double MeanDeltaL);
internal sealed record ColorProofGuidance(
    double? MidtoneExposureEv, bool ExposureBounded, double? NeutralDeltaA, double? NeutralDeltaB,
    int MidtonePixels, int NeutralPixels);

internal sealed record ColorProofResult(
    ColorProofAlignment? Alignment, double Coverage, string Message, ColorProofMetrics? Metrics = null,
    ColorProofGuidance? Guidance = null, Frame? Current = null, Frame? Reference = null, Frame? Difference = null)
{
    public bool Accepted => Metrics != null;
}

internal static partial class ColorProof
{
    public const double MaximumHeatmapDeltaE76 = 20;
    static readonly double[] LinearCodes = Enumerable.Range(0, 256)
        .Select(i => i / 255d <= .04045 ? i / (255d * 12.92) : Math.Pow((i / 255d + .055) / 1.055, 2.4)).ToArray();

    // Both inputs must use the same sRGB display encoding and carry their orientation
    // in the pixels. The reported colour values are from this preview sampling grid.
    public static ColorProofResult Compare(Frame current, Frame reference, CancellationToken ct = default, int previewEdge = 1280)
    {
        ct.ThrowIfCancellationRequested();
        Validate(current);
        Validate(reference);
        if (previewEdge is < 80 or > 2048) throw new ArgumentOutOfRangeException(nameof(previewEdge));
        var (alignment, message) = Align(current, reference, ct);
        if (alignment == null) return new(null, 0, message);

        var (width, height) = FitSize(current, Math.Min(previewEdge, Math.Min(LongEdge(current), LongEdge(reference))));
        var currentPixels = new byte[checked(4 * width * height)];
        var referencePixels = new byte[currentPixels.Length];
        var differencePixels = new byte[currentPixels.Length];
        double currentEdge = LongEdge(current), referenceEdge = LongEdge(reference);
        double sourceX = (double)current.Width / width, sourceY = (double)current.Height / height;
        var a = new LevelsAccumulator();
        var b = new LevelsAccumulator();
        var deltaE = new Histogram(0, 400);
        var absoluteDeltaL = new Histogram(0, 100);
        var exposure = new Histogram(-5, 5, 100);
        var deltaA = new Histogram(-40, 40);
        var deltaB = new Histogram(-40, 40);
        double redBias = 0, greenBias = 0, blueBias = 0;
        int overlap = 0;
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            double cy = (y + .5) * sourceY - .5;
            double ny = (cy - (current.Height - 1) * .5) / currentEdge;
            for (int x = 0; x < width; x++)
            {
                double cx = (x + .5) * sourceX - .5;
                double nx = (cx - (current.Width - 1) * .5) / currentEdge;
                var (tx, ty) = alignment.Map.ReferenceAt(nx, ny);
                double rx = tx * referenceEdge + (reference.Width - 1) * .5;
                double ry = ty * referenceEdge + (reference.Height - 1) * .5;
                if (rx < 0 || ry < 0 || rx > reference.Width - 1 || ry > reference.Height - 1) continue;
                var left = Sample(current, cx, cy);
                var right = Sample(reference, rx, ry);
                if (!left.Opaque || !right.Opaque) continue;

                var labA = ToLab(left);
                var labB = ToLab(right);
                double dl = labB.L - labA.L, da = labB.A - labA.A, db = labB.B - labA.B;
                double distance = Math.Sqrt(dl * dl + da * da + db * db);
                int index = (y * width + x) * 4;
                Write(currentPixels, index, left);
                Write(referencePixels, index, right);
                Write(differencePixels, index, Heatmap(distance));

                a.Add(left, labA.L);
                b.Add(right, labB.L);
                absoluteDeltaL.Add(Math.Abs(dl));
                deltaE.Add(distance);
                redBias += right.R - left.R;
                greenBias += right.G - left.G;
                blueBias += right.B - left.B;
                overlap++;
                if (labA.Y is >= .075 and <= .62 && labB.Y is >= .075 and <= .62 &&
                    left.NoClipping && right.NoClipping)
                {
                    exposure.Add(Math.Log2(labB.Y / labA.Y));
                    if (labA.ChromaSquared < 20 * 20 && labB.ChromaSquared < 20 * 20)
                    {
                        deltaA.Add(da);
                        deltaB.Add(db);
                    }
                }
            }
        }

        double coverage = (double)overlap / (width * height);
        if (coverage < .65)
            return new(alignment, coverage, "可用交集少于当前预览的 65%，无法可靠比较颜色");
        var leftStats = a.Summarize(overlap);
        var rightStats = b.Summarize(overlap);
        var metrics = new ColorProofMetrics(overlap, leftStats, rightStats,
            new(redBias / overlap, greenBias / overlap, blueBias / overlap),
            deltaE.Summarize(), absoluteDeltaL.Summarize(), rightStats.MeanLStar - leftStats.MeanLStar);
        int needed = Math.Max(128, overlap / 40);
        double? ev = exposure.Count >= needed ? exposure.At(.5) : null;
        var guidance = new ColorProofGuidance(ev.HasValue ? Math.Clamp(ev.Value, -1, 1) : null, Math.Abs(ev ?? 0) > 1,
            deltaA.Count >= needed ? deltaA.At(.5) : null, deltaB.Count >= needed ? deltaB.At(.5) : null,
            exposure.Count, deltaA.Count);

        return new(alignment, coverage, message, metrics, guidance,
            Preview(currentPixels, "当前调色"), Preview(referencePixels, "对齐参考"), Preview(differencePixels, "ΔE76 差异"));

        Frame Preview(byte[] pixels, string kind) =>
            new(pixels, width, height, current.OriginalWidth, current.OriginalHeight, kind, 0);
    }

    static void Validate(Frame frame)
    {
        if (frame.Width < 1 || frame.Height < 1 || frame.Bgra.LongLength != 4L * frame.Width * frame.Height)
            throw new ArgumentException("颜色对照需要有效的 BGRA 图像", nameof(frame));
    }

    static int LongEdge(Frame frame) => Math.Max(frame.Width, frame.Height);

    static (int Width, int Height) FitSize(Frame frame, int edge)
    {
        double scale = (double)edge / LongEdge(frame);
        return (Math.Max(1, (int)Math.Round(frame.Width * scale)), Math.Max(1, (int)Math.Round(frame.Height * scale)));
    }

    static double Median(IEnumerable<double> values) => Quantile(values.OrderBy(value => value).ToArray(), .5);

    static double Quantile(double[] sorted, double q)
    {
        double index = q * (sorted.Length - 1);
        int lo = (int)index, hi = Math.Min(lo + 1, sorted.Length - 1);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (index - lo);
    }

    readonly record struct Rgb(double R, double G, double B, bool Opaque)
    {
        public bool NoClipping => R is > 1 and < 254 && G is > 1 and < 254 && B is > 1 and < 254;
    }

    static Rgb Sample(Frame frame, double x, double y)
    {
        int x0 = (int)x, x1 = Math.Min(x0 + 1, frame.Width - 1);
        int y0 = (int)y, y1 = Math.Min(y0 + 1, frame.Height - 1);
        double fx = x - x0, fy = y - y0;
        if (fx == 0) x1 = x0;
        if (fy == 0) y1 = y0;
        int p = 4 * (y0 * frame.Width + x0), q = 4 * (y0 * frame.Width + x1);
        int r = 4 * (y1 * frame.Width + x0), s = 4 * (y1 * frame.Width + x1);
        var bytes = frame.Bgra;
        if (bytes[p + 3] != 255 || bytes[q + 3] != 255 || bytes[r + 3] != 255 || bytes[s + 3] != 255) return default;
        return new(Interpolate(bytes, p + 2, q + 2, r + 2, s + 2, fx, fy),
            Interpolate(bytes, p + 1, q + 1, r + 1, s + 1, fx, fy),
            Interpolate(bytes, p, q, r, s, fx, fy), true);
    }

    static double Interpolate(byte[] bytes, int p, int q, int r, int s, double x, double y)
    {
        double upper = bytes[p] + x * (bytes[q] - bytes[p]);
        double lower = bytes[r] + x * (bytes[s] - bytes[r]);
        return upper + y * (lower - upper);
    }

    static void Write(byte[] bytes, int offset, Rgb sample)
    {
        bytes[offset] = (byte)(sample.B + .5);
        bytes[offset + 1] = (byte)(sample.G + .5);
        bytes[offset + 2] = (byte)(sample.R + .5);
        bytes[offset + 3] = 255;
    }

    static Rgb Heatmap(double distance)
    {
        double t = Math.Clamp(distance / MaximumHeatmapDeltaE76, 0, 1);
        return new(255 * Math.Min(1, 2 * t), 250 * (t < .5 ? 2 * t : 2 * (1 - t)),
            200 * t * (1 - t), true);
    }

    readonly record struct Lab(double L, double A, double B, double Y)
    {
        public double ChromaSquared => A * A + B * B;
    }

    static Lab ToLab(Rgb code)
    {
        double r = Linear(code.R), g = Linear(code.G), b = Linear(code.B);
        double x = (.4124564 * r + .3575761 * g + .1804375 * b) / .95047;
        double y = .2126729 * r + .7151522 * g + .0721750 * b;
        double z = (.0193339 * r + .1191920 * g + .9503041 * b) / 1.08883;
        double fy = LabCurve(y);
        return new(Math.Clamp(116 * fy - 16, 0, 100), 500 * (LabCurve(x) - fy), 200 * (fy - LabCurve(z)), y);
    }

    static double Linear(double code)
    {
        int i = (int)code;
        return i >= 255 ? 1 : LinearCodes[i] + (code - i) * (LinearCodes[i + 1] - LinearCodes[i]);
    }

    static double LabCurve(double v) => v > 216d / 24389 ? Math.Cbrt(v) : (24389d / 27 * v + 16) / 116;

    sealed class LevelsAccumulator
    {
        readonly Histogram luminance = new(0, 100);
        double sum;
        int dark, light, darkR, darkG, darkB, lightR, lightG, lightB;

        public void Add(Rgb color, double l)
        {
            luminance.Add(l);
            sum += l;
            if (color.R <= 1) darkR++;
            if (color.G <= 1) darkG++;
            if (color.B <= 1) darkB++;
            if (color.R >= 254) lightR++;
            if (color.G >= 254) lightG++;
            if (color.B >= 254) lightB++;
            if (Math.Max(color.R, Math.Max(color.G, color.B)) <= 1) dark++;
            if (Math.Min(color.R, Math.Min(color.G, color.B)) >= 254) light++;
        }

        public ColorProofLevels Summarize(int count)
        {
            double percentage = 100d / count;
            return new(sum / count, luminance.At(.5), dark * percentage, light * percentage,
                new(darkR * percentage, darkG * percentage, darkB * percentage),
                new(lightR * percentage, lightG * percentage, lightB * percentage));
        }
    }

    sealed class Histogram(double minimum, double maximum, int binsPerUnit = 10)
    {
        readonly int[] bins = new int[(int)Math.Round((maximum - minimum) * binsPerUnit) + 1];
        public int Count { get; private set; }

        public void Add(double value)
        {
            int index = Math.Clamp((int)Math.Round((value - minimum) * binsPerUnit), 0, bins.Length - 1);
            bins[index]++;
            Count++;
        }

        public double At(double q)
        {
            int rank = (int)Math.Floor((Count - 1) * q), seen = 0;
            for (int i = 0; i < bins.Length; i++)
            {
                seen += bins[i];
                if (seen > rank) return minimum + (double)i / binsPerUnit;
            }
            throw new InvalidOperationException("颜色统计缺少采样");
        }

        public ColorProofPercentiles Summarize() => new(At(.5), At(.95));
    }
}
