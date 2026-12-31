namespace TimeCraft;

internal static class RidgeGuide
{
    const int Search = 28;
    const int Sample = 12;
    readonly record struct Ridge(float Y, float Width)
    {
        internal bool Found => Width > 0;
    }

    internal static byte[] Weights(int w, int h, float[] luma, byte[] sky, int strength,
        bool toSky, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (w <= 0 || h <= 0 || (long)w * h != sky.Length || luma.Length != sky.Length)
            throw new ArgumentException("原片亮度和天空蒙版尺寸不一致");

        var weights = new byte[sky.Length];
        float protection = Math.Clamp(strength, 1, 100) / 100f;
        if (h < Sample * 2 + 1) return weights;
        var draft = new int[w];
        var ridge = new Ridge[w];
        var coverage = new int[h + 1];
        var brightness = new float[h + 1];
        var variation = new float[h + 1];

        for (int x = 0; x < w; x++)
        {
            ct.ThrowIfCancellationRequested();
            float previous = luma[x];
            for (int y = 0, i = x; y < h; y++, i += w)
            {
                if ((y & 2047) == 0) ct.ThrowIfCancellationRequested();
                float value = luma[i];
                coverage[y + 1] = coverage[y] + sky[i];
                brightness[y + 1] = brightness[y] + value;
                variation[y + 1] = variation[y] + MathF.Abs(value - previous);
                previous = value;
            }
            draft[x] = DraftBoundary(coverage, h, ct);
            if (draft[x] >= 0) ridge[x] = ImageBoundary(brightness, variation, h, draft[x], protection);
        }

        for (int x = 0; x < w; x++)
        {
            ct.ThrowIfCancellationRequested();
            var edge = ridge[x];
            if (!FollowsRidge(ridge, x, protection)) edge = default;
            if (!edge.Found)
            {
                for (int y = 0, i = x; y < h; y++, i += w)
                {
                    if ((y & 2047) == 0) ct.ThrowIfCancellationRequested();
                    coverage[y + 1] = coverage[y] + sky[i];
                }
            }

            for (int y = 0, i = x; y < h; y++, i += w)
            {
                if ((y & 2047) == 0) ct.ThrowIfCancellationRequested();
                float target = edge.Found
                    ? 255 * Math.Clamp(.5f + (edge.Y - (y + .5f)) / edge.Width, 0, 1)
                    : StableTarget(coverage, h, draft[x], y, toSky);
                if (target < 0) continue;

                // The caller adds sky with max and removes it by multiplication.
                // Express both operations as the same move toward the observed alpha.
                int current = sky[i];
                if (target is > 0 and < 255)
                {
                    // A narrow tolerance keeps existing fractional edge coverage
                    // when it already agrees with the image to within measurement error.
                    float tolerance = 12 * protection;
                    target = Math.Clamp(current, Math.Max(0, target - tolerance), Math.Min(255, target + tolerance));
                }
                if (toSky && target > current)
                    weights[i] = (byte)MathF.Round(target);
                else if (!toSky && current > target)
                    weights[i] = (byte)MathF.Round(255 * (current - target) / current);
            }
        }
        return weights;
    }

    static int DraftBoundary(int[] coverage, int h, CancellationToken ct)
    {
        float best = 0;
        int boundary = -1;
        for (int y = Sample; y <= h - Sample; y++)
        {
            if ((y & 2047) == 0) ct.ThrowIfCancellationRequested();
            float above = (coverage[y] - coverage[y - Sample]) / (float)Sample;
            float below = (coverage[y + Sample] - coverage[y]) / (float)Sample;
            if (above < 150 || below > 105 || above - below < 95) continue;
            float center = (coverage[y + 2] - coverage[y - 2]) * .25f;
            float score = above - below - .35f * MathF.Abs(center - 127.5f);
            if (score <= best) continue;
            best = score;
            boundary = y;
        }
        return boundary;
    }

    static Ridge ImageBoundary(float[] light, float[] variation, int h, int draft, float protection)
    {
        int boundary = -1;
        float best = 0;
        for (int y = Math.Max(Sample, draft - Search); y <= Math.Min(h - Sample, draft + Search); y++)
        {
            float upper = Mean(light, y - Sample, y - 5);
            float lower = Mean(light, y + 5, y + Sample);
            float wide = upper - lower;
            float narrow = Mean(light, y - 5, y - 1) - Mean(light, y + 1, y + 5);

            // A star or a thin line can raise one band. The step must remain
            // visible in a second, disjoint pair of bands and exceed their texture.
            float noise = .5f * (Mean(variation, y - Sample + 1, y - 5) +
                Mean(variation, y + 6, y + Sample));
            float contrast = MathF.Min(wide, narrow);
            if (contrast < MathF.Max(.85f + .4f * protection, (.52f + .28f * protection) * noise)) continue;
            float proximity = 1 - .45f * MathF.Abs(y - draft) / Search;
            float score = (contrast - .5f * noise) * proximity;
            if (score <= best) continue;
            boundary = y;
            best = score;
        }
        if (boundary < 0) return default;

        float sky = Mean(light, boundary - Sample, boundary - 5);
        float ground = Mean(light, boundary + 5, boundary + Sample);
        float middle = .5f * (sky + ground);
        float fit = 0;
        var ridge = default(Ridge);
        int first = boundary - 4;
        float a = Smoothed(light, first);
        for (int y = first + 1; y <= boundary + 4; y++)
        {
            float b = Smoothed(light, y);
            if (a >= middle && b <= middle && a > b)
            {
                float center = y - .5f + (a - middle) / (a - b);
                float score = (a - b) / (1 + .35f * MathF.Abs(center - boundary));
                if (score > fit)
                {
                    fit = score;
                    // The three-sample smoothing already broadens the measured step.
                    float width = (sky - ground) / (a - b) - .45f;
                    ridge = new(center, Math.Clamp(width, 1, 6));
                }
            }
            a = b;
        }
        return ridge;
    }

