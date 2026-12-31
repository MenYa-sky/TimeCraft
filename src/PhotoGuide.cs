using System.Runtime.InteropServices;

namespace TimeCraft;

// The guide never includes exposure, white balance, a local edit or an overlay.
// Keep full-sized samples in 16 bits, including during mask inspection.
internal sealed class PhotoGuide(byte[] pixels,int width,int height)
{
    public byte[] Pixels {get;}=pixels;
    public int W {get;}=width;
    public int H {get;}=height;
    public bool Precise=>Pixels.LongLength==8L*W*H;
    readonly object gate=new();
    SkyMask? lastMask;
    byte[]? lastRefined;

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_refine_sky_v25([In]byte[] source,nuint bytes,nuint w,nuint h,
        [In,Out]byte[] matte,nuint count,float scale);

    internal byte[] Refined(SkyMask mask,CancellationToken ct)
    {
        lock(gate)
        {
            ct.ThrowIfCancellationRequested();
            if(lastMask==mask&&lastRefined!=null)return lastRefined;
            var data=mask.PhotoWeights(W,H,ct);
            if(ReferenceEquals(data,mask.Weights))data=data.ToArray();
            float scale=Math.Clamp(Math.Max(W/(float)mask.Width,H/(float)mask.Height),1,64);
            if(tc_refine_sky_v25(Pixels,(nuint)Pixels.Length,(nuint)W,(nuint)H,data,(nuint)data.Length,scale)!=1)
                throw new IOException("天地边缘细化失败");
            ct.ThrowIfCancellationRequested();
            lastMask=mask;lastRefined=data;
            return data;
        }
    }

    internal PhotoGuide Fit(int w,int h)
    {
        if(W==w&&H==h)return this;
        var dst=new byte[checked(w*h*4)];
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            var c=Pick((x+.5)/w,(y+.5)/h);
            int i=(y*w+x)*4;
            dst[i]=(byte)Math.Round(c.B*255);dst[i+1]=(byte)Math.Round(c.G*255);
            dst[i+2]=(byte)Math.Round(c.R*255);dst[i+3]=255;
        }
        return new(dst,w,h);
    }

    internal PhotoColor Pick(double x,double y)
    {
        int i=Math.Clamp((int)(y*H),0,H-1)*W+Math.Clamp((int)(x*W),0,W-1);
        if(!Precise)return new(Pixels[i*4+2]/255f,Pixels[i*4+1]/255f,Pixels[i*4]/255f);
        var rgb=MemoryMarshal.Cast<byte,ushort>(Pixels.AsSpan(i*8,6));
        return new(rgb[0]/65535f,rgb[1]/65535f,rgb[2]/65535f);
    }
}

internal readonly record struct PhotoColor(float R,float G,float B)
{
    internal float Light=>Math.Clamp(.2126f*R+.7152f*G+.0722f*B,0,1);
    internal bool Valid=>R is >=0 and <=1&&G is >=0 and <=1&&B is >=0 and <=1;
}

internal sealed record PhotoSelection(float Low=0,float High=1,float Soft=.04f,PhotoColor Color=default,float Tolerance=.12f)
{
    internal bool Valid=>Low is >=0 and <=1&&Low<=High&&High<=1&&Soft is >=0 and <=1&&
        Tolerance is >=0 and <=1&&Color.Valid;
}

internal sealed record PhotoReference(PhotoGuide Guide,bool Refine)
{
    internal byte[] Weights(SkyMask mask,int w,int h,CancellationToken ct)
    {
        if(Guide.W!=w||Guide.H!=h)throw new InvalidDataException("选区参考与照片尺寸不符");
        return Refine?Guide.Refined(mask,ct):mask.PhotoWeights(w,h,ct);
    }
}
