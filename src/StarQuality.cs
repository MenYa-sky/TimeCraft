using System.Runtime.InteropServices;

namespace TimeCraft;

internal readonly record struct StarReading(double X,double Y,double Red0,double Red1,double Blue0,double Blue1,
    double Radius0,double Radius1)
{
    internal double Offset0=>(Red0+Blue0)/2;
    internal double Offset1=>(Red1+Blue1)/2;
}
internal readonly record struct BackgroundReading(int Samples,double Before,double After,double Ev)
{
    internal bool Measured=>Samples>=128&&Before>1e-9;
    internal string Ratio=>Measured?$"{After/Before:0.00}×":"样本不足";
}

// Comparisons use the same output coordinates and the same support in both
// frames. Work on RGB16 before any viewing boost, annotations or upscaling.
internal sealed record StarQuality(StarReading[] Stars,BackgroundReading Background,int Unpaired)
{
    internal static double Median(double[] a)
    {
        if(a.Length==0)return double.NaN;
        Array.Sort(a);
        return (a[(a.Length-1)/2]+a[a.Length/2])*.5;
    }
    internal double Med(Func<StarReading,double> value)=>Median(Stars.Select(value).ToArray());

    const int Radius=12;
    readonly record struct Spot(double X,double Y,double Variance)
    {
        internal double Distance(Spot p)=>Math.Sqrt((X-p.X)*(X-p.X)+(Y-p.Y)*(Y-p.Y));
    }
    // A small box mean is used only to find the footprint. Centroids and
    // moments are weighted by the unblurred, background-subtracted samples.
    static int Smooth(ReadOnlySpan<ushort> a,int i,int s)=>
        (a[i-s-3]+a[i-s]+a[i-s+3]+a[i-3]+a[i]+a[i+3]+a[i+s-3]+a[i+s]+a[i+s+3]+4)/9;
    static bool Measure(ReadOnlySpan<ushort> rgb,int w,int x,int y,int c,out Spot spot)
    {
        spot=default;
        const int r=Radius;
        if(x<=r||x>=w-1-r||y<=r||y>=rgb.Length/(3*w)-r-1)return false;
        Span<int> mean=stackalloc int[(2*r+1)*(2*r+1)];
        double sum=0,sum2=0,peak=0,rawPeak=0;
        int pos=0;
        for(int j=-r;j<=r;j++)
        for(int i=-r;i<=r;i++)
        {
            int p=3*((y+j)*w+x+i)+c;
            double v=mean[pos++]=Smooth(rgb,p,w*3);
            if(Math.Abs(j)==r||Math.Abs(i)==r){sum+=v;sum2+=v*v;}
            peak=Math.Max(peak,v);rawPeak=Math.Max(rawPeak,rgb[p]);
        }
        double bg=sum/(8*r),sigma=Math.Sqrt(Math.Max(0,sum2/(8*r)-bg*bg));
        if(rawPeak>=64500||peak-bg<Math.Max(1300,sigma*(c==1?5:3.8)))return false;
        double cut=bg+Math.Max(2.7*sigma,(peak-bg)*.2),mass=0,mx=0,my=0,m2=0;
        int strong=0;
        for(int j=1-r;j<r;j++)
        for(int i=1-r;i<r;i++)
        {
            if(mean[(j+r)*(2*r+1)+i+r]<=cut)continue;
            double a=rgb[3*((y+j)*w+x+i)+c]-cut;
            if(a<=0)continue;
            if(a>.15*(rawPeak-cut))strong++;
            mass+=a;mx+=i*a;my+=j*a;m2+=(i*i+j*j)*a;
        }
        if(mass<=0||strong<4)return false;
        mx/=mass;my/=mass;
        double variance=m2/mass-mx*mx-my*my;
        if(variance is <.35 or >35||mx*mx+my*my>(c==1?9:64))return false;
        spot=new(mx,my,variance);return true;
    }

