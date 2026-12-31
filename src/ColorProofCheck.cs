using System.Buffers.Binary;
using System.Text;

namespace TimeCraft;

internal static class ColorProofCheck
{
    internal static void Run(Action<bool, string> check)
    {
        CheckMetadata(check);
        var current = Synthetic(960, 639, 8280, 5512, ColorProofMap.Identity, false);
        var unmoved = ColorProof.Compare(current, current, previewEdge: 480);
        check(unmoved.Accepted && unmoved.Coverage > .995 && unmoved.Metrics!.DeltaE76.P95 <= .1 &&
            Math.Abs(unmoved.Metrics.MeanDeltaL) < .1, "identical sRGB previews retain tone and coverage");

        var map = new ColorProofMap(.00373, -.00517, 1.01260, -.00656, .00476, 1.01654, -.032);
        var reference = Synthetic(920, 613, 8256, 5504, map, true);
        var proof = ColorProof.Compare(current, reference, previewEdge: 640);
        double transformError = double.PositiveInfinity;
        if (proof.Alignment is { } alignment)
        {
            transformError = new[] { (-.37, -.22), (.32, -.20), (-.25, .23), (.30, .21), (0d, 0d) }
                .Select(point =>
                {
                    var expected = map.ReferenceAt(point.Item1, point.Item2);
                    var measured = alignment.Map.ReferenceAt(point.Item1, point.Item2);
                    return 960 * Math.Sqrt(Math.Pow(expected.X - measured.X, 2) + Math.Pow(expected.Y - measured.Y, 2));
                }).Max();
        }
        check(proof.Accepted && transformError < .75 && proof.Coverage is > .94 and < .997 &&
            (proof.Alignment?.CoveredGridCells ?? 0) >= 6,
            $"subpixel geometry across crop, colour and radial shift. Worst control error {transformError:F3}px, {proof.Coverage:P2}. {proof.Message}");
        var metrics = proof.Metrics;
        check(metrics is { MeanDeltaL: > 2, ChannelBias.Red: > 8, ChannelBias.Green: > 3, ChannelBias.Blue: < -2 } &&
            metrics.DeltaE76.Median is > 4 and < 15 && metrics.DeltaE76.P95 >= metrics.DeltaE76.Median &&
            proof.Guidance?.MidtoneExposureEv is > 0 and <= 1 &&
            metrics.Current.ShadowClipPercent > 0 && metrics.Reference.HighlightClipByChannel.Red > 0 &&
            metrics.Reference.HighlightClipPercent < metrics.Reference.HighlightClipByChannel.Red,
            $"colour and exposure direction survives registration. {metrics}");
        check(proof.Current is { } a && proof.Reference is { } b && proof.Difference is { } d &&
            a.Width == b.Width && a.Height == d.Height && d.Bgra[3] == 0 &&
            a.Bgra[(a.Height / 2 * a.Width + a.Width / 2) * 4 + 3] == 255 &&
            d.Bgra[(d.Height / 2 * d.Width + d.Width / 2) * 4 + 3] == 255,
            "aligned previews share dimensions and transparent out-of-intersection pixels");

        var unrelated = Synthetic(920, 613, 8256, 5504, map, true, 562);
        var rejected = ColorProof.Compare(current, unrelated, previewEdge: 480);
        check(!rejected.Accepted && rejected.Metrics == null && rejected.Difference == null, "unrelated scene is rejected");
        var flat = new byte[480 * 320 * 4];
        Array.Fill(flat, (byte)255);
        var flatFrame = new Frame(flat, 480, 320, 480, 320, "", 0);
        check(!ColorProof.Compare(flatFrame, flatFrame).Accepted, "solid scene cannot claim geometric verification");
        try
        {
            ColorProof.Compare(current, reference, new CancellationToken(true));
            check(false, "cancel before analysis");
        }
        catch (OperationCanceledException)
        {
            check(true, "cancel before analysis");
        }
    }

