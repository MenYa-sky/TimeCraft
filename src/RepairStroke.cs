using Windows.Foundation;

namespace TimeCraft;

internal sealed record RepairStroke(int Mode, int Radius, int Feather, Point[] Points)
{
    // Frozen in original coordinates for undo and all animated selection endpoints.
    internal GuideStamp? Stamp {get;init;}

    const int BandHeight = 16;
    const int BlockWidth = 64;
    const int MaxPixels = 105_000_000;
    const int MaxPoints = 4096;

    // The caller owns the working plane and can discard it if application is canceled.
    internal void Apply(byte[] plane, int width, int height, CancellationToken ct, byte[]? ceiling = null,
        RasterPose? pose = null)
    {
        ct.ThrowIfCancellationRequested();
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels ||
            plane.Length != width * height || (ceiling != null && ceiling.Length != plane.Length))
            throw new InvalidDataException("原片修正蒙版尺寸无效");
        if (Mode is < 1 or > 4 || Radius is < 1 or > 128 || Feather is < 0 or > 100 ||
            Points is not { Length: > 0 and <= MaxPoints })
            throw new InvalidDataException("原片修正笔画参数无效");
        foreach (var point in Points)
            if (!(Math.Abs(point.X) <= int.MaxValue && Math.Abs(point.Y) <= int.MaxValue))
                throw new InvalidDataException("原片修正笔画坐标无效");

        if (pose?.Valid == false) throw new InvalidDataException("原片修正蒙版变换无效");
        if (pose?.IsIdentity == true) pose = null;
        if (Stamp != null)
        {
            if (pose == null) Stamp.Apply(plane, width, height, Mode, ceiling, ct);
            else MotionRepair.ApplyGuide(Stamp, plane, width, height, Mode, ceiling, pose, ct);
            return;
        }

        if(pose?.Perspective==true)
        {
            // Warp the stroke into the immutable plane. Median and fill
            // still read the unedited neighbourhood in that plane.
            var brush=new byte[plane.Length];
            (this with{Mode=1}).Apply(brush,width,height,ct);
            var weights=pose.Inverse().Warp(brush,width,height,0,ct);
            Band? pending=null;
            for(int y=0;y<height;y+=BandHeight)
            {
                ct.ThrowIfCancellationRequested();
                var band=new Band(y,Math.Min(BandHeight,height-y),width);
                band.Load(weights);
                band.Resolve(plane,height,Mode,ct,ceiling);
                pending?.Write(plane);
                pending=band;
            }
            pending?.Write(plane);
            return;
        }

        // Rotate the frame brush into axes parallel and perpendicular to a
        // basis row. Keep the brush circular in frame pixels even when the
        // original and proxy grids have different aspect ratios.
        double xScale = 1, yScale = 1, skew = 0, dx = 0, dy = 0, ux = 1, uy = 0;
        if (pose != null)
        {
            double xy = pose.M12 * width / height, yx = pose.M21 * height / width;
            xScale = double.Hypot(pose.M11, yx);
            ux = pose.M11 / xScale;
            uy = yx / xScale;
            yScale = ux * pose.M22 - uy * xy;
            skew = ux * xy + uy * pose.M22;
            dx = ux * (pose.OffsetX * width) + uy * (pose.OffsetY * height);
            dy = ux * (pose.OffsetY * height) - uy * (pose.OffsetX * width);
        }
        (double X, double Y) Rotate(Point p) => (ux * p.X + uy * p.Y, ux * p.Y - uy * p.X);

        var segments = new List<Segment>(Points.Length);
        for (int i = 0; i < Points.Length; i++)
        {
            if (i == 0 && Points.Length > 1) continue;
            var a = Rotate(Points[Math.Max(0, i - 1)]);
            var b = Rotate(Points[i]);
            if (i > 1 && a == b) continue;
            double top = Math.Max(0, Math.Ceiling((Math.Min(a.Y, b.Y) - Radius - dy) / yScale - .5));
            double bottom = Math.Min(height - 1, Math.Floor((Math.Max(a.Y, b.Y) + Radius - dy) / yScale - .5));
            if (top <= bottom && (pose != null ||
                Math.Max(a.X, b.X) + Radius >= .5 && Math.Min(a.X, b.X) - Radius <= width - .5))
                segments.Add(new(a, b, (int)top, (int)bottom));
        }
        if (segments.Count == 0) return;
        segments.Sort((a, b) => a.Top.CompareTo(b.Top));

