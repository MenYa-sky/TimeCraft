using System.Security.Cryptography;

namespace TimeCraft;

// Local components are stored in picture coordinates, never in window pixels.
internal sealed record PhotoPart(int Op,int Kind,GradePoint Shape,float Radius,float[] Path,PhotoSelection? Selection=null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RangeMap? Mapping {get;init;}
    internal PhotoPart Copy()=>this with{Shape=Shape.Copy(),Path=Path.ToArray()};
    internal bool Valid=>(Mapping==null||Kind is 4 or 5&&Mapping.Valid)&&Op is >=1 and <=3 && Kind is >=1 and <=6 && Shape?.Valid==true &&
        (Kind>=4?Selection?.Valid==true:Selection==null) && Path!=null && (Kind is 3 or 6
            ? Radius is >=.0001f and <=.5f && Path.Length>=2 && Path.Length%2==0 && Path.All(v=>v is >=0 and <=1)
            : Radius==0 && Path.Length==0);

    internal static float[] Pack(PhotoAdjustment[] items,int width=0,int height=0)
    {
        long edgeBytes=0;
        var values=new List<float>();
        for(int i=3;i<items.Length;i++)
        {
            foreach(var part in items[i].Parts??[])
            {
                if(part.Kind==6&&width>0&&height>0)
                {
                    float radius=part.Radius*Math.Min(width,height);
                    int Extent(int axis,int size)
                    {
                        float low=size,high=0;
                        for(int j=axis;j<part.Path.Length;j+=2)
                        {
                            float v=part.Path[j]*size;
                            low=Math.Min(low,v);high=Math.Max(high,v);
                        }
                        return Math.Min(size,(int)Math.Ceiling(high+radius))-Math.Clamp((int)(low-radius),0,size-1);
                    }
                    edgeBytes+=((long)Extent(0,width)*Extent(1,height)+63)/64*8;
                    if(edgeBytes>512L*1024*1024)
                        throw new InvalidDataException("边缘画笔的选区占用超过 512 MiB，请缩短跨图笔迹或移除部分边缘画笔");
                }
                var p=part.Shape;
                if(part.Selection is {} s)
                {
                    var c=s.Color;
                    if(part.Kind==4)values.AddRange([i,part.Op,part.Mapping==null?4:8,s.Low,s.High,0,0,0,s.Soft,p.Opacity,0]);
                    else if(part.Kind==5)values.AddRange([i,part.Op,part.Mapping==null?5:9,c.R,c.G,c.B,s.Tolerance,0,s.Soft,p.Opacity,0]);
                    else values.AddRange([i,part.Op,6,c.R,c.G,part.Radius,c.B,s.Tolerance,p.Feather,p.Opacity,part.Path.Length/2]);
                }
                else values.AddRange([i,part.Op,part.Kind,p.X,p.Y,part.Kind==3?part.Radius:p.RadiusX,
                    p.RadiusY,p.Angle,p.Feather,p.Opacity,part.Path.Length/2]);
                values.AddRange(part.Path);
                if(part.Mapping is {} map)values.AddRange([(float)map.X,(float)map.Y,(float)map.Scale,(float)map.Degrees]);
            }
            if(items[i].Inverted)values.AddRange([i,1,7,0,0,0,0,0,0,1,0]);
        }
        return values.ToArray();
    }
}

// A manual skyline belongs to one photograph. The neutral preview fingerprint
// permits a moved file to match without storing its path in a shared recipe.
internal sealed record PhotoBoundary(int Width,int Height,string Identity,byte[] Bits)
{
    internal bool Valid=>Width is >0 and <=1280 && Height is >0 and <=1280 &&
        Bits?.Length==(Width*Height+7)/8 && Identity is {Length:64} && Identity.All(Uri.IsHexDigit);

    internal static string Identify(Frame frame)=>Convert.ToHexString(SHA256.HashData(frame.Bgra));

    internal static PhotoBoundary Save(SkyMask matte,string identity)
    {
        byte[] bits=new byte[(matte.Sky.Length+7)/8];
        for(int i=0;i<matte.Sky.Length;i++)
            if(matte.Sky[i]!=0)bits[i/8]|=(byte)(1<<(i%8));
        return new(matte.Width,matte.Height,identity,bits);
    }

    internal SkyMask? Restore(SkyMask auto,string identity)
    {
        if(!Valid||Width!=auto.Width||Height!=auto.Height||identity!=Identity)return null;
        var pixels=new byte[Width*Height];
        for(int i=0;i<pixels.Length;i++)pixels[i]=(Bits[i/8]&(1<<(i%8)))!=0?(byte)255:(byte)0;
        return auto.Edit(pixels);
    }

    // The last segment wins if the pen doubles back. Only columns touched
    // by a hand-drawn boundary are replaced. Paint is local to a circular tip.
    internal static SkyMask Correct(SkyMask mask,float[] path,int tool,float radius)
    {
        int w=mask.Width,h=mask.Height;
        var sky=mask.Sky.ToArray();
        int r=Math.Max(1,(int)Math.Round(radius*Math.Min(w,h)));
        int px=0,py=0;
        for(int i=0;i<path.Length;i+=2)
        {
            int x=Math.Clamp((int)(path[i]*w),0,w-1),y=Math.Clamp((int)(path[i+1]*h),0,h-1);
            if(i==0){px=x;py=y;}
            int steps=Math.Max(1,tool==3?Math.Abs(x-px):Math.Max(Math.Abs(x-px),Math.Abs(y-py)));
            for(int j=1;j<=steps;j++)
            {
                int cx=px+(x-px)*j/steps,cy=py+(y-py)*j/steps;
                if(tool==3)
                {
                    for(int row=0;row<h;row++)sky[row*w+cx]=row<cy?(byte)255:(byte)0;
                    continue;
                }
                for(int row=Math.Max(0,cy-r);row<=Math.Min(h-1,cy+r);row++)
                {
                    int span=(int)Math.Sqrt(r*r-(row-cy)*(row-cy));
                    int start=Math.Max(0,cx-span),end=Math.Min(w,cx+span+1);
                    sky.AsSpan(row*w+start,end-start).Fill(tool==1?(byte)255:(byte)0);
                }
            }
            px=x;py=y;
        }
        return mask.Edit(sky);
    }
}
