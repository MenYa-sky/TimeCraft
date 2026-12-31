using Windows.Graphics.Imaging;

namespace TimeCraft;

// Coordinates are relative to the developed frame, never the UI viewport.
// The hashed batch plan owns the selected geometry.
internal sealed record MeteorTrail(int Index,float X1,float Y1,float X2,float Y2,float Radius)
{
    public static readonly IComparer<MeteorTrail> ByIndex=Comparer<MeteorTrail>.Create((a,b)=>a.Index.CompareTo(b.Index));
    public string Command()=>FormattableString.Invariant($"{Index} {X1:R} {Y1:R} {X2:R} {Y2:R} {Radius:R}");
    // A trail continuing in the same direction across consecutive exposures
    // is a less likely meteor. Keep these visible for manual review.
    public static bool[] Continuing(MeteorTrail[] lines,int w,int h)
    {
        var flags=new bool[lines.Length];
        for(int i=1;i<lines.Length;i++)
        for(int k=i-1;k>=0&&lines[k].Index>=lines[i].Index-1;k--)
        {
            var a=lines[k];var b=lines[i];
            if(b.Index!=a.Index+1)continue;
            double ax=(a.X2-a.X1)*w,ay=(a.Y2-a.Y1)*h,bx=(b.X2-b.X1)*w,by=(b.Y2-b.Y1)*h;
            double la=Math.Sqrt(ax*ax+ay*ay),lb=Math.Sqrt(bx*bx+by*by);
            if(la==0||lb==0||Math.Abs(ax*bx+ay*by)<.975*la*lb)continue;
            double dx=(a.X1+a.X2-b.X1-b.X2)*.5*w,dy=(a.Y1+a.Y2-b.Y1-b.Y2)*.5*h;
            if(Math.Abs(dx*ay-dy*ax)>.012*h*la||dx*dx+dy*dy>Math.Pow(.8*(la+lb)+.02*h,2))continue;
            flags[k]=flags[i]=true;
        }
        return flags;
    }
    public static void Validate(MeteorTrail[] trails,int count)
    {
        int last=-1;
        if(trails.Length>100_000)throw new InvalidDataException("保护轨迹太多，请分段处理");
        HashSet<(float,float,float,float)> seen=[];
        foreach(var t in trails)
        {
            if(t!=null&&t.Index!=last)seen.Clear();
            if(t==null||t.Index<0||t.Index<last||t.Index>=count||seen.Count>=16||
                seen.Contains((t.X2,t.Y2,t.X1,t.Y1))||!seen.Add((t.X1,t.Y1,t.X2,t.Y2))||t.Radius is not (>0 and <=.05f)||
               !new[]{t.X1,t.Y1,t.X2,t.Y2}.All(v=>v is >=0 and <=1)||t.X1==t.X2&&t.Y1==t.Y2)
                throw new InvalidDataException("流星保护轨迹无效");
            last=t.Index;
        }
    }
}

internal static class MeteorScan
{
    // Fast path for the unrotated landscape preview embedded in a Nikon NEF.
    // Bound both the bytes read and decoded dimensions. Other layouts use the TimeCraft image decoder.
    internal static async Task<Frame> Preview(StackInput input,int w,int h,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(StackInput.Read(input.Path)!=input)throw new IOException("原片有变化，请重新导入");
        if(w!=8280||h!=5512)return Reader.Preview(input.Path,1620,ct);
        using var f=new FileStream(input.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        var bytes=new byte[Math.Min(2_000_000,f.Length)];
        await f.ReadExactlyAsync(bytes,ct);
        for(int pos=0;pos<bytes.Length-4;)
        {
            int next=bytes.AsSpan(pos).IndexOf(new byte[]{255,216,255});
            if(next<0)break;
            int start=pos+next;pos=start+3;
            int k=start+2;
            while(k+9<bytes.Length&&bytes[k]==255)
            {
                int size=bytes[k+2]*256+bytes[k+3];
                if(size<2||bytes[k+1]==218)break;
                if(bytes[k+1] is 192 or 194)
                {
                    int width=bytes[k+7]*256+bytes[k+8],height=bytes[k+5]*256+bytes[k+6];
                    if(width!=1620||height!=1080)break;
                    int end=bytes.AsSpan(k).IndexOf(new byte[]{255,217});
                    if(end<0)break;
                    try
                    {
                        using var part=new MemoryStream(bytes,start,k+end+2-start,false);
                        using var stream=part.AsRandomAccessStream();
                        var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId,stream);
                        if(decoder.PixelWidth!=width||decoder.PixelHeight!=height)break;
                        var pixels=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,
                            new BitmapTransform(),ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
                        return new(pixels.DetachPixelData(),width,height,w,h,"NEF 内嵌",0);
                    }
                    catch(Exception) when(!ct.IsCancellationRequested){break;}
                }
                k+=size+2;
            }
        }
        return Reader.Preview(input.Path,1620,ct);
    }

