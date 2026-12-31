using System.Runtime.InteropServices;

namespace TimeCraft;

internal enum LensComparison { Aligned, Color, Shading, Original }
internal sealed record LensTile(ProofArea Area,Frame Left,Frame Right,StarQuality Quality);
internal sealed record LensInspection(int Width,int Height,LensTile[] Tiles,Frame Navigator)
{
    internal static ProofArea[] Areas(int w,int h,int pixelsX,int pixelsY,int zoom,bool corners,double x,double y)
    {
        if(!corners)return [ProofArea.Fit(w,h,x,y,pixelsX,pixelsY,zoom)];
        // Distance from each outer edge, mirrored about the two axes. Keep
        // every corner pinned at zero inset even when the magnification changes.
        int nx=Math.Clamp(pixelsX/zoom,1,Math.Max(1,w/2));
        int ny=Math.Clamp(pixelsY/zoom,1,Math.Max(1,h/2));
        int dx=Math.Clamp((int)Math.Round(x*w),0,Math.Max(0,w/2-nx));
        int dy=Math.Clamp((int)Math.Round(y*h),0,Math.Max(0,h/2-ny));
        return [new(dx,dy,nx,ny,zoom),new(w-dx-nx,dy,nx,ny,zoom),
            new(dx,h-dy-ny,nx,ny,zoom),new(w-dx-nx,h-dy-ny,nx,ny,zoom)];
    }

    static MasterImage Original(MasterImage source,Framing settings,Framing.Map map,ProofArea a,CancellationToken ct)
    {
        // Show native RGB samples (quarter turns are exact). Near image edges
        // the unwarped region has to slide inwards to stay on the sensor.
        int w=source.Width,h=source.Height;
        var q=map.Source(a.X+a.Width/2,a.Y+a.Height/2);
        var (x,y)=settings.Turns switch{
            1=>(h-1-q.Y,q.X),2=>(w-1-q.X,h-1-q.Y),3=>(q.Y,w-1-q.X),_=>(q.X,q.Y)};
        var native=new Framing.Map(Framing.Full(w,h) with{Turns=settings.Turns},w,h);
        var local=a with{
            X=Math.Clamp((int)Math.Round(x)-a.Width/2,0,native.W-a.Width),
            Y=Math.Clamp((int)Math.Round(y)-a.Height/2,0,native.H-a.Height)};
        return Framing.Region(source,native,local,false,false,ct);
    }

    static Frame Overview(MasterImage source,Framing.Map map,bool boost,CancellationToken ct)
    {
        // A locator, not a measurement input. Subsample the current full-sized
        // frame at the green reference coordinates, without a second RAW pass.
        double scale=Math.Min(1,Math.Min(420d/map.W,252d/map.H));
        int w=Math.Max(1,(int)Math.Round(map.W*scale)),h=Math.Max(1,(int)Math.Round(map.H*scale));
        var pixels=new byte[4*w*h];
        var rgb=MemoryMarshal.Cast<byte,ushort>(source.Rgb16);
        for(int y=0;y<h;y++)
        {
            ct.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                var s=map.Source((int)((x+.5)*map.W/w),(int)((y+.5)*map.H/h));
                int i=Math.Clamp((int)Math.Round(s.X),0,source.Width-1),j=Math.Clamp((int)Math.Round(s.Y),0,source.Height-1);
                int pos=4*(y*w+x);
                int step=Math.Clamp((int)(1/scale/4),1,6);
                int red=0,green=0,blue=0;
                for(int v=-2;v<=2;v++)for(int u=-2;u<=2;u++)
                {
                    int p=3*(Math.Clamp(j+v*step,0,source.Height-1)*source.Width+Math.Clamp(i+u*step,0,source.Width-1));
                    red+=rgb[p];green+=rgb[p+1];blue+=rgb[p+2];
                }
                byte Code(int sum)=>(byte)Math.Min(255,(sum*(boost?4:1)+3212)/6425);
                pixels[pos]=Code(blue);pixels[pos+1]=Code(green);pixels[pos+2]=Code(red);
                pixels[pos+3]=255;
            }
        }
        return new(pixels,w,h,map.W,map.H,"取景定位",0);
    }

    internal static LensInspection Inspect(MasterImage source,Framing settings,int px,int py,int zoom,
        bool corners,double x,double y,LensComparison mode,bool boost,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var map=new Framing.Map(settings,source.Width,source.Height);
        var areas=Areas(map.W,map.H,px,py,zoom,corners,x,y);
        var tiles=new LensTile[areas.Length];
        for(int i=0;i<areas.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var area=areas[i];
            var baseImage=Framing.Region(source,map,area,false,false,ct);
            var ca=map.Lens?.Separate==true?Framing.Region(source,map,area,true,false,ct):baseImage;
            var output=map.Lens?.Shading==true||settings.Vignette!=0?
                Framing.Region(source,map,area,true,true,ct):ca;
            var quality=StarQuality.Read(baseImage,ca,output,ct,map,area);
            var left=mode switch{
                LensComparison.Original=>Original(source,settings,map,area,ct),
                LensComparison.Shading=>ca,_=>baseImage};
            var right=mode==LensComparison.Color?ca:output;
            var local=area with{X=0,Y=0};
            Frame Show(MasterImage m)=>local.Sample(m.Width,m.Height,m,null,0,boost);
            var l=Show(left);
            tiles[i]=new(area,l,ReferenceEquals(left,right)?l:Show(right),quality);
        }
        return new(map.W,map.H,tiles,Overview(source,map,boost,ct));
    }
}