    static float Mean(float[] prefix, int first, int end) => (prefix[end] - prefix[first]) / (end - first);

    static float Smoothed(float[] prefix, int y) =>
        .25f * (prefix[y + 2] - prefix[y - 1] + prefix[y + 1] - prefix[y]);

    static bool FollowsRidge(Ridge[] ridge, int x, float protection)
    {
        if (!ridge[x].Found) return false;
        for (int d = 1; d <= 3; d++)
        {
            int left = x - d, right = x + d;
            bool a = left >= 0 && ridge[left].Found;
            bool b = right < ridge.Length && ridge[right].Found;
            if (a && b)
            {
                float middle = .5f * (ridge[left].Y + ridge[right].Y);
                if (MathF.Abs(ridge[x].Y - middle) <= 1.65f - .3f * protection + .2f * MathF.Abs(ridge[left].Y - ridge[right].Y))
                    return true;
            }
            else if (a || b)
            {
                if (MathF.Abs(ridge[x].Y - ridge[a ? left : right].Y) <= 1.5f * d) return true;
            }
        }
        return false;
    }

    static float StableTarget(int[] coverage, int h, int prior, int y, bool toSky)
    {
        // With no reliable image edge, act only on isolated defects surrounded
        // by the requested side. Leave the vicinity of the draft edge intact.
        const int inner = 4, outer = 15;
        if (y < outer || y + outer >= h || prior >= 0 &&
            (toSky ? y > prior - Search - inner : y < prior + Search + inner)) return -1;

        int above = coverage[y - inner] - coverage[y - outer];
        int below = coverage[y + outer + 1] - coverage[y + inner + 1];
        int limit = (outer - inner) * (toSky ? 224 : 31);
        if (toSky) return above >= limit && below >= limit ? 255 : -1;
        return above <= limit && below <= limit ? 0 : -1;
    }

    internal static void Check(Action<bool, string> check)
    {
        const int w = 96, h = 112;
        var source = new float[w * h];
        var over = new byte[source.Length];
        var under = new byte[source.Length];
        var expected = new byte[source.Length];
        for (int x = 0; x < w; x++)
        {
            float ridge = 50.5f + 7 * MathF.Sin((x - 48) / 9f) + .08f * x;
            for (int y = 0; y < h; y++)
            {
                int i = y * w + x;
                float edge = Math.Clamp(.5f + (ridge - y - .5f) / 2f, 0, 1);
                expected[i] = (byte)MathF.Round(255 * edge);
                source[i] = 12 + 17 * edge + ((x * 17 + y * 31) % 7 - 3) * .21f;
                if (y == 73) source[i] += 38;
                over[i] = y < ridge + 7 || y == 73 ? (byte)255 : (byte)0;
                under[i] = y < ridge - 6 ? (byte)255 : (byte)0;
            }
        }
        const int star = 45 * w + 39;
        source[star] += 5;
        under[star] = 170;
        var remove = Weights(w, h, source, over, 75, false, default);
        var add = Weights(w, h, source, under, 75, true, default);
        check(remove[star] == 0 && add[star] == 255, "ridge guide retains weak sky point");
        check(Enumerable.Range(0, w).All(x => remove[73 * w + x] == 255),
            "ridge guide clears interior line");
        bool sides = true, edgeRange = true;
        for (int y = 24; y < 85; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * w + x;
            float removed = over[i] * (1 - remove[i] / 255f);
            int added = Math.Max(under[i], add[i]);
            if (expected[i] == 0) sides &= added <= 42 && removed <= 42;
            if (expected[i] == 255) sides &= added >= 213 && removed >= 213;
            if (expected[i] is > 75 and < 180)
                edgeRange &= added is > 15 and < 240 && removed is > 15 and < 240;
        }
        check(sides && edgeRange, "ridge guide follows slopes and retains fractional edge");

        var cautious = Weights(w, h, source, over, 100, false, default);
        var permissive = Weights(w, h, source, over, 1, false, default);
        check(cautious.Zip(permissive).Any(pair => pair.First > 0 && pair.First < pair.Second) &&
            cautious[73 * w + 48] == 255 && permissive[73 * w + 48] == 255,
            "ridge guide strength protects the fractional edge and clears the interior");

        Array.Fill(source, 20);
        var ambiguous = Weights(w, h, source, over, 100, false, default);
        check(ambiguous[49 * w + 48] == 0 && ambiguous[0] == 0,
            "ridge guide abstains on ambiguous edge and does not pad crop");
        Array.Fill(over, (byte)0);
        over[60 * w + 48] = 190;
        var isolated = Weights(w, h, source, over, 75, false, default);
        check(isolated[60 * w + 48] == 255, "ridge guide clears an isolated ground defect");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool stopped = false;
        try { Weights(w, h, source, over, 75, false, cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        check(stopped, "ridge guide cancellation");
    }
}
