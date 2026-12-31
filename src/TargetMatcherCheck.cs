namespace TimeCraft;

internal static class TargetMatcherCheck
{
    const int Width = 1280;
    const int Height = 112;
    const int TargetX = 24;
    const int TargetY = 30;
    const int TargetSize = 40;
    const int TextureSize = 60;
    const int Margin = 10;

    internal static void Check(Action<bool, string> check)
    {
        byte[] pixels = new byte[Width * Height * 4];
        Array.Fill(pixels, (byte)100);
        Frame frame = new(pixels, Width, Height, Width, Height, "tracking-check", 0);
        var texture = Texture();
        Draw(pixels, texture, 0, 0, 1, 0);
        var matcher = new TargetMatcher(frame, TargetX, TargetY, TargetSize, TargetSize);
        var samples=new List<TrackObservation>{new(0,0,0,1)};
        double sumSquared = 0, maximum = 0;
        int valid = 0;
        bool confidenceValid = true;
        for (int index = 1; index <= 1200; index++)
        {
            double dx = .035 * index + 2.4 * Math.Sin(index * .053);
            double dy = 8 * Math.Sin(index * .018) + 1.3 * Math.Sin(index * .09);
            double gain = .8 + .35 * (1 + Math.Sin(index * .13));
            double bias = 8 + 18 * Math.Cos(index * .097);
            Draw(pixels, texture, dx, dy, gain, bias);
            if (matcher.Next(frame, default) is not { } result)
                continue;
            double error = Math.Sqrt(Math.Pow(result.Dx - dx, 2) + Math.Pow(result.Dy - dy, 2));
            samples.Add(new(index,result.Dx,result.Dy,result.Confidence));
            valid++;
            sumSquared += error * error;
            maximum = Math.Max(maximum, error);
            confidenceValid &= result.Confidence is >= 0 and <= 1;
        }

        double rms = valid > 0 ? Math.Sqrt(sumSquared / valid) : double.PositiveInfinity;
        check(valid >= 1195 && rms < .18 && maximum < .43 && confidenceValid,
            $"1200 帧平移和亮度干扰，有效 {valid}/1200，均方根误差 {rms:F3} 像素，最大 {maximum:F3} 像素");

        if(valid==1200)
        {
            var path=StablePath.Build(samples,default);
            var original=new GroupMotion(.4,.4,Width,Height,new());
            var result=new TargetTrack(0,new(TargetX,TargetY,TargetSize,TargetSize),Width,Height,original,true,
                path.Keys,path.Bridged,path.Rejected,0,1200);
            var motion=result.Compose(new Dictionary<int,(double,double)>());
            double peak=0,total=0;
            for(int i=1;i<=1200;i++)
            {
                var pose=motion.At(i,true);
                double x=(pose.X-.4)*Width-(.035*i+2.4*Math.Sin(i*.053));
                double y=(pose.Y-.4)*Height-(8*Math.Sin(i*.018)+1.3*Math.Sin(i*.09));
                double d2=x*x+y*y;
                total+=d2;peak=Math.Max(peak,Math.Sqrt(d2));
            }
            check(peak<.6&&motion.Frames.Count<300,$"应用到组键后共 {motion.Frames.Count} 键，1200 帧 RMS {Math.Sqrt(total/1200):F3}，最大误差 {peak:F3} 代理像素");
        }
        Draw(pixels, texture, 0, 0, 1, 0);
        matcher = new TargetMatcher(frame, TargetX, TargetY, TargetSize, TargetSize);
        Draw(pixels, texture, 2.4, -1.7, 1, 0);
        bool before = Near(matcher.Next(frame, default), 2.4, -1.7);
        ClearRegion(pixels);
        bool lost = matcher.Next(frame, default) is null;
        lost &= matcher.Next(frame, default) is null;
        lost &= matcher.Next(frame, default) is null;
        Draw(pixels, texture, 11.6, -7.3, .69, 22);
        check(before && lost && Near(matcher.Next(frame, default), 11.6, -7.3),
            "连续遮挡返回无匹配，恢复后按最初目标重新定位");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool cancelled = false;
        try
        {
            matcher.Next(frame, cancellation.Token);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token)
        {
            cancelled = true;
        }

        Draw(pixels, texture, 12.2, -6.4, 1, 0);
        check(cancelled && Near(matcher.Next(frame, default), 12.2, -6.4),
            "取消传递对应令牌，随后仍可沿可信状态继续");

        ClearRegion(pixels);
        check(Rejects(frame, TargetX, TargetY), "拒绝低纹理跟踪框");
        check(Rejects(frame, Width - TargetSize + 1, 0), "拒绝越界跟踪框");

        for (int y = 0; y < Height; y++)
            for (int x = 0; x < 160; x++)
                SetPixel(pixels, x, y, (byte)Math.Round(118 + 36 * Math.Sin(x * Math.PI / 3) +
                    29 * Math.Cos(y * .43)));
        matcher = new TargetMatcher(frame, TargetX, TargetY, TargetSize, TargetSize);
        check(matcher.Next(frame, default) is null, "拒绝得分相近的周期纹理候选");
    }

    static bool Rejects(Frame frame, int x, int y)
    {
        try
        {
            _ = new TargetMatcher(frame, x, y, TargetSize, TargetSize);
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    static bool Near((double Dx, double Dy, double Confidence)? result, double x, double y) =>
        result is { } point && Math.Abs(point.Dx - x) < .3 && Math.Abs(point.Dy - y) < .3;

    static double[] Texture()
    {
        // A reproducible, nonperiodic surface with features at several spatial scales.
        var values = new double[TextureSize * TextureSize];
        for (int y = 0; y < TextureSize; y++)
            for (int x = 0; x < TextureSize; x++)
                values[y * TextureSize + x] = 102 + 21 * Math.Sin(.39 * x + .023 * y * y)
                    + 18 * Math.Cos(.37 * y - .017 * x * x) + 13 * Math.Sin(.54 * x + .21 * y)
                    + 10 * Math.Cos(.28 * x - .57 * y);
        return values;
    }

    static void Draw(byte[] pixels, double[] texture, double dx, double dy, double gain, double bias)
    {
        ClearRegion(pixels);
        double left = TargetX - Margin + dx, top = TargetY - Margin + dy;
        for (int y = (int)Math.Ceiling(top); y < top + TextureSize - 1; y++)
        {
            double sourceY = y - top;
            int row = (int)sourceY;
            double fy = sourceY - row;
            for (int x = (int)Math.Ceiling(left); x < left + TextureSize - 1; x++)
            {
                double sourceX = x - left;
                int col = (int)sourceX;
                double fx = sourceX - col;
                int i = row * TextureSize + col;
                double a = texture[i] * (1 - fx) + texture[i + 1] * fx;
                double b = texture[i + TextureSize] * (1 - fx) + texture[i + TextureSize + 1] * fx;
                int value = (int)Math.Round(gain * (a * (1 - fy) + b * fy) + bias);
                SetPixel(pixels, x, y, (byte)Math.Clamp(value, 0, 255));
            }
        }
    }

    static void ClearRegion(byte[] pixels)
    {
        for (int row = 0; row < Height; row++)
            Array.Fill(pixels, (byte)100, row * Width * 4, 144 * 4);
    }

    static void SetPixel(byte[] pixels, int x, int y, byte value)
    {
        int i = (y * Width + x) * 4;
        pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
    }
}
