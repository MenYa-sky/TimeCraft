using System.Numerics;
using System.Runtime.InteropServices;

namespace TimeCraft;

// X and Y are the center in canvas coordinates. Scale is relative to the fitted canvas.
internal readonly record struct VideoPlacement(double X, double Y, double Scale, double Opacity);

internal enum VideoTransition { PushLeft, WipeSoft }

internal static class VideoMixer
{
    const int Width = 3840;
    const int Height = 2160;
    const int PreviewWidth = Width / 3;
    const int PreviewHeight = Height / 3;
    const int LumaSamples = Width * Height;
    const int ChromaSamples = LumaSamples / 4;
    const int One = 1024;
    const double WipeFeather = .08;

    // Frames are opaque, already fitted to the canvas and in display-encoded sample values.
    // Callers own the destination buffer and discard it if cancellation interrupts a write.
    internal static void Preview(byte[] bottom, byte[] top, VideoPlacement place, CancellationToken ct)
    {
        CheckPair(bottom, top, PreviewWidth * PreviewHeight * 4, ct);
        int alpha = PlacementWeight(place);
        if (alpha == 0) return;

        var dst = MemoryMarshal.Cast<byte, uint>(bottom.AsSpan());
        var src = MemoryMarshal.Cast<byte, uint>(top.AsSpan());
        if (IsCenteredFullSize(place))
        {
            for (int y = 0; y < PreviewHeight; y++)
            {
                ct.ThrowIfCancellationRequested();
                int row = y * PreviewWidth;
                if (alpha == One)
                    src.Slice(row, PreviewWidth).CopyTo(dst[row..]);
                else
                    for (int i = row; i < row + PreviewWidth; i++)
                        dst[i] = MixRgb(dst[i], src[i], alpha);
            }
            return;
        }

        var xAxis = new Axis(PreviewWidth, place.X, place.Scale);
        var yAxis = new Axis(PreviewHeight, place.Y, place.Scale);
        if (xAxis.First == xAxis.Past || yAxis.First == yAxis.Past) return;

        Span<Sample> columns = stackalloc Sample[xAxis.Past - xAxis.First];
        xAxis.Map(columns);
        for (int y = yAxis.First; y < yAxis.Past; y++)
        {
            ct.ThrowIfCancellationRequested();
            var ys = yAxis.At(y + .5, 1);
            var upper = src.Slice(ys.First * PreviewWidth, PreviewWidth);
            var lower = src.Slice(ys.Next * PreviewWidth, PreviewWidth);
            var row = dst.Slice(y * PreviewWidth + xAxis.First, columns.Length);
            for (int x = 0; x < row.Length; x++)
            {
                var xs = columns[x];
                uint a = MixRgb(upper[xs.First], upper[xs.Next], xs.Weight);
                uint b = MixRgb(lower[xs.First], lower[xs.Next], xs.Weight);
                row[x] = MixRgb(row[x], MixRgb(a, b, ys.Weight), alpha);
            }
        }
    }

    internal static void Output(byte[] bottom, byte[] top, VideoPlacement place,
        VideoSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        CheckPair(bottom, top, settings.FrameBytes, ct);
        int alpha = PlacementWeight(place);
        if (alpha == 0) return;
        // The export stream and the Windows host use little-endian 10-bit samples.
        if (settings.Hevc)
            PlaceYuv<ushort>(MemoryMarshal.Cast<byte, ushort>(bottom.AsSpan()),
                MemoryMarshal.Cast<byte, ushort>(top.AsSpan()), place, alpha, ct);
        else
            PlaceYuv<byte>(bottom, top, place, alpha, ct);
    }

