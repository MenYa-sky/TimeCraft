using System;

namespace TimeCraft;

internal static class Twilight
{
    const int MaxFrames = 100_000;
    const int Context = 6;
    const double MinimumStep = .075;

    readonly record struct Edge(double Jump, bool Boundary);
    readonly record struct Slope(double Rate, double Noise, int Count);

    // Levels are pre-grade EV. Protected samples are excluded from all fits.
    internal static float[] Fit(float[] levels, bool[] locked, int radius, int strength, byte[]? hints=null, float[]? whole=null)
    {
        ValidateLevels(levels);
        ArgumentNullException.ThrowIfNull(locked);
        if (levels.Length != locked.Length)
            throw new ArgumentException("曝光过渡的保护标记数量与帧数不符", nameof(locked));
        if (radius is < 2 or > 30)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (strength is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(strength));

        var result = new float[levels.Length];
        if (levels.Length < 3 || strength == 0)
            return result;

        var edges = FindEdges(levels, locked, hints, whole);
        var baseline = new double[levels.Length];
        var ramp = new double[levels.Length];
        var weights = new double[radius + 1];
        for (int distance = 0; distance <= radius; distance++)
        {
            double proximity = 1 - distance / (radius + 1d);
            weights[distance] = proximity * proximity;
        }

        int start = 0;
        while (start < levels.Length)
        {
            if (Excluded(levels, locked, start))
            {
                start++;
                continue;
            }

            int end = start + 1;
            while (end < levels.Length && !Excluded(levels, locked, end) && !edges[end].Boundary)
                end++;

            for (int i = start; i < end; i++)
            {
                // Estimate the continuous lighting trend with the suspected
                // exposure offsets removed. Add each offset back as a ramp.
                double jump = edges[i].Jump;
                baseline[i] = i == start
                    ? levels[i]
                    : baseline[i - 1] + ((double)levels[i] - levels[i - 1]) - jump;
                if (jump != 0)
                    AddRamp(ramp, start, end, i, radius, jump);
            }

            if (end - start >= 3)
                for (int i = start; i < end; i++)
                {
                    double smooth = TrendCorrection(baseline, weights, start, end, i);
                    result[i] = (float)(Math.Clamp(smooth + ramp[i], -.5, .5) * (strength / 100d));
                }

            start = end;
        }

        return result;
    }

    // Index i refers to the transition from frame i-1 to frame i. This marks
    // metered candidates for review or for the global component of event detection.
    internal static bool[] ExposureSteps(float[] levels, byte[]? hints=null, bool[]? locked=null, float[]? whole=null)
    {
        ValidateLevels(levels);
        var edges = FindEdges(levels, locked, hints, whole);
        var result = new bool[edges.Length];
        for (int i = 0; i < result.Length; i++)
            result[i] = edges[i].Jump != 0;
        return result;
    }

