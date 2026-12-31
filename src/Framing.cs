using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TimeCraft;

// All adjustments, masks and tracking remain in the oriented source plane.
// Crop edges are fractions of the upright, straightened, inscribed rectangle.
// Aspect describes the canvas where the crop was drawn. Calculate rotation and
// locked proportions in the actual pixel grid, including a RAW proxy's partial block.
internal sealed partial record Framing(double Aspect,int Turns,double Angle,double Distortion,double Vignette,
    double Left,double Top,double Right,double Bottom)
{
    internal const double Minimum=.025;
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public double LockedRatio {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LensCorrection? Optics {get;init;}
    internal static Framing Full(int width,int height)=>new((double)width/height,0,0,0,0,0,0,1,1);
    internal bool Neutral=>Optics==null&&Turns==0&&Angle==0&&Distortion==0&&Vignette==0&&Left==0&&Top==0&&Right==1&&Bottom==1;
    internal bool Valid=>Optics is not {Valid:false}&&Aspect is >=.00001 and <=100000&&Turns is >=0 and <=3&&Angle is >=-45 and <=45&&
        Distortion is >=-100 and <=100&&Vignette is >=-100 and <=100&&
        Left>=0&&Top>=0&&Right<=1&&Bottom<=1&&Right-Left>=Minimum-1e-9&&Bottom-Top>=Minimum-1e-9&&
        (LockedRatio==0||LockedRatio>0&&Math.Abs(UprightAspect*(Right-Left)/(Bottom-Top)-LockedRatio)<1e-7);
    internal double UprightAspect=>Turns%2==0?Aspect:1/Aspect;
    internal Framing Uncropped()=>this with{Left=0,Top=0,Right=1,Bottom=1,LockedRatio=0};
    double InvertedRatio=>LockedRatio>0?1/LockedRatio:0;
    internal Framing Rotate(bool clockwise)=>clockwise?
        this with{Turns=(Turns+1)%4,Left=1-Bottom,Top=Left,Right=1-Top,Bottom=Right,LockedRatio=InvertedRatio}:
        this with{Turns=(Turns+3)%4,Left=Top,Top=1-Right,Right=Bottom,Bottom=1-Left,LockedRatio=InvertedRatio};
    internal Framing FitRatio(double ratio)
    {
        if(ratio<=0)return this with{LockedRatio=0};
        double r=ratio/UprightAspect;
        double w=Math.Min(1,r),h=Math.Min(1,1/r);
        if(Math.Min(w,h)<Minimum)return this;
        double l=Math.Clamp((Left+Right-w)/2,0,1-w),t=Math.Clamp((Top+Bottom-h)/2,0,1-h);
        return this with{Left=l,Top=t,Right=l+w,Bottom=t+h,LockedRatio=ratio};
    }
    internal (int W,int H) Size(int width,int height)
    {
        var plan=new Map(this,width,height);
        return (plan.W,plan.H);
    }

    // Coordinates refer to pixel centres. Inverse rotation and radial correction
    // are evaluated together, so even a fine rotation is sampled just once.
    internal readonly struct Map
    {
        internal readonly int W,H;
        readonly int w,h;
        internal readonly LensMap? Lens;
        readonly double xx,xy,x0,yx,yy,y0,k,falloff,weight;
        internal readonly bool Exact;
        internal Map(Framing f,int width,int height,int previewEdge=0)
        {
            if(!f.Valid||width<1||height<1)throw new InvalidDataException("裁剪或镜头校正参数无效");
            (w,h)=(width,height);
            double a=(double)w/h;
            double radians=f.Angle*Math.PI/180;
            var (s,c)=Math.SinCos(radians);
            k=f.Distortion*.0024;
            falloff=f.Vignette*.01;
            weight=a*a/(1+a*a);
            // A conservative, monotonic bound covers every point on all four
            // edges, even when the maximum radial shift is between corners.
            double limit=1/(c+Math.Abs(s)*Math.Max(a,1/a));
            double fit=limit;
            if(f.Optics!=null)
            {
                Lens=LensMap.For(f.Optics,k);
                fit=limit/Lens.EdgeBound(weight);
            }
            else if(k>0)
            {
                double low=0,high=limit;
                for(int i=0;i<45;i++)
                {
                    double m=(low+high)*.5;
                    if(m*(1+k*m*m)>limit)high=m;else low=m;
                }
                fit=low;
            }
            var (uw,uh)=f.Turns%2==0?(w,h):(h,w);
            double scale=previewEdge>0?Math.Min(1,previewEdge/(double)Math.Max(w,h)):1;
            double cw=f.Right-f.Left,ch=f.Bottom-f.Top,lx=f.Left,ty=f.Top;
            if(f.LockedRatio>0&&Math.Abs(f.LockedRatio-f.UprightAspect)>1e-10)
            {
                // Keep the fractional zoom and centre. Rebuild the shorter side
                // instead of trimming the long side twice for rounded proxy grids.
                double extent=Math.Max(cw,ch),ratio=f.LockedRatio*uh/uw;
                cw=extent*Math.Min(1,ratio);ch=extent*Math.Min(1,1/ratio);
                lx=Math.Clamp((f.Left+f.Right-cw)*.5,0,1-cw);
                ty=Math.Clamp((f.Top+f.Bottom-ch)*.5,0,1-ch);
            }
            W=Math.Max(1,(int)Math.Round(uw*fit*cw*scale));
            H=Math.Max(1,(int)Math.Round(uh*fit*ch*scale));
            Exact=f.Angle==0&&k==0&&scale==1&&f.Optics?.Geometry!=true;
            double dx=2*fit*cw/W,dy=2*fit*ch/H;
            double l=fit*(2*lx-1)+dx*.5,t=fit*(2*ty-1)+dy*.5;
            if(Exact)
            {
                // A crop or quarter turn is an integer copy, including odd sizes.
                dx=2d/uw;dy=2d/uh;
                l=(Math.Clamp(Math.Round(((1-fit)*.5+lx*fit)*uw),0,uw-W)+.5)*dx-1;
                t=(Math.Clamp(Math.Round(((1-fit)*.5+ty*fit)*uh),0,uh-H)+.5)*dy-1;
            }
            var (cs,sn)=f.Turns switch{0=>(1,0),1=>(0,1),2=>(-1,0),_=>(0,-1)};
            double m00=c*cs-s*sn/a,m01=c*sn+s*cs/a;
            double m10=-s*a*cs-c*sn,m11=-s*a*sn+c*cs;
            (xx,xy,x0)=(m00*dx,m01*dy,m00*l+m01*t);
            (yx,yy,y0)=(m10*dx,m11*dy,m10*l+m11*t);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal (double X,double Y,double Gain) Source(int x,int y)
        {
            var value=Coordinates(x,y);
            return (value.X,value.Y,value.Gain*value.Light);
        }

        // Convert the channel shift at this position to the local output
        // plane. Large radial offsets can move a peak outside the green window.
        internal (int X,int Y) ChannelOffset(int x,int y,int channel)
        {
            var p=Coordinates(x,y);
            var a=Source(x+1,y);var b=Source(x,y+1);
            double ax=a.X-p.X,ay=a.Y-p.Y,bx=b.X-p.X,by=b.Y-p.Y;
            double det=ax*by-ay*bx;
            if(Math.Abs(det)<1e-6)return default;
            double shift=(channel==0?p.Red:p.Blue)-1;
            double dx=(p.X-(w-1)*.5)*shift,dy=(p.Y-(h-1)*.5)*shift;
            return ((int)Math.Round((dx*by-dy*bx)/det),(int)Math.Round((dy*ax-dx*ay)/det));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal (double X,double Y,double Gain,double Red,double Blue,double Light) Coordinates(int x,int y)
        {
            double u=xx*x+xy*y+x0,v=yx*x+yy*y+y0;
            double r2=weight*u*u+(1-weight)*v*v;
            var (factor,red,blue,light)=Lens==null?(1+k*r2,1d,1d,1d):Lens.At(r2);
            double gain=falloff>=0?1+falloff*r2:1/(1-falloff*r2);
            return ((u*factor+1)*(.5*w)-.5,(v*factor+1)*(.5*h)-.5,gain,red,blue,light);
        }
    }

    internal Frame Preview(Frame source,CancellationToken ct=default,bool mask=false,int edge=0)
    {
        ct.ThrowIfCancellationRequested();
        if(Neutral&&(edge<=0||Math.Max(source.Width,source.Height)<=edge))return source;
        var map=new Map(this,source.Width,source.Height,edge);
        var bytes=Warp<byte>(source.Bgra,source.Width,source.Height,4,map,mask,ct);
        var size=Size(source.OriginalWidth,source.OriginalHeight);
        return source with{Width=map.W,Height=map.H,OriginalWidth=size.W,OriginalHeight=size.H,Bgra=bytes};
    }
    internal MasterImage Master(MasterImage image,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(Neutral)return image;
        var map=new Map(this,image.Width,image.Height);
        return new(map.W,map.H,Warp<ushort>(image.Rgb16,image.Width,image.Height,3,map,false,ct));
    }
    internal byte[] Coverage(byte[] alpha,int w,int h,CancellationToken ct)=>
        Warp<byte>(alpha,w,h,1,new(this,w,h),true,ct);

    // Never rebuild a map with TCA turned off for an A/B pair. That would
    // change EdgeBound and compare different stars at both ends of the image.
    internal static MasterImage Region(MasterImage source,Map map,ProofArea area,bool color,bool light,CancellationToken ct)
    {
        if(area.X<0||area.Y<0||area.Width<1||area.Height<1||area.X>map.W-area.Width||area.Y>map.H-area.Height)
            throw new InvalidDataException("原片检查区域越界");
        return new(area.Width,area.Height,Warp<ushort>(source.Rgb16,source.Width,source.Height,3,map,false,ct,
            area.X,area.Y,area.Width,area.Height,color,light));
    }

    // Catmull-Rom, clamped to the four nearest samples to suppress halos on
    // high-contrast ridges and stars. Identical kernels for proxy, RGB16 and matte.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Cubic(float a,float b,float c,float d,float t)=>
        b+.5f*t*((c-a)+t*(2*a-5*b+4*c-d+t*(3*(b-c)+d-a)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Row<T>(ReadOnlySpan<T> src,int row,int l,int x,int r,int rr,float t)
        where T:unmanaged,INumber<T> => Cubic(float.CreateChecked(src[row+l]),float.CreateChecked(src[row+x]),
            float.CreateChecked(src[row+r]),float.CreateChecked(src[row+rr]),t);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Sample<T>(ReadOnlySpan<T> src,int w,int h,int channels,int j,double sx,double sy)
        where T:unmanaged,INumber<T>
    {
        sx=Math.Clamp(sx,0,w-1);sy=Math.Clamp(sy,0,h-1);
        int x=(int)sx,y=(int)sy,stride=w*channels;
        float tx=(float)(sx-x),ty=(float)(sy-y);
        int l=Math.Max(x-1,0)*channels,r=Math.Min(x+1,w-1)*channels,rr=Math.Min(x+2,w-1)*channels;
        int a=Math.Max(y-1,0)*stride,b=y*stride,c=Math.Min(y+1,h-1)*stride,d=Math.Min(y+2,h-1)*stride;
        x*=channels;
        float v=Cubic(Row(src,a+j,l,x,r,rr,tx),Row(src,b+j,l,x,r,rr,tx),
            Row(src,c+j,l,x,r,rr,tx),Row(src,d+j,l,x,r,rr,tx),ty);
        float v1=float.CreateChecked(src[b+x+j]),v2=float.CreateChecked(src[b+r+j]);
        float v3=float.CreateChecked(src[c+x+j]),v4=float.CreateChecked(src[c+r+j]);
        return Math.Clamp(v,Math.Min(Math.Min(v1,v2),Math.Min(v3,v4)),Math.Max(Math.Max(v1,v2),Math.Max(v3,v4)));
    }

    static byte[] Warp<T>(byte[] data,int w,int h,int channels,Map map,bool mask,CancellationToken ct,
        int left=0,int top=0,int width=0,int height=0,bool useColor=true,bool useLight=true)
        where T:unmanaged,IBinaryInteger<T>,IMinMaxValue<T>
    {
        ct.ThrowIfCancellationRequested();
        int bytes=Unsafe.SizeOf<T>();
        if(data.LongLength!=(long)w*h*channels*bytes)throw new InvalidDataException("取景源像素尺寸不符");
        if(width==0)width=map.W;
        if(height==0)height=map.H;
        var result=GC.AllocateUninitializedArray<byte>(checked(width*height*channels*bytes));
        int n=Math.Min(channels,3),stride=w*channels;
        bool separate=!mask&&useColor&&map.Lens?.Separate==true;
        double cx=(w-1)*.5,cy=(h-1)*.5;
        float max=float.CreateChecked(T.MaxValue);
        Parallel.For(0,height,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=6},iy=>{
            ReadOnlySpan<T> src=MemoryMarshal.Cast<byte,T>(data);
            var dst=MemoryMarshal.Cast<byte,T>(result).Slice(iy*width*channels,width*channels);
            Span<float> values=stackalloc float[3];
            for(int ix=0,p=0;ix<width;ix++,p+=channels)
            {
                var (sx,sy,brightness,red,blue,light)=map.Coordinates(ix+left,iy+top);
                if(!useLight)light=1;
                float gain=mask||!useLight?1:(float)brightness;
                if(channels==4)dst[p+3]=T.MaxValue;
                if(map.Exact&&!separate&&(mask||light==1))
                {
                    int from=(int)Math.Round(sy)*stride+(int)Math.Round(sx)*channels;
                    for(int j=0;j<n;j++)dst[p+j]=gain==1?src[from+j]:
                        T.CreateSaturating(float.CreateChecked(src[from+j])*gain+.5f);
                    continue;
                }
                for(int j=0;j<n;j++)
                {
                    // BGRA8 and RGB16 have opposite channel orders. Masks stay
                    // on the green reference plane, including overlay colours.
                    double factor=!separate||j==1?1:j==(channels==4?2:0)?red:blue;
                    values[j]=map.Exact&&factor==1?
                        float.CreateChecked(src[(int)Math.Round(sy)*stride+(int)Math.Round(sx)*channels+j]):
                        Sample(src,w,h,channels,j,cx+(sx-cx)*factor,cy+(sy-cy)*factor);
                }
                if(!mask&&light!=1)LensExposure.Correct(values,max,(float)light);
                for(int j=0;j<n;j++)dst[p+j]=T.CreateTruncating(Math.Min(max,values[j]*gain+.5f));
            }
        });
        return result;
    }
}
