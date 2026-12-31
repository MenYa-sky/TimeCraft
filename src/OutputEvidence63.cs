using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void Saturated63(Action<bool,string> check)
    {
        var data=new byte[32*32*8];
        var codes=MemoryMarshal.Cast<byte,ushort>(data);
        for(int i=0;i<codes.Length;i+=4){codes[i+1]=codes[i+3]=65535;}
        var items=LookTransfer.Blank().Items;
        items[1]=items[1] with{Point=GradePoint.Neutral with{Ev=-1}};
        var mask=new SkyMask(32,32,Enumerable.Range(0,1024).Select(i=>(byte)(i<512?255:0)).ToArray(),false,false,false);
        var output=PhotoPixels.Grade(data,32,32,items,mask,CancellationToken.None,null,new(2,PhotoSpace.Profile(2),data));
        var rgb=MemoryMarshal.Cast<byte,ushort>(output.Rgb16);
        int off=0;
        for(int i=0;i<1024;i++)
        {
            int g=i<512?44590:65535;
            if(Math.Abs(rgb[i*3+1]-g)>2||rgb[i*3]>2||rgb[i*3+2]>2)off++;
        }
        check(off==0,$"超出 sRGB 范围的 ProPhoto 绿经天空 −1 EV 未剪裁，地景逐样本保持 · 异常 {off}，首像素 {rgb[0]}/{rgb[1]}/{rgb[2]}");
    }

    // A saturated green edge contributes to more than one channel in
    // Adobe RGB and ROMM. Applying red/blue offsets there produces a fringe.
    static void LensExport63(Action<bool,string> check)
    {
        const int w=512,h=304;
        var srgb=PhotoSpace.Profile(0);
        var source=new byte[w*h*8];
        var samples=MemoryMarshal.Cast<byte,ushort>(source);
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
        {
            int i=(y*w+x)*4;
            samples[i]=11000;
            samples[i+1]=(ushort)((x/10+y/12)%2==0?48000:3500);
            samples[i+2]=8000;samples[i+3]=65535;
        }
        var clip=Framing.Full(w,h) with{Angle=1,Optics=new(null,false,false,0,3,-2.5)};
        var items=LookTransfer.Blank().Items;
        var mask=new SkyMask(w,h,new byte[w*h],false,false,false);
        var expected=clip.Master(PhotoPixels.Grade(source,w,h,items,mask,CancellationToken.None),CancellationToken.None);
        foreach(int index in new[]{1,2})
        {
            var icc=PhotoSpace.Profile(index);
            var input=source.ToArray();
            PhotoSpace.ConvertRgba(input,srgb,icc);
            var result=PhotoPixels.Grade(input,w,h,items,mask,CancellationToken.None,null,new(index,icc,source,clip));
            int n=result.Width*result.Height;
            var decoded=new byte[n*8];
            for(int i=0;i<n;i++)result.Rgb16.AsSpan(i*6,6).CopyTo(decoded.AsSpan(i*8,6));
            PhotoSpace.ConvertRgba(decoded,icc,srgb);
            var got=MemoryMarshal.Cast<byte,ushort>(decoded);var want=MemoryMarshal.Cast<byte,ushort>(expected.Rgb16);
            long sum=0;int max=0;
            for(int i=0;i<n;i++)for(int j=0;j<3;j++)
            {
                int delta=Math.Abs(got[i*4+j]-want[i*3+j]);
                sum+=delta;max=Math.Max(max,delta);
            }
            double error=sum/(n*3d*257);
            check(error<.12&&max<514,$"{PhotoSpace.Names[index]} 旋转与色差校正共用工作通道 · 均差 {error:F4}/255，最大 {max/257d:F3}");
        }
    }

    async Task CheckOutput63(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        await PhotoOutputCheck.RunAsync(App.Results,PhotoSpace.Profile(0),check,ct,args[1],args[2]);
        var panel=new OutputPanel63(lastOutput,8280,5512);
        check(panel.Valid&&panel.Read()==lastOutput&&panel.Quality.Visibility==Visibility.Collapsed,"默认 sRGB 原尺寸 16 位 TIFF");
        panel.Format.SelectedIndex=1;panel.Space.SelectedIndex=1;panel.Quality.Value=93;
        panel.Edge.Value=2400;panel.Sharpen.IsChecked=true;panel.Exif.IsChecked=false;
        check(panel.Read()==new PhotoDelivery(new(PhotoOutputFormat.Jpeg,93,2400,true,false),1)&&panel.Quality.Visibility==Visibility.Visible,
            "输出参数读取完整");
        panel.Edge.Value=50000;
        check(!panel.Valid,"过大画幅拒绝");
        await Task.Run(()=>{Saturated63(check);LensExport63(check);});
        if(args.Length<4)return;
        SetWorkspace(Workbench.Photo);
        string folder=Directory.CreateDirectory(args[3]).FullName;
        await OpenAsync(args[1],new(.15,5100,5));
        await photoGradeTask;
        string canceled=Path.Combine(folder,"取消-"+Guid.NewGuid().ToString("N")+".tif");
        var pendingOutput=ExportPhoto(canceled);
        await Task.Delay(30);
        StopPhotoOutput();
        bool stopped=false;
        try{await pendingOutput;}catch(OperationCanceledException){stopped=true;}
        check(stopped&&!busy&&!photoSaving&&!File.Exists(canceled)&&developed!=null,"原尺寸导出准备阶段可中止，保留预览，无残留文件");
        PhotoGradePanel.IsExpanded=true;PhotoScopeClick(PhotoSky,new RoutedEventArgs());
        PhotoLayerEv.Value=-.20;
        AddPhotoMask(1);
        SetPhotoGradePoint(PhotoNeutral with{Ev=.15f,Y=.44f});
        PhotoScopeClick(PhotoGround,new RoutedEventArgs());PhotoLayerEv.Value=.30;
        await photoGradeTask;
        string To(string leaf)=>Path.Combine(folder,Path.GetFileNameWithoutExtension(args[1])+"-"+leaf);
        string target=To("sRGB-16.tif");
        await ExportPhoto(target);
        var accepted=photoMaster!;
        int w=accepted.Width,h=accepted.Height;
        await Task.Run(async()=>{
            await using var input=File.OpenRead(target);
            var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,input.AsRandomAccessStream());
            var rgba=await TiffPixels.Read(decoder,true,ct);
            bool equal=decoder.BitmapPixelFormat==BitmapPixelFormat.Rgba16&&decoder.PixelWidth==w&&decoder.PixelHeight==h;
            for(int i=0;equal&&i<w*h;i++)
                equal=rgba.AsSpan(8*i,6).SequenceEqual(accepted.Rgb16.AsSpan(6*i,6));
            check(equal,$"全尺寸 {w}×{h} 16 位 sRGB 导出重新解码逐像素一致，含天地与局部渐变");
        });
        var source=StackInput.Read(args[1]);
        CapturePhoto().Save(To("分层.tcphoto"));
        await Snapshot("output63.png");
        async Task Review(string leaf,PhotoDelivery options)
        {
            string file=To(leaf);
            await ExportPhoto(file,options);
            await Task.Run(async()=>{
                await using var input=File.OpenRead(file);
                var decoder=await BitmapDecoder.CreateAsync(input.AsRandomAccessStream());
                int a=(int)decoder.PixelWidth,b=(int)decoder.PixelHeight;
                var rgba=await TiffPixels.Read(decoder,true,ct);
                if(options.Space!=0)PhotoSpace.ConvertRgba(rgba,PhotoSpace.Profile(options.Space),PhotoSpace.Profile(0));
                var proxy=new Frame(PhotoPixels.Display8(rgba,a,b,4,ct),a,b,w,h,"输出",0);
                var error=MatchDisplay(proxy,Rebin(accepted,proxy));
                check((a,b)==TimeCraft.PhotoOutput.Dimensions(w,h,options.Settings.LongEdge)&&
                    (options.Jpeg||decoder.BitmapPixelFormat==BitmapPixelFormat.Rgba16)&&error<4,
                    $"{options.Label} {a}×{b} · 解码转回 sRGB 对照 16 位成片 MAE {error:F4}/255");
            });
        }
        using(var stop=new CancellationTokenSource())
        {
            var recipe=CurrentRecipe;
            var items=photoGradeItems.ToArray();
            var mask=photoMatte!;
            var guide=CurrentPhotoRef;
            var basePixels=photoFullBase!;
            var wide=Task.Run(()=>WideMaster63(args[1],recipe,2,PhotoSpace.Profile(2),basePixels,w,h,items,mask,guide,stop.Token));
            await Task.Delay(300);stop.Cancel();bool abort=false;
            try{await wide;}catch(OperationCanceledException){abort=true;}
            check(abort&&ReferenceEquals(accepted,photoMaster),"取消专用宽色域显影不关闭主显影会话");
        }
        await Review("sRGB.jpg",new(new(PhotoOutputFormat.Jpeg,95,2560,true),0));
        await Review("AdobeRGB.jpg",new(new(PhotoOutputFormat.Jpeg,95,2560,true),1));
        await Review("ProPhoto-16.tif",new(new(PhotoOutputFormat.Tiff16,LongEdge:2560),2));
        check(ReferenceEquals(accepted,photoMaster)&&source==StackInput.Read(args[1])&&!photoSaving&&PhotoExport.IsEnabled,
            "宽色域分支没有改变照片母版、原片和交互状态");
        log.WriteLine("输出 "+folder);
    }
}