        var active = new List<Segment>();
        Band? previous = null;
        double inner = Radius * (1 - Feather / 100d);
        for (int next = 0, top = segments[0].Top / BandHeight * BandHeight;
            next < segments.Count || active.Count != 0; top += BandHeight)
        {
            ct.ThrowIfCancellationRequested();
            active.RemoveAll(segment => segment.Bottom < top);
            if (active.Count == 0)
            {
                if (next == segments.Count) break;
                top = Math.Max(top, segments[next].Top / BandHeight * BandHeight);
            }
            int end = Math.Min(height, top + BandHeight);
            while (next < segments.Count && segments[next].Top < end)
                active.Add(segments[next++]);

            var band = new Band(top, end - top, width);
            foreach (var segment in active)
            {
                ct.ThrowIfCancellationRequested();
                for (int y = Math.Max(top, segment.Top); y <= segment.Bottom && y < end; y++)
                    band.Rasterize(segment, y, (y + .5) * yScale + dy, xScale, (y + .5) * skew + dx,
                        Radius, inner, ct);
            }
            band.Resolve(plane, height, Mode, ct, ceiling);

            // Neighborhoods extend at most 12 rows. The previous band's source
            // pixels must remain intact until this band has finished reading them.
            previous?.Write(plane);
            if (Mode <= 2) band.Write(plane);
            else previous = band;
        }
        ct.ThrowIfCancellationRequested();
        previous?.Write(plane);
    }

    readonly struct Segment
    {
        readonly double x, y, dx, dy, xEnd, yEnd, unitX, unitY, invLengthSquared;
        internal readonly int Top, Bottom;

        internal Segment((double X, double Y) a, (double X, double Y) b, int top, int bottom)
        {
            Top = top; Bottom = bottom;
            x = a.X; y = a.Y; xEnd = b.X; yEnd = b.Y;
            dx = xEnd - x; dy = yEnd - y;
            double squared = dx * dx + dy * dy;
            invLengthSquared = squared < 1e-24 ? 0 : 1 / squared;
            double invLength = Math.Sqrt(invLengthSquared);
            unitX = dx * invLength; unitY = dy * invLength;
        }

        internal (double left, double right) Slice(double row, double radius)
        {
            double left = double.PositiveInfinity, right = double.NegativeInfinity;
            Cap(x, y);
            Cap(xEnd, yEnd);
            if (dy != 0)
            {
                Side(x, y, dx, dy, -unitY * radius, unitX * radius);
                Side(x, y, dx, dy, unitY * radius, -unitX * radius);
            }
            return (left, right);

            void Cap(double cx, double cy)
            {
                double offset = row - cy;
                if (Math.Abs(offset) > radius) return;
                double extent = Math.Sqrt(Math.Max(0, radius * radius - offset * offset));
                left = Math.Min(left, cx - extent);
                right = Math.Max(right, cx + extent);
            }

            void Side(double sx, double sy, double vx, double vy, double ox, double oy)
            {
                double t = (row - sy - oy) / vy;
                if (t < 0 || t > 1) return;
                double cross = sx + ox + t * vx;
                left = Math.Min(left, cross);
                right = Math.Max(right, cross);
            }
        }

        internal double Distance(double px, double py)
        {
            double t = Math.Clamp(((px - x) * dx + (py - y) * dy) * invLengthSquared, 0, 1);
            double u = px - x - t * dx, v = py - y - t * dy;
            return Math.Sqrt(u * u + v * v);
        }
    }

    sealed class Band(int top, int rows, int width)
    {
        readonly Dictionary<int, byte[]> blocks = [];

        internal void Load(byte[] weights)
        {
            for(int start=0;start<width;start+=BlockWidth)
            {
                int stride=Math.Min(BlockWidth,width-start);
                for(int row=0;row<rows;row++)
                {
                    var span=weights.AsSpan((top+row)*width+start,stride);
                    if(span.IndexOfAnyExcept((byte)0)<0)continue;
                    if(!blocks.TryGetValue(start,out var block))blocks.Add(start,block=new byte[rows*stride]);
                    span.CopyTo(block.AsSpan(row*stride));
                }
            }
        }

        internal void Rasterize(Segment segment, int y, double row, double xScale, double xOffset,
            double radius, double inner, CancellationToken ct)
        {
            var (left, right) = segment.Slice(row, radius);
            const double epsilon = 1e-9;
            double first = Math.Max(0, Math.Ceiling((left - xOffset) / xScale - .5 - epsilon));
            double last = Math.Min(width - 1, Math.Floor((right - xOffset) / xScale - .5 + epsilon));
            if (first > last) return;
            for (int x = (int)first; x <= (int)last;)
            {
                if ((x & 4095) == 0) ct.ThrowIfCancellationRequested();
                int start = x / BlockWidth * BlockWidth;
                int stride = Math.Min(BlockWidth, width - start);
                int count = Math.Min(start + stride, (int)last + 1) - x;
                if (!blocks.TryGetValue(start, out var block))
                    blocks.Add(start, block = new byte[rows * stride]);
                var span = block.AsSpan((y - top) * stride + x - start, count);
                if (radius == inner) span.Fill(255);
                else
                {
                    for (int i = 0; i < span.Length; i++)
                    {
                        if (span[i] == 255) continue;
                        double distance = segment.Distance((x + i + .5) * xScale + xOffset, row);
                        double strength = Math.Clamp((radius - distance) / (radius - inner), 0, 1);
                        span[i] = Math.Max(span[i], (byte)(strength * 255 + .5));
                    }
                }
                x += count;
            }
        }

        internal void Resolve(byte[] plane, int height, int mode, CancellationToken ct, byte[]? ceiling)
        {
            Span<byte> neighbors = stackalloc byte[25];
            foreach (var (start, block) in blocks)
            {
                ct.ThrowIfCancellationRequested();
                int stride = Math.Min(BlockWidth, width - start);
                for (int row = 0; row < rows; row++)
                {
                    int y = top + row, source = y * width + start;
                    for (int col = 0; col < stride; col++)
                    {
                        int offset = row * stride + col;
                        int weight = block[offset];
                        byte value = plane[source + col];
                        if (weight != 0)
                        {
                            int x = start + col;
                            value = mode switch
                            {
                                1 => Math.Max(value, ceiling == null ? (byte)weight : (byte)((weight * ceiling[source + col] + 127) / 255)),
                                2 => Blend(value, 0, weight),
                                3 => Blend(value, Median(plane, width, height, x, y, value, neighbors), weight),
                                _ => Blend(value, Fill(plane, width, height, x, y, value), weight)
                            };
                        }
                        block[offset] = value;
                    }
                }
            }
        }

        internal void Write(byte[] plane)
        {
            foreach (var (start, block) in blocks)
            {
                int stride = Math.Min(BlockWidth, width - start);
                for (int row = 0; row < rows; row++)
                    block.AsSpan(row * stride, stride).CopyTo(plane.AsSpan((top + row) * width + start, stride));
            }
        }
    }

    static byte Blend(byte source, byte target, int strength)
        => (byte)((source * (255 - strength) + target * strength + 127) / 255);

    static byte Median(byte[] plane, int width, int height, int x, int y, byte value, Span<byte> neighbors)
    {
        int count = 0, same = 0;
        for (int row = Math.Max(y - 2, 0); row <= Math.Min(y + 2, height - 1); row++)
        {
            int start = row * width;
            for (int col = Math.Max(x - 2, 0); col <= Math.Min(x + 2, width - 1); col++)
            {
                byte neighbor = plane[start + col];
                neighbors[count++] = neighbor;
                if (neighbor == value) same++;
            }
        }
        if (same > count / 2) return value;
        neighbors[..count].Sort();
        // At the image edge an even count can leave two valid middle values.
        return Math.Clamp(value, neighbors[(count - 1) / 2], neighbors[count / 2]);
    }

    static byte Fill(byte[] plane, int width, int height, int x, int y, byte value)
    {
        // Require a confident opposite class in every direction. A window
        // meeting the image border lacks a closed ring and stays as painted.
        bool fillHigh = value < 128;
        for (int radius = 4; radius <= 12; radius += 4)
        {
            if (x < radius || x >= width - radius || y < radius || y >= height - radius) break;
            int top = (y - radius) * width + x, bottom = (y + radius) * width + x;
            int center = y * width + x;
            if (!Opposite(plane[top]) || !Opposite(plane[bottom]) ||
                !Opposite(plane[center - radius]) || !Opposite(plane[center + radius])) continue;

            int step = radius / 2;
            int north = 0, south = 0, west = 0, east = 0, sum = 0;
            for (int offset = -radius; offset <= radius; offset += step)
            {
                Add(plane[top + offset], ref north, ref sum);
                Add(plane[bottom + offset], ref south, ref sum);
                if (Math.Abs(offset) == radius) continue;
                int row = center + offset * width;
                Add(plane[row - radius], ref west, ref sum);
                Add(plane[row + radius], ref east, ref sum);
            }
            if (north >= 4 && south >= 4 && west >= 2 && east >= 2)
            {
                int count = north + south + west + east;
                return (byte)((sum + count / 2) / count);
            }
        }
        return value;

        bool Opposite(byte sample) => fillHigh ? sample >= 192 : sample <= 63;

        void Add(byte sample, ref int count, ref int sum)
        {
            if (!Opposite(sample)) return;
            count++;
            sum += sample;
        }
    }

    internal static void Check(Action<bool, string> check)
    {
        const int w = 73, h = 34;
        Point At(int x, int y) => new(x + .5, y + .5);
        int Index(int x, int y) => y * w + x;
        byte[] Plane(byte value = 0)
        {
            var data = new byte[w * h];
            Array.Fill(data, value);
            return data;
        }
        void Apply(byte[] mask, int mode, int radius, int feather, params Point[] points)
            => new RepairStroke(mode, radius, feather, points).Apply(mask, w, h, default);

        var dots = Plane();
        Apply(dots, 1, 1, 0, At(0, 0));
        check(dots.Count(value => value == 255) == 3 && dots[Index(1, 1)] == 0,
            "repair stroke clipped one-pixel radius dot");
        Apply(dots, 1, 4, 100, At(10, 10));
        check(dots[Index(10, 10)] == 255 && dots[Index(12, 10)] == 128 && dots[Index(14, 10)] == 0,
            "repair stroke feather at original pixel centers");
        var erased = Plane(200);
        Apply(erased, 2, 4, 100, At(0, 16), At(72, 16), At(0, 16), At(72, 16));
        check(erased[Index(64, 16)] == 0 && erased[Index(64, 18)] == 100 && erased[Index(64, 20)] == 200,
            "repair stroke continuous erase and maximum overlap");
        var diagonal = Plane();
        Apply(diagonal, 1, 1, 0, At(-2, -2), At(36, 36));
        check(Enumerable.Range(0, h).All(x => diagonal[Index(x, x)] == 255) && diagonal[Index(16, 18)] == 0,
            "repair stroke diagonal crosses image and band boundaries");

        var ridge = Plane();
        for (int y = 0; y < 15; y++) ridge.AsSpan(y * w, w).Fill(255);
        ridge.AsSpan(16 * w, w).Fill(255);
        ridge.AsSpan(17 * w, w).Fill(255);
        ridge[Index(15, 6)] = 0;
        Apply(ridge, 3, 3, 0, At(15, 6), At(15, 18));
        check(ridge[Index(15, 6)] == 255 && ridge[Index(15, 14)] == 255 &&
            ridge[Index(15, 17)] == 0 && ridge[Index(25, 17)] == 255,
            "repair stroke cleans two-pixel ridge and hole locally across bands");

        var holes = Plane();
        for (int y = 0; y < h; y++) holes.AsSpan(y * w, 10).Fill(255);
        for (int y = 13; y <= 19; y++) holes.AsSpan(Index(19, y), 7).Fill(255);
        holes[Index(5, 17)] = 0;
        Apply(holes, 4, 10, 0, At(23, 16), At(5, 17));
        check(holes[Index(22, 16)] == 0 && holes[Index(5, 17)] == 255 &&
            Enumerable.Range(9, 16).All(y => holes[Index(9, y)] == 255 && holes[Index(10, y)] == 0),
            "repair stroke fills isolated ground and sky errors while retaining the main edge");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var untouched = Plane(17);
        bool stopped = false, invalid = false;
        try { new RepairStroke(1, 8, 0, [At(4, 4)]).Apply(untouched, w, h, canceled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        try { Apply(untouched, 1, 129, 0, At(4, 4)); }
        catch (InvalidDataException) { invalid = true; }
        check(stopped && invalid && untouched.All(value => value == 17),
            "repair stroke cancellation and input validation precede writes");
    }
}
