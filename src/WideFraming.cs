using System.Numerics;
using System.Runtime.InteropServices;

namespace TimeCraft;

internal sealed partial record Framing
{
    static Matrix4x4 ToXyz(byte[] profile)
    {
        var m=WidePhoto.Colorants(profile);
        return new((float)m[0],(float)m[1],(float)m[2],0,(float)m[3],(float)m[4],(float)m[5],0,
            (float)m[6],(float)m[7],(float)m[8],0,0,0,0,1);
    }
    static float UnboundedLinear(float x)=>Math.Abs(x)<=.04045f?x/12.92f:
        MathF.CopySign(MathF.Pow((Math.Abs(x)+.055f)/1.055f,2.4f),x);
    static float UnboundedCode(float x)=>Math.Abs(x)<=.0031308f?x*12.92f:
        MathF.CopySign(1.055f*MathF.Pow(Math.Abs(x),1/2.4f)-.055f,x);

    // Only geometric corrections need this floating point intermediate.
    // Apply channel offsets on the common sRGB axes, because a color-space
    // matrix and three different lens offsets cannot be exchanged.
    internal MasterImage WideMaster(byte[] input,int w,int h,WidePhoto wide,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(input.LongLength!=12L*w*h||!Matrix4x4.Invert(ToXyz(wide.Icc),out var inverse))
            throw new InvalidDataException("镜头校正的宽色域输入不完整");
        var matrix=ToXyz(PhotoSpace.Profile(0))*inverse;
        var map=new Map(this,w,h);
        var output=GC.AllocateUninitializedArray<byte>(checked(map.W*map.H*6));
        double cx=(w-1)*.5,cy=(h-1)*.5;
        bool separate=map.Lens?.Separate==true;
        Parallel.For(0,map.H,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=6},y=>
        {
            ReadOnlySpan<float> src=MemoryMarshal.Cast<byte,float>(input);
            var dst=MemoryMarshal.Cast<byte,ushort>(output).Slice(y*map.W*3,map.W*3);
            Span<float> rgb=stackalloc float[3];
            for(int x=0,i=0;x<map.W;x++,i+=3)
            {
                var (sx,sy,falloff,red,blue,light)=map.Coordinates(x,y);
                for(int j=0;j<3;j++)
                {
                    double scale=!separate||j==1?1:j==0?red:blue;
                    float code=map.Exact&&scale==1?src[((int)Math.Round(sy)*w+(int)Math.Round(sx))*3+j]:
                        Sample(src,w,h,3,j,cx+(sx-cx)*scale,cy+(sy-cy)*scale);
                    rgb[j]=UnboundedLinear(code);
                }
                if(light!=1)
                {
                    float gain=LensExposure.SafeGain(Math.Max(rgb[0],Math.Max(rgb[1],rgb[2])),(float)light);
                    for(int j=0;j<3;j++)rgb[j]*=gain;
                }
                if(falloff!=1)
                    for(int j=0;j<3;j++)rgb[j]=UnboundedLinear(UnboundedCode(rgb[j])*(float)falloff);
                var target=Vector3.Transform(new Vector3(rgb[0],rgb[1],rgb[2]),matrix);
                dst[i]=PhotoTransfer.Encode(target.X,wide.Space);
                dst[i+1]=PhotoTransfer.Encode(target.Y,wide.Space);
                dst[i+2]=PhotoTransfer.Encode(target.Z,wide.Space);
            }
        });
        return new(map.W,map.H,output);
    }
}
