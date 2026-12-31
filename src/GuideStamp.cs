using Windows.Foundation;

namespace TimeCraft;

internal enum BrushGuide { Off, Luminance, Color, Combined, Building, Ridge, Windows }

// One immutable footprint per accepted stroke. Only the final matte goes into
// the recipe. Neither a frame change nor an undo needs to run edge detection.
internal sealed record GuideStamp(int X,int Y,int Width,int Height,byte[] Weights,bool Reverse)
{
    internal const int MaxPixels=4_194_304;
    internal const int DraftLimit=64_000_000;

    internal static RepairStroke Prepare(ProofSource source,int width,int height,int overlay,
        byte[] visible,RepairStroke stroke,BrushGuide kind,int strength,int available,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool structural=kind is BrushGuide.Ridge or BrushGuide.Windows;
        if(kind is <BrushGuide.Luminance or >BrushGuide.Windows||stroke.Mode is not (1 or 2)||
            stroke.Radius is <1 or >128||stroke.Feather is <0 or >100||
            stroke.Points.Length is 0 or >4096||stroke.Stamp!=null||strength is <1 or >100||
            visible.Length!=(long)width*height||structural&&overlay is not (1 or 3))
            throw new InvalidDataException("原片引导画笔参数不正确");
        var points=stroke.Points;
        if(points.Any(p=>!(p.X>=0&&p.X<width&&p.Y>=0&&p.Y<height)))
            throw new InvalidDataException("笔画超出原片区域");

        int r=stroke.Radius;
        int x0=Math.Max(0,(int)points.Min(p=>p.X)-r),x1=Math.Min(width,(int)points.Max(p=>p.X)+r+1);
        int y0=Math.Max(0,(int)points.Min(p=>p.Y)-r),y1=Math.Min(height,(int)points.Max(p=>p.Y)+r+1);
        int sw=x1-x0,sh=y1-y0;
        if((long)sw*sh>available)throw new InvalidDataException("引导笔画草稿已满，请先应用到整段");
        int margin=structural?48:5;
        int x=Math.Max(0,x0-margin),y=Math.Max(0,y0-margin);
        int w=Math.Min(width,x1+margin)-x,h=Math.Min(height,y1+margin)-y;
        if((long)w*h>MaxPixels)throw new InvalidDataException("引导区域过大，请分几笔绘制或放大画面");
        var local=new RepairStroke(1,r,stroke.Feather,points.Select(p=>new Point(p.X-x,p.Y-y)).ToArray());
        var brush=new byte[w*h];
        local.Apply(brush,w,h,ct);
        var guide=source.ReadGuide(x,y,w,h,!structural,ct);
        byte[] gate;
        int mode=stroke.Mode;
        if(structural)
        {
            var sky=new byte[w*h];
            for(int row=0;row<h;row++)
            {
                int start=(row+y)*width+x;
                for(int col=0;col<w;col++)
                {
                    byte a=visible[start+col];
                    sky[row*w+col]=overlay==1?a:(byte)(255-a);
                }
            }
            if(kind==BrushGuide.Windows)
            {
                mode=overlay==1?2:1;
                gate=FacadeGuide.Weights(w,h,guide.Luma,sky,strength,ct);
            }
            else gate=RidgeGuide.Weights(w,h,guide.Luma,sky,strength,(overlay==1)==(mode==1),ct);
        }
        else
        {
            var first=local.Points[0];
            byte[]? target=null;
            if(kind==BrushGuide.Building&&overlay is 1 or 3)
            {
                target=new byte[w*h];
                for(int row=0;row<h;row++)
                for(int col=0;col<w;col++)
                {
                    byte a=visible[(row+y)*width+x+col];
                    target[row*w+col]=mode==1?a:(byte)(255-a);
                }
            }
            gate=guide.Connected(brush,(int)first.X,(int)first.Y,kind,strength,ct,target);
        }
        var result=new byte[sw*sh];
        for(int row=0;row<sh;row++)
        {
            ct.ThrowIfCancellationRequested();
            int start=(y0-y+row)*w+x0-x;
            for(int col=0;col<sw;col++)
            {
                int i=start+col;
                result[row*sw+col]=(byte)((brush[i]*gate[i]+127)/255);
            }
        }
        return stroke with{Mode=mode,Stamp=new(x0,y0,sw,sh,result,structural&&overlay==3)};
    }

    internal void Apply(byte[] plane,int w,int h,int mode,byte[]? ceiling,CancellationToken ct)
    {
        if(mode is not (1 or 2)||X<0||Y<0||X>w-Width||Y>h-Height||Weights.Length!=(long)Width*Height)
            throw new InvalidDataException("原片引导笔画尺寸无效");
        // Ridge and window weights are defined in sky polarity on both layers.
        bool add=(mode==1)!=Reverse;
        for(int y=0;y<Height;y++)
        {
            ct.ThrowIfCancellationRequested();
            int start=(Y+y)*w+X;
            for(int x=0;x<Width;x++)
            {
                int weight=Weights[y*Width+x];
                if(weight==0)continue;
                int i=start+x,value=Reverse?255-plane[i]:plane[i];
                if(add)
                {
                    if(ceiling!=null)weight=(weight*ceiling[i]+127)/255;
                    value=Math.Max(value,weight);
                }
                else value=(value*(255-weight)+127)/255;
                plane[i]=(byte)(Reverse?255-value:value);
            }
        }
    }
}
