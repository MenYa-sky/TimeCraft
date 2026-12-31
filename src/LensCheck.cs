using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static (double X,double Y,double Width) Spot49(Frame f,int x,int y,int channel)
    {
        double sum=0,u=0,v=0,m=0;
        for(int j=-7;j<=7;j++)for(int i=-7;i<=7;i++)
        {
            double a=f.Bgra[4*((y+j)*f.Width+x+i)+channel];
            sum+=a;u+=i*a;v+=j*a;m+=(i*i+j*j)*a;
        }
        return (x+u/sum,y+v/sum,Math.Sqrt((m-(u*u+v*v)/sum)/sum));
    }
    static void LensPixels49(Action<bool,string> check,string folder)
    {
        const int w=951,h=681;
        var data=new byte[w*h*4];var bits=new byte[w*h*6];var alpha=new byte[w*h];
        double[] scales=[.9976,1,1.0024];
        var centers=new[]{(35,45),(w-36,45),(35,h-46),(w-36,h-46)};
        foreach(var (x,y) in centers)
        for(int j=y-10;j<=y+10;j++)for(int i=x-10;i<=x+10;i++)
        {
            int n=j*w+i;
            for(int c=0;c<3;c++)
            {
                double dx=i-(w-1)/2-(x-(w-1)/2)*scales[c],dy=j-(h-1)/2-(y-(h-1)/2)*scales[c];
                byte value=(byte)Math.Round(208*Math.Exp(-(dx*dx+dy*dy)/(2*1.35*1.35)));
                data[4*n+c]=value;bits[6*n+2*(2-c)]=bits[6*n+2*(2-c)+1]=value;
            }
            data[4*n+3]=255;alpha[n]=data[4*n+1];
        }
        string xml=Path.Combine(folder,"合成镜头.xml");
        File.WriteAllText(xml,"""
            <lensdatabase version="1">
              <lens><maker>Test</maker><model>Simulated 35</model><mount>Test</mount><cropfactor>1</cropfactor>
                <calibration>
                  <tca model="linear" focal="35" kr="1.0024" kb="0.9976"/>
                  <vignetting model="pa" focal="35" aperture="2" distance="1000" k1="-0.5" k2="0" k3="0"/>
                </calibration>
              </lens>
            </lensdatabase>
            """);
        var entry=LensCatalog.Import(xml).Lenses.Single();
        var profile=entry.Resolve(35,2,1)!;
        check(profile is {Valid:true,Geometry:null,Color:not null,Light:not null}&&entry.Resolve(85,2,1)==null&&
            entry.Resolve(35,8,1)?.Light==null,"导入 Lensfun XML，未标定的畸变、焦距或光圈不套用猜测值");
        var bad=Path.Combine(folder,"无效配置.xml");
        File.WriteAllText(bad,"<!DOCTYPE lensdatabase><lensdatabase version='1'/>");
        bool refused=false;
        try{LensCatalog.Import(bad);}catch(System.Xml.XmlException){refused=true;}
        check(refused,"导入拒绝 DTD 与外部引用");
        var full=Framing.Full(w,h);
        var optics=LensCorrection.From(profile);
        var ca=full with{Optics=optics with{Shading=0}};
        var frame=new Frame(data,w,h,w,h,"模拟星点",0);
        var corrected=ca.Preview(frame);
        var precise=ca.Master(new(w,h,bits),default);
        var mask=ca.Coverage(alpha,w,h,default);
        double previous=0,residual=0,spread=0;
        foreach(var (x,y) in centers)
        {
            int u=x-(w-corrected.Width)/2,v=y-(h-corrected.Height)/2;
            var g=Spot49(corrected,u,v,1);
            foreach(int c in new[]{0,2})
            {
                var s=Spot49(frame,x,y,c);var d=Spot49(corrected,u,v,c);
                previous=Math.Max(previous,Math.Sqrt(Math.Pow(s.X-x,2)+Math.Pow(s.Y-y,2)));
                residual=Math.Max(residual,Math.Sqrt(Math.Pow(d.X-g.X,2)+Math.Pow(d.Y-g.Y,2)));
                spread=Math.Max(spread,Math.Abs(d.Width/g.Width-1));
            }
        }
        check(previous>1&&residual<.08&&spread<.05,$"四角模拟星点最大色边 {previous:F3} → {residual:F3} px，星宽相对绿通道最大变化 {spread:P2}");
        check(Enumerable.Range(0,mask.Length).All(i=>corrected.Bgra[i*4+1]==mask[i]&&
            Enumerable.Range(0,3).All(c=>Math.Abs(corrected.Bgra[i*4+2-c]-
                BitConverter.ToUInt16(precise.Rgb16,i*6+2*c)/257d)<.51)),"绿通道与蒙版重合，BGRA8 与 RGB16 色差方向及量化一致");
        var light=full with{Optics=optics with{Color=false}};
        var flat=frame with{Bgra=Enumerable.Repeat((byte)90,data.Length).ToArray()};
        var gain=light.Preview(flat);
        check(gain.Width==w&&gain.Bgra[0] is >=123 and <=126&&gain.Bgra[4*(w*h/2)]==90&&
            light.Coverage(alpha,w,h,default).SequenceEqual(alpha),"暗角按线性光补偿，光心与选区权重不变");
        var off=full with{Optics=optics with{Color=false,Shading=0}};
        check(off.Master(new(w,h,bits),default).Rgb16.SequenceEqual(bits),"关闭全部校正分量时恢复原始 RGB16");
        check(!(ca with{Optics=optics with{Red=double.NaN}}).Valid&&
              !(ca with{Optics=optics with{Profile=profile with{Light=new(-2,0,0)}}}).Valid,"拒绝非法色差位移与负透射率");
        var curve=new LensPolynomial(1.07,0,-.07,0,0);
        var extreme=LensMap.For(LensCorrection.From(profile with{Geometry=curve}),-.24);
        double last=-1;
        bool monotone=true;
        for(int i=0;i<=4096;i++)
        {
            double r=i/4096d,s=r*extreme.At(r*r).G;
            if(s<=last)monotone=false;
            last=s;
        }
        check(monotone,"标定与极限手动畸变复合后半径保持单调");
    }

    async Task CheckLens49(string[] args,StreamWriter log,Action<bool,string> check)
    {
        string folder=Directory.CreateDirectory(Path.Combine(App.Results,"镜头-"+Guid.NewGuid().ToString("N"))).FullName;
        LensPixels49(check,folder);
        var db=await Task.Run(()=>LensCatalog.Installed);
        var example=new LensMetadata("NIKON CORPORATION","NIKON Z 7_2","NIKKOR Z 100-400mm f/4.5-5.6 VR S",100,4.5,100);
        var benchmark=db.Match(example);
        var standard=benchmark?.Resolve(100,4.5,1);
        check(standard is {Geometry:not null,Color:not null,Light:not null,Valid:true}&&
            Math.Abs(standard.Color.Red.Constant-1.0000703)<1e-7&&Math.Abs(standard.Light.K1+.8755)<1e-6,
            $"离线数据库 {db.Lenses.Count} 条可选记录，按机身、卡口及完整镜头型号匹配实际标定");
        check(db.Match(example with{Camera="UNKNOWN"})==null&&db.Match(example with{Lens="NIKKOR Z 100-400"})==null&&
            db.Match(example with{Lens=""})==null,"未知机身、相近镜头、无型号均不猜测");
        var mid=benchmark!.Resolve(117.5,5.6,1)!;
        check(mid.Valid&&Math.Abs(mid.Color!.Red.Constant-1.0000602)<1e-7,"相邻焦段间的色差标定插值");
        var e=new RoutedEventArgs();
        var samples=await SampleSequence(folder);
        var files=Directory.GetFiles(samples,"*.tif").Order().ToArray();
        SetWorkspace(Workbench.Photo);
        await OpenAsync(files[0],strip:files);await photoGradeTask;
        await StartFraming(false);
        check(!LensAuto.IsEnabled&&frameDraft.Optics==null,"无 EXIF 的 TIFF 默认不校正");
        SelectLensEntry(benchmark);
        check(double.IsNaN(LensSensor.Value),"无机身信息时不把镜头标定画幅当成机身画幅");
        LensSensor.Value=1;LensFocal.Value=100;LensAperture.Value=4.5;
        ApplySelectedLens(this,e);await framingPaint;
        check(frameDraft.Optics?.Profile==standard&&LensCA.IsEnabled&&LensLightOn.IsEnabled,"手动选择标定可用于 TIFF");
        LensGain.Value=63;RedScale.Value=.05;await framingPaint;
        check(frameDraft.Optics is {Shading:63,Red:.05},"暗角强度及手动色差微调单独记录");
        CloseFraming(FramingApply,e);await photoGradeTask;
        var photo=CapturePhoto();
        check(photo.Version==7&&photoCrop?.Optics?.Profile==standard&&ReplayEdit(false)&&photoCrop==null&&
            ReplayEdit(true)&&photoCrop==photo.Crop,"镜头校正占一步撤销与重做");
        await photoGradeTask;
        var path=Path.Combine(folder,"单张.tcphoto");
        photo.Save(path);
        check(PhotoRecipe.Read(path).Crop==photoCrop,"照片 v7 内嵌标定，不依赖外部 XML");
        var output=Path.Combine(folder,"自动校正.tif");
        await ExportPhoto(output);
        await using(var stream=File.OpenRead(output))
        {
            var d=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,stream.AsRandomAccessStream());
            var rgba=await TiffPixels.Read(d,true,default);
            var master=photoMaster!;
            check(d.PixelWidth==master.Width&&d.PixelHeight==master.Height&&
                Enumerable.Range(0,master.Width*master.Height).All(i=>rgba.AsSpan(i*8,6).SequenceEqual(master.Rgb16.AsSpan(i*6,6))),
                "已校正的 16 位 TIFF 回读逐值一致");
        }
        await StartFraming(false);
        check(LensGain.IsEnabled&&LensGainLabel.Text=="63%","重新打开编辑器仍正确显示暗角强度");
        ResetFraming(this,e);await framingPaint;
        check(frameDraft.Neutral&&frameDraft.Optics==null,"重置清除配置和手动参数");
        CloseFraming(FramingCancel,e);
        check(photoCrop==photo.Crop,"取消保留已应用的配置");

        var raw=args.Skip(1).TakeWhile(s=>s!="--wide").ToArray();
        int wide=Array.IndexOf(args,"--wide");
        if(wide>0)
        {
            var other=args.Skip(wide+1).Select(StackInput.Read).ToArray();
            var meta=ReadLensFile(other[0]);
            var entry=db.Match(meta);
            var actual=entry?.Resolve(meta.Focal,meta.Aperture,db.Sensor(meta).Crop);
            check(actual?.Geometry!=null,$"广角实拍识别 {meta.Summary}");
            bool mixed=false;
            try{VerifyLensSequence(other,meta,default);}
            catch(InvalidDataException){mixed=true;}
            check(mixed,"同一变焦镜头从 14 到 20 mm 时拒绝自动套用固定参数");
            await OpenAsync(other[0].Path,strip:[other[0].Path]);await photoGradeTask;
            await StartFraming(false);await AutoLens();await framingPaint;
            var wideFrame=frameDraft;
            var size=wideFrame.Size(8280,5512);
            check(wideFrame.Optics is {Geometry:true,Color:true,Shading:100}&&size.W>=8264&&size.H>=5501,
                $"14 mm 广角排除中心倍率引起的多余裁切，原画幅 8280 × 5512 可用 {size.W} × {size.H}");
            double limit=LensMap.For(wideFrame.Optics!,0).At(1).Gain;
            LensProtect.IsChecked=false;LensOptionClick(LensProtect,e);await framingPaint;
            var unprotected=frameDraft.Optics!;
            double complete=LensMap.For(unprotected,0).At(1).Gain;
            double sensor=LensMap.For(unprotected with{Geometry=false},0).At(1).Gain;
            // At 14 mm the PTLens curve maps the output corner to 0.922025
            // of the sensor radius. Only the unwarped corner reaches r = 1.
            check(limit==4&&Math.Abs(complete-4.682591)<.001&&Math.Abs(sensor-1/.1095)<.001,
                $"默认保护增益 {limit:F1}×，关闭保护后畸变校正角落 {complete:F2}×，传感器角落 {sensor:F2}×");
            await Snapshot("lens49-wide.png");
            CloseFraming(FramingCancel,e);
        }
        if(raw.Length>=3)
        {
            await OpenAsync(raw[raw.Length/2],strip:raw);await photoGradeTask;
            await StartFraming(false);
            check(LensAuto.IsEnabled&&frameDraft.Optics==null,"原片识别 "+LensInfo.Text);
            await AutoLens();await framingPaint;
            check(frameDraft.Optics is {Geometry:true,Color:true,Shading:100},"实拍自动匹配并启用三项校正 "+LensNote.Text);
            check(LensGain.IsEnabled&&LensGainLabel.Text=="100%"&&LensProtect.IsEnabled,
                "自动匹配后暗角与噪声保护控件可用");
            await Snapshot("lens49-photo.png");
            CloseFraming(FramingApply,e);await photoGradeTask;
            photo=CapturePhoto();
            await EnsurePhotoPrecision(viewRevision,load.Token);
            var m=photoMaster!;
            log.WriteLine($"单张原片 {m.Width} × {m.Height}");
            var source=photoGradeSource!;var original=photoFullBase!;var applied=photoCrop!;
            log.WriteLine(await Task.Run(()=>MeasureColor49(m,source.Width,source.Height,original,applied)));
        }

        var inputs=raw.Length>=3?raw:files;
        int index=inputs.Length/2;
        SetWorkspace(Workbench.Time);
        await OpenTime("",index,inputs);await timeStripTask;await timeSeekTask;
        var current=clip!;
        var prior=keys;
        await StartFraming(true);
        if(raw.Length>=3)await AutoLens();
        else SetLensProfile(standard);
        await framingPaint;
        var crop=frameDraft;
        check(crop.Optics?.Profile==photo.Crop?.Optics?.Profile&&FramingApply.IsEnabled&&framingTime,
            "单张与延时使用同一镜头标定 "+LensNote.Text);
        await Snapshot("lens49-time.png");
        CloseFraming(FramingApply,e);await timeSeekTask;
        check(keys.Crop==crop&&ReferenceEquals(prior.Mask,keys.Mask)&&ReferenceEquals(prior.Light,keys.Light)&&
            ReplayEdit(false)&&keys.Crop==null&&ReplayEdit(true)&&keys.Crop==crop,"整段使用同一校正，保留测光与蒙版，支持撤销重做");
        await timeSeekTask;
        string keyfile=Path.Combine(folder,"校正.json");
        keys.Write(keyfile);
        var saved=TimeKeys.Read(keyfile,current);
        check(keys.ForStorage().Version==20&&saved.Crop==crop&&saved.Version==prior.Version,"序列 v20 还原光学校正与原调色版本");
        bool bad=false;
        try{TimeKeys.ValidateStored(keys.ForStorage() with{Version=19},current);}
        catch(InvalidDataException){bad=true;}
        check(bad,"拒绝旧版本伪装的镜头配置");
        var proxy=current.Output(timeBase!,saved,index);
        var editor=new EditProxy();
        var copy=await editor.Read(new EditSource(current,saved,null),index,default);
        check(copy.Bgra.SequenceEqual(proxy.Bgra),"剪辑代理与延时代理逐像素相同");
        var precise=new MasterRender(current,saved,index,index+1);
        MasterImage? full=null;
        await Task.Run(()=>precise.Render(null,(_,image)=>full=image,_=>{},default));
        var rgb=full!;
        check(photoMaster==null||raw.Length<3||(rgb.Width,rgb.Height)==(photoMaster.Width,photoMaster.Height),
            $"原片回算 {rgb.Width} × {rgb.Height}，代理 {proxy.Width} × {proxy.Height}");
        if(raw.Length>=3)await Task.Run(()=>MeasureStars49(proxy,rgb,check));
        EditAddClick(TimeToEdit,e);await editSeekTask;await editThumbTask;
        SetWorkspace(Workbench.Time);await timeSeekTask;
        await SaveProject("镜头校正",true,folder);
        string root=vault!.Folder;
        await OpenManagedProject(root,"open");await timeSeekTask;await photoGradeTask;
        check(keys.Crop==crop&&photoCrop==photo.Crop&&film.Cuts[0].Source.Keys.Crop==crop,
            "重开工程后单张、延时与剪辑各自保留解析后的校正");
        check(await CloseProject(),"镜头校正验收完成");
    }

    // Independent diagnostic on the actual photograph. Reject clipped and
    // low-contrast spots before measuring R/G and B/G centroid separations.
    static string MeasureColor49(MasterImage image,int width,int height,byte[] original,Framing crop)
    {
        static double Separation(byte[] pixels,int w,int h,int stride,int x,int y)
        {
            const int r=13;
            if(x<r||y<r||x>=w-r||y>=h-r)return double.NaN;
            Span<double> u=stackalloc double[3],v=stackalloc double[3];
            var rgb=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,ushort>(pixels);
            for(int c=0;c<3;c++)
            {
                double sum=0,sq=0,peak=0;
                for(int j=-r;j<=r;j++)for(int i=-r;i<=r;i++)
                {
                    double a=rgb[((y+j)*w+x+i)*stride+c];
                    if(Math.Abs(i)==r||Math.Abs(j)==r){sum+=a;sq+=a*a;}
                    peak=Math.Max(peak,a);
                }
                double bg=sum/(8*r),sigma=Math.Sqrt(Math.Max(0,sq/(8*r)-bg*bg));
                if(peak>64500||peak-bg<Math.Max(3200,sigma*6))return double.NaN;
                double cut=bg+(peak-bg)*.2,mass=0,mx=0,my=0;
                for(int j=1-r;j<r;j++)for(int i=1-r;i<r;i++)
                {
                    double a=Math.Max(0,rgb[((y+j)*w+x+i)*stride+c]-cut);
                    mass+=a;mx+=a*i;my+=a*j;
                }
                if(mass==0||Math.Abs(mx)>mass*4||Math.Abs(my)>mass*4)return double.NaN;
                u[c]=mx/mass;v[c]=my/mass;
            }
            return .5*(Math.Sqrt(Math.Pow(u[0]-u[1],2)+Math.Pow(v[0]-v[1],2))+
                Math.Sqrt(Math.Pow(u[2]-u[1],2)+Math.Pow(v[2]-v[1],2)));
        }
        int w=image.Width/4,h=image.Height/4;
        var proxy=Rebin(image,new Frame([],w,h,w,h,"",0));
        var stars=StarField.Detect(proxy.Bgra,w,h,default).Stars;
        var map=new Framing.Map(crop,width,height);
        List<double> before=[],after=[];
        foreach(var star in stars)
        {
            if(Math.Max(Math.Abs(2*star.X/w-1),Math.Abs(2*star.Y/h-1))<.7)continue;
            int x=(int)(star.X*image.Width/w),y=(int)(star.Y*image.Height/h);
            var q=map.Source(x,y);
            double a=Separation(original,width,height,4,(int)Math.Round(q.X),(int)Math.Round(q.Y));
            double b=Separation(image.Rgb16,image.Width,image.Height,3,x,y);
            if(!double.IsFinite(a+b))continue;
            before.Add(a);after.Add(b);
        }
        before.Sort();after.Sort();
        if(before.Count==0)return "实拍边角色偏诊断 · 无有效样本";
        return $"实拍外围 {before.Count} 个未饱和亮点，红绿与蓝绿质心距离均值的中位数 "+
            $"{before[before.Count/2]:F3} → {after[after.Count/2]:F3} 原片像素";
    }

    static void MeasureStars49(Frame proxy,MasterImage full,Action<bool,string> check)
    {
        var small=Rebin(full,proxy);
        var refStars=StarField.Detect(small.Bgra,small.Width,small.Height,default).Stars;
        var measured=StarField.Detect(proxy.Bgra,proxy.Width,proxy.Height,default).Stars;
        static double Distance(Star a,Star b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
        double Radius(Star s)=>Math.Max(Math.Abs(2*s.X/proxy.Width-1),Math.Abs(2*s.Y/proxy.Height-1));
        var edge=measured.Where(s=>Radius(s)>=.7).Take(150).ToArray();
        var errors=new List<double>();
        foreach(var p in edge)
        {
            if(refStars.Length==0)break;
            var q=refStars.MinBy(s=>Distance(s,p));
            if(Distance(p,q)<3&&measured.MinBy(s=>Distance(s,q))==p)errors.Add(Distance(p,q));
        }
        errors.Sort();
        check(errors.Count>=20&&errors.Count>=.7*edge.Length,$"外围 15% 区域互为最近邻亮点 {errors.Count} / {edge.Length}");
        double median=errors[errors.Count/2],p90=errors[errors.Count*9/10];
        check(median<1&&p90<2,$"外围亮点质心偏差中位 {median:F3}、P90 {p90:F3} 代理像素");
        long diff=0;
        for(int i=0;i<small.Bgra.Length;i++)diff+=Math.Abs(small.Bgra[i]-proxy.Bgra[i]);
        double mae=diff/(3d*proxy.Width*proxy.Height);
        check(mae<6,$"原片缩图对比代理 RGB 平均绝对偏差 {mae:F3} / 255");
    }
}
