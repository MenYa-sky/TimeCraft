namespace TimeCraft;

// Measurements are in preview pixels. Use the transient component, not the
// apparent colour or brightness of every star under the Hough segment.
internal sealed record SurveyTrace(int Length,int Peak,int Coverage,int Edge,int Flat,int Width10,
    int Flashes,int Red,int Extension,bool Clipped,int PreviewWidth,int PreviewHeight,int StrongerEnd)
{
    internal bool Valid=>Length is >=1 and <=200000&&Peak is >=0 and <=255&&Coverage is >=0 and <=100&&
        Edge is >=0 and <=100&&Flat is >=0 and <=100&&Width10 is >=0 and <=50&&
        Flashes>=0&&Flashes<=Length&&Red is >=0 and <=100&&Extension is >=0 and <=100&&
        PreviewWidth is >=120 and <=100000&&PreviewHeight is >=96 and <=100000&&StrongerEnd>=Edge&&StrongerEnd<=100;

    internal static SurveyTrace Measure(MeteorTrail t,byte[] previous,byte[] current,byte[] next,
        byte[] beforeBgra,byte[] bgra,byte[] afterBgra,int w,int h,bool nikon)
    {
        double X(float u)=>nikon?(u*8280d-12)*w/8256-.5:u*w-.5;
        double Y(float v)=>nikon?(v*5512d-4)*h/5504-.5:v*h-.5;
        double x=X(t.X1),y=Y(t.Y1),dx=X(t.X2)-x,dy=Y(t.Y2)-y;
        double length=Math.Sqrt(dx*dx+dy*dy);
        dx/=length;dy/=length;
        // MeteorScan pads the detected endpoints by five pixels on each side.
        int n=Math.Max(1,(int)Math.Round(length)-9);
        var values=new int[n];
        int peak=0,wide=0,lit=0,red=0;
        int Offset(double u,int v)
        {
            int px=(int)Math.Round(x+u*dx-v*dy),py=(int)Math.Round(y+u*dy+v*dx);
            return (uint)px<w&&(uint)py<h?py*w+px:-1;
        }
        for(int j=0;j<n;j++)
        {
            int high=0,at=-1;
            for(int side=-2;side<=2;side++)
            {
                int p=Offset(j+5,side);
                if(p<0)continue;
                int val=current[p]-Math.Max(previous[p],next[p]);
                if(val>=15)wide++;
                if(val>high){high=val;at=p;}
            }
            if(high>=15)
            {
                lit++;
                // Do not mistake static red ground lighting under a neutral
                // moving source for the source's own navigation light.
                int Rise(int channel)
                {
                    int k=4*at+channel;
                    return Math.Max(0,bgra[k]-Math.Max(beforeBgra[k],afterBgra[k]));
                }
                if(Rise(2)-Math.Max(Rise(0),Rise(1))>=36)red++;
            }
            values[j]=high;
        }
        var smooth=new int[n];
        for(int j=0;j<n;j++)
        {
            smooth[j]=(values[Math.Max(0,j-1)]+values[j]+values[Math.Min(n-1,j+1)])/3;
            peak=Math.Max(peak,smooth[j]);
        }
        int ends=Math.Max(1,n/6);
        double left=smooth.Take(ends).Average(),right=smooth.TakeLast(ends).Average();
        double edge=(left+right)*.5;
        int flashes=0,last=-5;
        // Count bright spikes separated by a real drop on BOTH sides.
        for(int j=2;j+2<n;j++)
        {
            if(values[j]<52||values[j]<values[j-1]||values[j]<=values[j+1]||j-last<4)continue;
            int low=Math.Max(Math.Min(values[j-2],values[j-1]),Math.Min(values[j+1],values[j+2]));
            if(values[j]-low<Math.Max(28,values[j]*.36))continue;
            last=j;flashes++;
        }
        // A faint adjacent continuation can be real even if it failed to win
        // that exposure's line search. Test both sides, regardless of orientation.
        int Continuation(byte[] adjacent,int sign)
        {
            int hits=0,count=0;
            for(int j=0;j<Math.Clamp(n/2,16,42);j++)
            {
                int value=0;
                double u=sign<0?-j:length+j;
                if(Offset(u,0)<0)break;
                for(int side=-3;side<=3;side++)
                {
                    int p=Offset(u,side);
                    if(p>=0)value=Math.Max(value,adjacent[p]-current[p]);
                }
                if(value>=12)hits++;
                count++;
            }
            return count>=12?hits*100/count:0;
        }
        int outside=Math.Max(Math.Max(Continuation(previous,-1),Continuation(next,-1)),
            Math.Max(Continuation(previous,1),Continuation(next,1)));
        bool clipped=Offset(-3,0)<0||Offset(length+3,0)<0;
        return new(n,peak,lit*100/n,(int)Math.Round(100*edge/Math.Max(1,peak)),
            smooth.Count(v=>v>=.65*peak)*100/n,wide*10/n,flashes,red*100/Math.Max(1,lit),outside,clipped,w,h,
            (int)Math.Round(100*Math.Max(left,right)/Math.Max(1,peak)));
    }
}