    internal static void FadePreview(byte[] frame, double opacity, CancellationToken ct)
    {
        CheckFrame(frame, PreviewWidth * PreviewHeight * 4, ct);
        int alpha = UnitWeight(opacity, nameof(opacity));
        if (alpha == One) return;
        var dst = MemoryMarshal.Cast<byte, uint>(frame.AsSpan());
        for (int y = 0; y < PreviewHeight; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = dst.Slice(y * PreviewWidth, PreviewWidth);
            if (alpha == 0)
                row.Fill(0xff000000);
            else
                for (int x = 0; x < row.Length; x++)
                    row[x] = MixRgb(0, row[x], alpha);
        }
    }

    internal static void FadeOutput(byte[] frame, double opacity, VideoSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        CheckFrame(frame, settings.FrameBytes, ct);
        int alpha = UnitWeight(opacity, nameof(opacity));
        if (alpha == One) return;
        if (settings.Hevc)
            FadeYuv<ushort>(MemoryMarshal.Cast<byte, ushort>(frame.AsSpan()), 4, alpha, ct);
        else
            FadeYuv<byte>(frame, 1, alpha, ct);
    }

    // The preceding frame is read-only and the current frame receives the transition result.
    internal static void TransitionPreview(byte[] outgoing, byte[] incoming, VideoTransition transition,
        double progress, CancellationToken ct)
    {
        CheckPair(outgoing, incoming, PreviewWidth * PreviewHeight * 4, ct);
        CheckTransition(transition, progress);
        var before = MemoryMarshal.Cast<byte, uint>(outgoing.AsSpan());
        var current = MemoryMarshal.Cast<byte, uint>(incoming.AsSpan());
        if (transition == VideoTransition.PushLeft || progress is 0 or 1)
        {
            PushRows(current, before, PreviewWidth, Shift(PreviewWidth, progress), ct);
            return;
        }

        Span<int> weights = stackalloc int[PreviewWidth];
        var (first, past) = WipeWeights(weights, 1, progress);
        for (int y = 0; y < PreviewHeight; y++)
        {
            ct.ThrowIfCancellationRequested();
            var dst = current.Slice(y * PreviewWidth, PreviewWidth);
            var src = before.Slice(y * PreviewWidth, PreviewWidth);
            src[past..].CopyTo(dst[past..]);
            for (int x = first; x < past; x++)
                dst[x] = MixRgb(src[x], dst[x], weights[x]);
        }
    }

    internal static void TransitionOutput(byte[] outgoing, byte[] incoming, VideoTransition transition,
        double progress, VideoSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        CheckPair(outgoing, incoming, settings.FrameBytes, ct);
        CheckTransition(transition, progress);
        if (settings.Hevc)
            TransitionYuv<ushort>(MemoryMarshal.Cast<byte, ushort>(incoming.AsSpan()),
                MemoryMarshal.Cast<byte, ushort>(outgoing.AsSpan()), transition, progress, ct);
        else
            TransitionYuv<byte>(incoming, outgoing, transition, progress, ct);
    }

    readonly record struct Sample(int First, int Next, int Weight);

    readonly record struct Axis(int Size, double Center, double Scale)
    {
        public int First => Boundary(Center - Scale * .5);
        public int Past => Boundary(Center + Scale * .5);

        int Boundary(double edge) => (int)Math.Ceiling(Math.Clamp(edge, 0, 1) * Size - .5);

        public Sample At(double position, int step)
        {
            double normalized = (position / Size - Center) / Scale + .5;
            int samples = Size / step;
            double index = Math.Clamp(normalized * samples - .5, 0, samples - 1);
            int first = (int)index;
            return new Sample(first, Math.Min(first + 1, samples - 1), Weight(index - first));
        }

        public void Map(Span<Sample> columns)
        {
            int first = First;
            for (int x = 0; x < columns.Length; x++)
                columns[x] = At(first + x + .5, 1);
        }
    }

    readonly record struct ChromaSample(Sample Sample, int Covered);

    static ChromaSample ChromaAt(Axis axis, int index, int first, int past)
    {
        // Chroma is centered in each 2x2 luma group. At an odd edge use the center
        // of the covered pixels and blend in proportion to their coverage.
        int start = Math.Max(index * 2, first);
        int end = Math.Min(index * 2 + 2, past);
        return new ChromaSample(axis.At((start + end) * .5, 2), end - start);
    }

