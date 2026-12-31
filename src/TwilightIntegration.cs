using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckTwilight71(string[] args,StreamWriter log,Action<bool,string> check)
    {
        TwilightCheck.Run(check);
        LightBand Step(int mode,bool exif,bool camera)
        {
            var meter=new LayerLight.Meter(60,0);
            float[]? last=null;
            for(int i=0;i<60;i++)
            {
                float level=-4+.012f*i+(i>=25?-.32f:0);
                var row=Enumerable.Repeat(level,770).ToArray();
                if(mode==1&&i is 25 or 26)row[1]+=.8f;
                row[^1]=0;row[^2]=mode==2&&i==25?1:0;
                if(mode==3&&i==40)for(int j=0;j<384;j++)row[j]+=.7f;
                meter.Add(i,row,last);last=row;
            }
            var hints=Enumerable.Repeat(exif?(byte)1:(byte)0,60).ToArray();
            hints[0]=0;if(camera)hints[25]=Twilight.Gain(mode==4?-.04:-.32);
            return meter.Finish(1,hints:hints);
        }
        var known=Step(0,true,true);
        var scene=Step(0,true,false);
        check(known.Steps[25]&&!known.Locked(25)&&known.Ev(25)>.05&&known.Valid(60),"调档优先于整层的脉冲判定");
        check(scene.Locked(25)&&scene.Ev(25)==0&&scene.Steps.All(x=>!x),"相同画面亮度阶跃，固定拍摄参数时保护现场光变化");
        check(Step(0,false,false).Steps[25],"无 EXIF 按画面识别持续调档");
        check(Step(1,true,true).Locked(25)&&Step(2,true,true).Locked(25)&&Step(3,true,true).Locked(40),"调档并发的局部亮光、流星和相邻全幅闪光均受保护");
        check(!(known with{ExposureHints=new byte[5]}).Valid(60)&&!(known with{ExposureHints=Enumerable.Repeat((byte)255,60).ToArray()}).Valid(60),"拒绝损坏的调档凭据");
        check(Step(4,true,true).Locked(25),"微小调档与同方向大幅现场灯光并发，优先保护灯光");
        var missing=Step(0,false,false);
        var support=Enumerable.Range(0,60).Select(i=>-4+.012f*i).ToArray();
        var reference=(missing with{Reference=new(.1,.1,.7,.3),FullLayer=support}).Fit();
        check(reference.Valid(60)&&reference.Steps.All(v=>!v)&&Math.Abs(reference.Ev(25))<.001f&&
            !(reference with{FullLayer=null}).Valid(60),"无整层支持时小参考框的持续亮光不会被误作调档");
        var match=(reference with{FullLayer=(float[])reference.Levels.Clone()}).Fit();
        check(match.Valid(60)&&match.Steps[25]&&match.Ev(25)==missing.Ev(25),"参考框与整层同向同幅时正常过渡");
        check(Twilight.Gain(0)==1&&Twilight.Gain(double.NaN)==0&&Twilight.Stops(Twilight.Gain(3))<2&&
            Math.Abs(Twilight.Stops(Twilight.Gain(-.35))+.35)<.008,"EXIF 补偿带符号、限幅且量化误差不超过 1/128 EV");
        if(args.Length<3)return;
        SetWorkspace(Workbench.Time);
        string output=Directory.CreateDirectory(args[2]).FullName;
        var ct=CancellationToken.None;
        var sw=Stopwatch.StartNew();
        var inputs=Enumerable.Range(9687,237).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")).ToArray();
        int[] shifts=[12,20,26,33,39,46,52,57,69,81,93,105,117,131,142,152,160,168,175,182,189,197,208,223];
        var progress=new Progress<int>(i=>{if(i%24==0||i==inputs.Length)log.WriteLine($"晨光代理 {i} / {inputs.Length}  {sw.Elapsed.TotalSeconds:F1} s");});
        var loaded=await Task.Run(()=>Landscape.Import(inputs,progress,ct));
        await OpenTime("",0,inputs,prepared:loaded);await timeStripTask;await timeSeekTask;
        var current=clip!;
        check(clip?.Count==237&&current.Source?.Raw==true&&timeLoaded==0&&keys.Light!=null,"DSC_9687–9923 连续 237 张 NEF 进入延时工作台");
        log.WriteLine("代理 "+current.Source!.ProxySummary);
        var old=keys.Snapshot();
        var original=old.ForStorage();
        check(original.Version==3&&TimeKeys.ValidateStored(original,current).Light!.Layers==null&&!DayNightOption.IsChecked.GetValueOrDefault(),"旧风光配方默认不启用日夜过渡");
        DayNightOption.IsChecked=true;LightSkyRounds.SelectedIndex=1;LightGroundRounds.SelectedIndex=1;
        check(LightOptions is {DayNight:true,SkyRounds:2,GroundRounds:2}&&keys.Light!.Layers==null,"选择曝光过渡与两轮去闪，分析前不动旧画面");
        await AnalyzeTime();await timeSeekTask;
        var pair=keys.Light!.Layers!;
        check(pair?.Options.DayNight==true&&pair.Split&&pair.Sky.Rendered?.Length==2&&pair.Ground.Rendered?.Length==2,
            "分层过渡完成，天空地景各重测两轮 "+TimeNotice.Text);
        var sky=pair!.Sky;var land=pair.Ground;
        check(shifts.SequenceEqual(Enumerable.Range(0,current.Count).Where(i=>sky.ExposureHints![i]>1))&&
            Twilight.Stops(sky.ExposureHints![223])>0&&Twilight.Stops(sky.ExposureHints![12])<0,"相机 EXIF 的 24 次调档与独立读取清单逐帧相符");
        void Score(LightBand band,string name)
        {
            var seen=Enumerable.Range(0,current.Count).Where(i=>band.Steps.Length>i&&band.Steps[i]).ToArray();
            double Avg(Func<int,float> level)=>shifts.Average(i=>Math.Abs((double)level(i)-level(i-1)));
            double before=Avg(i=>band.Levels[i]),after=Avg(band.Visual);
            double delta=Math.Abs(band.Visual(current.Count-1)-band.Visual(0)-(band.Levels[^1]-band.Levels[0]));
            log.WriteLine(name+" 识别调档序号（从 0 起） "+string.Join(",",seen));
            log.WriteLine($"{name} 实际保护 {Enumerable.Range(0,current.Count).Count(band.Locked)}  起止残差 {delta:F6} EV");
            check(band.Valid(current.Count)&&seen.All(shifts.Contains)&&
                Enumerable.Range(0,current.Count).Where(band.Locked).All(i=>band.Ev(i)==0),name+" 调档位置可复核，受保护帧补偿为零");
            double max=shifts.Max(i=>Math.Abs(band.Levels[i]-band.Levels[i-1]));
            check(shifts.SequenceEqual(Enumerable.Range(0,current.Count).Where(i=>band.ExposureMarkers[i]))&&
                max<.035&&seen.Length==0,$"{name} 调档可逐帧定位，最大相邻差 {max:F6} EV，未误判为大阶跃");
            check(after<before&&delta<.1,
                $"{name} 额外过渡 {seen.Length}/24，全部 24 处相邻帧平均绝对亮度差 {before:F6} → {after:F6} EV，首末趋势偏差 {delta:F6} EV");
        }
        var csv=new StringBuilder("照片,曝光方向,相机变化EV,天空原始EV,天空补偿EV,天空实测EV,天空阶跃,天空保护,地景原始EV,地景补偿EV,地景实测EV,地景阶跃,地景保护\r\n");
        for(int i=0;i<current.Count;i++)
        {
            string Part(LightBand b)=>FormattableString.Invariant($"{b.Levels[i]:F6},{b.Ev(i):F6},{b.Visual(i):F6},{(b.Steps.Length>i&&b.Steps[i]?1:0)},{(b.Locked(i)?1:0)}");
            string state=sky.ExposureHints![i] switch{0=>"无",1=>"不变",_=>Twilight.Stops(sky.ExposureHints[i])>0?"增加":"减少"};
            csv.AppendLine($"{current.Centers[i]},{state},{Twilight.Stops(sky.ExposureHints[i]).ToString("F5",CultureInfo.InvariantCulture)},{Part(sky)},{Part(land)}");
        }
        string id=DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var csvFile=Path.Combine(output,"晨光曝光-"+id+".csv");
        await File.WriteAllTextAsync(csvFile,csv.ToString(),new UTF8Encoding(true));
        log.WriteLine(csvFile);
        Score(sky,"天空");Score(land,"地景");
        var stored=keys.ForStorage();
        bool Invalid(TimeKeys data)
        {
            try{TimeKeys.ValidateStored(data,current);return false;}catch(InvalidDataException){return true;}
        }
        check(stored.Version==22&&stored.SceneVersion==5&&Invalid(stored with{Version=5,SceneVersion=null})&&
            Invalid(original with{Version=22,SceneVersion=3}),"日夜配方 v22 拒绝伪装成旧格式和空壳升级");
        var graded=keys.WithGrades([GradeTrack.Create(1,0,0,GradePoint.Neutral,0).SetTone(20,0,.4f) with{Stellar=true}])
            with{Crop=Framing.Full(current.Width,current.Height) with{Angle=1.2}};
        var nested=JsonSerializer.Deserialize<TimeKeys>(JsonSerializer.SerializeToUtf8Bytes(graded.ForStorage()))!;
        var replayed=TimeKeys.ValidateStored(nested,current);
        check(nested is {Version:22,SceneVersion:21,InnerVersion:8}&&replayed.Crop==graded.Crop&&
            replayed.Grades![0].Stellar&&replayed.Light!.Layers!.Options.DayNight&&
            replayed.Light.Layers.Sky.Correction.SequenceEqual(sky.Correction),"取景和星空细节与日夜过渡共同保存重开");
        var pin=sky.Pin(57);
        check(pin.Locked(57)&&pin.Ev(57)==0&&pin.Valid(current.Count)&&pin.DayNight&&pin.Rendered==null&&
            !pin.Steps[57],"调档位置人工保护使本层补偿归零，保留过渡模式");
        string path=Path.Combine(output,"晨光日夜过渡-"+id+".json");
        await File.WriteAllBytesAsync(path,JsonSerializer.SerializeToUtf8Bytes(stored));
        var read=TimeKeys.Read(path,current);
        check(read.Light!.Layers!.Sky.Correction.SequenceEqual(sky.Correction)&&read.Light.Layers.Ground.Correction.SequenceEqual(land.Correction)
            &&read.Light.Layers.Options==pair.Options&&read.Light.Layers.Sky.Steps.SequenceEqual(sky.Steps),"保存重开配方，补偿、重测和标记一致");
        log.WriteLine(path);
        meterGround=false;LightControls();JumpExposure(NextExposure,new());await timeSeekTask;
        check(frameIndex==shifts[0]&&sky.ExposureMarkers[frameIndex]&&NextExposure.IsEnabled&&timeLoaded==frameIndex&&
            EventInfo.Text.Contains("无明显阶跃"),"界面定位到下一处调档，区分画面阶跃");
        await Snapshot("twilight71.png");
        var source=new EditSource(current,read,null);
        var edit=new EditProject([source],[new(source,54,64)],new(true,false));
        string project=edit.Save(output,ct);log.WriteLine(project);
        var restored=await EditProject.Load(project,_=>{},ct);
        check(restored.Sources[0].Keys.Light!.Layers!.Ground.Correction.SequenceEqual(land.Correction),"带日夜过渡的剪辑工程复用测光结果");
        int start=56;
        var samples=new Frame[2];
        for(int j=0;j<2;j++)samples[j]=current.Apply(await current.Read(start+j,1280,ct),read,start+j);
        var job=new MasterRender(current,read,start,start+2);
        await Task.Run(()=>job.Render(null,(i,image)=>{
            var p=samples[i-start];var q=Rebin(image,p);
            double error=0;
            for(int k=0;k<p.Bgra.Length;k++)if(k%4!=3)error+=Math.Abs(p.Bgra[k]-q.Bgra[k]);
            error/=3d*p.Width*p.Height;
            // This fixed Z7 II fixture develops at the same size as the V63 lossless still export.
            check(error<5&&image.Width==8280&&image.Height==5512&&image.Rgb16.LongLength==6L*8280*5512,
                $"{current.Centers[i]} 原片回算 {image.Width}×{image.Height}，与代理 RGB MAE {error:F4}/255");
        },_=>{},ct));
        log.WriteLine($"晨光总用时 {sw.Elapsed.TotalSeconds:F1} s");
    }
}
