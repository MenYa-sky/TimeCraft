using System.Runtime.InteropServices;

namespace TimeCraft;

internal sealed class ProofSource
{
    readonly TimeClip clip;
    readonly int index;
    readonly int width;
    readonly int height;
    readonly byte[] pixels;
    readonly bool linear;

    ProofSource(TimeClip clip,int index,int width,int height,byte[] pixels,bool linear)
    {
        this.clip=clip;
        this.index=index;
        this.width=width;
        this.height=height;
        this.pixels=pixels;
        this.linear=linear;
    }

    // Called inside the worker's shared mapping lifetime, before the next request or ACK.
    internal static ProofSource FromFrame(TimeClip clip,int index,int width,int height,nint raw,byte[]? rgba,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(raw==0)return new(clip,index,width,height,rgba!,false);
        var pixels=GC.AllocateUninitializedArray<byte>(checked(12*width*height));
        Marshal.Copy(raw,pixels,0,pixels.Length);
        ct.ThrowIfCancellationRequested();
        return new(clip,index,width,height,pixels,true);
    }

    internal GuidePatch ReadGuide(int x,int y,int w,int h,bool color,CancellationToken ct)
    {
        if(x<0||y<0||w<1||h<1||w>width-x||h>height-y||(long)w*h>GuideStamp.MaxPixels)
            throw new InvalidDataException("引导区域超出原片尺寸");
        var guide=new GuidePatch(w,h,color);
        var raw=MemoryMarshal.Cast<byte,float>(pixels);
        var rgba=MemoryMarshal.Cast<byte,ushort>(pixels);
        static float Encode(float v)
        {
            if(!float.IsFinite(v))return 0;
            v=Math.Clamp(v,0,1);
            return 255*(v<=.0031308f?12.92f*v:1.055f*MathF.Pow(v,1f/2.4f)-.055f);
        }
        for(int row=0;row<h;row++)
        {
            ct.ThrowIfCancellationRequested();
            int start=(y+row)*width+x;
            for(int col=0;col<w;col++)
            {
                int dst=row*w+col,i=start+col;
                if(linear)guide.Set(dst,Encode(raw[3*i]),Encode(raw[3*i+1]),Encode(raw[3*i+2]));
                else guide.Set(dst,rgba[4*i]/257f,rgba[4*i+1]/257f,rgba[4*i+2]/257f);
            }
        }
        return guide;
    }

    internal (MasterImage Current,MasterImage? Before) Regrade(TimeKeys keys,int mode,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var before=ProofRender.Comparison(keys,index,mode);
        var job=new MasterRender(clip,keys,index,index+1);
        if(!linear)
        {
            var result=job.GradeProof(before,index,width,height,0,pixels,ct);
            return ProofRender.Pair(result.Current,result.Before,mode);
        }

        var handle=GCHandle.Alloc(pixels,GCHandleType.Pinned);
        try
        {
            var result=job.GradeProof(before,index,width,height,handle.AddrOfPinnedObject(),null,ct);
            return ProofRender.Pair(result.Current,result.Before,mode);
        }
        finally
        {
            handle.Free();
        }
    }
}