    static void PlaceYuv<T>(Span<T> dst, ReadOnlySpan<T> src, VideoPlacement place, int alpha,
        CancellationToken ct) where T : unmanaged, IBinaryInteger<T>
    {
        if (IsCenteredFullSize(place))
        {
            MixRows(dst[..LumaSamples], src[..LumaSamples], Width, alpha, ct);
            MixRows(dst[LumaSamples..], src[LumaSamples..], Width / 2, alpha, ct);
            return;
        }

        var xAxis = new Axis(Width, place.X, place.Scale);
        var yAxis = new Axis(Height, place.Y, place.Scale);
        int firstX = xAxis.First, pastX = xAxis.Past, firstY = yAxis.First, pastY = yAxis.Past;
        if (firstX == pastX || firstY == pastY) return;

        Span<Sample> columns = stackalloc Sample[pastX - firstX];
        xAxis.Map(columns);
        for (int y = firstY; y < pastY; y++)
        {
            ct.ThrowIfCancellationRequested();
            var ys = yAxis.At(y + .5, 1);
            var upper = src.Slice(ys.First * Width, Width);
            var lower = src.Slice(ys.Next * Width, Width);
            var row = dst.Slice(y * Width + firstX, columns.Length);
            for (int x = 0; x < row.Length; x++)
                row[x] = Blend(row[x], Resample(upper, lower, columns[x], ys.Weight), alpha);
        }

        int start = firstX / 2;
        Span<ChromaSample> chromaColumns = stackalloc ChromaSample[(pastX + 1) / 2 - start];
        for (int x = 0; x < chromaColumns.Length; x++)
            chromaColumns[x] = ChromaAt(xAxis, start + x, firstX, pastX);
        PlaceChroma(dst.Slice(LumaSamples, ChromaSamples), src.Slice(LumaSamples, ChromaSamples),
            yAxis, firstY, pastY, start, chromaColumns, alpha, ct);
        PlaceChroma(dst[(LumaSamples + ChromaSamples)..], src[(LumaSamples + ChromaSamples)..],
            yAxis, firstY, pastY, start, chromaColumns, alpha, ct);
    }

    static void PlaceChroma<T>(Span<T> dst, ReadOnlySpan<T> src, Axis yAxis, int firstY, int pastY,
        int start, ReadOnlySpan<ChromaSample> columns, int alpha, CancellationToken ct)
        where T : unmanaged, IBinaryInteger<T>
    {
        const int stride = Width / 2;
        for (int y = firstY / 2; y < (pastY + 1) / 2; y++)
        {
            ct.ThrowIfCancellationRequested();
            var (ys, rowsCovered) = ChromaAt(yAxis, y, firstY, pastY);
            var upper = src.Slice(ys.First * stride, stride);
            var lower = src.Slice(ys.Next * stride, stride);
            var row = dst.Slice(y * stride + start, columns.Length);
            for (int x = 0; x < row.Length; x++)
            {
                var (xs, columnsCovered) = columns[x];
                int coverage = (alpha * rowsCovered * columnsCovered + 2) / 4;
                row[x] = Blend(row[x], Resample(upper, lower, xs, ys.Weight), coverage);
            }
        }
    }

    static void FadeYuv<T>(Span<T> dst, int depth, int alpha, CancellationToken ct)
        where T : unmanaged, IBinaryInteger<T>
    {
        FadeRows(dst[..LumaSamples], Width, 16 * depth, alpha, ct);
        FadeRows(dst[LumaSamples..], Width / 2, 128 * depth, alpha, ct);
    }

