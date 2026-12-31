using System.Buffers;

namespace TimeCraft;

internal sealed record SurveyZone(int Count,double Minor,double Major,double Stretch,double Cos,double Sin,
    double Noise,double Sky,double X,double Y);
internal sealed record SurveySample(string Source,int Width,int Height,SurveyZone[] Zones,string? Error=null)
{
    internal int Count=>Zones.Sum(z=>z.Count);
    internal static SurveySample Failed(string message)=>new("读取失败",0,0,[],message);
}

internal static class SurveyMeasure
{
    // The raw image is not demosaiced. A sliding 2x2 Bayer sum gives a
    // luminance-like sample at every original pixel. Noise uses unfiltered,
    // same-colour neighbours in the original mosaic.
    internal static void Strip(ushort[] data,int w,int h,int fullHeight,int top,int limit,bool mosaic,
        List<SurveyZone> zones,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int n=checked(w*h);
        if(data.Length<n||w<120||h<40)throw new InvalidDataException("画质取样区域不足");
        var plane=ArrayPool<ushort>.Shared.Rent(n);
        try
        {
            if(mosaic)
            {
                for(int y=0;y<h-1;y++)
                for(int p=y*w;p<(y+1)*w-1;p++)
                    plane[p]=(ushort)((data[p]+data[p+1]+data[p+w]+data[p+w+1]+2)>>2);
            }
            else Array.Copy(data,plane,n);
            for(int col=0;col<4;col++)
            {
                ct.ThrowIfCancellationRequested();
                int left=Math.Max(14,w*col/4),right=Math.Min(w-15,w*(col+1)/4);
                zones.Add(Zone(data,plane,w,h,fullHeight,top,left,right,limit,mosaic,ct));
            }
        }
        finally{ArrayPool<ushort>.Shared.Return(plane);}
    }

    static (double Noise,double Background) Background(ushort[] data,ushort[] plane,int w,int h,int l,int r,int max,bool raw)
    {
        List<double> residual=[],level=[];
        int d=raw?2:1;
        // Odd strides traverse every colour phase and every JPEG block phase.
        for(int y=5;y<h-5;y+=7)
        for(int x=l+2;x<r-2;x+=9)
        {
            int p=y*w+x,v=data[p];
            if(v>=max*.92||v==0)continue;
            level.Add(plane[p]);
            residual.Add(v-.25*(data[p-d]+data[p+d]+data[p-d*w]+data[p+d*w]));
        }
        if(level.Count<32)return default;
        var a=residual.ToArray();
        double center=StarQuality.Median(a);
        for(int i=0;i<a.Length;i++)a[i]=Math.Abs(a[i]-center);
        return (StarQuality.Median(a),StarQuality.Median(level.ToArray()));
    }

    readonly record struct Shape(double Minor,double Major,double C,double S);
    static bool Moment(ushort[] data,ushort[] luma,int w,int p,double floor,int max,out Shape shape)
    {
        shape=default;
        const int r=10;
        Span<int> ring=stackalloc int[8*r];
        int n=0;
        for(int i=-r;i<r;i++)
        {
            ring[n++]=luma[p-r*w+i];ring[n++]=luma[p+r*w-i];
            ring[n++]=luma[p+i*w+r];ring[n++]=luma[p-i*w-r];
        }
        ring.Sort();
        double bg=ring[n/2],peak=luma[p]-bg,sigma=Math.Max(floor,(ring[67]-ring[12])*.5);
        if(peak<Math.Max(5.5*sigma,max*.0025)||peak>max*.8)return false;
        double cut=bg+Math.Max(.15*peak,2.3*sigma);
        double m=0,mx=0,my=0,xx=0,yy=0,xy=0;
        int support=0;
        for(int j=1-r;j<r;j++)for(int i=1-r;i<r;i++)
        {
            int k=p+j*w+i;
            if(data[k]>=max-1)return false;
            double value=luma[k],v=value-cut;
            if(v<=0)continue;
            // Reject close doubles, sharp ridges, streaks crossing the window
            // and single photosites rather than measuring the distance between them.
            if(value>bg+peak*.64&&i*i+j*j>=25)return false;
            if(v>.12*peak)support++;
            m+=v;mx+=i*v;my+=j*v;xx+=i*i*v;yy+=j*j*v;xy+=i*j*v;
        }
        if(support<5||m<=0)return false;
        mx/=m;my/=m;
        if(mx*mx+my*my>4)return false;
        xx=xx/m-mx*mx;yy=yy/m-my*my;xy=xy/m-mx*my;
        double diff=Math.Sqrt((xx-yy)*(xx-yy)+4*xy*xy);
        double minor=Math.Sqrt(Math.Max(0,(xx+yy-diff)/2)),major=Math.Sqrt(Math.Max(0,(xx+yy+diff)/2));
        if(minor is <.42 or >4||major>5||major>minor*6)return false;
        double den=Math.Max(diff,.00001);
        shape=new(minor,major,(xx-yy)/den,2*xy/den);return true;
    }

    static SurveyZone Zone(ushort[] data,ushort[] a,int w,int h,int height,int top,int l,int r,int max,bool raw,CancellationToken ct)
    {
        var (noise,sky)=Background(data,a,w,h,l,r,max,raw);
        double floor=Math.Max(max*.0005,noise*(raw?.68:1.25));
        double threshold=sky+Math.Max(4*floor,max*.002);
        var candidates=new PriorityQueue<int,int>();
        for(int y=14;y<h-15;y++)
        {
            if((y&31)==0)ct.ThrowIfCancellationRequested();
            for(int x=l;x<r;x++)
            {
                int p=y*w+x,v=a[p];
                if(v<threshold||v>=max*.99||v<=a[p-1]||v<a[p+1]||v<=a[p-w]||v<a[p+w]||
                   v<=a[p-w-1]||v<=a[p-w+1]||v<a[p+w-1]||v<a[p+w+1])continue;
                int contrast=4*v-a[p-9]-a[p+9]-a[p-9*w]-a[p+9*w];
                if(contrast<floor*19)continue;
                if(candidates.Count<112)candidates.Enqueue(p,contrast);else candidates.EnqueueDequeue(p,contrast);
            }
        }
        var stars=new List<Shape>();var used=new List<int>();
        foreach(var item in candidates.UnorderedItems.OrderByDescending(t=>t.Priority).ThenBy(t=>t.Element))
        {
            int p=item.Element;
            if(used.Any(k=>Math.Abs(k/w-p/w)<10&&Math.Abs(k%w-p%w)<10))continue;
            if(!Moment(data,a,w,p,floor,max,out var s))continue;
            used.Add(p);stars.Add(s);
            if(stars.Count==48)break;
        }
        if(stars.Count==0)return new(0,0,0,0,0,0,noise,sky,(l+r)*.5/w,(top+.5*h)/height);
        double Med(Func<Shape,double> f)=>StarQuality.Median(stars.Select(f).ToArray());
        var directed=stars.Where(s=>s.Major/s.Minor>=1.18).ToArray();
        double c=directed.Sum(s=>s.C)/stars.Count,sn=directed.Sum(s=>s.S)/stars.Count;
        return new(stars.Count,Med(s=>s.Minor),Med(s=>s.Major),Med(s=>s.Major/s.Minor),c,sn,noise,sky,
            (used[0]%w+.5)/w,(top+used[0]/w+.5)/height);
    }
}
