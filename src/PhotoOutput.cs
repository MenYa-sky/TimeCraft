using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TimeCraft;

internal enum PhotoOutputFormat { Jpeg, Tiff16 }

internal sealed record PhotoOutputOptions(PhotoOutputFormat Format, int JpegQuality = 92, int LongEdge = 0,
    bool Sharpen = false, bool PreserveExif = true);

internal static class PhotoOutput
{
    const long MaxPixels = 105_000_000;
    internal const int IccBytesPerJpegMarker = 65519;

    // RGB16 is already oriented and encoded in the supplied profile's color space.
    public static Task SaveAsync(string targetPath, string sourcePath, MasterImage pixels, byte[] icc,
        PhotoOutputOptions options, CancellationToken ct, int space = 0) =>
        Task.Run(() => Save(targetPath, sourcePath, pixels, icc, options, ct, space), ct);

    static void Save(string targetPath, string sourcePath, MasterImage pixels, byte[] icc,
        PhotoOutputOptions options, CancellationToken ct, int space)
    {
        ct.ThrowIfCancellationRequested();
        string target = Path.GetFullPath(targetPath);
        string source = Path.GetFullPath(sourcePath);
        string extension = Path.GetExtension(target).ToLowerInvariant();
        bool jpeg = options.Format == PhotoOutputFormat.Jpeg;
        bool validExtension = options.Format switch
        {
            PhotoOutputFormat.Jpeg => extension is ".jpg" or ".jpeg",
            PhotoOutputFormat.Tiff16 => extension is ".tif" or ".tiff",
            _ => false
        };
        if (!validExtension)
            throw new IOException("输出文件扩展名与格式不符");
        if (jpeg && options.JpegQuality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(options), "JPEG 质量应在 1 至 100 之间");
        if (pixels.Width < 1 || pixels.Height < 1 || (long)pixels.Width * pixels.Height > MaxPixels ||
            pixels.Rgb16.LongLength != (long)pixels.Width * pixels.Height * 6)
            throw new InvalidDataException("16 位 RGB 像素与图像尺寸不符");
        if (options.LongEdge < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "输出长边尺寸无效");
        if (icc.Length is < 132 or > 255 * IccBytesPerJpegMarker ||
            BinaryPrimitives.ReadUInt32BigEndian(icc) != icc.Length ||
            !icc.AsSpan(16, 4).SequenceEqual("RGB "u8) || !icc.AsSpan(36, 4).SequenceEqual("acsp"u8))
            throw new InvalidDataException("输出 ICC 文件不是有效的 RGB 配置");

        var (width, height) = Dimensions(pixels.Width, pixels.Height, options.LongEdge);
        if ((long)width * height > MaxPixels || (jpeg && Math.Max(width, height) > ushort.MaxValue))
            throw new IOException("输出画幅超出支持的尺寸");
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) || File.Exists(target) || Directory.Exists(target))
            throw new IOException("目标文件已存在或指向原片，请另选位置");

        // A Win32 alternate stream or device name cannot be published like a regular file.
        string name = Path.GetFileName(target);
        string stem = name.Split('.')[0].TrimEnd();
        if (name.Contains(':') || name.EndsWith(' ') || name.EndsWith('.') ||
            stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(stem[3])))
            throw new IOException("输出文件名无效");

        var metadata = PhotoOutputMetadata.Read(options.PreserveExif ? source : null, ct);
        var rows = new PhotoOutputRows(pixels, width, height, options.Sharpen, ct, space);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".timecraft-{Guid.NewGuid():N}.part");
        bool ownsTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew,
                jpeg ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None, 64 * 1024))
            {
                ownsTemporary = true;
                if (jpeg)
                {
                    PhotoOutputJpeg.Encode(stream, rows, options.JpegQuality, ct);
                    PhotoOutputJpeg.Embed(stream, metadata.Jpeg(width, height), icc, ct);
                }
                else
                {
                    stream.Write(metadata.Tiff(width, height, icc));
                    if (width == pixels.Width && height == pixels.Height && !options.Sharpen)
                    {
                        // Preserve every sample, including when no pixel operation was selected.
                        const int chunkSize = 256 * 1024;
                        for (int offset = 0; offset < pixels.Rgb16.Length;)
                        {
                            ct.ThrowIfCancellationRequested();
                            int length = Math.Min(chunkSize, pixels.Rgb16.Length - offset);
                            stream.Write(pixels.Rgb16, offset, length);
                            offset += length;
                        }
                    }
                    else
                    {
                        var row = new ushort[checked(width * 3)];
                        for (int y = 0; y < height; y++)
                        {
                            rows.Copy(y, row);
                            stream.Write(MemoryMarshal.AsBytes(row.AsSpan()));
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            // Same-directory move with overwrite disabled also protects against concurrent publishers and hard links.
            File.Move(temporary, target, false);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static (int Width, int Height) Dimensions(int width, int height, int edge)
    {
        int longest = Math.Max(width, height);
        if (edge == 0 || edge == longest) return (width, height);
        int Scale(int n) => Math.Max(1, (int)(((long)n * edge + longest / 2) / longest));
        return (Scale(width), Scale(height));
    }
}

internal sealed class PhotoOutputRows(MasterImage pixels, int width, int height, bool sharpen, CancellationToken ct, int space = 0)
{
    readonly bool resize = width != pixels.Width || height != pixels.Height;
    ushort[]? first, center, last;
    public int Width => width;
    public int Height => height;

    // Call in increasing row order. The three rows for the sharpening kernel
    // keep resized data in 16-bit precision without a second full image.
    public void Copy(int y, Span<ushort> destination)
    {
        ct.ThrowIfCancellationRequested();
        if (!sharpen)
        {
            Read(y, destination);
            return;
        }
        if (y == 0)
        {
            first = new ushort[width * 3];
            center = new ushort[width * 3];
            last = new ushort[width * 3];
            Read(0, center);
            center.CopyTo(first, 0);
        }
        Read(Math.Min(y + 1, height - 1), last!);
        for (int i = 0; i < width * 3; i += 3)
        {
            int l = i == 0 ? i : i - 3;
            int r = i == width * 3 - 3 ? i : i + 3;
            int middle = Luma(center!, i);
            int left = Luma(center!, l), right = Luma(center!, r);
            int top = Luma(first!, i), bottom = Luma(last!, i);
            int detail = middle - (left + right + top + bottom + 2) / 4;
            // Soft threshold, limited gain and shared RGB delta prevent amplified
            // noise, strong halos and channel clipping in the output color space.
            int change = Math.Sign(detail) * Math.Min(1400, Math.Max(0, Math.Abs(detail) - 180) * 9 / 20);
            int min = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
            int max = Math.Max(Math.Max(left, right), Math.Max(top, bottom));
            int red = center![i], green = center[i + 1], blue = center[i + 2];
            change = Math.Clamp(change, Math.Max(Math.Min(0, min - middle), -Math.Min(red, Math.Min(green, blue))),
                Math.Min(Math.Max(0, max - middle), ushort.MaxValue - Math.Max(red, Math.Max(green, blue))));
            destination[i] = (ushort)(red + change);
            destination[i + 1] = (ushort)(green + change);
            destination[i + 2] = (ushort)(blue + change);
        }
        (first, center, last) = (center, last, first);
    }

    static int Luma(ushort[] row, int i) => (54 * row[i] + 183 * row[i + 1] + 19 * row[i + 2]) >> 8;

    void Read(int y, Span<ushort> destination)
    {
        var rgb = MemoryMarshal.Cast<byte, ushort>(pixels.Rgb16.AsSpan());
        if (!resize)
        {
            rgb.Slice(y * width * 3, width * 3).CopyTo(destination);
            return;
        }

        var linear = PhotoTransfer.Linear(space);
        int sw = pixels.Width, sh = pixels.Height;
        double sx = (double)sw / width, sy = (double)sh / height;
        if (sx <= 1 && sy <= 1)
        {
            double py = Math.Clamp((y + 0.5) * sy - 0.5, 0, sh - 1);
            int top = (int)py, bottom = Math.Min(top + 1, sh - 1);
            double fy = py - top;
            for (int x = 0; x < width; x++)
            {
                if ((x & 4095) == 0) ct.ThrowIfCancellationRequested();
                double px = Math.Clamp((x + 0.5) * sx - 0.5, 0, sw - 1);
                int l = (int)px, r = Math.Min(l + 1, sw - 1);
                double fx = px - l;
                for (int c = 0; c < 3; c++)
                {
                    double a = linear[rgb[(top * sw + l) * 3 + c]] * (1 - fx) + linear[rgb[(top * sw + r) * 3 + c]] * fx;
                    double b = linear[rgb[(bottom * sw + l) * 3 + c]] * (1 - fx) + linear[rgb[(bottom * sw + r) * 3 + c]] * fx;
                    destination[x * 3 + c] = PhotoTransfer.Encode(a * (1 - fy) + b * fy, space);
                }
            }
            return;
        }

        // Exact overlap of each destination footprint with its source pixels.
        // Unlike a point or bilinear sample, this integrates stars and fine texture on strong reductions.
        double y0 = y * sy, y1 = Math.Min(sh, (y + 1) * sy);
        int firstY = (int)y0, lastY = (int)Math.Ceiling(y1);
        for (int x = 0; x < width; x++)
        {
            if ((x & 1023) == 0) ct.ThrowIfCancellationRequested();
            double x0 = x * sx, x1 = Math.Min(sw, (x + 1) * sx);
            int firstX = (int)x0, lastX = (int)Math.Ceiling(x1);
            double red = 0, green = 0, blue = 0;
            for (int iy = firstY; iy < lastY; iy++)
            {
                if ((iy & 255) == 0) ct.ThrowIfCancellationRequested();
                double wy = Math.Min(y1, iy + 1) - Math.Max(y0, iy);
                int i = (iy * sw + firstX) * 3;
                for (int ix = firstX; ix < lastX; ix++, i += 3)
                {
                    double w = (Math.Min(x1, ix + 1) - Math.Max(x0, ix)) * wy;
                    red += linear[rgb[i]] * w;
                    green += linear[rgb[i + 1]] * w;
                    blue += linear[rgb[i + 2]] * w;
                }
            }
            double area = (x1 - x0) * (y1 - y0);
            destination[x * 3] = PhotoTransfer.Encode(red / area, space);
            destination[x * 3 + 1] = PhotoTransfer.Encode(green / area, space);
            destination[x * 3 + 2] = PhotoTransfer.Encode(blue / area, space);
        }
    }
}
