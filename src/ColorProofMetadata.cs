using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TimeCraft;

internal enum ColorProofPairLevel { Verified, Uncertain, Rejected, SameSecond }

internal sealed record ColorProofPair(ColorProofPairLevel Level, string Reason)
{
    public bool Verified => Level == ColorProofPairLevel.Verified;
}

internal sealed record ColorProofMetadata(
    string FileName, int Width, int Height, int Orientation, string? Make, string? Model, string? SerialNumber,
    DateTime? CapturedLocal, string? Subseconds, TimeSpan? CaptureOffset, string? XmpOriginalFileName,
    string? CreatorTool, string? Software, int? ExifColorSpace, string? IccProfileName, bool HasIccProfile,
    string? XmpCaptureTime, string? ExifCaptureTime, bool CaptureTimeConflict, string? XmpIccProfileName)
{
    public static ColorProofMetadata Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Read(stream, Path.GetFileName(path));
    }

    // The caller keeps ownership of the stream. TIFF offsets are relative to its start.
    internal static ColorProofMetadata Read(Stream stream, string filename)
    {
        var file = new Tiff(stream);
        var main = file.Directory(file.FirstDirectory);
        var exif = file.Directory(file.Number(main, 34665));
        var dimensions = main;
        if (Path.GetExtension(filename).Equals(".nef", StringComparison.OrdinalIgnoreCase))
        {
            // Nikon stores a thumbnail in IFD0. The full mosaic has its own SubIFD.
            foreach (ulong offset in file.Offsets(main, 330))
            {
                var candidate = file.Directory(offset);
                ulong width = file.Number(candidate, 256), height = file.Number(candidate, 257);
                if (width is > 0 and <= 100_000 && height is > 0 and <= 100_000 &&
                    width * height > (double)file.Number(dimensions, 256) * file.Number(dimensions, 257))
                    dimensions = candidate;
            }
        }
        var xmp = ReadXmp(file.Bytes(main, 700));
        string? Get(XNamespace ns, string name) =>
            xmp?.Descendants().Attributes(ns + name).Select(a => a.Value.Trim()).FirstOrDefault(s => s.Length > 0) ??
            xmp?.Descendants(ns + name).Select(e => e.Value.Trim()).FirstOrDefault(s => s.Length > 0);

        XNamespace xmpNs = "http://ns.adobe.com/xap/1.0/";
        XNamespace mm = "http://ns.adobe.com/xap/1.0/mm/";
        XNamespace exifNs = "http://ns.adobe.com/exif/1.0/";
        XNamespace aux = "http://ns.adobe.com/exif/1.0/aux/";
        XNamespace photoshop = "http://ns.adobe.com/photoshop/1.0/";
        XNamespace crs = "http://ns.adobe.com/camera-raw-settings/1.0/";
        XNamespace tiff = "http://ns.adobe.com/tiff/1.0/";
        var exifCapture = file.Ascii(exif, 36867);
        var xmpCapture = Get(exifNs, "DateTimeOriginal") ?? Get(photoshop, "DateCreated");
        var xmpDate = ParseXmpTime(xmpCapture);
        var exifDate = DateTime.TryParseExact(exifCapture, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var local) ? local : (DateTime?)null;
        var exifSubseconds = Digits(file.Ascii(exif, 37521));
        var exifOffset = ParseOffset(file.Ascii(exif, 36881));
        var conflict = exifDate.HasValue && xmpDate.Time.HasValue &&
            (!SameMoment(exifDate.Value, exifOffset, xmpDate.Time.Value, xmpDate.Offset) ||
             exifSubseconds != null && xmpDate.Subseconds != null && !FractionMatches(exifSubseconds, xmpDate.Subseconds));
        var profile = file.Bytes(main, 34675);
        int colorSpace = Small(file.Number(exif, 40961));
        return new(FileNameOnly(filename), Small(file.Number(dimensions, 256)), Small(file.Number(dimensions, 257)),
            Small(file.Number(main, 274)), file.Ascii(main, 271) ?? Get(tiff, "Make"),
            file.Ascii(main, 272) ?? Get(tiff, "Model"), file.Ascii(exif, 42033) ?? Get(aux, "SerialNumber"),
            exifDate ?? xmpDate.Time, exifSubseconds ?? (conflict ? null : xmpDate.Subseconds),
            exifOffset ?? (conflict ? null : xmpDate.Offset), Get(mm, "PreservedFileName") ?? Get(crs, "RawFileName"),
            Get(xmpNs, "CreatorTool"), file.Ascii(main, 305),
            colorSpace == 0 ? null : colorSpace, ProfileName(profile), main.ContainsKey(34675) && main[34675].Count > 0,
            xmpCapture, exifCapture, conflict, Get(photoshop, "ICCProfile"));
    }

    public static ColorProofPair Pair(ColorProofMetadata raw, ColorProofMetadata reference)
    {
        var source = FileNameOnly(reference.XmpOriginalFileName ?? "");
        var namedSource = source.Length > 0 && !FileNameOnly(reference.FileName).Equals(source, StringComparison.OrdinalIgnoreCase);
        if (namedSource && !Same(source, raw.FileName))
            return new(ColorProofPairLevel.Rejected, "参考图记录的原始文件名与所选原片不同");
        if (raw.CaptureTimeConflict || reference.CaptureTimeConflict)
            return new(ColorProofPairLevel.Uncertain, "EXIF 与 XMP 的拍摄时间存在冲突");
        // RawTherapee writes NIKON / Z 7_2 for an original carrying
        // NIKON CORPORATION / NIKON Z 7_2. Keep all model suffixes, including _2.
        static string? MakeName(string? value) => Same(value,"NIKON CORPORATION")?"NIKON":value;
        static string? ModelName(ColorProofMetadata metadata)
        {
            var value=metadata.Model?.Trim();
            return Same(MakeName(metadata.Make),"NIKON")&&value?.StartsWith("NIKON ",StringComparison.OrdinalIgnoreCase)==true
                ?value[6..].Trim():value;
        }
        if (Conflict(MakeName(raw.Make), MakeName(reference.Make)) || Conflict(ModelName(raw), ModelName(reference)) ||
            Conflict(raw.SerialNumber, reference.SerialNumber))
            return new(ColorProofPairLevel.Rejected, "参考图的相机标识与所选原片不同");
        if (raw.CapturedLocal is not DateTime rawTime || reference.CapturedLocal is not DateTime refTime)
            return new(ColorProofPairLevel.Uncertain, "至少一个文件缺少可核验的拍摄时间");
        if (!SameMoment(rawTime, raw.CaptureOffset, refTime, reference.CaptureOffset) ||
            raw.Subseconds is { } a && reference.Subseconds is { } b && !FractionMatches(a, b))
            return new(ColorProofPairLevel.Rejected, "参考图与原片的拍摄时间不同");
        bool sameCamera = Same(ModelName(raw), ModelName(reference)) || Same(raw.SerialNumber, reference.SerialNumber);
        if (namedSource)
            return new(ColorProofPairLevel.Verified, "XMP 原始文件名与拍摄时间一致");
        if (sameCamera && raw.Subseconds is { Length: >= 2 } && reference.Subseconds is { Length: >= 2 })
            return new(ColorProofPairLevel.Verified, "相机标识与亚秒拍摄时间一致");
        if (sameCamera && Same(Path.GetFileNameWithoutExtension(FileNameOnly(raw.FileName)),
                Path.GetFileNameWithoutExtension(FileNameOnly(reference.FileName))))
            return new(ColorProofPairLevel.SameSecond, "文件主名、机型和拍摄时间一致，缺少亚秒，仍可能为同秒连拍");
        return new(ColorProofPairLevel.Uncertain, "缺少原始文件名或亚秒拍摄时间，无法区分同秒连拍");
    }

    static string FileNameOnly(string s) => s.Replace('\\', '/').Split('/')[^1].Trim();
    static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    static bool Conflict(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && !Same(a, b);

    static bool SameMoment(DateTime a, TimeSpan? offsetA, DateTime b, TimeSpan? offsetB) =>
        offsetA.HasValue && offsetB.HasValue ? a.Ticks - offsetA.Value.Ticks == b.Ticks - offsetB.Value.Ticks : a == b;

    static bool FractionMatches(string a, string b)
    {
        int count = Math.Min(a.Length, b.Length);
        return a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count));
    }

    static string? Digits(string? s) => s is { Length: > 0 and <= 12 } && s.All(char.IsAsciiDigit) ? s : null;

    static TimeSpan? ParseOffset(string? s)
    {
        if (s == "Z") return TimeSpan.Zero;
        if (s is not { Length: 6 } || s[0] is not ('+' or '-')) return null;
        if (!TimeSpan.TryParseExact(s[1..], @"hh\:mm", CultureInfo.InvariantCulture, out var offset) ||
            offset > TimeSpan.FromHours(14)) return null;
        return s[0] == '-' ? -offset : offset;
    }

    static (DateTime? Time, string? Subseconds, TimeSpan? Offset) ParseXmpTime(string? s)
    {
        if (s is not { Length: >= 19 } ||
            !DateTime.TryParseExact(s[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) return default;
        int offsetStart = 19;
        string? subseconds = null;
        if (s.Length > 19 && s[19] == '.')
        {
            offsetStart = 20;
            while (offsetStart < s.Length && char.IsAsciiDigit(s[offsetStart])) offsetStart++;
            subseconds = Digits(s[20..offsetStart]);
        }
        var offset = offsetStart == s.Length ? null : ParseOffset(s[offsetStart..]);
        return (time, subseconds, offset);
    }

    static XDocument? ReadXmp(byte[]? bytes)
    {
        if (bytes == null) return null;
        try
        {
            int length = bytes.Length;
            // TIFF tag 700 is an XML packet, sometimes followed by ASCII NUL padding.
            bool utf16 = length >= 2 && (bytes[0] == 0xff && bytes[1] == 0xfe ||
                bytes[0] == 0xfe && bytes[1] == 0xff || bytes[0] == 0 && bytes[1] == '<' ||
                bytes[0] == '<' && bytes[1] == 0);
            if (utf16)
                while (length >= 2 && bytes[length - 1] == 0 && bytes[length - 2] == 0) length -= 2;
            else
                while (length > 0 && bytes[length - 1] == 0) length--;
            using var buffer = new MemoryStream(bytes, 0, length, false);
            using var xml = XmlReader.Create(buffer, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = Tiff.MaxValueBytes,
                MaxCharactersFromEntities = 0
            });
            return XDocument.Load(xml);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    static string? ProfileName(byte[]? bytes)
    {
        if (bytes == null || bytes.Length < 132 || !bytes.AsSpan(36, 4).SequenceEqual("acsp"u8)) return null;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(128, 4));
        if (count > (bytes.Length - 132) / 12) return null;
        for (int i = 0; i < (int)count; i++)
        {
            var entry = bytes.AsSpan(132 + i * 12, 12);
            if (!entry[..4].SequenceEqual("desc"u8)) continue;
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            if (length < 12 || (ulong)offset + length > (ulong)bytes.Length) return null;
            var tag = bytes.AsSpan((int)offset, (int)length);
            if (tag[..4].SequenceEqual("desc"u8))
            {
                uint n = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
                if (n > tag.Length - 12) return null;
                return Encoding.ASCII.GetString(tag.Slice(12, (int)n)).TrimEnd('\0').Trim();
            }
            if (!tag[..4].SequenceEqual("mluc"u8) || tag.Length < 28 ||
                BinaryPrimitives.ReadUInt32BigEndian(tag[8..]) == 0 ||
                BinaryPrimitives.ReadUInt32BigEndian(tag[12..]) != 12) return null;
            var localized = tag[16..28];
            uint size = BinaryPrimitives.ReadUInt32BigEndian(localized[4..]);
            uint start = BinaryPrimitives.ReadUInt32BigEndian(localized[8..]);
            if ((size & 1) != 0 || (ulong)start + size > (ulong)tag.Length) return null;
            return Encoding.BigEndianUnicode.GetString(tag.Slice((int)start, (int)size)).TrimEnd('\0').Trim();
        }
        return null;
    }

    static int Small(ulong value) => value <= int.MaxValue ? (int)value : 0;

    readonly record struct Tag(ushort Type, ulong Count, ulong FieldOffset);

    sealed class Tiff
    {
        public const int MaxValueBytes = 4 * 1024 * 1024;
        const int MaxDirectoryTags = 4096;
        readonly Stream stream;
        readonly bool little, bigTiff;
        public ulong FirstDirectory { get; }

        public Tiff(Stream stream)
        {
            if (!stream.CanSeek || !stream.CanRead)
                throw new ArgumentException("需要可随机读取的 TIFF 或 NEF 文件流", nameof(stream));
            this.stream = stream;
            Span<byte> header = stackalloc byte[16];
            Read(0, header[..8]);
            little = header[..2].SequenceEqual("II"u8);
            if (!little && !header[..2].SequenceEqual("MM"u8))
                throw new InvalidDataException("文件缺少 TIFF 或 NEF 文件头");
            switch (U16(header[2..]))
            {
                case 42:
                    FirstDirectory = U32(header[4..]);
                    break;
                case 43:
                    if (U16(header[4..]) != 8 || U16(header[6..]) != 0)
                        throw new InvalidDataException("BigTIFF 偏移格式无效");
                    bigTiff = true;
                    Read(8, header[8..]);
                    FirstDirectory = U64(header[8..]);
                    break;
                default:
                    throw new InvalidDataException("文件不是支持的 TIFF 或 NEF 元数据布局");
            }
            if (FirstDirectory == 0) throw new InvalidDataException("文件缺少主图像目录");
        }

        public Dictionary<ushort, Tag> Directory(ulong offset)
        {
            var tags = new Dictionary<ushort, Tag>();
            if (offset == 0) return tags;
            int countSize = bigTiff ? 8 : 2, entrySize = bigTiff ? 20 : 12;
            Span<byte> countField = stackalloc byte[8];
            Read(offset, countField[..countSize]);
            ulong count = bigTiff ? U64(countField) : U16(countField);
            if (count > MaxDirectoryTags) throw new InvalidDataException("TIFF 元数据目录超出条目上限");
            var entries = new byte[(int)count * entrySize];
            Read(offset + (uint)countSize, entries);
            for (int i = 0; i < (int)count; i++)
            {
                var entry = entries.AsSpan(i * entrySize, entrySize);
                ushort key = U16(entry);
                if (key is 256 or 257 or 271 or 272 or 274 or 305 or 330 or 700 or 34665 or 34675 or 36867 or 36881 or 37521 or 40961 or 42033)
                {
                    var tag = new Tag(U16(entry[2..]), bigTiff ? U64(entry[4..]) : U32(entry[4..]),
                        offset + (uint)(countSize + i * entrySize + (bigTiff ? 12 : 8)));
                    if (!tags.TryAdd(key, tag)) throw new InvalidDataException("TIFF 图像目录含重复元数据标签");
                }
            }
            return tags;
        }

        public byte[]? Bytes(Dictionary<ushort, Tag> directory, ushort key)
        {
            if (!directory.TryGetValue(key, out var tag)) return null;
            int size = tag.Type switch { 1 or 2 or 7 => 1, 3 => 2, 4 or 13 => 4, 16 or 18 => 8, _ => 0 };
            if (size == 0 || tag.Count == 0 || tag.Count > (ulong)(MaxValueBytes / size)) return null;
            int length = (int)tag.Count * size;
            int inlineSize = bigTiff ? 8 : 4;
            ulong offset = tag.FieldOffset;
            if (length > inlineSize)
            {
                Span<byte> field = stackalloc byte[8];
                Read(offset, field[..inlineSize]);
                offset = bigTiff ? U64(field) : U32(field);
            }
            var result = new byte[length];
            Read(offset, result);
            return result;
        }

        public string? Ascii(Dictionary<ushort, Tag> directory, ushort key)
        {
            if (!directory.TryGetValue(key, out var tag) || tag.Type != 2 || tag.Count > 1024) return null;
            var bytes = Bytes(directory, key);
            if (bytes == null) return null;
            int end = Array.IndexOf(bytes, (byte)0);
            string text = Encoding.ASCII.GetString(bytes, 0, end < 0 ? bytes.Length : end).Trim();
            return text.Length == 0 ? null : text;
        }

        public ulong[] Offsets(Dictionary<ushort, Tag> directory, ushort key)
        {
            if (!directory.TryGetValue(key, out var tag) || tag.Count is 0 or > 16 ||
                tag.Type is not (4 or 13 or 16 or 18)) return [];
            var bytes = Bytes(directory, key);
            if (bytes == null) return [];
            var offsets = new ulong[(int)tag.Count];
            int size = bytes.Length / offsets.Length;
            for (int i = 0; i < offsets.Length; i++)
                offsets[i] = size == 4 ? U32(bytes.AsSpan(i * size)) : U64(bytes.AsSpan(i * size));
            return offsets;
        }

        public ulong Number(Dictionary<ushort, Tag> directory, ushort key)
        {
            if (!directory.TryGetValue(key, out var tag) || tag.Count != 1) return 0;
            var bytes = Bytes(directory, key);
            if (bytes == null) return 0;
            return tag.Type switch { 3 => U16(bytes), 4 or 13 => U32(bytes), 16 or 18 => U64(bytes), _ => 0 };
        }

        void Read(ulong offset, Span<byte> bytes)
        {
            ulong size = (ulong)stream.Length;
            if (offset > size || (ulong)bytes.Length > size - offset)
                throw new InvalidDataException("TIFF 元数据偏移超出文件范围");
            stream.Position = (long)offset;
            stream.ReadExactly(bytes);
        }

        ushort U16(ReadOnlySpan<byte> a) => little ? BinaryPrimitives.ReadUInt16LittleEndian(a) : BinaryPrimitives.ReadUInt16BigEndian(a);
        uint U32(ReadOnlySpan<byte> a) => little ? BinaryPrimitives.ReadUInt32LittleEndian(a) : BinaryPrimitives.ReadUInt32BigEndian(a);
        ulong U64(ReadOnlySpan<byte> a) => little ? BinaryPrimitives.ReadUInt64LittleEndian(a) : BinaryPrimitives.ReadUInt64BigEndian(a);
    }
}
