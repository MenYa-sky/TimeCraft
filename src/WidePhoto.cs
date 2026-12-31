using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TimeCraft;

// The neutral plate remains in the same color space as mask creation.
// Only the working pixels and published image use the export space.
internal sealed record WidePhoto(int Space,byte[] Icc,byte[] Neutral,Framing? Projection=null)
{
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_master_v63([In]byte[] rgba,nuint bytes,nuint w,nuint h,
        [In]byte[] weights,nuint len,nuint mw,nuint mh,int soft,[Out]byte[] output,nuint resultBytes,
        [In]float[] records,nuint trackCount,[In]float[] ops,nuint opLength,[In]byte[] guide,nuint guideBytes,
        int space,[In]double[] xy,nuint count,int projection);

    internal static double[] Colorants(byte[] profile)
    {
        int Word(int offset)=>BinaryPrimitives.ReadInt32BigEndian(profile.AsSpan(offset,4));
        int count=Word(128);
        if(count<3||count>(profile.Length-132)/12)throw new InvalidDataException("色彩配置的色度表无效");
        var xyz=new double[9];
        int found=0;
        for(int i=0;i<count;i++)
        {
            int pos=132+i*12;
            int col=Word(pos) switch{0x7258595A=>0,0x6758595A=>1,0x6258595A=>2,_=>-1};
            if(col<0)continue;
            int address=Word(pos+4);
            if(address<132+12*count||address>profile.Length-20||Word(pos+8)<20||Word(address)!=0x58595A20||
                (found&(1<<col))!=0)throw new InvalidDataException("输出配置 XYZ 色度标记无效");
            found|=1<<col;
            for(int r=0;r<3;r++)xyz[col*3+r]=Word(address+8+4*r)/65536d;
        }
        if(found!=7)throw new InvalidDataException("输出配置缺少 RGB 色度矩阵");
        return xyz;
    }
    internal int Grade(byte[] rgba,int w,int h,SkyMask mask,PhotoReference? reference,byte[] result,
        float[] data,int count,float[] ops,CancellationToken ct)
    {
        var weights=reference?.Weights(mask,w,h,ct)??mask.Weights;
        int mw=reference!=null?w:mask.Width,mh=reference!=null?h:mask.Height;
        var guide=reference?.Guide.Pixels??Neutral;
        double[] xy=[..Colorants(PhotoSpace.Profile(0)),..Colorants(Icc)];
        ct.ThrowIfCancellationRequested();
        return tc_master_v63(rgba,(nuint)rgba.Length,(nuint)w,(nuint)h,weights,(nuint)weights.Length,
            (nuint)mw,(nuint)mh,reference==null&&mask.Soft?1:0,result,(nuint)result.Length,data,(nuint)count,
            ops,(nuint)ops.Length,guide,(nuint)guide.Length,Space,xy,(nuint)xy.Length,Projection!=null?1:0);
    }
}
