namespace TimeCraft;

internal sealed class TargetMatcher
{
    const int MaxRadius = 36;
    const double MinScore = .76;
    const double MinPeakGap = .045;

    readonly int frameWidth, frameHeight, originX, originY, width, height;
    readonly int sampleStep, sampleColumns, sampleRows, sampleCount;
    readonly byte[] template, region;
    readonly double[] scores = new double[(2 * MaxRadius + 1) * (2 * MaxRadius + 1)];
    readonly int templateSum;
    readonly byte[] denseTemplate;
    readonly double templateVariance;
    double lastX, lastY, velocityX, velocityY;
    int missing;

    internal TargetMatcher(Frame frame, int x, int y, int width, int height)
    {
        if (width < 3 || height < 3 || x < 0 || y < 0 ||
            width > frame.Width || height > frame.Height ||
            x > frame.Width - width || y > frame.Height - height)
            throw new InvalidDataException("跟踪框超出画面或尺寸过小。");

        frameWidth = frame.Width;
        frameHeight = frame.Height;
        originX = x;
        originY = y;
        this.width = width;
        this.height = height;
        lastX = x;
        lastY = y;
        sampleStep = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(width * (double)height / 1600)));
        sampleColumns = (width - 3) / sampleStep + 1;
        sampleRows = (height - 3) / sampleStep + 1;
        sampleCount = sampleColumns * sampleRows;
        template = new byte[sampleCount];
        denseTemplate = new byte[(width - 2) * (height - 2)];
        for (int row = 1; row < height - 1; row++)
            for (int col = 1; col < width - 1; col++)
                denseTemplate[(row - 1) * (width - 2) + col - 1] =
                    (byte)Luma(frame.Bgra, (y + row) * frameWidth + x + col);
        // Keep isolated highlights (moving stars, glints) from dominating
        // a broad textured reference. Leave sparse point targets intact.
        LimitHighlights(denseTemplate);
        region = new byte[Math.Min(frameWidth, width + 2 * MaxRadius) *
            Math.Min(frameHeight, height + 2 * MaxRadius)];

        int sumSquared = 0, gxSquared = 0, gySquared = 0, cross = 0;
        int index = 0;
        for (int row = 0; row < sampleRows; row++)
        {
            int pixel = (y + 1 + row * sampleStep) * frameWidth + x + 1;
            for (int col = 0; col < sampleColumns; col++, pixel += sampleStep)
            {
                int value = denseTemplate[row * sampleStep * (width-2) + col * sampleStep];
                template[index++] = (byte)value;
                templateSum += value;
                sumSquared += value * value;
                int gx = Luma(frame.Bgra, pixel + 1) - Luma(frame.Bgra, pixel - 1);
                int gy = Luma(frame.Bgra, pixel + frameWidth) - Luma(frame.Bgra, pixel - frameWidth);
                gxSquared += gx * gx;
                gySquared += gy * gy;
                cross += gx * gy;
            }
        }

        templateVariance = sumSquared - (double)templateSum * templateSum / sampleCount;
        // The smaller eigenvalue measures the available detail along the weaker axis.
        double weakAxis = (gxSquared + gySquared -
            Math.Sqrt(Math.Pow(gxSquared - (double)gySquared, 2) + 4.0 * cross * cross)) / 2;
        if (templateVariance < 36.0 * sampleCount || weakAxis < 3.0 * sampleCount)
            throw new InvalidDataException("跟踪框内纹理不足。请选择包含清晰细节的目标。");
    }

    internal (double Dx, double Dy, double Confidence)? Next(Frame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width != frameWidth || frame.Height != frameHeight)
            return Lost();

        int radius = missing == 0 ? 9 : Math.Min(MaxRadius, 15 + 7 * missing);
        int lookAhead = Math.Min(3, missing + 1);
        int predictedX = Math.Clamp((int)Math.Round(lastX + velocityX * lookAhead), 0, frameWidth - width);
        int predictedY = Math.Clamp((int)Math.Round(lastY + velocityY * lookAhead), 0, frameHeight - height);
        int left = Math.Max(0, predictedX - radius), top = Math.Max(0, predictedY - radius);
        int right = Math.Min(frameWidth - width, predictedX + radius);
        int bottom = Math.Min(frameHeight - height, predictedY + radius);
        int columns = right - left + 1, rows = bottom - top + 1;
        int regionWidth = columns + width - 1, regionHeight = rows + height - 1;
        for (int row = 0; row < regionHeight; row++)
        {
            ct.ThrowIfCancellationRequested();
            int source = (top + row) * frameWidth + left;
            int offset = row * regionWidth;
            for (int col = 0; col < regionWidth; col++)
                region[offset + col] = (byte)Luma(frame.Bgra, source + col);
        }

        if(denseTemplate.Length>=2000)LimitHighlights(region.AsSpan(0, regionWidth * regionHeight));
        double bestScore = double.NegativeInfinity;
        int bestX = 0, bestY = 0;
        for (int row = 0; row < rows; row++)
        {
            ct.ThrowIfCancellationRequested();
            for (int col = 0; col < columns; col++)
            {
                double score = Score((row + 1) * regionWidth + col + 1, regionWidth);
                scores[row * columns + col] = score;
                if (score > bestScore)
                {
                    bestX = col;
                    bestY = row;
                    bestScore = score;
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (bestScore < MinScore)
            return Lost();

        // The sparse search can mistake a star or a light for part of a
        // ridge. Rescore the peak neighbourhood and competing local maxima
        // with every interior pixel before measuring the subpixel offset.
        double Dense(int x, int y)
        {
            int offset=(y+1)*regionWidth+x+1, k=0;
            long aa=0, bb=0, ab=0;
            int a=0, b=0;
            for(int j=0;j<height-2;j++,offset+=regionWidth)
                for(int i=0;i<width-2;i++)
                {
                    int u=denseTemplate[k++], v=region[offset+i];
                    a+=u; b+=v; aa+=u*u; bb+=v*v; ab+=u*v;
                }
            double va=aa-(double)a*a/k, vb=bb-(double)b*b/k;
            return va<=0||vb<9d*k?-1:(ab-(double)a*b/k)/Math.Sqrt(va*vb);
        }
        double runnerUp = -1;
        int competitors=0;
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < columns; col++)
            {
                double score = scores[row * columns + col];
                if (score <= runnerUp || score < bestScore - .18 ||
                    (Math.Abs(col - bestX) <= 2 && Math.Abs(row - bestY) <= 2))
                    continue;
                if (IsPeak(col, row, columns, rows, score))
                {
                    if(++competitors>32)return Lost();
                    if(sampleStep>1)
                    {
                        score=Dense(col,row);
                        // Reject only a separate dense peak, not a shoulder
                        // on the way towards the winning location.
                        int towardX=col+Math.Sign(bestX-col),towardY=row+Math.Sign(bestY-row);
                        if(Dense(towardX,towardY)>score||Dense(towardX,row)>score||Dense(col,towardY)>score)
                            continue;
                    }
                    runnerUp=Math.Max(runnerUp,score);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if(sampleStep>1)
        {
            int cx=bestX,cy=bestY;
            bestScore=-1;
            for(int j=Math.Max(0,cy-2);j<=Math.Min(rows-1,cy+2);j++)
            {
                ct.ThrowIfCancellationRequested();
                for(int i=Math.Max(0,cx-2);i<=Math.Min(columns-1,cx+2);i++)
                {
                    double score=scores[j*columns+i]=Dense(i,j);
                    if(score>bestScore){bestX=i;bestY=j;bestScore=score;}
                }
            }
            if(bestScore<MinScore)return Lost();
            // A peak on the boundary needs a fresh neighbourhood for
            // interpolation. Never mix coarse and dense sample scores.
            if(Math.Abs(bestX-cx)==2||Math.Abs(bestY-cy)==2)
            {
                for(int y=Math.Max(0,bestY-1);y<=Math.Min(rows-1,bestY+1);y++)
                    for(int x=Math.Max(0,bestX-1);x<=Math.Min(columns-1,bestX+1);x++)
                    {
                        double value=scores[y*columns+x]=Dense(x,y);
                        if(value>bestScore)return Lost();
                    }
            }
        }
        double gap = bestScore - runnerUp;
        if (gap < MinPeakGap)
            return Lost();

        var (fractionX, fractionY) = Fraction(bestX, bestY, columns, rows);
        double currentX = left + bestX + fractionX, currentY = top + bestY + fractionY;
        double elapsed = missing + 1;
        velocityX = Math.Clamp((currentX - lastX) / elapsed, -8, 8);
        velocityY = Math.Clamp((currentY - lastY) / elapsed, -8, 8);
        lastX = currentX;
        lastY = currentY;
        missing = 0;
        double confidence = Math.Clamp(bestScore * Math.Min(1, gap / .12), 0, 1);
        return (lastX - originX, lastY - originY, confidence);
    }

    (double Dx, double Dy, double Confidence)? Lost()
    {
        // Retain the last credible location and the original template through gaps.
        missing = Math.Min(missing + 1, 3);
        return null;
    }

    double Score(int offset, int stride)
    {
        int sum = 0, sumSquared = 0, dot = 0;
        int index = 0;
        int rowStep = sampleStep * stride;
        for (int row = 0; row < sampleRows; row++, offset += rowStep)
        {
            int pixel = offset;
            for (int col = 0; col < sampleColumns; col++, pixel += sampleStep)
            {
                int value = region[pixel];
                sum += value;
                sumSquared += value * value;
                dot += value * template[index++];
            }
        }

        // Zero-mean normalized correlation removes a uniform exposure gain and offset.
        double variance = sumSquared - (double)sum * sum / sampleCount;
        if (variance < 9.0 * sampleCount)
            return -1;
        double covariance = dot - (double)sum * templateSum / sampleCount;
        return covariance / Math.Sqrt(variance * templateVariance);
    }

    bool IsPeak(int x, int y, int columns, int rows, double score)
    {
        for (int row = Math.Max(0, y - 1); row <= Math.Min(rows - 1, y + 1); row++)
            for (int col = Math.Max(0, x - 1); col <= Math.Min(columns - 1, x + 1); col++)
                if (scores[row * columns + col] > score)
                    return false;
        return true;
    }

    (double X, double Y) Fraction(int x, int y, int columns, int rows)
    {
        int center = y * columns + x;
        bool hasX = x > 0 && x < columns - 1;
        bool hasY = y > 0 && y < rows - 1;
        double score = scores[center];
        double dx = hasX ? (scores[center + 1] - scores[center - 1]) / 2 : 0;
        double dy = hasY ? (scores[center + columns] - scores[center - columns]) / 2 : 0;
        double xx = hasX ? scores[center + 1] + scores[center - 1] - 2 * score : 0;
        double yy = hasY ? scores[center + columns] + scores[center - columns] - 2 * score : 0;
        if (hasX && hasY)
        {
            double xy = (scores[center + columns + 1] + scores[center - columns - 1] -
                scores[center + columns - 1] - scores[center - columns + 1]) / 4;
            double determinant = xx * yy - xy * xy;
            if (xx < -1e-6 && yy < -1e-6 && determinant > 1e-8)
                return (Math.Clamp((xy * dy - yy * dx) / determinant, -.5, .5),
                    Math.Clamp((xy * dx - xx * dy) / determinant, -.5, .5));
        }

        return (xx < -1e-6 ? Math.Clamp(-dx / xx, -.5, .5) : 0,
            yy < -1e-6 ? Math.Clamp(-dy / yy, -.5, .5) : 0);
    }

    static void LimitHighlights(Span<byte> values)
    {
        if (values.Length < 2000) return;
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        foreach(byte v in values)histogram[v]++;
        int count = 0, upper=255, lower=0;
        while(upper>0 && (count+=histogram[upper])<values.Length/100)upper--;
        count=0;
        while(lower<255 && (count+=histogram[lower])<values.Length/10)lower++;
        if(upper-lower<16 || upper>=245)return;
        byte cap=(byte)(upper+10);
        for(int i=0;i<values.Length;i++)if(values[i]>cap)values[i]=cap;
    }

    static int Luma(byte[] bgra, int pixel)
    {
        int i = pixel * 4;
        return (29 * bgra[i] + 150 * bgra[i + 1] + 77 * bgra[i + 2] + 128) >> 8;
    }
}
