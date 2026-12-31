using System.Buffers.Binary;

namespace TimeCraft;

// Two original-pixel strips. The narrow reader is intentionally limited to
// the exact Z 7II layout verified here. Compressed NEF and rotated images use
// the normal decoder, and their measurements never share a RAW baseline.
internal sealed class SurveyReader
{
    internal const int W=8288,H=5520,Rows=224,Pitch=14512;
    readonly byte[] header=new byte[384*1024],band=new byte[Pitch*Rows];
    readonly ushort[] raw=new ushort[W*Rows];

    internal static int RawOffset(byte[] b,int length,long fileSize)
    {
        if(length<12||b[0]!=73||b[1]!=73||b[2]!=42||b[3]!=0)return 0;
        int Word(int p)=>p>=0&&p<=length-2?BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p)):0;
        int Dword(int p)=>p>=0&&p<=length-4?BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p)):0;
        int Tag(int dir,int id,int type,int count)
        {
            int n=Word(dir);
            if(dir<8||n is <1 or >512||dir>length-2-12*n)return 0;
            for(int j=dir+2;j<dir+2+n*12;j+=12)
                if(Word(j)==id&&Word(j+2)==type&&Dword(j+4)==count)
                    return type==3&&count==1?Word(j+8):Dword(j+8);
            return 0;
        }
        int root=Dword(4),subs=Tag(root,330,4,3);
        if(Word(root)==0||Tag(root,274,3,1)!=1||subs<=0||subs>length-12)return 0;
        int body=Tag(root,272,2,12);
        if(body<=0||body>length-12||!b.AsSpan(body,12).SequenceEqual("NIKON Z 7_2\0"u8))return 0;
        for(int i=0;i<3;i++)
        {
            int d=Dword(subs+4*i);
            int Value(int id)=>Math.Max(Tag(d,id,4,1),Tag(d,id,3,1));
            if(Value(256)!=W||Value(257)!=H||Value(258)!=14||Value(259)!=34713||
                Value(262)!=32803||Value(277)!=1||Value(278)!=H||Value(279)!=H*Pitch||
                Tag(d,33421,3,2)!=0x00020002||Tag(d,33422,1,4)!=0x02010100)continue;
            int start=Value(273);
            if(start>=length&&start<=fileSize-H*Pitch)return start;
        }
        return 0;
    }

    internal static void Unpack(ReadOnlySpan<byte> bytes,Span<ushort> dst)
    {
        // Four consecutive little-endian 14 bit Bayer samples in seven bytes.
        if(dst.Length%4!=0||bytes.Length<dst.Length/4*7)throw new InvalidDataException("14 位原片行长度不符");
        int i=0;
        for(int p=0;p<dst.Length;p+=4,i+=7)
        {
            ulong v=bytes.Length-i>=8?BinaryPrimitives.ReadUInt64LittleEndian(bytes[i..]):
                BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..])|((ulong)bytes[i+4]<<32)|((ulong)bytes[i+5]<<40)|((ulong)bytes[i+6]<<48);
            dst[p]=(ushort)(v&16383);dst[p+1]=(ushort)((v>>14)&16383);
            dst[p+2]=(ushort)((v>>28)&16383);dst[p+3]=(ushort)((v>>42)&16383);
        }
    }
    internal static int Top(int h,int rows,int percent)=>Math.Clamp((h*percent/100-rows/2)&~1,0,h-rows);
    internal SurveySample Read(StackInput input,int upper,int lower,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var f=Landscape.Lock(input);
        if(Reader.IsRaw(input.Path))
        {
            int n=f.ReadAtLeast(header,header.Length,throwOnEndOfStream:false);
            int start=RawOffset(header,n,f.Length);
            if(start!=0)
            {
                List<SurveyZone> zones=[];
                foreach(int position in new[]{upper,lower})
                {
                    ct.ThrowIfCancellationRequested();
                    int y=Top(H,Rows,position);
                    f.Position=start+(long)y*Pitch;
                    f.ReadExactly(band);
                    for(int j=0;j<Rows;j++)Unpack(band.AsSpan(j*Pitch,Pitch),raw.AsSpan(j*W,W));
                    SurveyMeasure.Strip(raw,W,Rows,H,y,16383,true,zones,ct);
                }
                return new("NEF 14 位",W,H,zones.ToArray());
            }
        }
        var frame=Reader.Preview(input.Path,2560,ct);
        return FromFrame(frame,upper,lower,ct);
    }
    internal static SurveySample FromFrame(Frame frame,int upper,int lower,CancellationToken ct)
    {
        int w=frame.Width,h=frame.Height;
        if(w<120||h<96||frame.Bgra.Length!=4L*w*h)throw new InvalidDataException("预览尺寸不足，无法巡检");
        int rows=Math.Min(Rows,Math.Max(44,h/6));
        var data=new ushort[w*rows];
        List<SurveyZone> zones=[];
        foreach(int position in new[]{upper,lower})
        {
            int y=Top(h,rows,position);
            for(int j=0,p=4*w*y;j<data.Length;j++,p+=4)
                data[j]=(ushort)((frame.Bgra[p]+frame.Bgra[p+2]+2*frame.Bgra[p+1]+2)>>2);
            SurveyMeasure.Strip(data,w,rows,h,y,255,false,zones,ct);
        }
        return new(frame.Kind,w,h,zones.ToArray());
    }
}