    static bool Pair(ReadOnlySpan<ushort> a,ReadOnlySpan<ushort> b,int w,int x,int y,int c,
        Framing.Map? map,ProofArea area,out Spot before,out Spot after)
    {
        before=after=default;
        (int dx,int dy)=map?.ChannelOffset(area.X+x,area.Y+y,c)??default;
        // A substantial offset can put the uncorrected star outside the
        // common aperture. Search both possible locations and reject blends.
        bool large=Math.Max(Math.Abs(dx),Math.Abs(dy))>=5;
        for(int k=0;k<(large?2:1);k++)
        {
            int ax=k==0&&large?dx:0,ay=k==0&&large?dy:0;
            int bx=k==1?-dx:0,by=k==1?-dy:0;
            if(!Measure(a,w,x+ax,y+ay,c,out var p)||!Measure(b,w,x+bx,y+by,c,out var q))continue;
            before=p with{X=p.X+ax,Y=p.Y+ay};after=q with{X=q.X+bx,Y=q.Y+by};
            if(before.Distance(after with{X=after.X+dx,Y=after.Y+dy})<2)return true;
        }
        return false;
    }
    static double Width(Spot r,Spot g,Spot b)
    {
        double u=(r.X+g.X+b.X)/3,v=(r.Y+g.Y+b.Y)/3;
        double Spread(Spot s)=>s.Variance+(s.X-u)*(s.X-u)+(s.Y-v)*(s.Y-v);
        return Math.Sqrt((Spread(r)+Spread(g)+Spread(b))/3);
    }
    static StarReading[] StarsIn(MasterImage a,MasterImage b,CancellationToken ct,Framing.Map? map,ProofArea area,out int unpaired)
    {
        var before=MemoryMarshal.Cast<byte,ushort>(a.Rgb16);
        var after=MemoryMarshal.Cast<byte,ushort>(b.Rgb16);
        int w=a.Width,h=a.Height;
        // Rank local green maxima by contrast, retaining a bounded number
        // even on highly textured ground or a noisy long exposure.
        var peaks=new PriorityQueue<int,int>();unpaired=0;
        var greenMean=new int[w*h];
        for(int y=1;y<h-1;y++)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=1;x<w-1;x++)greenMean[y*w+x]=Smooth(before,3*(y*w+x)+1,3*w);
        }
        for(int y=Radius+1;y<h-Radius-1;y++)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=Radius+1;x<w-Radius-1;x++)
            {
                int p=y*w+x;
                int v=greenMean[p];
                if(v<1300||v>=64500||v<=greenMean[p-1]||v<greenMean[p+1]||v<=greenMean[p-w]||v<greenMean[p+w]||
                    v<=greenMean[p-w-1]||v<=greenMean[p-w+1]||v<greenMean[p+w-1]||v<greenMean[p+w+1])continue;
                int contrast=4*v-greenMean[p-Radius]-greenMean[p+Radius]-greenMean[p-w*Radius]-greenMean[p+w*Radius];
                if(contrast<5200)continue;
                if(peaks.Count<512)peaks.Enqueue(y*w+x,contrast);
                else peaks.EnqueueDequeue(y*w+x,contrast);
            }
        }
        var seen=new bool[w*h];
        var list=new List<StarReading>();
        foreach(var item in peaks.UnorderedItems.OrderByDescending(t=>t.Priority).ThenBy(t=>t.Element))
        {
            ct.ThrowIfCancellationRequested();
            int p=item.Element,x=p%w,y=p/w;
            if(seen[p]||!Measure(before,w,x,y,1,out var green))continue;
            for(int j=-Radius;j<=Radius;j++)Array.Fill(seen,true,p+j*w-Radius,Radius*2+1);
            if(!Pair(before,after,w,x,y,0,map,area,out var red,out var correctedRed)||
               !Pair(before,after,w,x,y,2,map,area,out var blue,out var correctedBlue)){unpaired++;continue;}
            list.Add(new(x+green.X,y+green.Y,green.Distance(red),green.Distance(correctedRed),
                green.Distance(blue),green.Distance(correctedBlue),Width(red,green,blue),Width(correctedRed,green,correctedBlue)));
            if(list.Count==128)break;
        }
        return list.ToArray();
    }

    static double Y(ReadOnlySpan<ushort> rgb,int i)=>.2126*LensExposure.Decode(rgb[i*3])+
        .7152*LensExposure.Decode(rgb[i*3+1])+.0722*LensExposure.Decode(rgb[i*3+2]);
    static double Residual(ReadOnlySpan<ushort> rgb,int i,int w)=>
        Y(rgb,i)-.25*(Y(rgb,i-1)+Y(rgb,i+1)+Y(rgb,i-w)+Y(rgb,i+w));
    static double Mad(double[] values)
    {
        double center=Median(values);
        for(int i=0;i<values.Length;i++)values[i]=Math.Abs(values[i]-center);
        return Median(values);
    }
    static BackgroundReading Noise(MasterImage a,MasterImage b,StarReading[] stars,CancellationToken ct)
    {
        var before=MemoryMarshal.Cast<byte,ushort>(a.Rgb16);
        var after=MemoryMarshal.Cast<byte,ushort>(b.Rgb16);
        int w=a.Width,h=a.Height;
        // Use corresponding dark, locally quiet blocks and exclude star apertures.
        // This measures changes of high-frequency output fluctuations, not sensor SNR.
        const int side=12;
        var blocks=new List<(int P,double Variance)>();
        for(int y=0;y+side<=h;y+=side)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=0;x+side<=w;x+=side)
            {
                bool star=false;
                foreach(var s in stars)
                    if(Math.Abs(s.X-x-side*.5)<=Radius+side*.5&&Math.Abs(s.Y-y-side*.5)<=Radius+side*.5)
                    {star=true;break;}
                if(star)continue;
                double sum=0,sum2=0,peak=0;
                int zeros=0;bool clipped=false;
                for(int j=0;j<side;j++)for(int i=0;i<side;i++)
                {
                    int p=(y+j)*w+x+i;
                    for(int c=3*p;c<3*p+3;c++)
                        if(before[c]>=61000||after[c]>=61000)clipped=true;
                    double v=Y(before,p);
                    if(v<=1e-6)zeros++;
                    sum+=v;sum2+=v*v;peak=Math.Max(peak,v);
                }
                double mean=sum/(side*side),variance=Math.Max(0,sum2/(side*side)-mean*mean);
                if(clipped||zeros>side*side/5||mean>.25||mean<=1e-5||peak>.45||
                   Math.Sqrt(variance)>.003+.42*mean||
                   peak-mean>Math.Max(.01,6*Math.Sqrt(variance)))continue;
                blocks.Add((y*w+x,variance));
            }
        }
        int count=Math.Min(256,(blocks.Count+1)/2);
        if(count<3)return default;
        var v0=new double[(side-2)*(side-2)*count];var v1=new double[v0.Length];var gain=new double[v0.Length];
        int k=0;
        foreach(var block in blocks.OrderBy(t=>t.Variance).Take(count))
        {
            ct.ThrowIfCancellationRequested();
            // Include all four pixel phases, including even/even samples.
            for(int y=1;y<side-1;y++)for(int x=1;x<side-1;x++)
            {
                int p=block.P+y*w+x;
                double l=Y(before,p);
                if(l<=1e-6||Y(after,p)<=1e-6)continue;
                v0[k]=Residual(before,p,w);v1[k]=Residual(after,p,w);
                gain[k++]=Math.Log2(Y(after,p)/l);
            }
        }
        if(k<128)return default;
        return new(k,Mad(v0[..k]),Mad(v1[..k]),Median(gain[..k]));
    }
    internal static StarQuality Read(MasterImage aligned,MasterImage chromatic,MasterImage output,CancellationToken ct,
        Framing.Map? map=null,ProofArea area=default)
    {
        ct.ThrowIfCancellationRequested();
        foreach(var image in new[]{aligned,chromatic,output})
            if(image.Width!=aligned.Width||image.Height!=aligned.Height||image.Rgb16.Length!=6L*image.Width*image.Height)
                throw new InvalidDataException("星点检查画幅不一致");
        var stars=StarsIn(aligned,chromatic,ct,map,area,out int unpaired);
        return new(stars,Noise(chromatic,output,stars,ct),unpaired);
    }
}
