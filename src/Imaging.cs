using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;

namespace TimeCraft;

internal record Frame(byte[] Bgra, int Width, int Height, int OriginalWidth, int OriginalHeight, string Kind, long Millis)
{
    internal Frame Framed(Framing? crop,CancellationToken ct=default,bool mask=false)=>crop?.Preview(this,ct,mask)??this;
    public WriteableBitmap ToImage()
    {
        var image = new WriteableBitmap(Width,Height);
        using (var pixels = image.PixelBuffer.AsStream()) pixels.Write(Bgra);
        image.Invalidate();
        return image;
    }
}

// The TimeCraft image decoder binds to the original native ABI.
// Its display pixels never become the input to the RAW engine.
internal static class Reader
{
    private const string Native = "TimeCraft.ImageDecoder";
    [StructLayout(LayoutKind.Sequential, Size=64)]
    private struct Options
    {
        public uint Size, Format, Width, Height;
        public int Orient, Preview;
        public IntPtr Cancel;
        public int SubImage;
        public uint Flags;
        public float Scale, X, Y, RegionWidth, RegionHeight;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Width, Height, Stride, Format, OriginalWidth, OriginalHeight, Frames, Flags;
        public int Orientation;
        public float Peak;
        public ulong Bytes;
    }

    [DllImport(Native, CallingConvention=CallingConvention.Cdecl)]
    static extern uint yaiv_native_abi_version();
    [DllImport(Native, CallingConvention=CallingConvention.Cdecl)]
    static extern int yaiv_decode_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, in Options options, out IntPtr frame);
    [DllImport(Native, CallingConvention=CallingConvention.Cdecl)]
    static extern int yaiv_decode_thumbnail([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint size, int diskCache, IntPtr cancel, out IntPtr frame);
    [DllImport(Native, CallingConvention=CallingConvention.Cdecl)]
    static extern int yaiv_image_get_info(IntPtr frame, out Info info);
    [DllImport(Native, CallingConvention=CallingConvention.Cdecl)]
    static extern IntPtr yaiv_image_get_pixels(IntPtr frame);
    [DllImport(Native, CallingConvention=CallingConvention.Cdecl)]
    static extern void yaiv_image_release(IntPtr frame);

    static Reader()
    {
        NativeLibrary.SetDllImportResolver(typeof(Reader).Assembly, (name, asm, _) => name == Native
            ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory,"codecs","Yaiv.Native.dll"),asm,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32)
            : IntPtr.Zero);
    }
    public static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".nef" or ".tif" or ".tiff";
    public static bool IsRaw(string path) => Path.GetExtension(path).Equals(".nef",StringComparison.OrdinalIgnoreCase);

    public static Frame Preview(string path, int edge, CancellationToken token,bool browse=false)
    {
        token.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        if (!(browse?Library.TypeOf(path)==AssetType.Photo:Supports(path)) || !File.Exists(path)) throw new IOException("请选择可用的 NEF 或 TIFF 文件");
        if (yaiv_native_abi_version()!=3 || Marshal.SizeOf<Info>()!=48) throw new InvalidDataException("TimeCraft 图像解码组件版本不匹配");
        IntPtr native=IntPtr.Zero;
        var signal=Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(signal,0);
            using var registration = token.Register(()=>Marshal.WriteInt32(signal,1));
            var raw=IsRaw(path);
            var opts = new Options { Size=64, Format=1, Orient=1, Width=(uint)edge, Height=(uint)edge,
                Preview=raw&&(!browse||edge>0)?1:0, SubImage=-1, Flags=1, Cancel=signal };
            bool tile=edge is >0 and <=360 && (raw||browse&&Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg");
            var status=tile ? yaiv_decode_thumbnail(path,(uint)edge,0,signal,out native)
                : yaiv_decode_file(path,in opts,out native);
            token.ThrowIfCancellationRequested();
            Info data=default;
            bool ok=status==0 && native!=IntPtr.Zero && yaiv_image_get_info(native,out data)==0;
            // ArchiveCraft's small embedded image is never enlarged for the viewer.
            if(browse && edge>0 && (tile||raw) && (!ok||Math.Max(data.Width,data.Height)<.8*Math.Min(edge,Math.Max(data.OriginalWidth,data.OriginalHeight))))
            {
                if(native!=IntPtr.Zero){yaiv_image_release(native);native=IntPtr.Zero;}
                opts.Preview=0;
                status=yaiv_decode_file(path,in opts,out native);
                token.ThrowIfCancellationRequested();
                ok=status==0 && native!=IntPtr.Zero && yaiv_image_get_info(native,out data)==0;
            }
            if (!ok)
                throw new InvalidDataException($"无法解码 {Path.GetFileName(path)}（{status}）");
            var pixels = yaiv_image_get_pixels(native);
            if (data.Format!=1 || pixels==IntPtr.Zero || data.Width is 0 or >100000 || data.Height is 0 or >100000 ||
                data.Stride < data.Width*4 || (ulong)data.Stride*data.Height > Math.Min(420_000_000UL,data.Bytes))
                throw new InvalidDataException("图像像素布局异常或尺寸超过预览上限");
            int w=(int)data.Width,h=(int)data.Height;
            byte[] bytes=GC.AllocateUninitializedArray<byte>(checked(w*h*4));
            if (data.Stride==w*4) Marshal.Copy(pixels,bytes,0,bytes.Length);
            else for (int y=0;y<h;y++) Marshal.Copy(pixels+(int)data.Stride*y,bytes,w*4*y,w*4);
            string kind = raw ? ((data.Flags&16)!=0 ? "相机内嵌" : "快速解码") : browse?(edge==0?"原尺寸":"快速预览"):edge==0?"TIFF 原图":"TIFF 预览";
            return new(bytes,w,h,(int)data.OriginalWidth,(int)data.OriginalHeight,kind,clock.ElapsedMilliseconds);
        }
        finally
        {
            if (native!=IntPtr.Zero) yaiv_image_release(native);
            Marshal.FreeHGlobal(signal);
        }
    }
}
