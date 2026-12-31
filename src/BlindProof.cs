using System.Security.Cryptography;
using System.Text.Json;

namespace TimeCraft;

// Independent visual contact sheets. No detector output, mark, EXIF time,
// name, or predicted class is consulted. Every cell uses the same transfer.
internal static class BlindProof
{
    internal static Frame Difference(Frame before,Frame here,Frame after,int step,bool comparison)
    {
        int w=here.Width,h=here.Height;
        if(before.Width!=w||before.Height!=h||after.Width!=w||after.Height!=h||step is <1 or >4)
            throw new InvalidDataException("对照画面的尺寸已变化");
        int width=w/step,height=h/step;
        var b=new byte[checked(width*height*4)];
        int Gray(Frame f,int p)=>(29*f.Bgra[p]+150*f.Bgra[p+1]+77*f.Bgra[p+2]+128)>>8;
        static byte Byte(int k)=>(byte)Math.Clamp(k,0,255);
        for(int y=0;y<height;y++)
        for(int x=0;x<width;x++)
        {
            int center=0,left=0,right=0,mean=0;
            for(int yy=0;yy<step;yy++)
            for(int xx=0;xx<step;xx++)
            {
                int p=4*((y*step+yy)*w+x*step+xx);
                int a=Gray(before,p),c=Gray(here,p),d=Gray(after,p);
                center=Math.Max(center,c-Math.Max(a,d));
                left=Math.Max(left,a-Math.Max(c,d));right=Math.Max(right,d-Math.Max(a,c));
                mean+=c;
            }
            int k=4*(y*width+x);
            int gray=Math.Clamp(mean/(step*step),0,44)/2+Math.Min(240,Math.Max(0,center-6)*9);
            b[k]=Byte(gray+(comparison?Math.Min(120,Math.Max(0,left-9)*3):0));
            b[k+1]=Byte(gray+(comparison?Math.Min(48,Math.Max(0,left-10)*2):0));
            b[k+2]=Byte(gray+(comparison?Math.Min(120,Math.Max(0,right-9)*3):0));
            b[k+3]=255;
        }
        return new(b,width,height,here.OriginalWidth,here.OriginalHeight,"三帧差分",0);
    }

