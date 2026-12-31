using System.Text.Json.Serialization;

namespace TimeCraft;

// Normalized coordinates, column vectors. Each matrix is divided by its
// bottom-right element before interpolation or storage.
internal readonly record struct SkyMap(
    [property:JsonRequired] double A,[property:JsonRequired] double B,[property:JsonRequired] double C,
    [property:JsonRequired] double D,[property:JsonRequired] double E,[property:JsonRequired] double F,
    [property:JsonRequired] double G,[property:JsonRequired] double H)
{
    internal static SkyMap Identity=>new(1,0,0,0,1,0,0,0);
    internal double Det=>A*(E-F*H)-B*(D-F*G)+C*(D*H-E*G);
    internal bool Valid=>Det is >1e-16 and <1e16&&1+Math.Min(0,G)+Math.Min(0,H)>.005&&
        Math.Max(Math.Abs(G),Math.Abs(H))<32&&Math.Abs(C)<1e9&&Math.Abs(F)<1e9&&
        Math.Max(Math.Abs(A)+Math.Abs(B),Math.Abs(D)+Math.Abs(E))<1e9;

    internal (double X,double Y) Project(double x,double y)
    {
        double w=1+G*x+H*y;
        return ((A*x+B*y+C)/w,(D*x+E*y+F)/w);
    }
    internal (double X,double Y) Pixel(double x,double y,int width,int height)
    {
        var p=Project(x/width,y/height);
        return (p.X*width,p.Y*height);
    }
    internal SkyMap Inverse()
    {
        double z=A*E-B*D;
        return new((E-F*H)/z,(C*H-B)/z,(B*F-C*E)/z,(F*G-D)/z,
            (A-C*G)/z,(C*D-A*F)/z,(D*H-E*G)/z,(B*G-A*H)/z);
    }
    internal SkyMap Then(SkyMap n)
    {
        if(n==Identity)return this;
        if(this==Identity)return n;
        double z=n.G*C+n.H*F+1;
        return new((n.A*A+n.B*D+n.C*G)/z,(n.A*B+n.B*E+n.C*H)/z,(n.A*C+n.B*F+n.C)/z,
            (n.D*A+n.E*D+n.F*G)/z,(n.D*B+n.E*E+n.F*H)/z,(n.D*C+n.E*F+n.F)/z,
            (n.G*A+n.H*D+G)/z,(n.G*B+n.H*E+H)/z);
    }

    internal static SkyMap CenterMix(SkyMap a,SkyMap b,double t)
    {
        double l=(1-t)/(1+.5*(a.G+a.H)),r=t/(1+.5*(b.G+b.H));
        return Mix(a,b,r/(l+r));
    }
    internal static SkyMap Mix(SkyMap a,SkyMap b,double t)
    {
        double L(double x,double y)=>x+t*(y-x);
        return new(L(a.A,b.A),L(a.B,b.B),L(a.C,b.C),L(a.D,b.D),L(a.E,b.E),L(a.F,b.F),L(a.G,b.G),L(a.H,b.H));
    }
    internal float[] Floats()=>[(float)A,(float)B,(float)C,(float)D,(float)E,(float)F,(float)G,(float)H];
}
