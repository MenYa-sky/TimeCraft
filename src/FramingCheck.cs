using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckFramePixels(Action<bool,string> check)
    {
        const int w=65,h=41;
        var pixels=new byte[w*h*4];var rgb=new byte[w*h*6];var mask=new byte[w*h];
        for(int i=0;i<mask.Length;i++)
        {
            int x=i%w,y=i/w;
            mask[i]=(byte)((x-23)*(x-23)+(y-16)*(y-16)<=64?225:20);
            pixels[4*i]=mask[i];pixels[4*i+1]=(byte)(x*3);pixels[4*i+2]=(byte)(y*5);pixels[4*i+3]=255;
            for(int c=0;c<3;c++)rgb[6*i+2*c]=rgb[6*i+2*c+1]=pixels[4*i+2-c];
        }
        var frame=new Frame(pixels,w,h,w,h,"试验",0);
        var source=new MasterImage(w,h,rgb);
        var full=Framing.Full(w,h);
        check(ReferenceEquals(frame,full.Preview(frame))&&ReferenceEquals(source,full.Master(source,default)),
            "无校正时不重采样原像素");
        var turned=full.Rotate(true).Preview(frame);
        check(turned.Width==h&&turned.Height==w&&Enumerable.Range(0,w*h).All(i=>
            turned.Bgra.AsSpan(i*4,4).SequenceEqual(pixels.AsSpan(4*((h-1-i%h)*w+i/h),4))),
            "奇数尺寸旋转 90° 方向和逐像素拷贝");
        var exact=full with{Left=3d/w,Top=2d/h,Right=44d/w,Bottom=40d/h};
        var part=exact.Master(source,default);
        check(part.Width==41&&part.Height==38&&Enumerable.Range(0,38).All(y=>
            part.Rgb16.AsSpan(246*y,246).SequenceEqual(rgb.AsSpan(6*((y+2)*w+3),246))),
            "整数裁剪原样保留 16 位像素");
        var plan=full.Rotate(false) with{Angle=12.5,Distortion=-54,Left=.07,Right=.94,Bottom=.91};
        var a=plan.Preview(frame);var b=plan.Master(source,default);
        var selected=plan.Coverage(mask,w,h,default);
        check(a.Width==b.Width&&a.Height==b.Height&&selected.Contains((byte)225)&&
            Enumerable.Range(0,selected.Length).All(i=>a.Bgra[4*i]==selected[i]&&
                Math.Abs((b.Rgb16[6*i+4]+256*b.Rgb16[6*i+5])/257d-selected[i])<=.51),
            "斜旋转和畸变后，蒙版与代理、RGB16 原片标记逐像素重合");
        var gain=full with{Vignette=45};
        check(gain.Preview(frame).Bgra[0]>pixels[0]&&gain.Preview(frame,mask:true).Bgra.SequenceEqual(pixels)&&
            gain.Coverage(mask,w,h,default).SequenceEqual(mask),"暗角提亮不改变选区权重");
        bool safe=true;
        foreach(int turn in Enumerable.Range(0,4))foreach(int degrees in new[]{-45,-18,0,11,45})
        foreach(int k in new[]{-100,0,100})
        {
            var map=new Framing.Map(full with{Angle=degrees,Turns=turn,Distortion=k},w,h);
            for(int x=0;x<map.W;x++)for(int y=0;y<map.H;y++)
            {
                var q=map.Source(x,y);
                safe&=q.X>=-.5&&q.X<=w-.5&&q.Y>=-.5&&q.Y<=h-.5;
            }
        }
        check(safe,"四个方向、五档角度及正负极限畸变均未越出原图");
        var locked=DragCrop(full.FitRatio(16d/9),10,.84,.74,.93,.97,16d/9);
        var move=DragCrop(locked,0,1,1,.3,.2,16d/9);
        var dimensions=Framing.Full(1183,788).FitRatio(16d/9).Size(8280,5512);
        check(move.Valid&&Math.Abs(dimensions.W-dimensions.H*16d/9)<=1&&
            Math.Abs((move.Right-move.Left)*full.Aspect/(move.Bottom-move.Top)-16d/9)<.0001&&
            Straighten(full,100,10).Angle== -5.7&&Straighten(full,-100,-10).Angle== -5.7,
            "锁定 16∶9 拖动到边缘，正反画线拉直结果一致");
        bool stopped=false;
        try{plan.Master(source,new(true));}catch(OperationCanceledException){stopped=true;}
        check(stopped&&!(plan with{Angle=double.NaN}).Valid&&!(plan with{Left=.97}).Valid,"取消计算和非法边界保护");
    }

    async Task CheckFraming48(string[] args,StreamWriter log,Action<bool,string> check)
    {
        CheckFramePixels(check);
        var e=new RoutedEventArgs();
        string folder=Directory.CreateDirectory(Path.Combine(App.Results,"取景-"+Guid.NewGuid().ToString("N"))).FullName;
        string frames=await SampleSequence(folder);
        var files=Directory.GetFiles(frames,"*.tif").Order().ToArray();
        SetWorkspace(Workbench.Photo);
        await OpenAsync(files[0],strip:files);
        PhotoGradePanel.IsExpanded=true;
        PhotoScopeClick(PhotoSky,e);AddPhotoMask(2);
        SetPhotoGradePoint(PhotoPoint with{Ev=.45f});
        await photoGradeTask;
        var original=CapturePhoto();
        var matte=photoMatte;
        int position=photoHistory.Position;
        await StartFraming(false);
        check(framingOpen&&FramingApply.IsEnabled&&frameSource!=null,"照片调色源进入裁剪编辑器 "+FramingHint.Text);
        RotateFraming(FramingClockwise,e);FramingAngle.Value=2.3;
        CloseFraming(FramingCancel,e);
        check(!framingOpen&&photoCrop==null&&photoHistory.Position==position,"取消草稿不改变照片与历史");
        await StartFraming(false);
        FramingRatio.SelectedIndex=4;FramingAngle.Value=4.8;
        FramingDistortion.Value=21;FramingVignette.Value=25;
        await framingPaint;
        var crop=frameDraft;
        await Snapshot("framing48.png");
        CloseFraming(FramingApply,e);await photoGradeTask;
        var (w,h)=crop.Size(360,240);
        check(photoCrop==crop&&photoRenderedCrop==crop&&photoHistory.Position==position+1&&
            photoGradeDisplay?.Bitmap.PixelWidth==w&&photoGradeDisplay.Bitmap.PixelHeight==h&&
            ReferenceEquals(matte,photoMatte)&&SamePhotoItems(original.Items)&&!PhotoEditing,
            $"单次应用保留天空、局部蒙版并按实际取景显示 {w} × {h}");
        check(ReplayEdit(false)&&photoCrop==null&&ReplayEdit(true)&&photoCrop==crop,"照片取景独立撤销重做");
        await photoGradeTask;
        string path=Path.Combine(folder,"照片.json");
        CapturePhoto().Save(path);
        var saved=PhotoRecipe.Read(path);
        check(saved.Version==6&&saved.Copy().Crop==crop&&original.Version<6,"照片 v6 保存复制，未校正配方仍用旧版本");
        await ApplyPhoto(original);await photoGradeTask;
        check(photoCrop==null&&photoGradeDisplay?.Bitmap.PixelWidth==360,"旧版调色配方还原原画幅");
        await ApplyPhoto(saved);await photoGradeTask;
        var target=Path.Combine(folder,"成片.tif");
        await ExportPhoto(target);
        var master=photoMaster!;
        check(master.Width==w&&master.Height==h&&photoRenderedCrop==crop&&developedNative,"单张原分辨率精算尺寸正确");
        await using(var input=File.OpenRead(target))
        {
            var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,input.AsRandomAccessStream());
            var rgba=await TiffPixels.Read(decoder,true,default);
            check(decoder.PixelWidth==w&&decoder.PixelHeight==h&&decoder.BitmapPixelFormat==BitmapPixelFormat.Rgba16&&
                Enumerable.Range(0,w*h).All(i=>rgba.AsSpan(8*i,6).SequenceEqual(master.Rgb16.AsSpan(i*6,6))),
                "读回 16 位 TIFF，所有通道与取景后的原片预览逐值一致");
        }
        ToggleCoordinates(PhotoCoordinates,e);await photoGradeTask;
        check(PhotoSourceSpace&&photoMaster?.Width==360&&photoRenderedCrop==null,"原图定位恢复未裁剪坐标");
        var second=Path.Combine(folder,"定位时导出.tif");
        await ExportPhoto(second);
        check(File.ReadAllBytes(second).SequenceEqual(File.ReadAllBytes(target)),"定位时导出与成片模式一致且只校正一次");
        ToggleCoordinates(PhotoCoordinates,e);await photoGradeTask;

        SetWorkspace(Workbench.Library);
        await ImportLibrary([frames]);
        SelectAssetRange(1,8);
        await TransferLibrary("time");await timeStripTask;await timeSeekTask;
        check(inTime&&clip?.Count==8,"延时导入 8 张连续 TIFF");
        var current=clip!;
        await StartFraming(true);
        RotateFraming(FramingClockwise,e);
        check(!FramingApply.IsEnabled,"刷新图像前不允许在旧图上操作新坐标");
        await framingPaint;
        keys=keys.Snapshot();
        CloseFraming(FramingApply,e);
        check(keys.Crop==null&&!framingOpen,"拒绝把旧草稿写回另一份配方");
        GradeTabClick(GradeLocal,e);GradeAdd(GradeRadial,e);
        GradeChange(LocalGrade!.At(0,false) with{Ev=.65f});
        await timeSeekTask;
        var before=keys;
        await StartFraming(true);
        RotateFraming(FramingClockwise,e);FramingRatio.SelectedIndex=6;FramingAngle.Value=-3.2;
        FramingDistortion.Value=-36;FramingVignette.Value=16;
        await framingPaint;
        var timeline=frameDraft;
        var size=timeline.Size(360,240);
        CloseFraming(FramingApply,e);await timeSeekTask;
        check(keys.Crop==timeline&&timeRenderedCrop==timeline&&ReferenceEquals(keys.Light,before.Light)&&
            ReferenceEquals(keys.Grades,before.Grades)&&ReferenceEquals(keys.Mask,before.Mask)&&
            timeBase?.Width==360&&GradeCanvas.Visibility==Visibility.Collapsed,"整段统一取景，去闪、分层和蒙版轨保留原图坐标");
        check(ReplayEdit(false)&&keys.Crop==null&&ReplayEdit(true)&&keys.Crop==timeline,"延时取景可撤销重做");
        await timeSeekTask;
        var keyfile=Path.Combine(folder,"延时.json");
        keys.Write(keyfile);var restored=TimeKeys.Read(keyfile,current);
        check(keys.ForStorage().Version==19&&restored.Crop==timeline&&restored.Version==before.Version&&
            restored.InnerVersion==null&&before.ForStorage().Version<19,"延时 v19 读取后调色布局、蒙版与取景独立");
        bool refused=false;
        try{TimeKeys.ValidateStored(keys.ForStorage() with{InnerVersion=19},current);}
        catch(InvalidDataException){refused=true;}
        check(refused,"拒绝无效的嵌套配方版本");
        var compare=LightComparison(current,timeBase!,keys,frameIndex);
        check(compare.Width==size.W*2&&compare.Height==size.H,"去闪双画面使用相同的竖幅取景");
        var first=current.Output(timeBase!,keys,frameIndex);
        ProofEnter(ProofOpen,e);await proofTask;await RunProof();
        var proof=proofCurrent!;
        check(proofCrop==timeline&&proof.Width==size.W&&proof.Height==size.H&&proofSource==null&&
            proofProxy!.Bgra.SequenceEqual(first.Bgra),"原片试算与延时工作台代理同一帧同一画幅");
        ProofStyle.SelectedIndex=1;await proofTask;
        var projected=proofAlpha!;
        check(projected.Length==size.W*size.H,"原片蒙版按最终画幅检查");
        await ChangeProofSpace();
        check(proofCrop==null&&proofCurrent?.Width==360&&proofSource!=null&&
            timeline.Coverage(proofAlpha!,360,240,default).SequenceEqual(projected),"切回原图修正时，蒙版与已取景选区逐像素对齐");
        CloseProof();await timeSeekTask;
        var exact=new List<MasterImage>();
        var render=new MasterRender(current,keys.Snapshot(),0,2);
        await Task.Run(()=>render.Render(null,(_,image)=>exact.Add(image),_=>{},default));
        check(exact.Count==2&&exact.All(m=>m.Width==size.W&&m.Height==size.H)&&
            exact[0].Rgb16.SequenceEqual(proof.Rgb16),"多帧原片回算与原片试算 RGB16 一致");
        int previewCount=0;
        var exported=await ExportTime(folder,(_,raw,img)=>{
            if(raw.Width==360&&img.Width==size.W&&img.Height==size.H)previewCount++;
        });
        check(exported!=null&&previewCount==8,"全部 8 帧代理导出使用统一画幅");
        var settings=new VideoSettings(false,false);
        var movie=await ExportMaster(folder,null,0,2,settings);
        check(movie!=null&&File.Exists(movie),"已校正帧直接回算输出 4K "+TimeNotice.Text);
        await InspectVideo(movie!,2,settings,log,check);
        EditAddClick(TimeToEdit,e);await editSeekTask;await editThumbTask;
        var firstCut=film.Cuts[0].Source;
        var edit=await Task.Run(()=>new EditProxy().Read(firstCut,0,default));
        check(firstCut.Keys.Crop==timeline&&edit.Bgra.SequenceEqual(first.Bgra)&&edit.Width==size.W,
            "剪辑交接后逐像素复用同一构图和调色");
        film.Trim(0,2);
        film.Append(new EditSource(current,keys with{Crop=crop},null));
        film.Trim(0,2);film.SetOptions(settings);
        var editedMovie=await ExportEdit(folder);
        check(editedMovie!=null&&film.Total==4&&film.Cuts.Length==2,"两种取景比例混合剪辑直接回算 4K "+EditNotice.Text);
        await InspectVideo(editedMovie!,film.Total,settings,log,check);
        SetWorkspace(Workbench.Time);await timeSeekTask;
        await SaveProject("取景检查",true,folder);
        var root=vault!.Folder;
        await OpenManagedProject(root,"open");await timeSeekTask;await photoGradeTask;
        check(photoCrop==crop&&keys.Crop==timeline&&film.Cuts[0].Source.Keys.Crop==timeline&&
            film.Cuts[1].Source.Keys.Crop==crop&&timeRenderedCrop==timeline,
            "工程重开保留单张、延时与剪辑的独立取景");
        check(await CloseProject(),"正常关闭取景工程");
        if(args.Length>=4)await CheckRawFraming(args.Skip(1).ToArray(),check);
        check(true,"取景验收完成");
    }

    async Task CheckRawFraming(string[] paths,Action<bool,string> check)
    {
        var (current,light)=await Task.Run(()=>Landscape.Import(paths,new Progress<int>(),default));
        int index=paths.Length/2;
        var raw=await Task.Run(()=>current.Read(index,1280,default));
        var crop=(Framing.Full(raw.Width,raw.Height) with{Angle=3.7,Distortion=24,Vignette=35}).FitRatio(16d/9);
        var k=TimeKeys.Create(current.Id).WithLight(light) with{
            Version=3,Mask=current.Source!.AutoMask,ContentId=current.Source.ContentId,Crop=crop};
        k.Tracks[1][0]=new(.35f,.5f,.6f);
        k.Tracks[3][0]=new(-.12f,.5f,.6f);
        var proxy=current.Output(raw,k,index);
        check(current.Source.Raw&&current.Count==paths.Length&&proxy.Width<raw.Width,
            $"星空 NEF {paths.Length} 张，带天地分层及去闪的代理 {proxy.Width} × {proxy.Height}");
        MasterImage? exact=null;
        await Task.Run(()=>new MasterRender(current,k,index,index+1).Render(null,(_,m)=>exact=m,_=>{},default));
        var result=exact!;
        var small=await Task.Run(()=>Rebin(result,proxy));
        long diff=0;
        for(int i=0;i<small.Bgra.Length;i++)diff+=Math.Abs(small.Bgra[i]-proxy.Bgra[i]);
        double mae=diff/(3d*proxy.Width*proxy.Height);
        check(result.Width>3840&&Math.Abs(result.Width-result.Height*16d/9)<=1.4&&mae<6,
            $"星空中间帧回算 {result.Width} × {result.Height}，缩回代理后 RGB 平均绝对偏差 {mae:F3} / 255");
        var detected=StarField.Detect(proxy.Bgra,proxy.Width,proxy.Height,default).Stars;
        var reference=StarField.Detect(small.Bgra,small.Width,small.Height,default).Stars;
        static double Distance(Star s,Star other)=>Math.Sqrt(Math.Pow(s.X-other.X,2)+Math.Pow(s.Y-other.Y,2));
        var errors=new List<double>();
        foreach(var s in detected.Take(150))
        {
            if(reference.Length==0)break;
            var nearest=reference.MinBy(p=>Distance(p,s));
            if(Distance(nearest,s)<3&&detected.MinBy(p=>Distance(p,nearest))==s)errors.Add(Distance(nearest,s));
        }
        errors.Sort();
        check(errors.Count>=20,$"代理与回算缩图的前 {Math.Min(detected.Length,150)} 个代理亮点中，{errors.Count} 对在 3 像素内互为最近邻");
        double median=errors[errors.Count/2],p90=errors[errors.Count*9/10];
        check(median<1&&p90<2,$"匹配亮点的质心距离中位 {median:F3}、P90 {p90:F3} 代理像素");

        SetWorkspace(Workbench.Photo);
        await OpenAsync(paths[index],strip:paths);
        await photoGradeTask;
        await StartFraming(false);
        FramingRatio.SelectedIndex=4;FramingAngle.Value=3.7;
        FramingDistortion.Value=24;FramingVignette.Value=35;
        await framingPaint;
        await Snapshot("framing48-nef.png");
        CloseFraming(FramingApply,new());await photoGradeTask;
        check(photoCrop!=null&&photoRenderedCrop==photoCrop&&photoGradeDisplay!=null,"单张 NEF 快速显影完成取景");
        await EnsurePhotoPrecision(viewRevision,load.Token);
        var full=photoMaster!;
        check(photoGradeSource!=null&&full.Width>3840&&Math.Abs(full.Width-full.Height*16d/9)<=1.4&&
            photoCrop!.Size(photoGradeSource.Width,photoGradeSource.Height)==(full.Width,full.Height),
            $"单张 NEF 原片取景精算 {full.Width} × {full.Height}");
        check((full.Width,full.Height)==(result.Width,result.Height),"单张与延时从不同预览尺寸设置相同取景，原片画幅一致");
    }
}