    static void CheckMetadata(Action<bool, string> check)
    {
        const string xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:RDF>
                <rdf:Description xmlns:xmp="http://ns.adobe.com/xap/1.0/"
                  xmlns:xmpMM="http://ns.adobe.com/xap/1.0/mm/" xmlns:exif="http://ns.adobe.com/exif/1.0/"
                  xmp:CreatorTool="Adobe Photoshop Lightroom Classic" xmpMM:PreservedFileName="DSC_9812.NEF"
                  exif:DateTimeOriginal="2026-07-27T04:46:30.01+08:00" />
              </rdf:RDF>
            </x:xmpmeta>
            """;
        using var rawStream = TiffWithXmp(xmp.Replace("xmpMM:PreservedFileName=\"DSC_9812.NEF\"", ""));
        using var refStream = TiffWithXmp(xmp);
        var raw = ColorProofMetadata.Read(rawStream, "DSC_9812.NEF");
        var reference = ColorProofMetadata.Read(refStream, "reference.tif");
        check(ColorProofMetadata.Pair(raw, reference).Verified && reference.XmpOriginalFileName == "DSC_9812.NEF" &&
            reference.CaptureOffset == TimeSpan.FromHours(8) && reference.Subseconds == "01" &&
            reference.CreatorTool == "Adobe Photoshop Lightroom Classic",
            "TIFF XMP original, renderer and capture time are read");
        check(ColorProofMetadata.Pair(raw with { FileName = "DSC_9813.NEF" }, reference).Level == ColorProofPairLevel.Rejected &&
            ColorProofMetadata.Pair(raw, reference with { XmpOriginalFileName = null }).Level == ColorProofPairLevel.Uncertain &&
            ColorProofMetadata.Pair(raw, reference with { Subseconds = "02" }).Level == ColorProofPairLevel.Rejected,
            "wrong file and timestamp are rejected, seconds alone stay uncertain");

        using var entity = TiffWithXmp("""<!DOCTYPE sample [<!ENTITY sample SYSTEM "file:///unused">]><sample>&sample;</sample>""");
        var ignored = ColorProofMetadata.Read(entity, "entity.tif");
        check(ignored.XmpOriginalFileName == null && ignored.CapturedLocal == null, "XMP DTD is rejected");
        using var damaged = TiffWithXmp(xmp);
        damaged.SetLength(35);
        try
        {
            _ = ColorProofMetadata.Read(damaged, "truncated.tif");
            check(false, "out-of-bounds TIFF data is rejected");
        }
        catch (InvalidDataException)
        {
            check(true, "out-of-bounds TIFF data is rejected");
        }
    }

    static MemoryStream TiffWithXmp(string packet)
    {
        var content = Encoding.UTF8.GetBytes(packet);
        var bytes = new byte[26 + content.Length];
        "II"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), 700);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(14), (uint)content.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(18), 26);
        content.CopyTo(bytes.AsSpan(26));
        return new MemoryStream(bytes, true);
    }

    static Frame Synthetic(int width, int height, int originalWidth, int originalHeight,
        ColorProofMap map, bool grade, int scene = 261)
    {
        var random = new Random(scene);
        var waves = Enumerable.Range(0, 20).Select(i => (
            X: (random.NextDouble() - .5) * (90 + i * 16),
            Y: (random.NextDouble() - .5) * (90 + i * 16),
            Phase: random.NextDouble() * Math.Tau,
            Strength: i < 6 ? 11d : 6d)).ToArray();
        var pixels = new byte[checked(4 * width * height)];
        double edge = Math.Max(width, height);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            double rx = (x - (width - 1) * .5) / edge, ry = (y - (height - 1) * .5) / edge;
            double nx = rx, ny = ry;
            for (int k = 0; k < 7; k++)
            {
                var (mx, my) = map.ReferenceAt(nx, ny);
                nx += rx - mx;
                ny += ry - my;
            }
            double l = 114 + 46 * Math.Sin(3 * nx + 2 * ny) + 25 * Math.Cos(5 * nx - 6 * ny);
            foreach (var wave in waves)
                l += wave.Strength * Math.Cos(nx * wave.X + ny * wave.Y + wave.Phase);
            double r = l + 14 * Math.Sin(15 * nx + 2 * ny);
            double g = l + 9 * Math.Sin(7 * nx - 5 * ny);
            double b = l + 11 * Math.Cos(4 * nx + 13 * ny);
            if (grade)
            {
                double tone = 4 * Math.Tanh((l - 115) / 24);
                r += 18 + tone;
                g += 11 + tone;
                b += -6 + tone;
            }
            int offset = 4 * (y * width + x);
            pixels[offset] = Code(b);
            pixels[offset + 1] = Code(g);
            pixels[offset + 2] = Code(r);
            pixels[offset + 3] = 255;
        }
        return new(pixels, width, height, originalWidth, originalHeight, "测试图", 0);
    }

    static byte Code(double x) => (byte)Math.Clamp(Math.Round(x), 0, 255);
}
