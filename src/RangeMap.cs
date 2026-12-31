namespace TimeCraft;

// Position of the neutral image's centre after composing all range edits.
internal sealed record RangeMap(double X=.5,double Y=.5,double Scale=1,double Degrees=0)
{
    internal bool Valid=>X is >=-8 and <=9&&Y is >=-8 and <=9&&Scale is >=.01 and <=100&&Degrees is >=-180 and <=180;
    internal RangeMap Then(MaskTransform next,int width,int height)
    {
        double u=(X-next.X)*width,v=(Y-next.Y)*height;
        var (s,c)=Math.SinCos(next.Degrees*Math.PI/180);
        var result=new RangeMap(next.X+next.Dx+(c*u-s*v)*next.Scale/width,
            next.Y+next.Dy+(s*u+c*v)*next.Scale/height,
            Scale*next.Scale,Math.IEEERemainder(Degrees+next.Degrees,360));
        if(!result.Valid)throw new InvalidDataException("范围蒙版变换超限，请减小幅度");
        return result;
    }
    internal (double X,double Y) Source(double x,double y,int w,int h)
    {
        var (s,c)=Math.SinCos(Degrees*Math.PI/180);
        double u=(x-X)*w/Scale,v=(y-Y)*h/Scale;
        return (.5+(u*c+v*s)/w,.5+(v*c-u*s)/h);
    }
}
