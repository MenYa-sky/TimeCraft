using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static bool EqualsRegion(MasterImage full,MasterImage patch,ProofArea a)
    {
        if(patch.Width!=a.Width||patch.Height!=a.Height)return false;
        for(int y=0;y<a.Height;y++)
            if(!full.Rgb16.AsSpan(((a.Y+y)*full.Width+a.X)*6,a.Width*6)
                .SequenceEqual(patch.Rgb16.AsSpan(y*a.Width*6,a.Width*6)))return false;
        return true;
    }
    static void InspectPixels50(Action<bool,string> check)
    {
        const int w=1201,h=841;
        var bytes=new byte[6*w*h];var raw=MemoryMarshal.Cast<byte,ushort>(bytes);
        var rng=new Random(50);
        for(int i=0;i<w*h;i++)
        {
            ushort level=(ushort)(9500+rng.Next(-210,211));
            raw[3*i]=raw[3*i+1]=raw[3*i+2]=level;
        }
        foreach(int x in new[]{90,w-91})foreach(int y in new[]{60,h-61})
        for(int j=-12;j<=12;j++)for(int i=-12;i<=12;i++)for(int c=0;c<3;c++)
        {
            double scale=(1-c)*.002;
            double dx=i-(x-w/2)*scale,dy=j-(y-h/2)*scale;
            raw[3*((y+j)*w+x+i)+c]+=(ushort)(39000*Math.Exp(-(dx*dx+dy*dy)/6));
        }
        var input=new MasterImage(w,h,bytes);
        var profile=new LensProfile("test","test",50,2,1,1,1.5,null,null,new(-.55,0,0));
        var f=Framing.Full(w,h) with{Optics=LensCorrection.From(profile) with{Red=2,Blue=-2}};
        var result=LensInspection.Inspect(input,f,218,154,1,true,0,0,LensComparison.Aligned,false,default);
        var stars=result.Tiles.SelectMany(t=>t.Quality.Stars).ToArray();
        check(stars.Length==4&&result.Tiles.All(t=>t.Quality.Stars.Length==1),"四角在同一绿通道位置各测得一颗孤立星");
        check(stars.All(s=>s.Offset0>1&&s.Offset1<.12&&s.Radius1<s.Radius0),
            $"已知偏移的四角星点，最大残差 {stars.Max(s=>s.Offset1):F3} px，校正后半径收敛");
        var noise=result.Tiles.Select(t=>t.Quality.Background).ToArray();
        check(noise.All(n=>n.Measured&&n.After>n.Before*1.35&&Math.Abs(n.Ev-Math.Log2(n.After/n.Before))<.2),
            $"线性光暗部波动随增益变化，四角倍率 {string.Join(" / ",noise.Select(n=>n.Ratio))}");
        var color=LensInspection.Inspect(input,f with{Optics=f.Optics! with{Shading=0}},218,154,1,true,0,0,LensComparison.Color,true,default);
        check(color.Tiles.All(t=>t.Quality.Background is {Measured:true} m&&m.Before==m.After&&m.Ev==0)&&
            stars.SequenceEqual(color.Tiles.SelectMany(t=>t.Quality.Stars)),"仅校正色差不会误报暗角噪声，显示提亮不影响星点读数");
        var none=LensInspection.Inspect(input,Framing.Full(w,h),240,206,2,false,.5,.5,LensComparison.Aligned,false,default).Tiles[0];
        check(none.Left.Bgra.SequenceEqual(none.Right.Bgra)&&none.Quality.Stars.Length==0,"无校正逐像素一致，平场不误报星点");
        var invalid=new MasterImage(96,96,new byte[96*96*6]);
        var test=MemoryMarshal.Cast<byte,ushort>(invalid.Rgb16);
        for(int j=0;j<5;j++)for(int i=0;i<5;i++)for(int c=0;c<3;c++)test[3*((30+j)*96+30+i)+c]=ushort.MaxValue;
        test[3*(61*96+61)+1]=54000;
        var rejected=StarQuality.Read(invalid,invalid,invalid,default);
        check(rejected.Stars.Length==0&&!rejected.Background.Measured,"拒绝过曝星、孤立坏点和全黑背景的虚假读数");
        for(int y=0;y<96;y++)for(int x=0;x<96;x++)
        {
            ushort value=(ushort)(9500+(((x|y)&1)==0?rng.Next(-420,421):0));
            for(int c=0;c<3;c++)test[(y*96+x)*3+c]=value;
        }
        var phase=StarQuality.Read(invalid,invalid,invalid,default);
        var clipped=new MasterImage(96,96,Enumerable.Repeat((byte)255,96*96*6).ToArray());
        check(phase.Background.Measured&&phase.Background.Before==phase.Background.After&&
            !StarQuality.Read(invalid,invalid,clipped,default).Background.Measured,
            "周期噪声只出现在偶数行偶数列时仍可测量，校正后剪切的背景不参与计算");
        var big=Framing.Full(10001,8001) with{Optics=new(null,false,false,0,3,-3)};
        var largeMap=new Framing.Map(big,10001,8001);
        var origin=new MasterImage(161,161,new byte[161*161*6]);
        var fixedStar=new MasterImage(161,161,new byte[161*161*6]);
        var p0=MemoryMarshal.Cast<byte,ushort>(origin.Rgb16);
        var p1=MemoryMarshal.Cast<byte,ushort>(fixedStar.Rgb16);
        for(int j=-10;j<=10;j++)for(int i=-10;i<=10;i++)for(int c=0;c<3;c++)
        {
            int dx=15*(c-1),dy=12*(c-1);
            ushort value=(ushort)(47000*Math.Exp(-(i*i+j*j)/6d));
            p0[3*((80+j+dy)*161+80+i+dx)+c]=p1[3*((80+j)*161+80+i)+c]=value;
        }
        var far=StarQuality.Read(origin,fixedStar,fixedStar,default,largeMap,new(0,0,161,161,1));
        check(far.Stars is [{Offset0:>19,Offset1:<.01}],"大画幅边角预测偏移超过 19 px 时仍能配对同一颗星");

        var combined=f.Rotate(true).FitRatio(.8) with{Angle=-3.2,Distortion=24,Vignette=14};
        var map=new Framing.Map(combined,w,h);
        var full=combined.Master(input,default);
        var areas=LensInspection.Areas(map.W,map.H,302,278,2,true,.035,.05);
        check(areas[0].X+areas[1].X+areas[1].Width==map.W&&areas[0].Y+areas[2].Y+areas[2].Height==map.H&&
            areas.All(a=>a.Width==151&&a.Height==139&&a.Zoom==2),"四角 200% 共用倍率，水平与垂直偏移镜像同步");
        check(areas.All(a=>EqualsRegion(full,Framing.Region(input,map,a,true,true,default),a)),
            "旋转、裁剪、拉直、畸变、色差与暗角组合，四角 RGB16 和整帧输出逐值一致");
        var original=LensInspection.Inspect(input,combined,300,240,4,true,0,0,LensComparison.Original,false,default);
        check(original.Tiles.All(t=>t.Left.Width==300&&t.Right.Height==240),"未校正原片保留原生采样，400% 显示尺寸正确");
        var middle=LensInspection.Inspect(input,combined,101,91,1,false,.4,.6,LensComparison.Original,false,default).Tiles[0];
        var center=map.Source(middle.Area.X+50,middle.Area.Y+45);
        int sample=3*((int)Math.Round(center.Y)*w+(int)Math.Round(center.X));
        check(middle.Left.Bgra[4*(45*101+50)+1]==(raw[sample+1]+128)/257,
            "旋转并裁剪后，未校正原片左侧中心对应成片中心指向的原生像素");
        bool cancel=false;
        try{LensInspection.Inspect(input,combined,200,160,1,false,0,0,LensComparison.Color,false,new(true));}
        catch(OperationCanceledException){cancel=true;}
        check(cancel,"已取消的请求不进入原片取样");
    }

    async Task AwaitInspect50()
    {
        await inspectLoadTask;await Task.Delay(70);
        Task paint;
        do{paint=inspectPaintTask;await paint;await Task.Delay(40);}while(!ReferenceEquals(paint,inspectPaintTask));
        if(inspection==null||!FramingApply.IsEnabled)
            throw new InvalidDataException("未完成原片试算 · "+InspectMessage.Text+" · "+FramingHint.Text);
    }
    static void WriteInspection50(StreamWriter log,LensInspection d,string section)
    {
        for(int i=0;i<d.Tiles.Length;i++)
        {
            var tile=d.Tiles[i];var q=tile.Quality;var b=q.Background;var a=tile.Area;
            string where=d.Tiles.Length==4?CornerTitles[i]:"局部";
            string color=q.Stars.Length>0?$"平均色偏中位 {q.Med(s=>s.Offset0):F3} → {q.Med(s=>s.Offset1):F3} px":"星点不足";
            log.WriteLine($"{section} · {where} · {a.X},{a.Y} {a.Width} × {a.Height} · {q.Stars.Length} 颗 · {color} · 背景 {b.Samples} 点 {b.Ratio} ({b.Ev:F3} EV)");
        }
    }

    async Task CheckInspection50(string[] args,StreamWriter log,Action<bool,string> check)
    {
        InspectPixels50(check);
        var e=new RoutedEventArgs();
        string root=Directory.CreateDirectory(Path.Combine(App.Results,"分屏-"+Guid.NewGuid().ToString("N"))).FullName;
        string samples=await SampleSequence(root);
        var files=Directory.GetFiles(samples,"*.tif").Order().ToArray();
        SetWorkspace(Workbench.Photo);
        await OpenAsync(files[0],strip:files);await photoGradeTask;
        PhotoGradePanel.IsExpanded=true;PhotoScopeClick(PhotoSky,e);AddPhotoMask(2);
        SetPhotoGradePoint(PhotoPoint with{Ev=.45f});await photoGradeTask;
        int position=photoHistory.Position;
        await StartFraming(false);FramingVignette.Value=33;RedScale.Value=.3;await framingPaint;
        var draft=frameDraft;var preview=photoGradeSource;
        BeginInspection();await AwaitInspect50();
        check(inspection!.Tiles.Length==4&&inspectSource is {Width:360,Height:240}&&ReferenceEquals(preview,photoGradeSource),
            "TIFF 单张带局部调色从原片取样，不替换编辑器预览");
        var original=inspectSource!;
        InspectLayout(InspectPair,e);await AwaitInspect50();
        check(inspection.Tiles.Length==1&&inspectHits.Count==2,"切换为左右分屏");
        InspectMode.SelectedIndex=3;InspectZoomClick(Inspect4,e);await AwaitInspect50();
        check(inspection.Tiles[0].Area.Zoom==4&&ReferenceEquals(original,inspectSource),"原生像素模式和 400% 放大复用已计算原帧");
        LeaveInspection();await framingPaint;
        check(!inspecting&&inspectSource==null&&frameDraft==draft&&FramingApply.IsEnabled,"返回取景仍保留校正草稿并释放检查图");
        CloseFraming(FramingApply,e);await photoGradeTask;
        check(photoCrop==draft&&photoHistory.Position==position+1,"原片检查不增加历史，应用草稿只记一步");
        await EnsurePhotoPrecision(viewRevision,load.Token);
        var actual=photoMaster!;
        var expected=draft.Master(original,default);
        check(actual.Rgb16.SequenceEqual(expected.Rgb16),"从私有试算生成的成片与主工作台精确调色逐值一致");

        var raw=args.Skip(1).ToArray();
        if(raw.Length>=3)
        {
            await OpenAsync(raw[raw.Length/2],strip:raw);await photoGradeTask;
            await StartFraming(false);await AutoLens();await framingPaint;
            var input=photoGradeSource;int edge=Edge;
            check(frameDraft.Optics is {Color:true,Shading:>0},"实拍星空已启用横向色差和暗角 "+LensApplied.Text);
            BeginInspection();await AwaitInspect50();
            var d=inspection!;
            check(ReferenceEquals(input,photoGradeSource)&&edge==Edge&&inspectSource!.Width>6000&&d.Tiles.Length==4&&inspectHits.Count==8,
                $"单张 NEF 读取 RGB16，校正后 {d.Width} × {d.Height}，四角共 8 个原片视窗");
            WriteInspection50(log,d,"单张");
            await Snapshot("inspect50-photo.png");
            InspectLift.IsChecked=true;InspectLiftClick(InspectLift,e);await AwaitInspect50();
            check(d.Tiles.Zip(inspection.Tiles).All(p=>p.First.Quality.Background==p.Second.Quality.Background&&
                p.First.Quality.Stars.SequenceEqual(p.Second.Quality.Stars)),"屏幕提亮 ×4 不改变星点与暗部读数");
            var plan=frameDraft;
            await Task.Run(()=>{
                var all=plan.Master(inspectSource!,default);
                check(inspection.Tiles.All(t=>t.Right.Bgra.SequenceEqual(
                    t.Area.Sample(all.Width,all.Height,all,null,0,true).Bgra)),"实拍四角显示与整幅回算后的相同区域逐值一致");
            });
            var tile=d.Tiles[3].Area;
            PanInspect(d,tile,3,-42,-28);QueueInspection();await AwaitInspect50();
            check(inspection.Tiles[0].Area is {X:42,Y:28},"从右下角向内平移，左上角同步移动 42、28 像素");
            InspectLift.IsChecked=false;
            int best=Enumerable.Range(0,4).MaxBy(i=>d.Tiles[i].Quality.Stars.Length);
            InspectLayout(InspectPair,e);
            inspectX=best%2==0?0:1;inspectY=best<2?0:1;
            InspectMode.SelectedIndex=1;QueueInspection();await AwaitInspect50();
            var q=inspection.Tiles[0].Quality;
            WriteInspection50(log,inspection,"单张");
            check(q.Stars.Length>0,"实拍星空局部找到有效星点");
            inspectStar=0;DrawInspection();
            check(InspectSample.Text.Contains("星点 1")&&InspectRed.Text.Contains("px")&&InspectBlue.Text.Contains("px"),"可查看单颗星点红绿、蓝绿和半径");
            await Snapshot("inspect50-star.png");
            InspectMode.SelectedIndex=2;LensGain.Value=51;LensGain.Value=0;await AwaitInspect50();
            check(inspection.Tiles[0].Left.Bgra.SequenceEqual(inspection.Tiles[0].Right.Bgra)&&
                inspection.Tiles[0].Quality.Background is {Measured:true} m&&m.After==m.Before,
                "连续调整暗角时仅发布最新结果，零补偿两侧一致");
            CloseFraming(FramingCancel,e);
            check(!inspecting&&photoCrop==null&&inspectSource==null,"取消检查中的未应用草稿不写回照片");
            files=raw;
        }
        SetWorkspace(Workbench.Time);
        int index=files.Length/2;
        await OpenTime("",index,files);await timeStripTask;await timeSeekTask;
        var prior=keys;var current=timeBase;
        await StartFraming(true);
        if(raw.Length>=3)await AutoLens();else FramingVignette.Value=37;
        await framingPaint;
        var active=frameDraft;
        BeginInspection();await AwaitInspect50();
        check(inspecting&&inspectIndex==index&&inspectSource!=null&&inspection!.Width==active.Size(inspectSource.Width,inspectSource.Height).W,
            $"延时从原始素材回算第 {index+1} 帧，检查画幅 {InspectSize.Text}");
        WriteInspection50(log,inspection!,"延时");
        InspectMode.SelectedIndex=2;await AwaitInspect50();
        await Snapshot("inspect50-time.png");
        RequestInspection(0);InspectRetryClick(InspectRetry,e);
        check(!inspectLoading&&inspection==null&&!FramingApply.IsEnabled,"中止试算立即清空旧读数和画面");
        InspectFrame.Value=index+2;InspectSeekClick(InspectGo,e);await AwaitInspect50();
        check(inspectIndex==index+1&&InspectFile.Text.Contains(clip!.Centers[index+1])&&frameIndex==index&&
            ReferenceEquals(timeBase,current)&&ReferenceEquals(keys,prior),"试算指定帧不移动主时间线，先前取消结果不能覆盖当前帧");
        CloseFraming(FramingApply,e);await timeSeekTask;
        check(!inspecting&&keys.Crop==active&&frameIndex==index&&ReplayEdit(false)&&keys.Crop==prior.Crop,
            "检查中应用整段校正并撤销，不改变原播放头");
        await timeSeekTask;
        await DrainInspection();
        check(!framingOpen&&!inspecting&&inspectSource==null&&inspection==null&&!timeBusy,"原片分屏检查完成");
    }
}
