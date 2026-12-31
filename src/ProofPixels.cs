using System.Runtime.InteropServices;

namespace TimeCraft;

// One source rectangle for both panes. Expand integral pixels here so that
// XAML has no fractional magnification or interpolation left to perform.
internal readonly record struct ProofArea(int X,int Y,int Width,int Height,int Zoom)
{
    internal static ProofArea Fit(int w,int h,double x,double y,int pixelsX,int pixelsY,int zoom)
    {
        int nx=Math.Clamp(pixelsX/zoom,1,w),ny=Math.Clamp(pixelsY/zoom,1,h);
        return new(Math.Clamp((int)Math.Round(x*w-nx*.5),0,w-nx),
            Math.Clamp((int)Math.Round(y*h-ny*.5),0,h-ny),nx,ny,zoom);
    }

    internal Frame Sample(int w,int h,MasterImage? full,Frame? proxy,int step,bool lift,byte[]? alpha=null,int style=0)
    {
        if(X<0||Y<0||Width<1||Height<1||X+Width>w||Y+Height>h||Zoom is not (1 or 2 or 4)||
            full!=null&&(full.Width!=w||full.Height!=h||full.Rgb16.Length!=6L*w*h)||
            alpha!=null&&alpha.Length!=(long)w*h||step<0||
            full==null&&(proxy==null||step>0&&((w+step-1)/step!=proxy.Width||(h+step-1)/step!=proxy.Height)))
            throw new InvalidDataException("检查区域与图像尺寸不匹配");
        int width=Width*Zoom,height=Height*Zoom,pitch=width*4;
        byte[] result=GC.AllocateUninitializedArray<byte>(checked(height*pitch));
        var rgb=MemoryMarshal.Cast<byte,ushort>((full?.Rgb16).AsSpan());
        int gain=lift?4:1;
        // Landscape NEF previews are integer blocks, including the partial
        // final block. Other proxies use normalized pixel centres.
        int Map(int p,int size,int preview)=>step>0?p/step:(int)((2L*p+1)*preview/(2L*size));
        for(int j=0;j<Height;j++)
        {
            int row=j*Zoom*pitch,py=full==null?Map(Y+j,h,proxy!.Height)*proxy.Width:0;
            for(int i=0;i<Width;i++)
            {
                int source=(Y+j)*w+X+i,dest=row+i*Zoom*4;
                int p=full==null?4*(py+Map(X+i,w,proxy!.Width)):source*3;
                for(int c=0;c<3;c++)
                {
                    int code=full==null?proxy!.Bgra[p+c]*gain:(rgb[p+2-c]*gain+128)/257;
                    int v=Math.Min(code,255);
                    if(alpha!=null)
                    {
                        int a=alpha[source];
                        v=style==2?a:v+((c==2?255:38)-v)*a/510;
                    }
                    result[dest+c]=(byte)v;
                }
                result[dest+3]=255;
                for(int k=1;k<Zoom;k++)result.AsSpan(dest,4).CopyTo(result.AsSpan(dest+4*k,4));
            }
            for(int k=1;k<Zoom;k++)result.AsSpan(row,pitch).CopyTo(result.AsSpan(row+pitch*k,pitch));
        }
        return new(result,width,height,w,h,"局部检查",0);
    }
}
