using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace TimeCraft;

internal static class PhotoOutputCheck
{
    public static async Task RunAsync(string folder, byte[] icc, Action<bool, string> check, CancellationToken ct,
        string? nef = null, string? tiff = null)
    {
        string root = Path.Combine(folder, "photo-output-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "camera-input.tif");
        await File.WriteAllBytesAsync(source, CameraFixture(), ct);
        var pixels = Synthetic(64, 40);
        string P(string name) => Path.Combine(root, name);
        var tiffOptions = new PhotoOutputOptions(PhotoOutputFormat.Tiff16);
        var jpegOptions = new PhotoOutputOptions(PhotoOutputFormat.Jpeg, JpegQuality: 96, LongEdge: 32);

        await PhotoOutput.SaveAsync(P("native.tif"), source, pixels, icc, tiffOptions, ct);
        byte[] full = await File.ReadAllBytesAsync(P("native.tif"), ct);
        var ifd = Ifd(full);
        check(Long(ifd, 256) == 64 && Long(ifd, 257) == 40 && Short(ifd, 274) == 1 &&
            Short(ifd, 259) == 1 && Short(ifd, 277) == 3 &&
            ifd[258].AsSpan().SequenceEqual(new byte[] { 16, 0, 16, 0, 16, 0 }), "TIFF 16-bit RGB and normalized orientation");
        check(full.AsSpan((int)Long(ifd, 273)).SequenceEqual(pixels.Rgb16), "TIFF pixel values round trip exactly");
        check(ifd[34675].AsSpan().SequenceEqual(icc), "TIFF embedded ICC matches bytes");
        ExamineExif(full, 64, 40, true, "TIFF", check);

        await PhotoOutput.SaveAsync(P("small.jpg"), source, pixels, icc, jpegOptions, ct);
        await PhotoOutput.SaveAsync(P("low.jpg"), source, pixels, icc, jpegOptions with { JpegQuality = 20, PreserveExif = false }, ct);
        var jpeg = JpegSegments(await File.ReadAllBytesAsync(P("small.jpg"), ct));
        var low = JpegSegments(await File.ReadAllBytesAsync(P("low.jpg"), ct));
        byte[] dimensions = jpeg.First(p => p.Marker is 0xc0 or 0xc1 or 0xc2).Payload;
        check(dimensions[0] == 8 && BinaryPrimitives.ReadUInt16BigEndian(dimensions.AsSpan(1)) == 20 &&
            BinaryPrimitives.ReadUInt16BigEndian(dimensions.AsSpan(3)) == 32 &&
            dimensions.Length == 15 && dimensions[7] == 0x11 && dimensions[10] == 0x11 && dimensions[13] == 0x11,
            "JPEG 8-bit 4:4:4 with proportional dimensions");
        check(!jpeg.First(p => p.Marker == 0xdb).Payload.AsSpan().SequenceEqual(low.First(p => p.Marker == 0xdb).Payload),
            "JPEG quality changes quantization");
        var profiles = jpeg.Where(p => p.Marker == 0xe2 && p.Payload.AsSpan().StartsWith("ICC_PROFILE\0"u8))
            .Select(p => p.Payload).ToArray();
        check(profiles.Length > 0 && profiles.Select((p, i) => p[12] == i + 1 && p[13] == profiles.Length).All(v => v) &&
            profiles.SelectMany(p => p.Skip(14)).SequenceEqual(icc), "JPEG numbered ICC APP2 segments match bytes");
        ExamineExif(jpeg.First(p => p.Marker == 0xe1).Payload[6..], 32, 20, true, "JPEG", check);
        ExamineExif(low.First(p => p.Marker == 0xe1).Payload[6..], 32, 20, false, "JPEG EXIF opt-out", check);

        var reduced = new ushort[3];
        var tiny = new MasterImage(2, 2, new byte[24]);
        for (int i = 0; i < 12; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(tiny.Rgb16.AsSpan(i * 2), (ushort)(i / 3 < 2 ? 0 : 60000));
        for (int space = 0; space < 3; space++)
        {
            new PhotoOutputRows(tiny, 1, 1, false, ct, space).Copy(0, reduced);
            var linear = PhotoTransfer.Linear(space);
            check(reduced.All(v => Math.Abs(linear[v] - linear[60000] / 2) < 0.00003),
                $"Linear-light area sampling · {PhotoSpace.Names[space]}");
            var wide = new ushort[9];
            new PhotoOutputRows(tiny, 3, 3, false, ct, space).Copy(1, wide);
            check(wide[4] == reduced[1], "Bilinear center and area mean agree");
        }
        check(PhotoOutput.Dimensions(16, 40, 25) == (10, 25) && PhotoOutput.Dimensions(40, 16, 80) == (80, 32) &&
            PhotoOutput.Dimensions(1, 1000, 1) == (1, 1), "Portrait, enlargement and one-pixel dimensions");

        string sharpened = P("sharpened.tif");
        await PhotoOutput.SaveAsync(sharpened, source, pixels, icc, tiffOptions with { Sharpen = true }, ct);
        byte[] sharp = await File.ReadAllBytesAsync(sharpened, ct);
        int pixelOffset = (int)Long(Ifd(sharp), 273);
        var sharpenedPixels = sharp[pixelOffset..];
        bool bounded = true;
        int changes = 0;
        for (int pos = 0; pos < pixels.Rgb16.Length; pos += 2)
        {
            int before = BinaryPrimitives.ReadUInt16LittleEndian(pixels.Rgb16.AsSpan(pos));
            int after = BinaryPrimitives.ReadUInt16LittleEndian(sharpenedPixels.AsSpan(pos));
            if (before != after) changes++;
            bounded &= Math.Abs(after - before) <= 1400 && (before is not (0 or 65535) || before == after);
        }
        check(bounded && changes > 0, "Output sharpening is active and bounded at clipping limits");

        byte[] initialSource = await File.ReadAllBytesAsync(source, ct);
        bool SamePath() => File.ReadAllBytes(source).AsSpan().SequenceEqual(initialSource);
        check(await Refused(PhotoOutput.SaveAsync(source, source, pixels, icc, tiffOptions, ct)) && SamePath(),
            "Source file overwrite is refused");
        check(await Refused(PhotoOutput.SaveAsync(P("native.tif"), source, pixels, icc, tiffOptions, ct)) &&
            File.ReadAllBytes(P("native.tif")).AsSpan().SequenceEqual(full), "Existing export is preserved");
        Task<bool> first = Refused(PhotoOutput.SaveAsync(P("race.tif"), source, pixels, icc, tiffOptions, ct));
        Task<bool> second = Refused(PhotoOutput.SaveAsync(P("race.tif"), source, pixels, icc, tiffOptions, ct));
        check(await first != await second, "Only one concurrent writer can publish the same target");
        using (var canceled = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            await canceled.CancelAsync();
            bool stopped = false;
            try { await PhotoOutput.SaveAsync(P("cancel.tif"), source, pixels, icc, tiffOptions, canceled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            check(stopped && !File.Exists(P("cancel.tif")), "Canceled job does not publish");
        }
        check(await Refused(PhotoOutput.SaveAsync(P("bad-profile.tif"), source, pixels, new byte[132], tiffOptions, ct)) &&
            !File.Exists(P("bad-profile.tif")), "Invalid ICC does not publish");
        check(!Directory.EnumerateFiles(root, "*.part").Any(), "No incomplete output after failures");

        foreach (var (fixture, name) in new[] { (nef, "NEF"), (tiff, "TIFF") })
        {
            if (fixture == null) continue;
            string target = P($"real-{name}.tif");
            await PhotoOutput.SaveAsync(target, fixture, pixels, icc, tiffOptions, ct);
            byte[] result = await File.ReadAllBytesAsync(target, ct);
            var primary = Ifd(result);
            var exif = Ifd(result, (int)Long(primary, 34665));
            check(primary.TryGetValue(272, out var model) && model.Length > 1 &&
                new ushort[] { 33434, 33437, 34855, 36867, 37386 }.All(exif.ContainsKey) &&
                !new ushort[] { 34853, 37500, 42032, 42033, 42037 }.Any(t => primary.ContainsKey(t) || exif.ContainsKey(t)),
                $"Real {name} camera and capture EXIF round trip");
        }
    }

    static void ExamineExif(byte[] bytes, int width, int height, bool preserve, string name, Action<bool, string> check)
    {
        var primary = Ifd(bytes);
        var exif = Ifd(bytes, (int)Long(primary, 34665));
        check(Short(primary, 274) == 1 && Long(exif, 40962) == width && Long(exif, 40963) == height,
            $"{name} EXIF orientation and output pixel size");
        if (preserve)
        {
            check(Text(primary, 271) == "NIKON CORPORATION" && Text(primary, 272) == "NIKON Z 7_2" &&
                Text(exif, 36867) == "2026:07:27 04:46:30" && Short(exif, 34855) == 640 &&
                U32(exif[33434]) == 1 && U32(exif[33434].AsSpan(4)) == 125 &&
                U32(exif[33437]) == 4 && U32(exif[37386]) == 24, $"{name} safe camera and exposure fields");
        }
        else
        {
            check(!primary.ContainsKey(271) && !primary.ContainsKey(272) && !exif.ContainsKey(36867) &&
                !exif.ContainsKey(34855), $"{name} drops camera and exposure fields");
        }
        check(!primary.ContainsKey(34853) && !exif.ContainsKey(37500) && !exif.ContainsKey(42033) &&
            !exif.ContainsKey(42037), $"{name} omits GPS, MakerNote and serial fields");
    }

    static async Task<bool> Refused(Task operation)
    {
        try { await operation; return false; }
        catch (IOException) { return true; }
        catch (InvalidDataException) { return true; }
    }

    static MasterImage Synthetic(int width, int height)
    {
        var data = new byte[width * height * 6];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        for (int c = 0; c < 3; c++)
        {
            int baseValue = 7000 + (int)(12000 * (1 + Math.Sin((x + y * .8) * .31))) + (x % 3) * 6000;
            int value = x == 0 ? 0 : x == width - 1 ? 65535 : baseValue + c * 4000;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((y * width + x) * 6 + c * 2), (ushort)value);
        }
        return new(width, height, data);
    }

    // Big-endian classic TIFF with nontrivial camera fields and unapproved tags.
    static byte[] CameraFixture()
    {
        var bytes = new byte[512];
        void S(int position, ushort value) => BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(position), value);
        void L(int position, uint value) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(position), value);
        void Tag(int position, ushort id, ushort type, uint count, uint value)
        {
            S(position, id); S(position + 2, type); L(position + 4, count); L(position + 8, value);
        }
        void T(int position, string value) => Encoding.ASCII.GetBytes(value, bytes.AsSpan(position));

        bytes[0] = bytes[1] = (byte)'M';
        S(2, 42); L(4, 8); S(8, 5);
        Tag(10, 271, 2, 18, 220); Tag(22, 272, 2, 12, 238);
        Tag(34, 274, 3, 1, 6u << 16);
        Tag(46, 34665, 4, 1, 80); Tag(58, 34853, 4, 1, 300);
        S(80, 8);
        Tag(82, 33434, 5, 1, 264); Tag(94, 33437, 5, 1, 272);
        Tag(106, 34855, 3, 1, 640u << 16); Tag(118, 36867, 2, 20, 280);
        Tag(130, 37386, 5, 1, 256); Tag(142, 37500, 7, 8, 300);
        Tag(154, 42033, 2, 8, 300); Tag(166, 42037, 2, 8, 300);
        T(220, "NIKON CORPORATION"); T(238, "NIKON Z 7_2");
        L(256, 24); L(260, 1); L(264, 1); L(268, 125); L(272, 4); L(276, 1);
        T(280, "2026:07:27 04:46:30"); T(300, "Private");
        return bytes;
    }

    static List<(byte Marker, byte[] Payload)> JpegSegments(byte[] bytes)
    {
        if (!bytes.AsSpan(0, 2).SequenceEqual(new byte[] { 0xff, 0xd8 }))
            throw new InvalidDataException("JPEG SOI missing");
        var result = new List<(byte, byte[])>();
        for (int p = 2; p < bytes.Length - 3;)
        {
            if (bytes[p] != 0xff) throw new InvalidDataException("JPEG marker missing");
            byte marker = bytes[p + 1];
            if (marker == 0xda) return result; // Entropy-coded scan starts here
            int size = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p + 2));
            result.Add((marker, bytes.AsSpan(p + 4, size - 2).ToArray()));
            p += size + 2;
        }
        throw new InvalidDataException("JPEG scan missing");
    }

    static Dictionary<ushort, byte[]> Ifd(byte[] bytes, int offset = 8)
    {
        var result = new Dictionary<ushort, byte[]>();
        if (!bytes.AsSpan(0, 4).SequenceEqual(new byte[] { 73, 73, 42, 0 }))
            throw new InvalidDataException("Output TIFF header missing");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
        for (int i = 0; i < count; i++)
        {
            int p = offset + 2 + 12 * i;
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p));
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(p + 2));
            int units = checked((int)U32(bytes.AsSpan(p + 4)));
            int size = units * (type switch { 3 => 2, 4 => 4, 5 or 10 => 8, _ => 1 });
            int data = size <= 4 ? p + 8 : checked((int)U32(bytes.AsSpan(p + 8)));
            result.Add(tag, bytes.AsSpan(data, size).ToArray());
        }
        return result;
    }

    static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32LittleEndian(value);
    static uint Long(Dictionary<ushort, byte[]> ifd, ushort tag) => U32(ifd[tag]);
    static ushort Short(Dictionary<ushort, byte[]> ifd, ushort tag) => BinaryPrimitives.ReadUInt16LittleEndian(ifd[tag]);
    static string Text(Dictionary<ushort, byte[]> ifd, ushort tag) => Encoding.ASCII.GetString(ifd[tag]).TrimEnd('\0');
}
