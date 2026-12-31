namespace TimeCraft;

internal readonly record struct Star(double X,double Y,double Flux);
internal sealed record StarField(int Width,int Height,Star[] Stars)
{
    // Pixel centres are at half-integers. Measure each peak against its own
    // background, so sky gradients and exposure changes don't move centroids.
    internal static StarField Detect(byte[] pixels,int w,int h,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(w<16||h<16||4L*w*h!=pixels.Length)throw new InvalidDataException("无法读取星点画幅");
        var gray=new byte[w*h];
        for(int p=0;p<gray.Length;p++)gray[p]=(byte)((pixels[4*p]+2*pixels[4*p+1]+pixels[4*p+2]+2)>>2);
        int columns=(w+39)/40;
        var cells=new List<Star>?[columns*((h+39)/40)];
        for(int y=4;y<h-4;y++)
        {
            if(y%16==0)ct.ThrowIfCancellationRequested();
            for(int x=4;x<w-4;x++)
            {
                int p=y*w+x,v=gray[p];
                if(v<6||v<=gray[p-1]||v<gray[p+1]||v<=gray[p-w]||v<gray[p+w]||
                    v<=gray[p-w-1]||v<=gray[p-w+1]||v<gray[p+w-1]||v<gray[p+w+1])continue;
                int sum=0,sq=0;
                for(int j=-3;j<=3;j++)
                for(int i=-3;i<=3;i++)
                {
                    if(Math.Abs(i)!=3&&Math.Abs(j)!=3)continue;
                    int a=gray[p+j*w+i];sum+=a;sq+=a*a;
                }
                double level=sum/24.0,peak=v-level,noise=Math.Sqrt(Math.Max(0,sq/24.0-level*level));
                if(peak<6||peak<3*noise)continue;
                double flux=0,dx=0,dy=0,cut=level+Math.Max(peak*.12,noise);
                for(int j=-2;j<=2;j++)
                for(int i=-2;i<=2;i++)
                {
                    double a=gray[p+j*w+i]-cut;
                    if(a<=0)continue;
                    flux+=a;dx+=a*i;dy+=a*j;
                }
                if(flux<peak*.96||flux>peak*11||dx*dx+dy*dy>flux*flux*.85)continue;
                var cell=cells[y/40*columns+x/40]??=new();
                var star=new Star(x+.5+dx/flux,y+.5+dy/flux,flux);
                int insert=0;
                while(insert<cell.Count&&cell[insert].Flux>=flux)insert++;
                if(insert<8){cell.Insert(insert,star);if(cell.Count>8)cell.RemoveAt(8);}
            }
        }
        return new(w,h,cells.Where(c=>c!=null).SelectMany(c=>c!).OrderByDescending(s=>s.Flux).Take(2400).ToArray());
    }
}
