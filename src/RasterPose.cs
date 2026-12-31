using System.Text.Json.Serialization;

namespace TimeCraft;

// Maps the immutable source plane to the current position in normalized image coordinates.
internal sealed record RasterPose(
    [property:JsonRequired] double M11, [property:JsonRequired] double M12,
    [property:JsonRequired] double M21, [property:JsonRequired] double M22,
    [property:JsonRequired] double OffsetX, [property:JsonRequired] double OffsetY)
{
    internal SkyMap Matrix=>new(M11,M12,OffsetX,M21,M22,OffsetY,0,0);
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SkyWarp? Optical {get;init;}
    [JsonIgnore] internal SkyWarp? First {get;init;}
    internal bool Perspective=>Optical!=null;
    const double Roundoff = 1e-12;

    internal static RasterPose Identity { get; } = new(1, 0, 0, 1, 0, 0);

    double Determinant => M11 * M22 - M12 * M21;

    internal bool Valid
    {
        get
        {
            if(Optical!=null)return Optical.Valid&&First?.Valid!=false;
            double determinant = Determinant;
            return determinant is >= 1e-16 and <= 1e16 && Math.Abs(OffsetX) <= 1e9 && Math.Abs(OffsetY) <= 1e9
                && double.IsFinite(M11 / determinant) && double.IsFinite(M12 / determinant)
                && double.IsFinite(M21 / determinant) && double.IsFinite(M22 / determinant);
        }
    }

    internal bool IsIdentity => this == Identity;

    internal (double X,double Y) Project(double x,double y)
    {
        if(First!=null)(x,y)=First.Project(x,y);
        return Optical?.Project(x,y)??Matrix.Project(x,y);
    }

    internal RasterPose Inverse()
    {
        if (!Valid) throw new InvalidDataException("蒙版变换不可逆");
        if (IsIdentity) return Identity;
        if(Optical!=null)return Identity with{Optical=(First??Optical).Inverse(),First=First!=null?Optical.Inverse():null};
        double d=Determinant;
        var result=new RasterPose(M22/d,-M12/d,-M21/d,M11/d,
            (M12*OffsetY-M22*OffsetX)/d,(M21*OffsetX-M11*OffsetY)/d);
        if (!result.Valid) throw new InvalidDataException("逆变换超出蒙版范围");
        return result;
    }

    internal RasterPose Then(MaskTransform next, int width, int height)
    {
        if (!Valid || width < 1 || height < 1 || next.X is not (>= 0 and <= 1) || next.Y is not (>= 0 and <= 1)
            || !double.IsFinite(next.Dx) || !double.IsFinite(next.Dy) || !double.IsFinite(next.Degrees)
            || !double.IsFinite(next.Scale) || next.Scale <= 0 || !double.IsFinite(1 / next.Scale))
            throw new InvalidDataException("蒙版变换参数或图像尺寸无效");

        double angle = Math.IEEERemainder(next.Degrees, 360);
        if (next.Dx == 0 && next.Dy == 0 && next.Scale == 1 && angle == 0)
            return this;

        double aspect = (double)width / height;
        var (sin, cos) = Math.SinCos(angle * Math.PI / 180);
        double a = cos * next.Scale;
        double b = -sin * next.Scale / aspect;
        double c = sin * next.Scale * aspect;
        double dx = next.Dx + (1 - a) * next.X - b * next.Y;
        double dy = next.Dy + (1 - a) * next.Y - c * next.X;
        if(Optical!=null)return this with{Optical=Optical.Then(new(a,b,dx,c,a,dy,0,0))};
        var result = new RasterPose(
            a * M11 + b * M21, a * M12 + b * M22,
            c * M11 + a * M21, c * M12 + a * M22,
            a * OffsetX + b * OffsetY + dx, c * OffsetX + a * OffsetY + dy);
        if (!result.Valid)
            throw new InvalidDataException("蒙版超出可变换范围");

        // A move and its inverse may leave small residuals in the matrix.
        if (Math.Abs(result.M11 - 1) <= Roundoff && Math.Abs(result.M22 - 1) <= Roundoff
            && Math.Abs(result.M12) * aspect <= Roundoff && Math.Abs(result.M21) / aspect <= Roundoff
            && Math.Abs(result.OffsetX) <= Roundoff && Math.Abs(result.OffsetY) <= Roundoff)
            return Identity;
        return result;
    }

    internal byte[] Warp(byte[] source, int w, int h, byte outside, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid || w < 1 || h < 1 || (long)w * h != source.Length)
            throw new InvalidDataException("蒙版变换参数或网格尺寸无效");
        if (IsIdentity)
            return (byte[])source.Clone();

        double determinant = Determinant;
        if(Perspective)return WarpPerspective(source,w,h,outside,ct);
        double ixx = M22 / determinant;
        double ixy = -M12 / determinant * ((double)w / h);
        double iyx = -M21 / determinant * ((double)h / w);
        double iyy = M11 / determinant;
        double startX = .5 - OffsetX * w;
        double startY = .5 - OffsetY * h;
        double ox = ixx * startX + ixy * startY - .5;
        double oy = iyx * startX + iyy * startY - .5;
        double spanX = double.Hypot(ixx, ixy);
        double spanY = double.Hypot(iyx, iyy);
        if (!double.IsFinite(ox) || !double.IsFinite(oy) || !double.IsFinite(spanX) || !double.IsFinite(spanY))
            throw new InvalidDataException("蒙版超出可变换范围");

        // A rounded proxy aspect may differ slightly from the master.
        // Reject extreme shear that would make the box filter unbounded.
        if ((ixx*ixx + ixy*ixy + iyx*iyx + iyy*iyy) * determinant > 8)
            throw new InvalidDataException("变换比例与蒙版画幅不符");
        var output = GC.AllocateUninitializedArray<byte>(source.Length);
        bool shrink = spanX > 1 + Roundoff || spanY > 1 + Roundoff;
        Parallel.For(0, h, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, y =>
        {
            int row = y * w;
            double rowX = ox + ixy * y;
            double rowY = oy + iyy * y;
            if (shrink)
            {
                for (int x = 0; x < w; x++)
                    output[row + x] = SampleArea(source, w, h, rowX + ixx * x, rowY + iyx * x, spanX, spanY, outside, ct);
            }
            else
            {
                for (int x = 0; x < w; x++)
                    output[row + x] = SampleLinear(source, w, h, rowX + ixx * x, rowY + iyx * x, outside);
            }
        });
        return output;
    }

    byte[] WarpPerspective(byte[] source,int w,int h,byte outside,CancellationToken ct)
    {
        var map=Inverse();
        var output=GC.AllocateUninitializedArray<byte>(source.Length);
        Parallel.For(0,h,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=4},y=>
        {
            double v=(y+.5)/h;
            for(int x=0;x<w;x++)
            {
                double u=(x+.5)/w;
                var p=map.Project(u,v);
                if(!(p.X is >=-.01 and <=1.01&&p.Y is >=-.01 and <=1.01)){output[y*w+x]=outside;continue;}
                double sx=p.X*w-.5,sy=p.Y*h-.5;
                var dx=map.Project(u+1d/w,v);var dy=map.Project(u,v+1d/h);
                double spanX=Math.Min(16,w*double.Hypot(dx.X-p.X,dy.X-p.X));
                double spanY=Math.Min(16,h*double.Hypot(dx.Y-p.Y,dy.Y-p.Y));
                output[y*w+x]=spanX>1.000001||spanY>1.000001
                    ?SampleArea(source,w,h,sx,sy,spanX,spanY,outside,ct):SampleLinear(source,w,h,sx,sy,outside);
            }
        });
        return output;
    }

    static byte SampleLinear(byte[] source, int w, int h, double x, double y, byte outside)
    {
        if (!(x > -1 && x < w && y > -1 && y < h))
            return outside;
        int left = (int)Math.Floor(x), top = (int)Math.Floor(y);
        int right = left + 1, bottom = top + 1;
        double u = x - left, v = y - top;
        double a, b, c, d;
        if (left >= 0 && right < w && top >= 0 && bottom < h)
        {
            int offset = top * w + left;
            a = source[offset];
            b = source[offset + 1];
            c = source[offset + w];
            d = source[offset + w + 1];
        }
        else
        {
            a = Read(source, w, h, left, top, outside);
            b = Read(source, w, h, right, top, outside);
            c = Read(source, w, h, left, bottom, outside);
            d = Read(source, w, h, right, bottom, outside);
        }
        double above = a + (b - a) * u, below = c + (d - c) * u;
        return (byte)(above + (below - above) * v + .5);
    }

    static byte Read(byte[] source, int w, int h, int x, int y, byte outside) =>
        (uint)x < (uint)w && (uint)y < (uint)h ? source[y * w + x] : outside;

    static byte SampleArea(byte[] source, int w, int h, double x, double y, double spanX, double spanY, byte outside,
        CancellationToken ct)
    {
        // A source-axis box footprint averages coverage under minification, including
        // partial pixels and the constant padding. It needs no intermediate planes.
        double halfW = Math.Max(1, spanX) * .5, halfH = Math.Max(1, spanY) * .5;
        double left = x + .5 - halfW, right = x + .5 + halfW;
        double top = y + .5 - halfH, bottom = y + .5 + halfH;
        if (!(right > 0 && left < w && bottom > 0 && top < h))
            return outside;

        left = Math.Max(0, left);
        right = Math.Min(w, right);
        top = Math.Max(0, top);
        bottom = Math.Min(h, bottom);
        int firstX = (int)Math.Floor(left), endX = (int)Math.Ceiling(right);
        int firstY = (int)Math.Floor(top), endY = (int)Math.Ceiling(bottom);
        double delta = 0;
        for (int sy = firstY; sy < endY; sy++)
        {
            if ((sy & 255) == 0)
                ct.ThrowIfCancellationRequested();
            double wy = (Math.Min(bottom, sy + 1) - Math.Max(top, sy)) / (2 * halfH);
            int row = sy * w;
            double horizontal = 0;
            for (int sx = firstX; sx < endX; sx++)
            {
                double wx = Math.Min(right, sx + 1) - Math.Max(left, sx);
                horizontal += (source[row + sx] - outside) * wx;
            }
            delta += horizontal / (2 * halfW) * wy;
        }
        return (byte)(Math.Clamp(outside + delta, 0, 255) + .5);
    }
}
