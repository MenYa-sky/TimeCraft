using Windows.Graphics.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static async Task CheckReferenceAlpha61(Action<bool,string> check,CancellationToken ct)
    {
        const int w=576,h=384;
        using var file=new MemoryStream();
        using(var stream=file.AsRandomAccessStream())
        {
            var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.TiffEncoderId,stream);
            byte[] data=new byte[w*h*4];
            var random=new Random(61);
            for(int p=0;p<w*h;p++)
            {
                byte y=(byte)random.Next(25,235);
                int i=p*4;
                data[i]=data[i+1]=data[i+2]=y;
                data[i+3]=(byte)(p%w>=w*4/5?0:255);
            }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Straight,w,h,96,96,data);
            await encoder.FlushAsync();
        }
        using var copy=new MemoryStream(file.ToArray());
        var frame=await DecodeReference60(copy,ct);
        int visible=frame.Bgra.Where((_,i)=>i%4==3).Count(v=>v==255);
        check(visible==w*4/5*h,$"参考透明 TIFF 验证 · 可用 {visible} / {w*h}");
        var valid=frame with{Bgra=frame.Bgra.ToArray()};
        for(int i=3;i<valid.Bgra.Length;i+=4)valid.Bgra[i]=255;
        var proof=await Task.Run(()=>ColorProof.Compare(valid,frame,ct));
        // Registration still estimates a small subpixel offset on random
        // noise. Change only invisible RGB and compare the whole result.
        var other=frame with{Bgra=frame.Bgra.ToArray()};
        for(int i=0;i<other.Bgra.Length;i+=4)
            if(other.Bgra[i+3]==0)other.Bgra[i]=other.Bgra[i+2]=255;
        var contrast=await Task.Run(()=>ColorProof.Compare(valid,other,ct));
        check(proof.Accepted&&proof.Coverage is >.77 and <.82&&proof.Metrics==contrast.Metrics&&
            proof.Alignment==contrast.Alignment&&proof.Reference!.Bgra.SequenceEqual(contrast.Reference!.Bgra)&&
            proof.Difference!.Bgra.SequenceEqual(contrast.Difference!.Bgra),
            $"透明区变色不改变配准、统计或拟合输入  {proof.Coverage:P2} · ΔE76 {proof.Metrics?.DeltaE76.Median:F1}");
    }

    // Measure on the same angular grid. Start from high-contrast peaks
    // of the re-binned original, then search at most one cell in the JPEG.
    static void CompareStellarPeaks(Frame proxy,Frame replay,StreamWriter log,Action<bool,string> check)
    {
        int w=proxy.Width,h=proxy.Height;
        double L(Frame frame,int x,int y)
        {
            int p=4*(x+y*w);
            return .2126*frame.Bgra[p+2]+.7152*frame.Bgra[p+1]+.0722*frame.Bgra[p];
        }
        double Base(Frame f,int x,int y)
        {
            double value=0;
            for(int j=-3;j<=3;j++)for(int i=-3;i<=3;i++)
                if(Math.Abs(i)==3||Math.Abs(j)==3)value+=L(f,x+i,y+j);
            return value/24;
        }
        var light=new List<double>();var faint=new List<double>();
        int exact=0,tips=0;
        for(int y=h/10;y<h*4/10;y++)for(int x=w/10;x<w*9/10;x++)
        {
            double center=L(replay,x,y);
            double peak=center-Base(replay,x,y);
            if(peak<12||center>238)continue;
            double top=-1;
            bool distinct=true;
            for(int j=-1;j<=1;j++)for(int i=-1;i<=1;i++)
            {
                if((i!=0||j!=0)&&L(replay,x+i,y+j)>=center)distinct=false;
                top=Math.Max(top,L(proxy,x+i,y+j));
            }
            if(!distinct)continue;
            var ratio=(top-Base(proxy,x,y))/peak;
            if(peak<25)faint.Add(ratio);else light.Add(ratio);
            if(top==L(proxy,x,y))exact++;
            if(ratio>=.5)tips++;
        }
        static double Median(List<double> values){values.Sort();return values.Count==0?double.NaN:values[values.Count/2];}
        int total=faint.Count+light.Count;
        log.WriteLine($"代理峰值 / 缩小原片 · 中间亮度 {faint.Count} 个中位 {Median(faint):F3}，较亮 {light.Count} 个中位 {Median(light):F3}，同格 {exact}，一格内保留过半 {tips}");
        check(total>=20&&tips*2>=total,"代理保留多数可辨认的点状高光");
    }
}