    static void FadeRows<T>(Span<T> dst, int width, int black, int alpha, CancellationToken ct)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int row = 0; row < dst.Length; row += width)
        {
            ct.ThrowIfCancellationRequested();
            var pixels = dst.Slice(row, width);
            if (alpha == 0)
                pixels.Fill(T.CreateTruncating(black));
            else
                for (int x = 0; x < pixels.Length; x++)
                    pixels[x] = T.CreateTruncating(Lerp(black, int.CreateTruncating(pixels[x]), alpha));
        }
    }

    static void TransitionYuv<T>(Span<T> dst, ReadOnlySpan<T> src, VideoTransition transition,
        double progress, CancellationToken ct) where T : unmanaged, IBinaryInteger<T>
    {
        if (transition == VideoTransition.PushLeft || progress is 0 or 1)
        {
            int shift = Shift(Width, progress);
            PushRows(dst[..LumaSamples], src[..LumaSamples], Width, shift, ct);
            if (shift % 2 == 0)
                PushRows(dst[LumaSamples..], src[LumaSamples..], Width / 2, shift / 2, ct);
            else
                PushOddChroma(dst[LumaSamples..], src[LumaSamples..], shift, ct);
            return;
        }

        Span<int> weights = stackalloc int[Width];
        WipePlane(dst[..LumaSamples], src[..LumaSamples], weights, 1, progress, ct);
        WipePlane(dst[LumaSamples..], src[LumaSamples..], weights[..(Width / 2)], 2, progress, ct);
    }

    static int Shift(int width, double progress) => (int)Math.Round(progress * width);

    static void PushRows<T>(Span<T> dst, ReadOnlySpan<T> src, int width, int shift, CancellationToken ct)
    {
        if (shift == width) return;
        int kept = width - shift;
        for (int row = 0; row < dst.Length; row += width)
        {
            ct.ThrowIfCancellationRequested();
            var pixels = dst.Slice(row, width);
            pixels[..shift].CopyTo(pixels[kept..]);
            src.Slice(row + shift, kept).CopyTo(pixels);
        }
    }

    static void PushOddChroma<T>(Span<T> dst, ReadOnlySpan<T> src, int shift, CancellationToken ct)
        where T : unmanaged, IBinaryInteger<T>
    {
        const int width = Width / 2;
        int offset = shift / 2;
        int seam = width - offset - 1;
        for (int row = 0; row < dst.Length; row += width)
        {
            ct.ThrowIfCancellationRequested();
            var current = dst.Slice(row, width);
            var before = src.Slice(row, width);
            // Moving by an odd luma column shifts centered chroma by half a sample.
            // Move right to left to keep the current row readable during the in-place push.
            for (int x = width - 1; x > seam; x--)
            {
                int source = x - seam - 1;
                current[x] = Average(current[source], current[source + 1]);
            }
            current[seam] = Average(before[^1], current[0]);
            for (int x = 0; x < seam; x++)
                current[x] = Average(before[x + offset], before[x + offset + 1]);
        }
    }

    static T Average<T>(T a, T b) where T : unmanaged, IBinaryInteger<T> =>
        T.CreateTruncating((int.CreateTruncating(a) + int.CreateTruncating(b) + 1) / 2);

    static (int First, int Past) WipeWeights(Span<int> weights, int step, double progress)
    {
        int width = weights.Length * step;
        double left = (progress * (1 + WipeFeather) - WipeFeather) * width;
        double inverseFeather = 1 / (WipeFeather * width);
        int first = weights.Length, past = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            double sum = 0;
            for (int j = 0; j < step; j++)
            {
                double t = Math.Clamp(1 - (i * step + j + .5 - left) * inverseFeather, 0, 1);
                sum += t * t * (3 - 2 * t);
            }
            int alpha = Weight(sum / step);
            weights[i] = alpha;
            if (alpha != One) first = Math.Min(first, i);
            if (alpha != 0) past = i + 1;
        }
        return (first, Math.Max(first, past));
    }

    static void WipePlane<T>(Span<T> dst, ReadOnlySpan<T> src, Span<int> weights, int step,
        double progress, CancellationToken ct) where T : unmanaged, IBinaryInteger<T>
    {
        var (first, past) = WipeWeights(weights, step, progress);
        int width = weights.Length;
        for (int row = 0; row < dst.Length; row += width)
        {
            ct.ThrowIfCancellationRequested();
            var current = dst.Slice(row, width);
            var before = src.Slice(row, width);
            before[past..].CopyTo(current[past..]);
            for (int x = first; x < past; x++)
                current[x] = Blend(before[x], int.CreateTruncating(current[x]), weights[x]);
        }
    }

    static void MixRows<T>(Span<T> dst, ReadOnlySpan<T> src, int width, int alpha, CancellationToken ct)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int row = 0; row < dst.Length; row += width)
        {
            ct.ThrowIfCancellationRequested();
            if (alpha == One)
                src.Slice(row, width).CopyTo(dst[row..]);
            else
                for (int i = row; i < row + width; i++)
                    dst[i] = Blend(dst[i], int.CreateTruncating(src[i]), alpha);
        }
    }

    static int Resample<T>(ReadOnlySpan<T> upper, ReadOnlySpan<T> lower, Sample x, int yWeight)
        where T : unmanaged, IBinaryInteger<T>
    {
        int a = Lerp(int.CreateTruncating(upper[x.First]), int.CreateTruncating(upper[x.Next]), x.Weight);
        int b = Lerp(int.CreateTruncating(lower[x.First]), int.CreateTruncating(lower[x.Next]), x.Weight);
        return Lerp(a, b, yWeight);
    }

    static uint MixRgb(uint a, uint b, int alpha)
    {
        uint blue = (uint)Lerp((int)(a & 255), (int)(b & 255), alpha);
        uint green = (uint)Lerp((int)((a >> 8) & 255), (int)((b >> 8) & 255), alpha);
        uint red = (uint)Lerp((int)((a >> 16) & 255), (int)((b >> 16) & 255), alpha);
        return 0xff000000 | (red << 16) | (green << 8) | blue;
    }

    static T Blend<T>(T from, int to, int alpha) where T : unmanaged, IBinaryInteger<T> =>
        T.CreateTruncating(Lerp(int.CreateTruncating(from), to, alpha));

    static int Lerp(int from, int to, int alpha) => (from * (One - alpha) + to * alpha + One / 2) >> 10;

    static int Weight(double value) => (int)Math.Round(value * One);

    static int UnitWeight(double value, string parameter)
    {
        if (!double.IsFinite(value) || value < 0 || value > 1)
            throw new ArgumentOutOfRangeException(parameter, "混合比例须在 0 到 1 之间。");
        return Weight(value);
    }

    static bool IsCenteredFullSize(VideoPlacement place) =>
        place.X == .5 && place.Y == .5 && place.Scale == 1;

    static int PlacementWeight(VideoPlacement place)
    {
        if (!double.IsFinite(place.X) || !double.IsFinite(place.Y) ||
            !double.IsFinite(place.Scale) || place.Scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(place), "视频图层的位置或缩放无效。");
        return UnitWeight(place.Opacity, nameof(place.Opacity));
    }

    static void CheckTransition(VideoTransition transition, double progress)
    {
        if (transition is not (VideoTransition.PushLeft or VideoTransition.WipeSoft))
            throw new ArgumentOutOfRangeException(nameof(transition));
        if (!double.IsFinite(progress) || progress < 0 || progress > 1)
            throw new ArgumentOutOfRangeException(nameof(progress), "转场进度须在 0 到 1 之间。");
    }

    static void CheckFrame(byte[] frame, int length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Length != length)
            throw new ArgumentException("视频合成的帧尺寸或像素格式异常。", nameof(frame));
    }

    static void CheckPair(byte[] destination, byte[] source, int length, CancellationToken ct)
    {
        CheckFrame(destination, length, ct);
        CheckFrame(source, length, ct);
        if (ReferenceEquals(destination, source))
            throw new ArgumentException("视频合成的输入和输出须使用不同缓冲区。", nameof(source));
    }
}
