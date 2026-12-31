using System.Numerics;

namespace TimeCraft;

// Work in display-referred, ungraded samples. Opponent channels separate
// hue differences from a common change in all three channels.
internal sealed class GuidePatch(int width,int height,bool color)
{
    internal float[] Luma {get;}=color?[]:new float[width*height];
    readonly Vector3[] samples=color?new Vector3[width*height]:[];

    internal void Set(int i,float r,float g,float b)
    {
        float y=.2126f*r+.7152f*g+.0722f*b;
        if(color)samples[i]=new(y,r-g,b-g);
        else Luma[i]=y;
    }

    internal byte[] Connected(byte[] brush,int sx,int sy,BrushGuide kind,int strength,CancellationToken ct,byte[]? target=null)
    {
        bool snap=kind==BrushGuide.Building;
        float loose=1-strength*.01f;
        float dy=1/(8+68*loose),dc=1/(5+48*loose);
        float Difference(Vector3 v)
        {
            float l=Math.Abs(v.X)*dy;
            float c=MathF.Sqrt(v.Y*v.Y+v.Z*v.Z)*dc;
            return kind switch{
                BrushGuide.Luminance=>l,BrushGuide.Color=>c,_=>MathF.Sqrt(l*l+c*c)};
        }
        Vector3 Sample(int x,int y)=>samples[Math.Clamp(y,0,height-1)*width+Math.Clamp(x,0,width-1)];
        var filtered=new Vector3[brush.Length];
        for(int y=0;y<height;y++)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=0;x<width;x++)
            {
                int i=y*width+x;
                var p=samples[i];
                // Dampen isolated sensor noise without blurring the boundary.
                Vector3 sum=p*3;
                float count=3;
                for(int v=-1;v<=1;v++)
                for(int u=-1;u<=1;u++)
                {
                    var q=Sample(x+u,y+v);
                    float d=Difference(q-p);
                    float weight=1/(1+16*d*d);
                    sum+=weight*q;count+=weight;
                }
                filtered[i]=sum/count;
            }
        }
        static byte Confidence(float d)
        {
            float t=Math.Clamp((1-d)/.48f,0,1);
            return (byte)MathF.Round(255*t*t*(3-2*t));
        }
        int seed=sy*width+sx;
        var anchor=filtered[seed];
        var confidence=new byte[brush.Length];
        for(int i=0;i<brush.Length;i++)
            if(brush[i]>0)confidence[i]=Confidence(Difference(filtered[i]-anchor)*(snap?.47f:1));
        if(snap&&target!=null)
        {
            // At dusk even a strong visual outline can have a low absolute
            // contrast. Seed the opposite side from the crop perimeter, not
            // from isolated windows inside the building.
            var exterior=new bool[brush.Length];
            var open=new Queue<int>();
            void Mark(int i)
            {
                if(exterior[i]||target[i]>strength*.8f)return;
                exterior[i]=true;open.Enqueue(i);
            }
            for(int x=0;x<width;x++){Mark(x);Mark((height-1)*width+x);}
            for(int y=0;y<height;y++){Mark(y*width);Mark(y*width+width-1);}
            int count=0;
            while(open.TryDequeue(out int i))
            {
                if((++count&2047)==0)ct.ThrowIfCancellationRequested();
                int x=i%width,y=i/width;
                if(x>0)Mark(i-1);
                if(x+1<width)Mark(i+1);
                if(y>0)Mark(i-width);
                if(y+1<height)Mark(i+width);
            }
            // Preserve a thin feature that matches the sampled side even
            // when the previous mask put the feature on the wrong side.
            for(int i=0;i<brush.Length;i++)
            {
                if(!exterior[i]||confidence[i]==0)continue;
                int x=i%width,y=i/width;
                Vector3 sum=default;int n=0;
                for(int v=-4;v<=4;v+=4)
                for(int u=-4;u<=4;u+=4)
                {
                    if(u==0&&v==0||x+u<0||x+u>=width||y+v<0||y+v>=height)continue;
                    int j=i+v*width+u;
                    if(exterior[j]){sum+=filtered[j];n++;}
                }
                if(n==0)continue;
                float contrast=Difference(filtered[i]-sum/n);
                if(contrast<=.23f+strength*.002f||Difference(filtered[i]-anchor)>=.55f*contrast)
                    confidence[i]=0;
            }
        }
        // Stay on the seed side of a coherent architectural edge. A line
        // response averaged along the tangent catches anti-aliased wall edges.
        byte Boundary(int x,int y,int u,int v)
        {
            Vector3 narrow=default,wide=default;
            for(int k=-2;k<=2;k++)
            {
                int a=x+k*v,b=y-k*u;
                narrow+=Sample(a+u,b+v)-Sample(a,b);
                wide+=Sample(a+2*u,b+2*v)-Sample(a-u,b-v);
            }
            float step=Difference(Sample(x+u,y+v)-Sample(x,y));
            // A nearby silhouette can raise the line response on the *same*
            // side of the wall. Require a real step across this pixel pair.
            float line=Math.Max(Difference(narrow)*.4f,Difference(wide)*.28f);
            return Confidence(Math.Max(step*1.25f,Math.Min(step*3.25f,line)));
        }

        // Widest connected path within the actual dab. A weak crossing limits
        // all pixels behind it, even if their color matches the initial sample.
        var reached=new byte[brush.Length];
        if(confidence[seed]==0)return reached;
        var buckets=new Queue<int>?[256];
        void Offer(int i,byte weight)
        {
            if(weight<=reached[i])return;
            reached[i]=weight;
            (buckets[weight]??=new()).Enqueue(i);
        }
        Offer(seed,255);
        int visited=0;
        for(int level=255;level>0;level--)
        {
            if(buckets[level] is not {} queue)continue;
            while(queue.TryDequeue(out int i))
            {
                if((++visited&1023)==0)ct.ThrowIfCancellationRequested();
                if(reached[i]!=level)continue;
                int x=i%width,y=i/width;
                void Visit(int j,int u,int v)
                {
                    byte pass=Math.Min((byte)level,confidence[j]);
                    if(pass<=reached[j])return;
                    if(snap)pass=Math.Min(pass,Boundary(x,y,u,v));
                    Offer(j,pass);
                }
                if(x>0)Visit(i-1,-1,0);
                if(x+1<width)Visit(i+1,1,0);
                if(y>0)Visit(i-width,0,-1);
                if(y+1<height)Visit(i+width,0,1);
            }
        }
        ct.ThrowIfCancellationRequested();
        return reached;
    }
}