    internal static async Task<(byte[] Gray,int W,int H)> Read(StackInput input,int w,int h,CancellationToken ct)
    {
        var image=await Preview(input,w,h,ct);
        if(Math.Abs((double)image.Width/image.Height*h/w-1)>.02)throw new IOException("预览方向或裁切不匹配，无法定位流星");
        var dst=new byte[image.Width*image.Height];
        var p=image.Bgra;
        for(int j=0;j<dst.Length;j++)dst[j]=(byte)((29*p[4*j]+150*p[4*j+1]+77*p[4*j+2]+128)>>8);
        return (dst,image.Width,image.Height);
    }

    public static async Task<MeteorTrail[]> Run(StackInput[] files,int[] ridge,int height,Action<int> report,CancellationToken ct)
    {
        var result=new List<MeteorTrail>();
        byte[]? a=null,b=null;
        int w=0,h=0;
        // Small prefetched groups bound memory independently of sequence length.
        for(int start=0;start<files.Length;start+=3)
        {
            ct.ThrowIfCancellationRequested();
            var batch=await Task.WhenAll(files.Skip(start).Take(3).Select(f=>Read(f,ridge.Length,height,ct)));
            for(int j=0;j<batch.Length;j++)
            {
                ct.ThrowIfCancellationRequested();
                var (c,width,rows)=batch[j];
                if(b!=null&&(width!=w||rows!=h))throw new IOException("序列预览尺寸不一致");
                w=width;h=rows;
                if(a!=null&&b!=null)
                {
                    // The two end exposures can still feed another frame's
                    // sky stack. Compare them with two samples on one side.
                    if(start+j==2)result.AddRange(FindAll(0,b,a,c,w,h,ridge,height,out _));
                    result.AddRange(FindAll(start+j-1,a,b,c,w,h,ridge,height,out _));
                    if(start+j==files.Length-1)result.AddRange(FindAll(start+j,a,c,b,w,h,ridge,height,out _));
                }
                a=b;b=c;report(start+j+1);
            }
        }
        return result.ToArray();
    }

    // A sparse Hough transform on transient bright pixels, followed by
    // contiguous support along the line. Reject broad flashes and star blobs.
    internal static MeteorTrail? Find(int index,byte[] a,byte[] b,byte[] c,int w,int h,int[] ridge,int height)
        =>Find(index,a,b,c,w,h,ridge,height,out _);
    internal static MeteorTrail? Find(int index,byte[] a,byte[] b,byte[] c,int w,int h,int[] ridge,int height,out bool crowded)
    {
        return Search(index,a,b,c,w,h,ridge,height,[],false,out crowded);
    }

    // Preserve the strong-line pass. Suppress its finite support only, so
    // remote collinear traces and crossing tracks remain eligible. Do not
    // alter the image used to measure colour, endpoints or temporal evidence.
    internal static MeteorTrail[] FindAll(int index,byte[] a,byte[] b,byte[] c,int w,int h,int[] ridge,int height,out bool crowded)
    {
        List<MeteorTrail> found=[];
        crowded=false;
        foreach(bool faint in new[]{false,true})
        {
            while(found.Count<8)
            {
                var t=Search(index,a,b,c,w,h,ridge,height,found,faint,out var dense);
                if(dense){if(!faint)crowded=true;break;}
                if(t==null||found.Any(old=>SameTrace(old,t)))break;
                found.Add(t);
            }
            if(crowded)break;
        }
        return found.ToArray();
    }

    internal static bool SameTrace(MeteorTrail a,MeteorTrail b)
    {
        if(a.Index!=b.Index)return false;
        double dx=a.X2-a.X1,dy=a.Y2-a.Y1,len=Math.Sqrt(dx*dx+dy*dy);
        if(len<=0)return false;
        dx/=len;dy/=len;
        double Offset(float x,float y)=>Math.Abs((x-a.X1)*dy-(y-a.Y1)*dx);
        if(Math.Max(Offset(b.X1,b.Y1),Offset(b.X2,b.Y2))>.004)return false;
        double x=(b.X1-a.X1)*dx+(b.Y1-a.Y1)*dy,y=(b.X2-a.X1)*dx+(b.Y2-a.Y1)*dy;
        return Math.Min(len,Math.Max(x,y))-Math.Max(0,Math.Min(x,y))>.45*Math.Min(len,Math.Abs(x-y));
    }