    sealed record Key(string Version,string Source,int[] Order);
    internal sealed record Receipt(string Session,int[] Labels);
    const string Format="TimeCraft/blind/1";
    static string Session(string source,int[] order)=>Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new Key(Format,source,order))));
    internal static int[] ValidateReceipt(StackInput[] files,int[] order,Receipt? receipt)
    {
        if(receipt?.Labels==null||order.Length!=files.Length||!order.Order().SequenceEqual(Enumerable.Range(0,files.Length))||
            Session(SurveyArchive.Fingerprint(files,Format),order)!=receipt.Session||receipt.Labels.Length!=order.Length||
            receipt.Labels.Any(i=>i is <1 or >6))throw new InvalidDataException("盲审编号、样本或原片清单与本次会话不符");
        return receipt.Labels;
    }
    internal static (int[] Order,string Id) Sequence(string dir,StackInput[] files,bool create)
    {
        string key=Path.Combine(dir,"session.json");
        string source=SurveyArchive.Fingerprint(files,Format);
        int[] order;
        if(File.Exists(key))
        {
            var data=JsonSerializer.Deserialize<Key>(File.ReadAllBytes(key));
            if(data?.Version!=Format||data.Source!=source||data.Order==null||
                !data.Order.Order().SequenceEqual(Enumerable.Range(0,files.Length)))
                throw new InvalidDataException("此处已有另一段盲审记录，请为本组素材指定空目录");
            order=data.Order;
        }
        else
        {
            if(!create||Directory.EnumerateFileSystemEntries(dir).Any())throw new InvalidDataException("缺少匹配的盲审会话，不复用未绑定的图像");
            order=Enumerable.Range(0,files.Length).ToArray();
            RandomNumberGenerator.Shuffle<int>(order);
            using var target=File.Open(key,FileMode.CreateNew,FileAccess.Write);
            JsonSerializer.Serialize(target,new Key(Format,source,order));
        }
        return (order,Session(source,order));
    }

    static async Task<Frame> Read(StackInput input)
    {
        using var hold=Landscape.Lock(input);
        return await MeteorScan.Preview(input,8280,5512,default);
    }
    static void Blit(Frame dest,Frame source,int x,int y)
    {
        for(int j=0;j<source.Height;j++)
            Buffer.BlockCopy(source.Bgra,j*source.Width*4,dest.Bgra,4*((y+j)*dest.Width+x),source.Width*4);
    }
    static Frame Blank(int w,int h)=>new(new byte[checked(w*h*4)],w,h,w,h,"盲审联页",0);
    // 1-based anonymous IDs are the positions within the shuffled array.
    internal static async Task Run(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var files=await Task.Run(()=>SurveyCheck.Originals(args[1]));
        string dir=Directory.CreateDirectory(Path.Combine(App.Results,"blind")).FullName;
        var (order,idKey)=Sequence(dir,files,true);
        log.WriteLine("匿名会话 "+idKey);
        check(files.Length==1200&&order.Order().SequenceEqual(Enumerable.Range(0,files.Length)),"盲审清单全段无重漏");
        if(args.Length>2)
        {
            foreach(int id in args.Skip(2).SelectMany(s=>s.Split(',')).Select(int.Parse))
            {
                int i=order[id-1],j=Math.Clamp(i-1,0,files.Length-3);
                var trio=await Task.WhenAll(files[j..(j+3)].Select(Read));
                var sides=trio.Where((_,k)=>j+k!=i).ToArray();
                var image=Blank(1620,1450);
                Blit(image,Difference(sides[0],trio[i-j],sides[1],1,true),0,0);
                for(int k=0;k<3;k++)
                {
                    var f=trio[k];
                    for(int y=0;y<360;y++)
                    for(int x=0;x<540;x++)
                    {
                        int o=((y+1090)*1620+k*540+x)*4;
                        for(int c=0;c<3;c++)
                        {
                            int sum=0;
                            for(int u=0;u<3;u++)
                            for(int v=0;v<3;v++)sum+=f.Bgra[4*((y*3+u)*f.Width+x*3+v)+c];
                            image.Bgra[o+c]=(byte)Math.Min(255,sum/3);
                        }
                        image.Bgra[o+3]=255;
                    }
                }
                var path=Path.Combine(dir,$"detail-{id:D4}.jpg");
                if(!File.Exists(path))await Develop.SaveProxy(path,image,()=>{});
            }
            check(true,"匿名三帧对照已生成");return;
        }
        int[] inverse=new int[order.Length];
        for(int k=0;k<order.Length;k++)inverse[order[k]]=k;
        const int cols=4,rows=3,n=cols*rows;
        var pages=new Frame[files.Length/n];
        int[] counts=new int[pages.Length];
        long bytes=0;
        async Task Place(int i,Frame a,Frame center,Frame b)
        {
            int k=inverse[i],p=k/n,cell=k%n;
            string path=Path.Combine(dir,$"sheet-{p+1:D3}.jpg");
            if(File.Exists(path))return;
            var page=pages[p]??=Blank(548*cols,368*rows);
            var tile=Difference(a,center,b,3,true);
            if(tile.Width!=540||tile.Height!=360)throw new InvalidDataException("内嵌图尺寸异常");
            Blit(page,tile,cell%cols*548+4,cell/cols*368+4);
            if(++counts[p]==n)
            {
                if(bytes>205_000_000)throw new IOException("盲审联页达到本批预算");
                await Develop.SaveProxy(path,page,()=>{});
                pages[p]=null!;bytes+=new FileInfo(path).Length;
            }
        }
        Frame? a=null,b=null;
        for(int i=0;i<files.Length;i+=4)
        {
            var block=await Task.WhenAll(files[i..(i+4)].Select(Read));
            for(int j=0;j<block.Length;j++)
            {
                int k=i+j;var c=block[j];
                if(a!=null&&b!=null)
                {
                    if(k==2)await Place(0,b,a,c);
                    await Place(k-1,a,b,c);
                    if(k==files.Length-1)await Place(k,a,c,b);
                }
                a=b;b=c;
            }
            if((i+4)%100==0)log.WriteLine($"盲审联页 {i+4} / {files.Length}");
        }
        check(Directory.EnumerateFiles(dir,"sheet-*.jpg").Count()==100,$"无预测盲审联页完成，本轮写入 {bytes} 字节");
    }
}
