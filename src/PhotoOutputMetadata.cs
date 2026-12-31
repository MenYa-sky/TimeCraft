using System.IO;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace TimeCraft;

// Only these IFD tags are copied. Directory pointers, XMP, MakerNote,
// thumbnails, owner fields, and device or lens serials do not enter the output.
internal sealed class PhotoOutputMetadata
{
    sealed record Entry(ushort Tag, ushort Type, uint Count, byte[] Value)
    {
        public static Entry Short(ushort tag, ushort value) =>
            new(tag, 3, 1, [(byte)value, (byte)(value >> 8)]);

        public static Entry Long(ushort tag, uint value)
        {
            var data = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(data, value);
            return new(tag, 4, 1, data);
        }

        public static Entry Bytes(ushort tag, ushort type, byte[] value) =>
            new(tag, type, (uint)value.Length, value);
    }

    readonly Dictionary<ushort, Entry> camera = [];
    readonly Dictionary<ushort, Entry> capture = [];

    public static PhotoOutputMetadata Read(string? path, CancellationToken ct)
    {
        if (path == null) return new();
        ct.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        return Read(file, ct);
    }

    internal static PhotoOutputMetadata Read(Stream source, CancellationToken ct)
    {
        var result = new PhotoOutputMetadata();
        long size = source.Length;
        bool Fetch(long offset, Span<byte> bytes)
        {
            if (offset < 0 || offset > size - bytes.Length) return false;
            source.Position = offset;
            return source.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length;
        }

        Span<byte> header = stackalloc byte[8];
        if (!Fetch(0, header) || header[0] != header[1] || header[0] is not ((byte)'I' or (byte)'M'))
            return result;
        bool little = header[0] == 'I';
        ushort Short(ReadOnlySpan<byte> bytes) =>
            little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
        uint Long(ReadOnlySpan<byte> bytes) =>
            little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (Short(header[2..]) != 42) return result;

        uint exif = 0;
        void Directory(uint offset, bool primary)
        {
            Span<byte> countBytes = stackalloc byte[2];
            if (offset < 8 || !Fetch(offset, countBytes)) return;
            int count = Short(countBytes);
            if (count > 4096 || (long)offset + 2 + count * 12 > size) return;
            var entries = new byte[count * 12];
            if (!Fetch(offset + 2L, entries)) return;

            Span<byte> buffer = stackalloc byte[256];
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var field = entries.AsSpan(12 * i, 12);
                ushort tag = Short(field), type = Short(field[2..]);
                uint units = Long(field[4..]);
                if (primary && tag == 34665 && type is 4 or 13 && units == 1)
                {
                    exif = Long(field[8..]);
                    continue;
                }

                bool cameraField = primary && tag is 271 or 272 or 306;
                Dictionary<ushort, Entry> destination = cameraField ? result.camera : result.capture;
                ushort expected = tag switch
                {
                    271 or 272 or 306 when cameraField => 2,       // Make, model, image date/time
                    36867 or 36868 or 37520 or 37521 or 37522 => 2, // Capture dates and subsecond times
                    42035 or 42036 => 2,                          // Lens make and model
                    33434 or 33437 or 37386 => 5,                 // Exposure time, f-number, focal length
                    37380 => 10,                                 // Exposure bias
                    34850 or 34855 or 37383 or 37385 or 41989 => 3, // Program, ISO, metering, flash, 35 mm equivalent
                    34867 => 4,                                  // ISO speed (Exif 2.3)
                    _ => 0
                };
                if (expected == 0 || type != expected || units == 0 ||
                    (type == 2 ? units > buffer.Length : units != 1))
                    continue;

                int length = type switch { 2 => (int)units, 3 => 2, 4 => 4, _ => 8 };
                var data = buffer[..length];
                if (length <= 4)
                    field.Slice(8, length).CopyTo(data);
                else if (!Fetch(Long(field[8..]), data))
                    continue;
                if (type == 2)
                {
                    int end = data.IndexOf((byte)0);
                    var text = end < 0 ? data : data[..end];
                    bool printable = true;
                    foreach (byte c in text)
                        printable &= c is >= 32 and <= 126;
                    if (!printable) continue;
                    string value = Encoding.ASCII.GetString(text).Trim();
                    if (value.Length == 0 || (tag is 306 or 36867 or 36868 &&
                        !DateTime.TryParseExact(value, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out _)))
                        continue;
                    if (tag is 37520 or 37521 or 37522 &&
                        (value.Length > 9 || value.Any(c => c is < '0' or > '9')))
                        continue;
                    destination[tag] = Entry.Bytes(tag, 2, Encoding.ASCII.GetBytes(value + "\0"));
                }
                else if (type == 3)
                    destination[tag] = Entry.Short(tag, Short(data));
                else if (type == 4)
                    destination[tag] = Entry.Long(tag, Long(data));
                else
                {
                    uint denominator = Long(data[4..]);
                    if (denominator == 0) continue;
                    var value = new byte[8];
                    BinaryPrimitives.WriteUInt32LittleEndian(value, Long(data));
                    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(4), denominator);
                    destination[tag] = new(tag, type, 1, value);
                }
            }
        }

        Directory(Long(header[4..]), true);
        Directory(exif, false);
        return result;
    }

    public byte[] Jpeg(int width, int height) => Build(width, height, null);
    public byte[] Tiff(int width, int height, byte[] icc) => Build(width, height, icc);

    byte[] Build(int width, int height, byte[]? icc)
    {
        var primary = camera.Values.ToList();
        // Image dimensions describe the new raster. The input already has its orientation applied.
        primary.Add(Entry.Long(256, (uint)width));
        primary.Add(Entry.Long(257, (uint)height));
        primary.Add(Entry.Short(274, 1));

        var exif = capture.Values.ToList();
        exif.Add(Entry.Bytes(36864, 7, "0232"u8.ToArray()));
        exif.Add(Entry.Short(40961, ushort.MaxValue)); // The embedded ICC profile defines color.
        exif.Add(Entry.Long(40962, (uint)width));
        exif.Add(Entry.Long(40963, (uint)height));

        if (icc == null)
            exif.Add(Entry.Bytes(37121, 7, [1, 2, 3, 0]));
        else
        {
            primary.Add(new(258, 3, 3, [16, 0, 16, 0, 16, 0]));
            primary.Add(Entry.Short(259, 1)); // Uncompressed and lossless
            primary.Add(Entry.Short(262, 2)); // RGB
            primary.Add(Entry.Long(273, 0)); // Strip offset, set after writing all directories and data
            primary.Add(Entry.Short(277, 3));
            primary.Add(Entry.Long(278, (uint)height));
            primary.Add(Entry.Long(279, checked((uint)((long)width * height * 6))));
            primary.Add(Entry.Short(284, 1)); // Interleaved
            primary.Add(Entry.Bytes(34675, 7, icc));
        }

        uint exifOffset = checked((uint)(8 + 2 + (primary.Count + 1) * 12 + 4));
        primary.Add(Entry.Long(34665, exifOffset));
        long valuesOffset = exifOffset + 2 + exif.Count * 12 + 4;
        long stripField = 0;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0x4949);
        writer.Write((ushort)42);
        writer.Write(8u);

        void Directory(List<Entry> fields)
        {
            writer.Write((ushort)fields.Count);
            foreach (var field in fields.OrderBy(f => f.Tag))
            {
                writer.Write(field.Tag);
                writer.Write(field.Type);
                writer.Write(field.Count);
                if (field.Tag == 273) stripField = stream.Position;
                if (field.Value.Length <= 4)
                {
                    writer.Write(field.Value);
                    for (int pad = field.Value.Length; pad < 4; pad++) writer.Write((byte)0);
                    continue;
                }

                writer.Write(checked((uint)valuesOffset));
                long next = stream.Position;
                stream.Position = valuesOffset;
                writer.Write(field.Value);
                if ((field.Value.Length & 1) != 0) writer.Write((byte)0);
                valuesOffset = stream.Position;
                stream.Position = next;
            }
            writer.Write(0u); // No thumbnail or subsequent IFD.
        }

        Directory(primary);
        Directory(exif);
        if (icc != null)
        {
            stream.Position = stripField;
            writer.Write(checked((uint)valuesOffset));
        }
        return stream.ToArray();
    }
}
