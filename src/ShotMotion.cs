using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed record ShotMotion(int Speed=100, bool Reverse=false, double Zoom0=1, double Zoom1=1,
    double X0=.5, double Y0=.5, double X1=.5, double Y1=.5, bool Smooth=true)
{
    internal const int MinSpeed=25, MaxSpeed=800;
    internal const double MaxZoom=8;

    // The window is in the complete shot's output coordinates, including in reverse.
    // A split keeps the original source span, sampling phase and camera path.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowStart { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowEnd { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int WindowTotal { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int ViewStart {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int ViewEnd {get;init;}
    // Changing source direction does not restart the camera curve on a cut.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int ViewOffset {get;init;}

    internal ShotMotion WithView(ShotMotion settings)
    {
        bool flip=Reverse!=settings.Reverse;
        int first=flip?WindowTotal-WindowEnd:WindowStart;
        int past=flip?WindowTotal-WindowStart:WindowEnd;
        return settings with{WindowStart=first,WindowEnd=past,WindowTotal=WindowTotal,ViewStart=first,ViewEnd=past};
    }

    internal ShotMotion Flip()
    {
        if(WindowTotal==0)return this with{Reverse=!Reverse};
        int start=WindowTotal-WindowEnd;
        return this with{Reverse=!Reverse,WindowStart=start,WindowEnd=WindowTotal-WindowStart,
            ViewOffset=WindowStart+ViewOffset-start};
    }

    internal bool Valid=>Speed is >=MinSpeed and <=MaxSpeed &&
        Zoom0 is >=1 and <=MaxZoom && Zoom1 is >=1 and <=MaxZoom &&
        X0 is >=0 and <=1 && X1 is >=0 and <=1 && Y0 is >=0 and <=1 && Y1 is >=0 and <=1 &&
        (long)WindowStart+ViewOffset>=0&&(long)WindowEnd+ViewOffset<=WindowTotal&&
        (ViewEnd==0?ViewStart==0:ViewStart>=0 && ViewEnd>ViewStart && ViewEnd<=WindowTotal) &&
        (WindowTotal==0 ? WindowStart==0 && WindowEnd==0 :
            WindowStart>=0 && WindowEnd>WindowStart && WindowEnd<=WindowTotal);

    internal bool ValidFor(int rawCount)
    {
        if (!Valid || rawCount<0) return false;
        long total=Duration(rawCount);
        return total<=int.MaxValue && (WindowTotal==0 || WindowTotal==total);
    }

    long Duration(int rawCount)=>((long)rawCount*100+Speed-1)/Speed;

    internal int Count(int rawCount)
    {
        if (!ValidFor(rawCount)) throw new InvalidDataException("镜头变速、运镜或切分区间参数无效");
        return WindowTotal==0 ? (int)Duration(rawCount) : WindowEnd-WindowStart;
    }

    int RangeCount(int start, int end)
    {
        if (start<0) throw new ArgumentOutOfRangeException(nameof(start));
        if (end<start) throw new ArgumentOutOfRangeException(nameof(end));
        return Count(end-start);
    }

    internal int Source(int start, int end, int local)
    {
        int count=RangeCount(start,end), rawCount=end-start;
        if ((uint)local>=(uint)count) throw new ArgumentOutOfRangeException(nameof(local));

        int total=WindowTotal==0 ? count : WindowTotal;
        int frame=WindowStart+local;
        // Sample the first and last exposures at the output endpoints. Reverse
        // changes the order of the same samples, including at rounding ties.
        if (total==1) return Reverse ? end-1 : start;
        int phase=Reverse ? total-1-frame : frame;
        int offset=(int)(((long)phase*(rawCount-1)+(total-1)/2)/(total-1));
        return start+offset;
    }

    internal ShotMotion Slice(int rawCount, int start, int end)
    {
        int count=Count(rawCount);
        if (start<0 || end<=start || end>count) throw new ArgumentOutOfRangeException(nameof(start));
        if (start==0 && end==count) return this;
        return this with { WindowStart=WindowStart+start, WindowEnd=WindowStart+end,
            WindowTotal=WindowTotal==0 ? count : WindowTotal };
    }

    // Rebase a slice before changing its speed or playback direction. Slicing
    // itself retains the window so it preserves every intermediate frame.
    internal (int Start,int End,ShotMotion Motion) Compact(int start, int end)
    {
        int count=RangeCount(start,end);
        if (WindowTotal==0) return (start,end,this);
        int a=Source(start,end,0), b=Source(start,end,count-1);
        var first=PoseAt(0,count);
        var last=PoseAt(count-1,count);
        return (Math.Min(a,b),Math.Max(a,b)+1,this with
        {
            WindowStart=0,WindowEnd=0,WindowTotal=0,ViewStart=0,ViewEnd=0,ViewOffset=0,
            Zoom0=first.Zoom,Zoom1=last.Zoom,X0=first.X,Y0=first.Y,X1=last.X,Y1=last.Y
        });
    }

    internal Frame Apply(Frame src, int local, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var crop=Crop(local,count);
        CheckLayout(src.Bgra,src.Width,src.Height,4);
        return crop.Scale==1 ? src :
            src with { Bgra=Resample<byte>(src.Bgra,src.Width,src.Height,4,crop,ct) };
    }

    internal MasterImage Apply(MasterImage src, int local, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var crop=Crop(local,count);
        CheckLayout(src.Rgb16,src.Width,src.Height,6);
        return crop.Scale==1 ? src :
            src with { Rgb16=Resample<ushort>(src.Rgb16,src.Width,src.Height,3,crop,ct) };
    }

    readonly record struct View(double Left, double Top, double Scale);

    View Crop(int local, int count)
    {
        var pose=PoseAt(local,count);
        double scale=1/pose.Zoom, half=scale*.5;
        double left=Math.Clamp(pose.X-half,0,1-scale);
        double top=Math.Clamp(pose.Y-half,0,1-scale);
        return new(left,top,scale);
    }

    internal (double Zoom,double X,double Y) PoseAt(int local, int count)
    {
        if (!Valid || (WindowTotal!=0 && count!=WindowEnd-WindowStart))
            throw new InvalidDataException("镜头运镜或切分区间参数无效");
        if (count<=0 || (uint)local>=(uint)count) throw new ArgumentOutOfRangeException(nameof(local));

        int total=WindowTotal==0 ? count : WindowTotal;
        int span=ViewEnd==0?total:ViewEnd-ViewStart;
        double t=span==1 ? 0 : Math.Clamp((WindowStart+ViewOffset+local-ViewStart)/(double)(span-1),0,1);
        if (Smooth) t=t*t*(3-2*t);
        return (Mix(Zoom0,Zoom1,t),Mix(X0,X1,t),Mix(Y0,Y1,t));
    }

    static double Mix(double a, double b, double t)=>t==1 ? b : a+(b-a)*t;

    static void CheckLayout(byte[]? bytes, int width, int height, int bytesPerPixel)
    {
        long pixels=(long)width*height;
        if (width<=0 || height<=0 || pixels>Array.MaxLength/bytesPerPixel ||
            bytes?.LongLength!=pixels*bytesPerPixel)
            throw new InvalidDataException("运镜源像素尺寸不符");
    }

    readonly record struct Tap(int Before, int Center, int Next, int After, float Weight);

    static Tap[] Taps(int length, int step, double edge, double scale)
    {
        var taps=new Tap[length];
        for (int i=0;i<length;i++)
        {
            // Both rasters sample the same normalized pixel centres.
            double position=Math.Clamp(edge*length+(i+.5)*scale-.5,0,length-1);
            int center=(int)position;
            taps[i]=new(Math.Max(0,center-1)*step,center*step,
                Math.Min(length-1,center+1)*step,Math.Min(length-1,center+2)*step,(float)(position-center));
        }
        return taps;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Cubic(float a, float b, float c, float d, float t)
    {
        float value=b+.5f*t*(c-a+t*(2*a-5*b+4*c-d+t*(3*(b-c)+d-a)));
        // Bound each pass to the adjacent samples to suppress halos around stars.
        return Math.Clamp(value,Math.Min(b,c),Math.Max(b,c));
    }

    static byte[] Resample<T>(byte[] data, int width, int height, int channels, View crop, CancellationToken ct)
        where T:unmanaged,IBinaryInteger<T>
    {
        var result=GC.AllocateUninitializedArray<byte>(data.Length);
        var horizontal=Taps(width,channels,crop.Left,crop.Scale);
        var vertical=Taps(height,1,crop.Top,crop.Scale);
        int stride=width*channels;
        const int rowsPerStrip=32;
        var options=new ParallelOptions { CancellationToken=ct,MaxDegreeOfParallelism=6 };
        Parallel.For(0,(height-1)/rowsPerStrip+1,options,
            ()=>new float[stride*Math.Min(height,4)],(strip,_,buffer)=>
        {
            ReadOnlySpan<T> source=MemoryMarshal.Cast<byte,T>(data);
            Span<T> output=MemoryMarshal.Cast<byte,T>(result);
            Span<int> rows=stackalloc int[4];
            rows.Fill(-1);
            int first=strip*rowsPerStrip, count=Math.Min(rowsPerStrip,height-first);
            for (int y=first;y<first+count;y++)
            {
                ct.ThrowIfCancellationRequested();
                var v=vertical[y];
                int a=HorizontalRow(source,buffer,rows,horizontal,v.Before,channels,stride);
                int b=HorizontalRow(source,buffer,rows,horizontal,v.Center,channels,stride);
                int c=HorizontalRow(source,buffer,rows,horizontal,v.Next,channels,stride);
                int d=HorizontalRow(source,buffer,rows,horizontal,v.After,channels,stride);
                int target=y*stride;
                for (int i=0;i<stride;i++)
                    output[target+i]=T.CreateSaturating(Cubic(buffer[a+i],buffer[b+i],buffer[c+i],buffer[d+i],v.Weight)+.5f);
            }
            return buffer;
        },_=>{});
        ct.ThrowIfCancellationRequested();
        return result;
    }

    static int HorizontalRow<T>(ReadOnlySpan<T> source, float[] buffer, Span<int> rows, Tap[] taps,
        int row, int channels, int stride) where T:unmanaged,IBinaryInteger<T>
    {
        // The vertical taps cover at most four consecutive lines, so their
        // slots do not overlap and neighbouring output rows can reuse work.
        int slot=row%4, offset=slot*stride;
        if (rows[slot]==row) return offset;
        rows[slot]=row;
        source=source.Slice(row*stride,stride);
        int target=offset;
        foreach (var h in taps)
            for (int j=0;j<channels;j++,target++)
                buffer[target]=Cubic(float.CreateChecked(source[h.Before+j]),float.CreateChecked(source[h.Center+j]),
                    float.CreateChecked(source[h.Next+j]),float.CreateChecked(source[h.After+j]),h.Weight);
        return offset;
    }
}
