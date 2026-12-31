using System.Runtime.CompilerServices;

namespace TimeCraft;

// A resolved profile contains no paths, library indices, or mutable calibration
// tables. A project or a queued render can use it without the original XML.
internal sealed record LensPolynomial(double Constant,double Linear,double Square,double Cube,double Fourth)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double At(double r)=>Constant+r*(Linear+r*(Square+r*(Cube+r*Fourth)));
    internal static LensPolynomial Mix(LensPolynomial a,LensPolynomial b,double t)=>
        new(a.Constant+(b.Constant-a.Constant)*t,a.Linear+(b.Linear-a.Linear)*t,
            a.Square+(b.Square-a.Square)*t,a.Cube+(b.Cube-a.Cube)*t,a.Fourth+(b.Fourth-a.Fourth)*t);
    internal bool Safe(double radius,bool color)
    {
        if(!(Math.Abs(Constant)<=2&&Math.Abs(Linear)<=4&&Math.Abs(Square)<=4&&
             Math.Abs(Cube)<=4&&Math.Abs(Fourth)<=4))return false;
        double previous=-1;
        for(int i=0;i<=128;i++)
        {
            double r=radius*i/128,factor=At(r);
            if((color?factor is <.98 or >1.02:factor is <.5 or >1.6)||r*factor<=previous)return false;
            previous=r*factor;
        }
        return true;
    }
}

internal sealed record LensColor(LensPolynomial Red,LensPolynomial Blue);
internal sealed record LensLight(double K1,double K2,double K3)
{
    internal double Transmission(double r2)=>1+r2*(K1+r2*(K2+r2*K3));
    internal bool Safe(double scale)
    {
        if(!(Math.Abs(K1)<=16&&Math.Abs(K2)<=16&&Math.Abs(K3)<=16))return false;
        for(int i=0;i<=128;i++)
            if(Transmission(scale*scale*i/128) is <.02 or >1.2)return false;
        return true;
    }
}

internal sealed record LensProfile(string Name,string Mount,double Focal,double Aperture,double CameraCrop,
    double CalibrationCrop,double Aspect,LensPolynomial? Geometry,LensColor? Color,LensLight? Light)
{
    // Lensfun v1: PTLens and TCA use half the short edge as their radius
    // unit. PA vignetting uses half the diagonal, in the distorted frame.
    internal double Scale=>CalibrationCrop/CameraCrop;
    internal double Radius=>Scale*Math.Sqrt(1+Aspect*Aspect);
    internal bool Valid=>Name is {Length:>0 and <=220}&&!Name.Any(char.IsControl)&&
        Mount is {Length:>0 and <=90}&&!Mount.Any(char.IsControl)&&
        Focal is >=.1 and <=3000&&Aperture is >=0 and <=256&&CameraCrop is >=.1 and <=30&&
        CalibrationCrop is >=.1 and <=30&&Scale<=1.06&&Aspect is >=1 and <=2.5&&
        (Geometry!=null||Color!=null||Light!=null)&&(Geometry?.Safe(Radius,false)??true)&&
        (Color==null||Color.Red?.Safe(Radius,true)==true&&Color.Blue?.Safe(Radius,true)==true)&&
        (Light==null||Aperture>0&&Light.Safe(Scale));
}

internal sealed record LensCorrection(LensProfile? Profile,bool Geometry,bool Color,int Shading,double Red,double Blue)
{
    public bool ProtectShadows {get;init;}=true;
    internal bool Valid=>(Profile==null||Profile.Valid)&&(!Geometry||Profile?.Geometry!=null)&&
        (!Color||Profile?.Color!=null)&&Shading is >=0 and <=100&&(Shading==0||Profile?.Light!=null)&&
        Red is >=-3 and <=3&&Blue is >=-3 and <=3&&(Profile!=null||Red!=0||Blue!=0);
    internal bool Separate=>Color||Red!=0||Blue!=0;
    internal static LensCorrection From(LensProfile p)=>new(p,p.Geometry!=null,p.Color!=null,p.Light==null?0:100,0,0);
}

