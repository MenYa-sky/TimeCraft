namespace TimeCraft;

// Three editable five-knot RGB curves. A robust, regularized fit suppresses
// edge misregistration and keeps unobserved colours close to identity.
internal static partial class ColorProof
{
    internal sealed record CurveSuggestion(GradePoint Point,double Before,double After);
    internal static CurveSuggestion? FitCurves(ColorProofResult proof,CancellationToken ct)
    {
        if(proof is not {Current:{} current,Reference:{} reference,Metrics:{} metrics}||metrics.DeltaE76.Median<1.2)
            return null;
        var sample=new int[3,256,256];
        int count=0;
        for(int y=0;y<current.Height;y++)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=0;x<current.Width;x++)
            {
                // Keep alternating blocks completely out of the fit.
                if(((x/32+y/32)&1)!=0)continue;
                int i=4*(x+y*current.Width);
                if(current.Bgra[i+3]!=255||reference.Bgra[i+3]!=255)continue;
                for(int c=0;c<3;c++)
                {
                    byte a=current.Bgra[i+2-c],b=reference.Bgra[i+2-c];
                    if(a is >1 and <254 && b is >1 and <254)sample[c,a,b]++;
                }
                count++;
            }
        }
        if(count<2500)return null;
        var point=GradePoint.Neutral;
        for(int c=0;c<3;c++)
        {
            double[] knots=[0,.25,.5,.75,1];
            for(int pass=0;pass<4;pass++)
            {
                ct.ThrowIfCancellationRequested();
                var normal=new double[5,6];
                for(int j=0;j<5;j++)
                {
                    normal[j,j]=count*(j is 0 or 4 ? .018:.004);
                    normal[j,5]=normal[j,j]*.25*j;
                }
                for(int a=2;a<254;a++)
                {
                    double u=a*4d/255;
                    int j=(int)u;
                    double v=u-j,h=1-v,estimate=knots[j]*h+knots[j+1]*v;
                    for(int b=2;b<254;b++)
                    {
                        if(sample[c,a,b]==0)continue;
                        double value=b/255d;
                        double weight=sample[c,a,b]/Math.Max(1,Math.Abs(value-estimate)/(pass==0 ? .15:.035));
                        normal[j,j]+=weight*h*h;
                        normal[j+1,j+1]+=weight*v*v;
                        normal[j,j+1]+=weight*h*v;
                        normal[j+1,j]+=weight*v*h;
                        normal[j,5]+=weight*h*value;
                        normal[j+1,5]+=weight*v*value;
                    }
                }
                for(int j=1;j<5;j++)
                {
                    double mult=normal[j,j-1]/normal[j-1,j-1];
                    normal[j,j]-=mult*normal[j-1,j];
                    normal[j,5]-=mult*normal[j-1,5];
                }
                for(int j=4;j>=0;j--)
                {
                    double estimate=(normal[j,5]-(j<4?knots[j+1]*normal[j,j+1]:0))/normal[j,j];
                    double limit=j is 0 or 4 ? .045:.18;
                    knots[j]=Math.Clamp(estimate,Math.Max(0,.25*j-limit),Math.Min(1,.25*j+limit));
                    if(j<4)knots[j]=Math.Min(knots[j],knots[j+1]-.06);
                }
            }
            for(int j=0;j<5;j++)point.Curves[(c+1)*5+j]=(float)knots[j];
        }
        if(!point.Valid)return null;
        var adjusted=RenderCurves(current,point,ct);
        var before=new Histogram(0,400);
        var after=new Histogram(0,400);
        for(int y=0;y<current.Height;y+=2)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=0;x<current.Width;x+=2)
            {
                if(((x/32+y/32)&1)==0||current.Bgra[4*(x+y*current.Width)+3]!=255)continue;
                var target=ToLab(Sample(reference,x,y));
                double Error(Frame image)
                {
                    var q=ToLab(Sample(image,x,y));
                    double dl=q.L-target.L,da=q.A-target.A,db=q.B-target.B;
                    return Math.Sqrt(dl*dl+da*da+db*db);
                }
                before.Add(Error(current));after.Add(Error(adjusted));
            }
        }
        if(before.Count<500||after.At(.5)+.3>=before.At(.5)||after.At(.95)>before.At(.95)+.5)return null;
        return new(point,before.At(.5),after.At(.5));
    }

    internal static Frame RenderCurves(Frame input,GradePoint point,CancellationToken ct)
    {
        PhotoAdjustment[] items=[new(0,0,point),new(1,0,GradePoint.Neutral),new(2,0,GradePoint.Neutral)];
        return PhotoPixels.Preview(input,items,new SkyMask(8,8,new byte[64],false,false,false),ct);
    }
}