    static void ValidateLevels(float[] levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Length > MaxFrames)
            throw new ArgumentOutOfRangeException(nameof(levels));
    }

    static bool Excluded(float[] levels, ReadOnlySpan<bool> locked, int i) =>
        (!locked.IsEmpty && locked[i]) || !float.IsFinite(levels[i]);

    // Compact signed net camera gain in 1/64 EV units. Codes 0/1 represent
    // missing/stable metadata. Codes 2/3 from early trials only have a sign.
    internal static byte Gain(double ev)
    {
        if (!double.IsFinite(ev))return 0;
        if (Math.Abs(ev)<=.025)return 1;
        int units=(int)Math.Round(Math.Min(125,Math.Abs(ev)*64));
        return (byte)(2+units*2+(ev<0?1:0));
    }
    internal static double Stops(byte hint)=>hint<4?0:((hint>>1)-1)/64d*((hint&1)==0?1:-1);

    static Edge[] FindEdges(float[] levels, ReadOnlySpan<bool> locked, byte[]? hints, float[]? whole)
    {
        if(hints!=null&&(hints.Length!=levels.Length||hints.Any(v=>v>253))||!locked.IsEmpty&&locked.Length!=levels.Length||
            whole!=null&&whole.Length!=levels.Length)
            throw new InvalidDataException("曝光过渡的拍摄参数或保护标记异常");
        var support=whole==null?null:FindEdges(whole,locked,hints,null);
        var edges = new Edge[levels.Length];
        int start = 0;
        while (start < levels.Length)
        {
            if (Excluded(levels, locked, start))
            {
                start++;
                continue;
            }

            int end = start + 1;
            while (end < levels.Length && !Excluded(levels, locked, end))
                end++;

            for (int i = start + 1; i < end; i++)
            {
                double change = (double)levels[i] - levels[i - 1];
                Slope left = MeasureSlope(levels, Math.Max(start + 1, i - Context), i);
                Slope right = MeasureSlope(levels, i + 1, Math.Min(end, i + 1 + Context));
                if (left.Count == 0 || right.Count == 0)
                {
                    // At an unsupported endpoint, allow only a strong
                    // discontinuity to split the domain.
                    double supportedRate = left.Count == 0 ? right.Rate : left.Rate;
                    if (Math.Abs(change - supportedRate) >= .40 && end - start >= 3)
                        edges[i] = new Edge(0, true);
                    continue;
                }

                double rate = (left.Rate + right.Rate) * .5;
                double jump = change - rate;
                double size = Math.Abs(jump);
                double noise = Math.Max(left.Noise, right.Noise);
                // A reliable unchanged shutter / ISO / aperture is evidence
                // against redistributing a scene-light change as camera gain.
                byte hint=hints?[i]??0;
                double stops=Stops(hint);
                // Metering uses the rendered proxy. Allow tone compression and
                // minor exposure bias without treating an unrelated floodlight
                // as part of a small camera gain change.
                bool camera=hint switch
                {
                    2=>jump>0,3=>jump<0,
                    >3=>jump*stops>0 && size<=.065+1.55*Math.Abs(stops) && size>=.16*Math.Abs(stops)-.025,
                    _=>false
                };
                if (size < (camera ? Math.Max(.035, .015 + 2 * noise) : Math.Max(MinimumStep, .025 + 4 * noise)) && size < 1)
                    continue;

                bool contradictsTrend = Math.Abs(rate) >= .008 && rate * jump < 0;
                double largestStep = contradictsTrend ? 1 : .80;
                bool supported=support==null||support[i].Jump*jump>0&&
                    size<=.065+1.55*Math.Abs(support[i].Jump)&&size>=.18*Math.Abs(support[i].Jump)-.025;
                bool exposure = supported && (hint==0||camera) && left.Count >= 3 && right.Count >= 3 &&
                    size <= largestStep &&
                    Math.Abs(left.Rate - right.Rate) <= .018 + .16 * size &&
                    Math.Abs(rate) <= .06 + .30 * size;

                // Weak candidates near an endpoint do not justify
                // separate regressions. Large cuts still isolate both sides.
                if (exposure)
                    edges[i] = new Edge(jump, false);
                else if (size >= .24 || left.Count >= 3 && right.Count >= 3)
                    edges[i] = new Edge(0, true);
            }

            // A brief rise and return (or an occlusion) is not a persistent
            // exposure change. Preserve the interval and its neighbors.
            for (int i = start + 1; i < end; i++)
            {
                if (edges[i].Jump == 0 && !edges[i].Boundary)
                    continue;
                double change = (double)levels[i] - levels[i - 1];
                for (int j = i + 1; j < Math.Min(end, i + 4); j++)
                {
                    if (edges[j].Jump == 0 && !edges[j].Boundary)
                        continue;
                    double next = (double)levels[j] - levels[j - 1];
                    double previousJump = edges[i].Jump == 0 ? change : edges[i].Jump;
                    double nextJump = edges[j].Jump == 0 ? next : edges[j].Jump;
                    if (previousJump * nextJump < 0 &&
                        Math.Abs(previousJump + nextJump) <= .045 + .25 * Math.Min(Math.Abs(previousJump), Math.Abs(nextJump)))
                    {
                        edges[i] = new Edge(0, true);
                        edges[j] = new Edge(0, true);
                    }
                    break;
                }
            }

            start = end;
        }

        return edges;
    }

    static Slope MeasureSlope(float[] levels, int start, int end)
    {
        int count = end - start;
        if (count == 0)
            return default;
        Span<double> differences = stackalloc double[Context];
        differences = differences[..count];
        for (int i = 0; i < count; i++)
            differences[i] = (double)levels[start + i] - levels[start + i - 1];
        differences.Sort();
        double rate = Median(differences);
        for (int i = 0; i < count; i++)
            differences[i] = Math.Abs(differences[i] - rate);
        differences.Sort();

        // Include the outer quartile for alternating exposures. A narrow
        // median deviation alone can hide alternate-frame flicker.
        double noise = Math.Max(Median(differences), .5 * differences[3 * count / 4]);
        return new Slope(rate, noise, count);
    }

    static double Median(ReadOnlySpan<double> sorted) =>
        (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) * .5;

    static void AddRamp(double[] ramp, int start, int end, int edge, int radius, double jump)
    {
        int halfWidth = Math.Min(radius, Math.Min(edge - start, end - edge));
        int first = edge - halfWidth;
        int count = 2 * halfWidth;
        for (int offset = 1; offset < count - 1; offset++)
        {
            double t = (double)offset / (count - 1);
            double smooth = t * t * (3 - 2 * t);
            ramp[first + offset] += jump * (smooth - (offset < halfWidth ? 0 : 1));
        }
    }

    static double TrendCorrection(double[] baseline, double[] weights, int start, int end, int center)
    {
        int radius = weights.Length - 1;
        double w = 0, x = 0, xx = 0, xxx = 0, xxxx = 0, y = 0, xy = 0, xxy = 0;
        double value = baseline[center];
        for (int i = Math.Max(start, center - radius); i < Math.Min(end, center + radius + 1); i++)
        {
            double weight = weights[Math.Abs(i - center)];
            double offset = (i - center) / (double)radius;
            double delta = baseline[i] - value;
            double offsetSquared = offset * offset;
            w += weight;
            x += weight * offset;
            xx += weight * offsetSquared;
            xxx += weight * offsetSquared * offset;
            xxxx += weight * offsetSquared * offsetSquared;
            y += weight * delta;
            xy += weight * offset * delta;
            xxy += weight * offsetSquared * delta;
        }

        // At a sequence end, fitting the linear and quadratic terms avoids
        // stopping the natural ramp or overshooting its range.
        double a = xx - x * x / w;
        double b = xxx - x * xx / w;
        double c = xxxx - xx * xx / w;
        double d = xy - x * y / w;
        double e = xxy - xx * y / w;
        double determinant = a * c - b * b;
        if (determinant <= 1e-12)
            return 0;
        double linear = (d * c - e * b) / determinant;
        double quadratic = (e * a - d * b) / determinant;
        double correction = (y - linear * x - quadratic * xx) / w;

        double previous = baseline[Math.Max(start, center - 1)] - value;
        double next = baseline[Math.Min(end - 1, center + 1)] - value;
        return Math.Clamp(correction, Math.Min(0, Math.Min(previous, next)), Math.Max(0, Math.Max(previous, next)));
    }
}
