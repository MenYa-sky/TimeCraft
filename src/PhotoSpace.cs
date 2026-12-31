using System.Runtime.InteropServices;

namespace TimeCraft;

// Only the standalone LittleCMS entry points run in the UI process. RAW
// parsing and all camera profile handling stay in the disposable worker.
internal static class PhotoSpace
{
    internal static readonly string[] Names=["sRGB","Adobe RGB (1998)","ProPhoto RGB"];
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int Export(uint index,[Out]byte[]? data,ref uint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int Convert16([In,Out]byte[] pixels,nuint count,byte[] source,uint sourceLength,byte[] dest,uint destLength);

    static readonly Lazy<nint> Module=new(()=>NativeLibrary.Load(
        Path.Combine(AppContext.BaseDirectory,"native","timecraft-rt.dll"),typeof(PhotoSpace).Assembly,
        DllImportSearchPath.UseDllDirectoryForDependencies|DllImportSearchPath.System32));
    static T Resolve<T>(string name)where T:Delegate=>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Module.Value,name));

    internal static byte[] Profile(int index)
    {
        if(index is <0 or >2)throw new ArgumentOutOfRangeException(nameof(index));
        if(index==0)
        {
            var srgb=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"engine","iccprofiles","output","RTv4_sRGB.icc"));
            if(srgb.Length is <128 or >33554432||!srgb.AsSpan(36,4).SequenceEqual("acsp"u8))
                throw new InvalidDataException("sRGB 配置文件未安装完整");
            return srgb;
        }
        var export=Resolve<Export>("tc_export_icc_v59");
        uint size=0;
        if(export((uint)index,null,ref size)!=0||size is <128 or >33554432)
            throw new IOException("无法准备输出色彩空间");
        byte[] data=new byte[size];
        if(export((uint)index,data,ref size)!=0||data.Length!=size)throw new IOException("输出配置不完整");
        return data;
    }

    internal static void ConvertRgba(byte[] rgba,byte[] source,byte[] destination)
    {
        if(rgba.Length==0||rgba.Length%8!=0)throw new ArgumentException("色彩转换需要 RGBA16 像素");
        var convert=Resolve<Convert16>("tc_convert_icc16_v59");
        if(convert(rgba,(nuint)(rgba.Length/8),source,(uint)source.Length,destination,(uint)destination.Length)!=0)
            throw new IOException("无法完成 ICC 色彩空间转换");
    }
}
