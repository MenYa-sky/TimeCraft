namespace TimeCraft;

// Division model in image-width units. Virtual coordinates may lie outside the image.
internal static class SkyLens
{
    internal static (double X,double Y) Rectify(double x,double y,double k,double aspect)
    {
        if(k==0)return (x,y);
        x-=.5;y-=.5;
        double d=1+k*(x*x+y*y/(aspect*aspect));
        return d<=.001?(double.NaN,double.NaN):(.5+x/d,.5+y/d);
    }
    internal static (double X,double Y) Project(SkyMap map,double x,double y,double k,double aspect)
    {
        if(k==0)return map.Project(x,y);
        var p=Rectify(x,y,k,aspect);
        if(!(1+map.G*p.X+map.H*p.Y>.001))return (double.NaN,double.NaN);
        var q=map.Project(p.X,p.Y);
        double u=q.X-.5,v=q.Y-.5;
        double f=2/(1+Math.Sqrt(1-4*k*(u*u+v*v/(aspect*aspect))));
        return (.5+u*f,.5+v*f);
    }

    internal static SkyPair[] Pairs(SkyPair[] pairs,int w,int h,double k)
    {
        if(k==0)return pairs;
        double aspect=(double)w/h;
        return pairs.Select(p=>{
            var a=Rectify(p.X/w,p.Y/h,k,aspect);var b=Rectify(p.U/w,p.V/h,k,aspect);
            return new SkyPair(a.X*w,a.Y*h,b.X*w,b.Y*h,p.Region);
        }).ToArray();
    }

    internal static double Estimate(SkyPair[] pairs,int w,int h,CancellationToken ct)
    {
        if(pairs.Length<36)return 0;
        double aspect=(double)w/h;
        if(aspect is <.5 or >3)return 0;
        double Cost(double k)
        {
            var fit=SkyFit.Solve(Pairs(pairs,w,h,k),w,h,ct,k!=0);
            if(fit==null)return double.PositiveInfinity;
            var d=pairs.Select(p=>{
                var q=Project(fit.Map,p.X/w,p.Y/h,k,aspect);
                double error=double.Hypot(q.X*w-p.U,q.Y*h-p.V);
                return double.IsFinite(error)?error:double.PositiveInfinity;
            }).Order().ToArray();
            return d[d.Length/2]+d[d.Length*4/5]*.6;
        }
        double straight=Cost(0),best=straight,lens=0;
        double bound=Math.Min(2.6,3.8/(1+1/(aspect*aspect)));
        void Try(double k)
        {
            if(k>=0||k< -bound)return;
            double error=Cost(k);
            if(error<best){best=error;lens=k;}
        }
        for(int i=1;i<=13;i++)Try(-.2*i);
        double center=lens;
        for(int i=-3;i<=3;i++)Try(center+.05*i);
        return best+.04<straight*.93?lens:0;
    }
}