// A one-dimensional radial table avoids three full-frame maps on 45 MP RAWs.
// Coordinates, including sub-pixel channel offsets, are normalised to the
// diagonal so proxy, proof, TIFF and video share one transfer function.
internal sealed class LensMap
{
    const int Steps=4096;
    readonly record struct Sample(double Green,double Red,double Blue,double Gain);
    readonly Sample[] table=new Sample[Steps+1];
    internal readonly bool Separate,Shading;
    sealed class Entry
    {
        internal double Manual;
        internal LensMap? Map;
    }
    static readonly ConditionalWeakTable<LensCorrection,Entry> cache=new();
    internal static LensMap For(LensCorrection optics,double manual)
    {
        var entry=cache.GetOrCreateValue(optics);
        lock(entry)
        {
            if(entry.Map==null||manual!=entry.Manual)
            {
                entry.Map=new(optics,manual);entry.Manual=manual;
            }
            return entry.Map;
        }
    }
    LensMap(LensCorrection optics,double manual)
    {
        Separate=optics.Separate;Shading=optics.Shading>0;
        var p=optics.Profile;
        var distortion=optics.Geometry?p!.Geometry:null;
        var color=optics.Color?p!.Color:null;
        double radius=p?.Radius??1,scale=p?.Scale??1;
        for(int i=0;i<=Steps;i++)
        {
            double r=(double)i/Steps;
            double g=distortion?.At(r*radius)??1;
            // Apply the residual adjustment at the radius produced by the
            // calibration. Multiplying both curves at r can fold the corners.
            g*=1+manual*Math.Min(1,r*r*g*g);
            double sensor=Math.Min(1,r*g);
            double red=(color?.Red.At(sensor*radius)??1)+optics.Red*.001;
            double blue=(color?.Blue.At(sensor*radius)??1)+optics.Blue*.001;
            double gain=1;
            if(Shading)
            {
                double s=sensor*scale;
                double transmission=p!.Light!.Transmission(s*s);
                // Interpolate in EV. The optional two-stop limit protects dark corners.
                double correction=1/transmission;
                if(optics.ProtectShadows)correction=Math.Min(4,correction);
                gain=Math.Pow(correction,optics.Shading*.01);
            }
            table[i]=new(g,red,blue,gain);
        }
    }
    internal double EdgeBound(double weight)
    {
        // The centre can be magnified without exceeding either edge. For
        // each radial interval, first bound the furthest possible coordinate
        // on the shorter axis. Take maxima over both interpolation endpoints.
        double shortSide=Math.Sqrt(Math.Min(weight,1-weight)),bound=1;
        var a=table[0];
        for(int i=1;i<=Steps;i++)
        {
            var b=table[i];
            double channel=Math.Max(1,Math.Max(Math.Max(a.Red,b.Red),Math.Max(a.Blue,b.Blue)));
            double factor=Math.Max(a.Green,b.Green)*channel;
            if(factor>bound&&i*factor>=shortSide*Steps)bound=factor;
            a=b;
        }
        return bound;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal (double G,double R,double B,double Gain) At(double r2)
    {
        double u=Math.Min(1,Math.Sqrt(r2))*Steps;
        int index=Math.Min(Steps-1,(int)u);
        double t=u-index;
        ref readonly var a=ref table[index];
        ref readonly var b=ref table[index+1];
        return (a.Green+(b.Green-a.Green)*t,a.Red+(b.Red-a.Red)*t,a.Blue+(b.Blue-a.Blue)*t,a.Gain+(b.Gain-a.Gain)*t);
    }
}

// The framing stage receives display-referred sRGB. Apply the lens
// transmission in linear light, with a common highlight roll-off for RGB.
internal static class LensExposure
{
    static readonly float[] linear=Enumerable.Range(0,65536).Select(i=>{
        double v=i/65535d;
        return (float)(v<=.04045?v/12.92:Math.Pow((v+.055)/1.055,2.4));
    }).ToArray();
    static readonly float[] encoded=Enumerable.Range(0,262145).Select(i=>{
        double v=i/262144d;
        return (float)(v<=.0031308?v*12.92:1.055*Math.Pow(v,1/2.4)-.055);
    }).ToArray();
    internal static float Decode(ushort code)=>linear[code];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Correct(Span<float> rgb,float max,float gain)
    {
        float peak=0,scale=65535/max;
        for(int j=0;j<3;j++)
        {
            float v=linear[(int)(rgb[j]*scale+.5f)];
            rgb[j]=v;peak=Math.Max(peak,v);
        }
        gain=SafeGain(peak,gain);
        for(int j=0;j<3;j++)
            rgb[j]=encoded[Math.Min(262144,(int)(rgb[j]*gain*262144+.5f))]*max;
    }
    internal static float SafeGain(float peak,float gain)
    {
        // Preserve coloured highlights instead of clipping the channels separately.
        if(gain>1&&peak*gain>.85f&&peak<1)
        {
            float lifted=peak*gain;
            float knee=.85f+.15f*(lifted-.85f)/(lifted-.7f);
            gain=Math.Max(1,knee/peak);
        }
        else if(gain>1&&peak>=1)gain=1;
        return gain;
    }
}