    static MeteorTrail? Search(int index,byte[] a,byte[] b,byte[] c,int w,int h,int[] ridge,int height,
        List<MeteorTrail> excluded,bool faint,out bool crowded)
    {
        crowded=false;
        int width=ridge.Length;
        double padX=width==8280&&height==5512?12:0,padY=padX==0?0:4;
        double X(double x)=>(padX+(x+.5)*(width-2*padX)/w)/width;
        double Y(double y)=>(padY+(y+.5)*(height-2*padY)/h)/height;
        var dots=new List<(int X,int Y)>();
        var top=new int[w];
        for(int x=0;x<w;x++)top[x]=(int)((ridge[(int)(X(x)*width)]-padY)*h/(height-2*padY))-3;
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            int p=y*w+x;
            if(y>=top[x]||b[p]-Math.Max(a[p],c[p])<(faint?9:18))continue;
            if(faint)
            {
                if(x<1||x>=w-1||y<1||y>=h-1)continue;
                bool Bright(int q)=>b[q]-Math.Max(a[q],c[q])>=8;
                if(!Bright(p-1)&&!Bright(p+1)&&!Bright(p-w)&&!Bright(p+w)&&
                   !Bright(p-w-1)&&!Bright(p-w+1)&&!Bright(p+w-1)&&!Bright(p+w+1))continue;
            }
            bool skip=false;
            foreach(var l in excluded)
            {
                double ax=(X(x)-l.X1)*width*w/(width-2*padX),ay=(Y(y)-l.Y1)*height*h/(height-2*padY);
                double u=(l.X2-l.X1)*width*w/(width-2*padX),v=(l.Y2-l.Y1)*height*h/(height-2*padY);
                double k=Math.Clamp((ax*u+ay*v)/Math.Max(1e-12,u*u+v*v),0,1);
                ax-=u*k;ay-=v*k;
                if(ax*ax+ay*ay<=12.25){skip=true;break;}
            }
            if(skip)continue;
            dots.Add((x,y));
            if(dots.Count>8000){crowded=true;return null;}
        }
        if(dots.Count<20)return null;
        int offset=w+h;
        var bins=new int[2*offset+3];
        int best=0;
        MeteorTrail? trail=null;
        for(int angle=0;angle<360;angle++)
        {
            double theta=angle*Math.PI/360,dx=Math.Cos(theta),dy=Math.Sin(theta);
            Array.Clear(bins);
            int peak=0;
            foreach(var (x,y) in dots)
            {
                int k=offset+(int)Math.Round((y*dx-x*dy)/2);
                if(++bins[k]>bins[peak])peak=k;
            }
            if(bins[peak]<16)continue;
            double normal=(peak-offset)*2;
            var hits=new SortedSet<int>();
            foreach(var (x,y) in dots)
                if(Math.Abs(y*dx-x*dy-normal)<=1.7)hits.Add((int)Math.Round(x*dx+y*dy));
            int first=0,last=0,n=0;
            foreach(int p in hits)
            {
                if(n==0||p-last>5){first=p;n=0;}
                last=p;n++;
                int length=last-first;
                if(length<(faint?20:24)||n<(faint?18:20)||n<length*(faint?.71:.64)||n<=best)continue;
                if(faint)
                {
                    // A cloud edge or a broad exposure pulse is not a narrow line.
                    int core=0,sides=0;
                    for(int d=first;d<=last;d++)
                    {
                        int Rise(double off)
                        {
                            int xx=(int)Math.Round(d*dx-(normal+off)*dy);
                            int yy=(int)Math.Round(d*dy+(normal+off)*dx);
                            if((uint)xx>=w||(uint)yy>=h)return 0;
                            int q=yy*w+xx;return Math.Max(0,b[q]-Math.Max(a[q],c[q]));
                        }
                        core+=Math.Max(Rise(0),Math.Max(Rise(-1),Rise(1)));
                        sides+=Rise(-4)+Rise(4);
                    }
                    int signal=length<33?12:10;
                    if(core<signal*(length+1)||sides>.76*core)continue;
                }
                best=n;
                float U(int q)=>(float)Math.Clamp(X(q*dx-normal*dy),0,1);
                float V(int q)=>(float)Math.Clamp(Y(q*dy+normal*dx),0,1);
                trail=new(index,U(first-5),V(first-5),U(last+5),V(last+5),.0045f);
            }
        }
        return trail;
    }
}
