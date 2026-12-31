namespace TimeCraft;

// Keep the anchor catalogue fixed. A local affine fit predicts where to search
// even when the wide-angle lens stretches one axis. The mask gets only the
// closest rotation + uniform scale, never shear or a resampled raster.
internal sealed class StarMatcher
{
    readonly record struct Fit(double X,double Y,double A,double B,double C,double D)
    {
        internal (double X,double Y) Map(double x,double y)=>(X+A*x+B*y,Y+C*x+D*y);
        internal Fit Predict(Fit v,int n)=>new(X+n*v.X,Y+n*v.Y,A+n*v.A,B+n*v.B,C+n*v.C,D+n*v.D);
    }
    readonly record struct Pair(int Id,double X,double Y,double U,double V,double Weight);
    readonly TargetBox box;
    readonly Star[] stars;
    readonly int width,height;
    readonly (double X,double Y)[] residual;
    Fit current,velocity;
    int gap;
    bool started;
    internal (double X,double Y)[] Points=>stars.Select(s=>(s.X,s.Y)).ToArray();

    internal StarMatcher(StarField field,TargetBox area)
    {
        box=area;width=field.Width;height=field.Height;
        current=new(box.Cx,box.Cy,1,0,0,1);
        var selected=new List<Star>();
        foreach(var s in field.Stars)
        {
            if(Math.Abs(s.X-box.Cx)>box.Width*.5||Math.Abs(s.Y-box.Cy)>box.Height*.5||
                selected.Any(p=>Sq(p.X-s.X,p.Y-s.Y)<36))continue;
            selected.Add(s);
            if(selected.Count==72)break;
        }
        stars=selected.ToArray();
        if(stars.Length<6)throw new InvalidDataException("请扩大选框，包含至少 6 颗分散的亮星，并避开地景和云层");
        residual=new (double,double)[stars.Length];
    }

    static double Sq(double x,double y)=>x*x+y*y;
    static double Error(Fit f,Pair p)
    {
        var (x,y)=f.Map(p.X,p.Y);
        return Sq(x-p.U,y-p.V);
    }

    // Solve two centred 2x2 systems. Suppress isolated mismatches, hot pixels
    // and transient streaks using residuals from the preceding iteration.
    static Fit? Solve(List<Pair> pairs,Fit seed,double limit)
    {
        double mass=0,x=0,y=0,u=0,v=0,xx=0,xy=0,yy=0,xu=0,xv=0,yu=0,yv=0;
        foreach(var p in pairs)
        {
            double t=1-Error(seed,p)/(limit*limit);
            if(t<=0)continue;
            double w=t*t*p.Weight;
            mass+=w;x+=w*p.X;y+=w*p.Y;u+=w*p.U;v+=w*p.V;
            xx+=w*p.X*p.X;xy+=w*p.X*p.Y;yy+=w*p.Y*p.Y;
            xu+=w*p.X*p.U;xv+=w*p.X*p.V;yu+=w*p.Y*p.U;yv+=w*p.Y*p.V;
        }
        if(mass<1)return null;
        x/=mass;y/=mass;u/=mass;v/=mass;
        xx-=mass*x*x;xy-=mass*x*y;yy-=mass*y*y;
        xu-=mass*x*u;xv-=mass*x*v;yu-=mass*y*u;yv-=mass*y*v;
        double det=xx*yy-xy*xy;
        if(det<16*mass*(xx+yy)||det<=0)return null;
        double a=(xu*yy-yu*xy)/det,b=(yu*xx-xu*xy)/det;
        double c=(xv*yy-yv*xy)/det,d=(yv*xx-xv*xy)/det;
        return new(u-a*x-b*y,v-c*x-d*y,a,b,c,d);
    }

    internal SimilarityHit? Next(StarField field,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(field.Width!=width||field.Height!=height)throw new InvalidDataException("星点跟踪画幅发生变化");
        int elapsed=++gap;
        var predicted=current.Predict(velocity,elapsed);
        var pairs=new List<Pair>();
        var used=new HashSet<int>();
        double search=started?Math.Min(5,2.2+.7*elapsed):6;
        for(int i=0;i<stars.Length;i++)
        {
            if(i%8==0)ct.ThrowIfCancellationRequested();
            var s=stars[i];
            double x=s.X-box.Cx,y=s.Y-box.Cy;
            var (u,v)=predicted.Map(x,y);
            u+=residual[i].X;v+=residual[i].Y;
            int match=-1;
            double best=search*search,second=double.MaxValue;
            for(int k=0;k<field.Stars.Length;k++)
            {
                var p=field.Stars[k];
                if(Math.Abs(p.X-u)>search||Math.Abs(p.Y-v)>search||p.Flux<s.Flux*.16||p.Flux>s.Flux*6)continue;
                double score=Sq(p.X-u,p.Y-v)+.45*Math.Pow(Math.Log(p.Flux/s.Flux),2);
                if(score<best){second=best;best=score;match=k;}
                else if(score<second)second=score;
            }
            if(match<0||second<best*1.4||!used.Add(match))continue;
            var m=field.Stars[match];
            pairs.Add(new(i,x,y,m.X,m.Y,1/(1+Sq(x/box.Width,y/box.Height)*5)));
        }
        int minimum=Math.Max(5,(stars.Length+4)/5);
        if(pairs.Count<minimum)return null;
        var fit=predicted;
        // Grow the residual allowance gradually for non-linear optical distortion.
        double limit=Math.Clamp(1.35+.0005*double.Hypot(current.X-box.Cx,current.Y-box.Cy)*Math.Max(box.Width,box.Height)/25,1.35,4);
        foreach(double gate in new[]{search*2+limit,limit*1.8,limit,limit})
        {
            if(Solve(pairs,fit,gate) is not {} f)return null;
            fit=f;
        }
        var inliers=pairs.Where(p=>Error(fit,p)<limit*limit).ToArray();
        double a=(fit.A+fit.D)/2,b=(fit.C-fit.B)/2,scale=double.Hypot(a,b);
        if(inliers.Length<minimum||fit.A*fit.D-fit.B*fit.C<=0||scale is <.25 or >4||
            Sq(fit.X-predicted.X,fit.Y-predicted.Y)>search*search||
            Sq(fit.A-predicted.A,fit.C-predicted.C)+Sq(fit.B-predicted.B,fit.D-predicted.D)>.035||
            Sq(fit.A-a,fit.C-b)>.09*scale*scale)return null;
        double rms=0;
        foreach(var p in inliers)
        {
            var (x,y)=fit.Map(p.X,p.Y);
            residual[p.Id]=(p.U-x,p.V-y);
            rms+=Sq(fit.X+a*p.X-b*p.Y-p.U,fit.Y+b*p.X+a*p.Y-p.V);
        }
        double blend=started?.32:1;
        double Speed(double next,double last,double old)=>old*(1-blend)+(next-last)*blend/elapsed;
        velocity=new(Speed(fit.X,current.X,velocity.X),Speed(fit.Y,current.Y,velocity.Y),
            Speed(fit.A,current.A,velocity.A),Speed(fit.B,current.B,velocity.B),
            Speed(fit.C,current.C,velocity.C),Speed(fit.D,current.D,velocity.D));
        current=fit;gap=0;started=true;
        return new(fit.X-box.Cx,fit.Y-box.Cy,scale,Math.Atan2(b,a)*180/Math.PI,
            (double)inliers.Length/stars.Length,inliers.Length,Math.Sqrt(rms/inliers.Length));
    }
}
