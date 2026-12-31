namespace TimeCraft;

internal static class FacadeGuide
{
    private const byte GroundAnchor = 32;
    private const byte ExteriorSeed = 192;
    private const byte ExteriorCore = 160;
    private const byte ExteriorFringe = 80;
    private const byte UnknownTone = 255;

    internal static byte[] Weights(int w, int h, float[] luma, byte[] sky, int strength, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (w <= 0 || h <= 0 || (long)w * h != luma.Length || sky.Length != luma.Length)
            throw new ArgumentException("原片亮度与建筑蒙版尺寸不一致");

        var weights = new byte[sky.Length];
        if (w < 3 || h < 3)
            return weights;

        strength = Math.Clamp(strength, 1, 100);
        int maxGap = 86 - strength / 4;
        int narrowGap = 27 - strength / 8;
        int skyToneTolerance = 1 + strength / 16;
        bool widenOutline = strength >= 86;

        var exterior = FindExterior(w, h, luma, sky, ct);
        var horizontal = new byte[sky.Length];
        var vertical = new byte[sky.Length];
        var skyDifference = new byte[sky.Length];
        Array.Fill(skyDifference, UnknownTone);
        for (int y = 0; y < h; y++)
        {
            ct.ThrowIfCancellationRequested();
            int start = y * w;
            MeasureLine(start, 1, w, horizontal);
            CompareWithExterior(start, 1, w, 0);
            CompareWithExterior(start + w - 1, -1, w, 0);
        }
        for (int x = 0; x < w; x++)
        {
            ct.ThrowIfCancellationRequested();
            MeasureLine(x, w, h, vertical);
            // Vertical references get a small penalty for the natural sky gradient.
            CompareWithExterior(x, w, h, 4);
            CompareWithExterior(x + (h - 1) * w, -w, h, 4);
        }

        for (int y = 0; y < h; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                byte frameDifference = weights[i];
                weights[i] = 0;
                if (sky[i] == 0 || exterior[i] || x == 0 || x == w - 1 || y == 0 || y == h - 1)
                    continue;

                int across = horizontal[i];
                int down = vertical[i];
                int widest = Math.Max(across, down);
                if (widest == 0)
                    continue;
                // Keep the immediate silhouette and antialiased sky boundary intact.
                if (exterior[i - 1] || exterior[i + 1] || exterior[i - w] || exterior[i + w])
                    continue;
                if (widenOutline && (x == 1 || x == w - 2 || y == 1 || y == h - 2 ||
                    exterior[i - 2] || exterior[i + 2] || exterior[i - 2 * w] || exterior[i + 2 * w] ||
                    exterior[i - w - 1] || exterior[i - w + 1] || exterior[i + w - 1] || exterior[i + w + 1]))
                    continue;

                bool enclosed = across != 0 && down != 0;
                float shape;
                if (enclosed)
                {
                    float broadSupport = Math.Clamp((maxGap + 1 - widest) / 17f, 0f, 1f);
                    float closeSupport = Math.Clamp((maxGap + 1 - Math.Min(across, down)) / 17f, 0f, 1f);
                    shape = closeSupport * (0.75f + 0.25f * broadSupport);
                }
                else
                {
                    if (widest > narrowGap || frameDifference < 7)
                        continue;
                    shape = 0.85f * Math.Min(1f, (narrowGap + 1 - widest) / 6f);
                }

                // A gap in a structure can show real sky. Similarity to a nearby,
                // connected sky sample is a veto even when frame supports enclose it.
                int difference = skyDifference[i];
                float tone = difference == UnknownTone
                    ? Math.Clamp(frameDifference / 9f, 0f, 1f)
                    : Math.Clamp((difference - skyToneTolerance) / 5f, 0f, 1f);
                weights[i] = (byte)MathF.Round(255f * shape * tone);
            }
        }
        // Low-alpha window edges also serve as frame anchors. Include a
        // narrow fringe only beside a confirmed pane, never grow it in place.
        for(int y=2;y<h-2;y++)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=2;x<w-2;x++)
            {
                int i=y*w+x;
                if(sky[i] is 0 or > GroundAnchor||exterior[i]||skyDifference[i]<=skyToneTolerance)continue;
                int votes=0;
                bool open=false;
                for(int v=-2;v<=2;v++)
                for(int u=-2;u<=2;u++)
                {
                    int j=i+v*w+u;
                    if(exterior[j])open=true;
                    if(sky[j]>GroundAnchor&&weights[j]>=224)votes++;
                }
                if(!open&&votes>=4)weights[i]=255;
            }
        }
        return weights;

        void MeasureLine(int start, int step, int length, byte[] span)
        {
            int previous = -1;
            for (int position = 0, i = start; position < length; position++, i += step)
            {
                if (sky[i] > GroundAnchor || exterior[i])
                    continue;

                int distance = position - previous;
                if (previous >= 0 && distance > 1 && distance <= maxGap + 1)
                {
                    int end = i - step;
                    int left = i - distance * step;
                    float slope = (luma[i] - luma[left]) / distance;
                    for (int sample = left + step, offset = 1; sample <= end; sample += step, offset++)
                    {
                        span[sample] = (byte)(distance - 1);
                        float frameTone = luma[left] + slope * offset;
                        byte contrast = (byte)Math.Clamp(MathF.Abs(luma[sample] - frameTone), 0f, 254f);
                        weights[sample] = Math.Max(weights[sample], contrast);
                    }
                }
                previous = position;
            }
        }

        void CompareWithExterior(int start, int step, int length, int penalty)
        {
            const int maxReferenceDistance = 96;
            int reference = -maxReferenceDistance - 1;
            float referenceTone = 0;
            for (int position = 0, i = start; position < length; position++, i += step)
            {
                if (exterior[i] && sky[i] >= ExteriorSeed)
                {
                    reference = position;
                    referenceTone = luma[i];
                }
                else if (position - reference <= maxReferenceDistance)
                {
                    float difference = MathF.Abs(luma[i] - referenceTone);
                    byte candidate = (byte)Math.Clamp(difference + penalty, 0f, 254f);
                    skyDifference[i] = Math.Min(skyDifference[i], candidate);
                }
            }
        }
    }

    private static bool[] FindExterior(int w, int h, float[] luma, byte[] sky, CancellationToken ct)
    {
        var exterior = new bool[sky.Length];
        var queue = new int[sky.Length];
        int tail = 0;
        for (int x = 0; x < w; x++)
        {
            if ((x & 4095) == 0)
                ct.ThrowIfCancellationRequested();
            Seed(x);
            Seed((h - 1) * w + x);
        }
        for (int y = 1; y < h - 1; y++)
        {
            if ((y & 4095) == 0)
                ct.ThrowIfCancellationRequested();
            Seed(y * w);
            Seed(y * w + w - 1);
        }

        for (int head = 0; head < tail; head++)
        {
            if ((head & 4095) == 0)
                ct.ThrowIfCancellationRequested();
            int i = queue[head];
            int x = i % w;
            int y = i / w;
            int left = Math.Max(0, x - 1);
            int right = Math.Min(w - 1, x + 1);
            int top = Math.Max(0, y - 1);
            int bottom = Math.Min(h - 1, y + 1);
            for (int ny = top; ny <= bottom; ny++)
            {
                for (int nx = left, n = ny * w + left; nx <= right; nx++, n++)
                {
                    if (exterior[n] || sky[n] < ExteriorFringe)
                        continue;
                    if (sky[n] < ExteriorCore && MathF.Abs(luma[n] - luma[i]) > 4f)
                        continue;
                    exterior[n] = true;
                    queue[tail++] = n;
                }
            }
        }
        return exterior;

        void Seed(int i)
        {
            if (sky[i] < ExteriorSeed)
                return;
            exterior[i] = true;
            queue[tail++] = i;
        }
    }

    internal static void Check(Action<bool, string> check)
    {
        const int w = 132;
        const int h = 106;
        var luma = new float[w * h];
        var sky = new byte[w * h];
        Array.Fill(luma, 101f);
        Array.Fill(sky, (byte)255);

        Paint(10, 14, 108, h, 32, 0);
        Paint(10, 13, 108, 14, 76, 137);
        Paint(108, 14, 109, h, 74, 145);
        for (int column = 0; column < 7; column++)
        {
            int x = 16 + column * 12;
            Paint(x, 19, x + 9, 25, 56 + column * 3, 170);
            Paint(x, 28, x + 9, 35, 42 + column * 4, 108);
        }
        Paint(26, 45, 78, 73, 172, 239);
        Paint(82, 45, 105, 65, 101, 255);
        Paint(90, 77, 105, 97, 83, 255);
        Paint(105, 81, 109, 83, 101, 106);
        Paint(20, 86, 51, 97, 32, 48);
        Paint(65, 87, 72, 94, 94, 162);

        var weights = Weights(w, h, luma, sky, 75, CancellationToken.None);
        var high = Weights(w, h, luma, sky, 100, CancellationToken.None);
        bool windows = true;
        for (int column = 0; column < 7; column++)
        {
            int x = 19 + column * 12;
            windows &= weights[22 * w + x] == 255 && weights[31 * w + x] == 255;
        }
        check(windows, "幕墙可连续补回两排亮窗和灰窗");
        check(weights[58 * w + 51] == 255 && weights[92 * w + 34] == 255,
            "幕墙可补回大块亮反光及同色灰选");
        check(weights[55 * w + 95] == 0 && weights[89 * w + 97] == 0,
            "幕墙保留封闭的同色透空和与外界相接的天空");

        bool outline = true;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (x < 10 || x >= 108 || y < 14)
                    outline &= weights[y * w + x] == 0;
            }
        }
        check(outline && weights[38 * w + 50] == 0, "幕墙保留整段开放天空、轮廓混合像素和实地景");
        check(weights[90 * w + 68] > 0 && high[90 * w + 68] == 0 && high[22 * w + 19] == 255,
            "加强幕墙边缘保护可保留近天空亮度区域并继续清除可信亮窗");
        check(sky[58 * w + 51] == 239 && luma[58 * w + 51] == 172f, "幕墙计算保留输入缓冲区");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            Weights(w, h, luma, sky, 75, cancelled.Token);
            check(false, "幕墙支持取消");
        }
        catch (OperationCanceledException)
        {
            check(true, "幕墙支持取消");
        }

        void Paint(int x0, int y0, int x1, int y1, float tone, byte coverage)
        {
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    luma[y * w + x] = tone;
                    sky[y * w + x] = coverage;
                }
            }
        }
    }
}
