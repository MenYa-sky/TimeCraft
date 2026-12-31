using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace TimeCraft;

// Mask coordinates belong to the oriented ungraded proxy, even for TIFF.
// Edits replace the complete snapshot. A render never sees a half-painted mask.
internal sealed class SkyMask(int width,int height,byte[] sky,bool soft,bool corrected,bool uncertain)
{
    public int Width {get;}=width;
    public int Height {get;}=height;
    public byte[] Sky {get;}=sky;
    public bool Soft {get;}=soft;
    public bool Corrected {get;}=corrected;
    public bool Uncertain {get;}=uncertain;
    byte[]? weights;
    [JsonIgnore] public byte[] Weights=>Soft?weights??=Soften():Sky;
    public bool ValidFor(SkyMask model)=>Width==model.Width&&Height==model.Height&&
        Sky?.Length==Width*Height&&Sky.All(v=>v is 0 or 255);

    public SkyMask Edit(byte[]? pixels=null,bool? softEdge=null)=>
        new(Width,Height,pixels??Sky,softEdge??Soft,Corrected||pixels!=null,Uncertain);
    public SkyMask Copy()=>new(Width,Height,(byte[])Sky.Clone(),Soft,Corrected,Uncertain);

    byte[] Soften()
    {
        // A fixed subpixel blend across the edge. Never recompute weights
        // from the changing brightness or color of the current frame.
        var result=new byte[Sky.Length];
        for(int i=0;i<Sky.Length;i++)
        {
            int x=i%Width;
            result[i]=(byte)((12*Sky[i]+Sky[x>0?i-1:i]+Sky[x+1<Width?i+1:i]+
                Sky[i>=Width?i-Width:i]+Sky[i+Width<Sky.Length?i+Width:i]+8)/16);
        }
        return result;
    }

    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_skyline_v10([In]byte[] pixels,nuint size,nuint w,nuint h,nuint count,[Out]byte[] sky);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_photo_sky_v23([In]byte[] pixels,nuint size,nuint w,nuint h,[Out]byte[] sky);

    internal static SkyMask ForPhoto(Frame frame,CancellationToken ct)
    {
        int sourceW=frame.Width,sourceH=frame.Height;
        if(sourceW<1||sourceH<1||(long)sourceW*sourceH>105_000_000||frame.Bgra.LongLength!=(long)sourceW*sourceH*4)
            throw new InvalidDataException("单张照片蒙版参考尺寸无效");
        ct.ThrowIfCancellationRequested();
        double scale=Math.Min(1,1280.0/Math.Max(sourceW,sourceH));
        int w=Math.Max(1,(int)Math.Round(sourceW*scale)),h=Math.Max(1,(int)Math.Round(sourceH*scale));
        var matte=new byte[w*h];
        if(w<8||h<16)return new(w,h,matte,true,false,true);

        // Average the original blocks to keep fine grain and star points from
        // dominating the lower-resolution skyline. Coordinates stay oriented.
        var pixels=frame.Bgra;
        if(w!=sourceW||h!=sourceH)
        {
            byte[] small=GC.AllocateUninitializedArray<byte>(w*h*4);
            Parallel.For(0,h,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=4},y=>
            {
                int top=(int)((long)y*sourceH/h),bottom=(int)((long)(y+1)*sourceH/h);
                for(int x=0;x<w;x++)
                {
                    int left=(int)((long)x*sourceW/w),right=(int)((long)(x+1)*sourceW/w);
                    long b=0,g=0,r=0;
                    for(int row=top;row<bottom;row++)
                    for(int i=4*(row*sourceW+left);i<4*(row*sourceW+right);i+=4)
                    {
                        b+=pixels[i];g+=pixels[i+1];r+=pixels[i+2];
                    }
                    int count=(bottom-top)*(right-left),target=4*(y*w+x);
                    small[target]=(byte)((b+count/2)/count);
                    small[target+1]=(byte)((g+count/2)/count);
                    small[target+2]=(byte)((r+count/2)/count);
                    small[target+3]=255;
                }
            });
            pixels=small;
        }
        int status=tc_photo_sky_v23(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,matte);
        ct.ThrowIfCancellationRequested();
        if(status is not (1 or 2))throw new IOException("单张照片自动天地分割失败");
        return new(w,h,matte,true,false,status==2);
    }

    internal byte[] PhotoWeights(int w,int h,CancellationToken ct,int step=0,bool interpolate=false)
    {
        if(w is <1 or >65535||h is <1 or >65535||(long)w*h>105_000_000||
            Width is <1 or >1280||Height is <1 or >1280||Sky.LongLength!=(long)Width*Height)
            throw new InvalidDataException("单张照片蒙版尺寸无效");
        ct.ThrowIfCancellationRequested();
        byte[] source=Weights;
        if(w==Width&&h==Height)return source;
        byte[] result=GC.AllocateUninitializedArray<byte>(w*h);
        static (int Left,int Right,float Fraction) Axis(int index,int original,int target)
        {
            // Identical pixel-center coordinate transform to master.rs.
            float offset=Math.Clamp((index+.5f)*original/target-.5f,0,original-1);
            int low=(int)offset;
            return (low,Math.Min(low+1,original-1),offset-low);
        }
        var xs=Enumerable.Range(0,w).Select(x=>Axis(x,Width,step>0?Width*step:w)).ToArray();
        Parallel.For(0,h,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=4},y=>
        {
            var (above,below,v)=Axis(y,Height,step>0?Height*step:h);
            int top=above*Width,bottom=below*Width,row=y*w;
            if(!Soft&&!interpolate)
            {
                int nearest=v<.5f?top:bottom;
                for(int x=0;x<w;x++)
                {
                    var (left,right,u)=xs[x];
                    result[row+x]=source[nearest+(u<.5f?left:right)];
                }
            }
            else
            {
                for(int x=0;x<w;x++)
                {
                    var (left,right,u)=xs[x];
                    float a=source[top+left]*(1-u)+source[top+right]*u;
                    float b=source[bottom+left]*(1-u)+source[bottom+right]*u;
                    result[row+x]=(byte)MathF.Round(a*(1-v)+b*v);
                }
            }
        });
        return result;
    }

    internal sealed class Samples(int frames)
    {
        readonly int count=frames>=5?5:3;
        int next,w,h;
        byte[]? pixels;
        public void Add(int index,Frame frame)
        {
            if(next==count||index!=(int)Math.Round((frames-1.0)*next/(count-1)))return;
            if(next==0)
            {
                w=frame.Width;h=frame.Height;
                pixels=new byte[checked(count*w*h*4)];
            }
            if(w!=frame.Width||h!=frame.Height||frame.Bgra.Length!=w*h*4)throw new IOException("蒙版参考帧尺寸不一致");
            frame.Bgra.CopyTo(pixels!,next++*w*h*4);
        }
        public SkyMask Finish()
        {
            if(next!=count||pixels==null)throw new IOException("缺少蒙版参考帧");
            var result=new byte[w*h];
            int status=tc_skyline_v10(pixels,(nuint)pixels.Length,(nuint)w,(nuint)h,(nuint)count,result);
            pixels=null;
            if(status is not (1 or 2))throw new IOException("自动天地分割失败");
            return new(w,h,result,true,false,status==2);
        }
    }
}
