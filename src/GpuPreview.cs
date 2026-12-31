using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

// All methods run on the UI thread. Source and profile are immutable once
// uploaded. Only viewport and recipe values cross the ABI on each draw.
internal sealed class GpuPreview : IDisposable
{
    const string Lib="timecraft-gpu.dll";
    [DllImport(Lib,ExactSpelling=true)]
    static extern int tc_gpu_create(IntPtr panel,out IntPtr renderer,[Out] ushort[] name);
    [DllImport(Lib)] static extern void tc_gpu_destroy(IntPtr renderer);
    [DllImport(Lib)] static extern void tc_gpu_clear(IntPtr renderer);
    [DllImport(Lib)] static extern int tc_gpu_upload(IntPtr renderer,byte[] source,int length);
    [DllImport(Lib)] static extern int tc_gpu_accept(IntPtr renderer,int width,int height,byte[] bgra,int length);
    [DllImport(Lib)] static extern void tc_gpu_drop_base(IntPtr renderer);
    [DllImport(Lib)] static extern int tc_gpu_draw4(IntPtr renderer,int w,int h,float sx,float sy,
        float x,float y,float width,float height,float split,float ev,int kelvin,int contrast,int reference);
    [DllImport(Lib)] static extern int tc_gpu_wait(IntPtr renderer);
    [DllImport(Lib)] static extern int tc_gpu_read(IntPtr renderer,int w,int h,[Out] byte[] pixels,int length,int viewport);

    IntPtr handle;
    public static bool Disabled => Environment.GetEnvironmentVariable("TIMECRAFT_DISABLE_GPU")=="1";
    public string Adapter { get; }
    public int Edge { get; private set; }=-1;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Frames { get; private set; }
    public int Uploads { get; private set; }
    public MetricsReport? Reference { get; private set; }
    public bool ShowingExact { get; private set; }
    public int ExactUploads { get; private set; }

    static void Check(int result) { if(result<0)Marshal.ThrowExceptionForHR(result); }
    public GpuPreview(SwapChainPanel panel)
    {
        var name=new ushort[128];
        try { Check(tc_gpu_create(((WinRT.IWinRTObject)panel).NativeObject.ThisPtr,out handle,name)); }
        finally { GC.KeepAlive(panel); }
        Adapter=new string(MemoryMarshal.Cast<ushort,char>(name.AsSpan())).TrimEnd('\0');
    }
    public void Upload(byte[] source,int edge)
    {
        Reference=null;
        Check(tc_gpu_upload(handle,source,source.Length));
        Edge=edge;Uploads++;
    }
    public void Accept(RenderResult result)
    {
        var f=result.Image;
        Reference=null;
        Check(tc_gpu_accept(handle,f.Width,f.Height,f.Bgra,f.Bgra.Length));
        Reference=result.Report;ExactUploads++;
    }
    public void Clear(bool keepExact=false)
    {
        if(handle!=IntPtr.Zero)
        {
            if(keepExact)tc_gpu_drop_base(handle);
            else tc_gpu_clear(handle);
        }
        if(!keepExact)Reference=null;
        Edge=-1;
    }
    public void Present(SwapChainPanel panel,bool exact,Recipe recipe,double x,double y,double w,double h,double split)
    {
        var sx=panel.CompositionScaleX;
        var sy=panel.CompositionScaleY;
        Width=Math.Max(1,(int)Math.Round(panel.Width*sx));
        Height=Math.Max(1,(int)Math.Round(panel.Height*sy));
        Check(tc_gpu_draw4(handle,Width,Height,sx,sy,(float)(x*sx),(float)(y*sy),
            (float)(w*sx),(float)(h*sy),(float)(split*sx),(float)recipe.Exposure,recipe.Kelvin,recipe.Contrast,exact?1:0));
        ShowingExact=exact;
        Frames++;
    }
    // --verify only
    public void WaitForGpu()=>Check(tc_gpu_wait(handle));
    public byte[] Read(int w,int h,bool viewport=false)
    {
        var data=new byte[checked(w*h*4)];
        Check(tc_gpu_read(handle,w,h,data,data.Length,viewport?1:0));
        return data;
    }
    public void Dispose()
    {
        if(handle!=IntPtr.Zero)tc_gpu_destroy(handle);
        handle=IntPtr.Zero;
        Reference=null;
        Edge=-1;
    }
}
