using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace TimeCraft;

[SupportedOSPlatform("windows")]
internal static class PhotoOutputJpeg
{
    static readonly Guid FactoryId = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    static readonly Guid Jpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    static readonly Guid Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");

    [DllImport("ole32.dll", ExactSpelling = true)]
    static extern int CoInitializeEx(nint reserved, uint model);

    [DllImport("ole32.dll", ExactSpelling = true)]
    static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IWicFactory factory);

    public static void Encode(FileStream output, PhotoOutputRows rows, int quality, CancellationToken ct)
    {
        const int ChangedMode = unchecked((int)0x80010106);
        int initialized = CoInitializeEx(0, 0);
        if (initialized != ChangedMode) Marshal.ThrowExceptionForHR(initialized);
        IWicFactory? factory = null;
        IWicEncoder? encoder = null;
        IWicFrame? frame = null;
        IPropertyBag? properties = null;
        try
        {
            Guid iid = typeof(IWicFactory).GUID;
            Marshal.ThrowExceptionForHR(CoCreateInstance(FactoryId, 0, 1, iid, out factory));
            factory.CreateEncoder(Jpeg, 0, out encoder);
            encoder.Initialize(new StreamBridge(output, ct), 2); // WICBitmapEncoderNoCache
            encoder.CreateNewFrame(out frame, out properties);
            SetOption(properties, "ImageQuality", new() { Type = 4, Float = quality / 100f }); // VT_R4
            SetOption(properties, "JpegYCrCbSubsampling", new() { Type = 17, Byte = 3 }); // VT_UI1, 4:4:4
            frame.Initialize(properties);
            frame.SetSize((uint)rows.Width, (uint)rows.Height);
            Guid format = Bgr24;
            frame.SetPixelFormat(ref format);
            if (format != Bgr24) throw new IOException("Windows JPEG 编码器不支持 24 位 BGR");

            int stride = checked(rows.Width * 3);
            int rowsPerChunk = Math.Max(1, 64 * 1024 / stride);
            var row = new ushort[stride];
            var chunk = new byte[stride * rowsPerChunk];
            for (int y = 0; y < rows.Height;)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(rowsPerChunk, rows.Height - y);
                for (int j = 0; j < count; j++)
                {
                    rows.Copy(y + j, row);
                    for (int i = 0; i < stride; i += 3)
                    {
                        int position = j * stride + i;
                        chunk[position] = (byte)((row[i + 2] + 128) / 257);
                        chunk[position + 1] = (byte)((row[i + 1] + 128) / 257);
                        chunk[position + 2] = (byte)((row[i] + 128) / 257);
                    }
                }
                frame.WritePixels((uint)count, (uint)stride, (uint)(count * stride), chunk);
                y += count;
            }
            ct.ThrowIfCancellationRequested();
            frame.Commit();
            encoder.Commit();
        }
        catch (COMException)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            if (properties != null) Marshal.ReleaseComObject(properties);
            if (frame != null) Marshal.ReleaseComObject(frame);
            if (encoder != null) Marshal.ReleaseComObject(encoder);
            if (factory != null) Marshal.ReleaseComObject(factory);
            if (initialized >= 0) CoUninitialize();
        }
    }

    static void SetOption(IPropertyBag properties, string name, Variant value)
    {
        var option = new PropertyBagEntry { Name = Marshal.StringToCoTaskMemUni(name) };
        try { properties.Write(1, in option, in value); }
        finally { Marshal.FreeCoTaskMem(option.Name); }
    }

    // Add standard Exif and numbered ICC APP markers after any existing JFIF APP0.
    // Relocate the compressed bytes in place, backwards in bounded chunks.
    public static void Embed(FileStream output, byte[] exif, byte[] icc, CancellationToken ct)
    {
        byte[] markers;
        using (var tags = new MemoryStream())
        {
            void Marker(byte kind, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> data)
            {
                tags.WriteByte(0xff);
                tags.WriteByte(kind);
                Span<byte> length = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)(data.Length + prefix.Length + 2)));
                tags.Write(length);
                tags.Write(prefix);
                tags.Write(data);
            }

            Marker(0xe1, "Exif\0\0"u8, exif);
            int limit = PhotoOutput.IccBytesPerJpegMarker;
            int count = (icc.Length + limit - 1) / limit;
            Span<byte> prefix = stackalloc byte[14];
            "ICC_PROFILE\0"u8.CopyTo(prefix);
            prefix[13] = (byte)count;
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                prefix[12] = (byte)(i + 1);
                int offset = i * limit;
                Marker(0xe2, prefix, icc.AsSpan(offset, Math.Min(limit, icc.Length - offset)));
            }
            markers = tags.ToArray();
        }

        Span<byte> header = stackalloc byte[4];
        output.Position = 0;
        output.ReadExactly(header[..2]);
        if (header[0] != 0xff || header[1] != 0xd8) throw new InvalidDataException("JPEG 编码结果无效");
        long start = 2, end = output.Length;
        while (start <= end - 4)
        {
            output.Position = start;
            output.ReadExactly(header);
            if (header[0] != 0xff || header[1] != 0xe0) break;
            int length = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
            if (length < 2 || start + 2 + length > end) throw new InvalidDataException("JPEG 标头长度无效");
            start += 2 + length;
        }

        var buffer = new byte[128 * 1024];
        output.SetLength(end + markers.Length);
        while (end > start)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, end - start);
            end -= count;
            output.Position = end;
            output.ReadExactly(buffer.AsSpan(0, count));
            output.Position = end + markers.Length;
            output.Write(buffer, 0, count);
        }
        output.Position = start;
        output.Write(markers);
    }

    // The codec writes to the same exclusively owned temporary file used by the publisher.
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    sealed class StreamBridge(FileStream file, CancellationToken ct) : IStream
    {
        public void Read(byte[] bytes, int count, nint read)
        {
            ct.ThrowIfCancellationRequested();
            int n = file.Read(bytes, 0, count);
            if (read != 0) Marshal.WriteInt32(read, n);
        }

        public void Write(byte[] bytes, int count, nint written)
        {
            ct.ThrowIfCancellationRequested();
            file.Write(bytes, 0, count);
            if (written != 0) Marshal.WriteInt32(written, count);
        }

        public void Seek(long offset, int origin, nint position)
        {
            long actual = file.Seek(offset, (SeekOrigin)origin);
            if (position != 0) Marshal.WriteInt64(position, actual);
        }

        public void SetSize(long size) => file.SetLength(size);
        public void Commit(int flags) => file.Flush();
        public void Stat(out STATSTG status, int flags) => status = new() { type = 2, cbSize = file.Length };
        static COMException Unsupported() => new("IStream method unavailable", unchecked((int)0x80030001));
        public void CopyTo(IStream other, long count, nint read, nint written) => throw Unsupported();
        public void Revert() => throw Unsupported();
        public void LockRegion(long offset, long count, int type) => throw Unsupported();
        public void UnlockRegion(long offset, long count, int type) => throw Unsupported();
        public void Clone(out IStream copy) => throw Unsupported();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyBagEntry
    {
        public uint Type;
        public ushort VariantType;
        public ushort ClipboardType;
        public uint Hint;
        public nint Name;
        public Guid ClassId;
    }

    // WIC's property bag accepts these two scalar VARIANTs without allocation.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public float Float;
        [FieldOffset(8)] public byte Byte;
    }

    // Placeholder declarations retain the native COM vtable slots ahead of methods we call.
    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWicFactory
    {
        void CreateDecoderFromFilename();
        void CreateDecoderFromStream();
        void CreateDecoderFromFileHandle();
        void CreateComponentInfo();
        void CreateDecoder();
        void CreateEncoder(in Guid format, nint vendor, out IWicEncoder encoder);
    }

    [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWicEncoder
    {
        void Initialize(IStream stream, uint cache);
        void GetContainerFormat();
        void GetEncoderInfo();
        void SetColorContexts();
        void SetPalette();
        void SetThumbnail();
        void SetPreview();
        void CreateNewFrame(out IWicFrame frame, out IPropertyBag properties);
        void Commit();
    }

    [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWicFrame
    {
        void Initialize(IPropertyBag properties);
        void SetSize(uint width, uint height);
        void SetResolution();
        void SetPixelFormat(ref Guid format);
        void SetColorContexts();
        void SetPalette();
        void SetThumbnail();
        void WritePixels(uint count, uint stride, uint size,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pixels);
        void WriteSource();
        void Commit();
    }

    [ComImport, Guid("22f55882-280b-11d0-a8a9-00a0c90c2004"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyBag
    {
        void Read();
        void Write(uint count, in PropertyBagEntry option, in Variant value);
    }
}
