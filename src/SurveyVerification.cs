using Microsoft.UI.Xaml;
using System.Text;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static SurveySample SyntheticSurvey(double sx,double sy,int noise=4,bool stars=true,bool single=false)
    {
        const int w=1152,h=720;
        byte[] bgra=new byte[w*h*4];
        var random=new Random(791);
        for(int i=0;i<w*h;i++)
        {
            byte value=(byte)(42+random.Next(-noise,noise+1));
            bgra[i*4]=bgra[i*4+1]=bgra[i*4+2]=value;bgra[i*4+3]=255;
        }
        foreach(int band in new[]{12,36})
        {
            int top=SurveyReader.Top(h,h/6,band);
            for(int row=0;row<3;row++)
            for(int col=0;col<24;col++)
            {
                int center=(top+20+row*40)*w+24+col*48;
                if(!stars)
                {
                    for(int c=0;c<3;c++)bgra[center*4+c]=210;
                    continue;
                }
                double width=single&&col>=6?sy:sx;
                for(int j=-12;j<=12;j++)
                for(int i=-12;i<=12;i++)
                {
                    byte v=(byte)Math.Round(155*Math.Exp(-.5*(i*i/(width*width)+j*j/(sy*sy))));
                    for(int c=0;c<3;c++)bgra[(center+j*w+i)*4+c]+=v;
                }
            }
        }
        return SurveyReader.FromFrame(new Frame(bgra,w,h,w,h,"合成",0),12,36,default);
    }
    static void SyntheticSurveyChecks(Action<bool,string> check)
    {
        ushort[] known=[0,16383,4095,127,1,2234,4010,12345];
        var packed=new byte[14];
        for(int i=0;i<known.Length;i++)
        for(int j=0;j<14;j++)
        {
            int bit=i*14+j;
            packed[bit/8]|=(byte)(((known[i]>>j)&1)<<(bit%8));
        }
        ushort[] unpacked=new ushort[known.Length];
        SurveyReader.Unpack(packed,unpacked);
        check(known.SequenceEqual(unpacked)&&SurveyReader.RawOffset(packed,packed.Length,1)==0,"14 位跨字节样值与不明布局拒绝");
        check(SurveyAnalysis.Indices(3,16,5,[1,5,8,9,18]).SequenceEqual(new[]{3,5,8,9,13,16}),"抽样保留区间首尾和去重后的关键帧");
        var normal=SyntheticSurvey(1.35,1.35);
        var wide=SyntheticSurvey(2.5,2.5);
        var trail=SyntheticSurvey(3.2,1.35);
        var noisy=SyntheticSurvey(1.35,1.35,14);
        var blocked=SyntheticSurvey(1,1,stars:false);
        var single=SyntheticSurvey(3.2,1.35,single:true);
        var records=Enumerable.Range(0,25).Select(i=>new SurveyRecord(i,new($"f{i}.tif",1,2),i switch
        {
            2=>wide,6=>trail,10=>noisy,12=>blocked,14=>SurveySample.Failed("测试读取失败"),
            16=>single,17=>normal with{Source="其他尺度"},_=>normal
        })).ToArray();
        var points=SurveyAnalysis.Analyze(records);
        check(points[2].Flags==SurveyFlag.Focus,$"圆形扩散标记失焦  {points[2].Status}  {points[2].Minor:F3} px");
        check(points[6].Flags==SurveyFlag.Trail,$"同向拉长标记拖线  {points[6].Status}  {points[6].Stretch:F3}×");
        check(points[10].Flags==SurveyFlag.Noise,$"背景波动标记噪声  {points[10].Status}  {points[10].Noise:F2}");
        check(points[12].Flags==SurveyFlag.Few&&points[12].Minor==0&&points[12].Noise>0,"遮挡及孤立热像素不冒充失焦，保留背景测量");
        check(points[14].Flags==SurveyFlag.Failed&&points[17].Flags==SurveyFlag.NoReference,"读取失败和不可比来源分开");
        check(points[16].Flags==0&&points.Count(p=>p.Flags!=0)==6,"局部拉长不当作全幅拖线，正常帧无标记");
        var light=noisy with{Zones=noisy.Zones.Select(z=>z with{Sky=z.Sky+5}).ToArray()};
        records[10]=records[10] with{Sample=light};
        check(SurveyAnalysis.Analyze(records)[10].Flags==SurveyFlag.Background,"亮度和波动同时上升提示复查背景，独立于噪声异常");
        var glare=noisy with{Zones=noisy.Zones.Select(z=>z with{Sky=z.Sky*3}).ToArray()};
        records[10]=records[10] with{Sample=glare};
        check(SurveyAnalysis.Analyze(records)[10].Flags==SurveyFlag.NoReference,"背景亮度跃变时不将亮度差归因为噪声");
    }
    // Controlled degradations of a separate in-memory copy of the real
    // sensor strips. Kernels stay on the original Bayer colour phase.
    static SurveyPoint[] SurveyControls51(SurveyRecord[] actual)
    {
        const int w=SurveyReader.W,h=SurveyReader.Rows,height=SurveyReader.H;
        const int center=600;
        var original=actual[center].Input;
        using var file=Landscape.Lock(original);
        byte[] header=new byte[384*1024],packed=new byte[SurveyReader.Pitch*h];
        file.ReadExactly(header);
        int start=SurveyReader.RawOffset(header,header.Length,file.Length);
        if(start==0)throw new IOException("控制试验需要可读取的原始传感器数据");
        ushort[] raw=new ushort[w*h],test=new ushort[w*h];
        var rng=new Random(380);
        var controls=new[]{new List<SurveyZone>(),new List<SurveyZone>(),new List<SurveyZone>()};
        foreach(int percent in new[]{12,36})
        {
            int y0=SurveyReader.Top(height,h,percent);
            file.Position=start+(long)y0*SurveyReader.Pitch;
            file.ReadExactly(packed);
            for(int y=0;y<h;y++)
                SurveyReader.Unpack(packed.AsSpan(y*SurveyReader.Pitch,SurveyReader.Pitch),raw.AsSpan(y*w,w));
            for(int kind=0;kind<3;kind++)
            {
                raw.CopyTo(test,0);
                for(int y=6;y<h-6;y++)
                for(int p=w*y+6;p<w*(y+1)-6;p++)
                {
                    int a=raw[p];
                    if(kind==0)
                    {
                        int v=0;
                        for(int j=-4;j<=4;j+=2)for(int i=-4;i<=4;i+=2)
                            v+=(6-Math.Abs(i))*(6-Math.Abs(j))*raw[p+j*w+i];
                        test[p]=(ushort)((v+162)/324);
                    }
                    else if(kind==1)
                        test[p]=(ushort)((raw[p-4]+2*raw[p-2]+2*a+2*raw[p+2]+raw[p+4]+4)/8);
                    else test[p]=(ushort)Math.Clamp(a+rng.Next(-200,201),0,16383);
                }
                SurveyMeasure.Strip(test,w,h,height,y0,16383,true,controls[kind],default);
            }
        }
        var sequence=actual[(center-19)..(center+20)];
        int[] at=[15,19,23];
        for(int k=0;k<3;k++)
        {
            var source=sequence[at[k]];
            sequence[at[k]]=source with{Sample=source.Sample with{Zones=controls[k].ToArray()}};
        }
        var result=SurveyAnalysis.Analyze(sequence);
        return at.Select(i=>result[i]).ToArray();
    }
    static void SurveyReport(SurveyPoint[] points,StreamWriter log)
    {
        using var csv=new StreamWriter(Path.Combine(App.Results,"quality51.csv"),false,new UTF8Encoding(true));
        csv.WriteLine("区间帧号,序列帧号,文件名,来源,取样星点,星宽px,长轴px,长短轴比,背景残差MAD,背景电平,相邻星宽,相邻轴比,相邻背景残差,相邻背景电平,变宽区域,拉长区域,噪声升高区域,同步变亮区域,结果");
        foreach(var p in points)
            csv.WriteLine(FormattableString.Invariant($"{p.Index-points[0].Index+1},{p.Index+1},{p.Name},{p.Sample.Source},{p.Sample.Count},{p.Minor:F5},{p.Major:F5},{p.Stretch:F5},{p.Noise:F4},{p.Sky:F2},{p.UsualMinor:F5},{p.UsualStretch:F5},{p.UsualNoise:F4},{p.UsualSky:F2},{p.Wider},{p.Longer},{p.Noisier},{p.Brighter},{p.Status}"));
        foreach(var g in points.GroupBy(q=>q.Status))log.WriteLine($"{g.Key}   {g.Count()} 帧   {string.Join(", ",g.Take(8).Select(p=>p.Name))}");
        for(int k=0;k<4;k++)
        {
            var sorted=points.Where(p=>SurveyValue(p,k)>0).OrderBy(p=>SurveyValue(p,k)).ToArray();
            if(sorted.Length==0)continue;
            log.WriteLine($"{SurveyKeys[k]}    {SurveyValue(sorted[0],k):F4}…{SurveyValue(sorted[^1],k):F4}    中位 {StarQuality.Median(sorted.Select(p=>SurveyValue(p,k)).ToArray()):F4}    最高 {sorted[^1].Name}");
        }
    }
    async Task CheckSurvey51(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SyntheticSurveyChecks(check);
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Time);SurveyOpen(this,e);
        check(surveyOpen&&SurveyFolder.IsEnabled&&!SurveyRun.IsEnabled,"空时间线可以直接选择原片目录");
        if(args.Length>1)
        {
            var records=await Task.Run(()=>File.ReadLines(Path.Combine(App.Results,"raw51.jsonl"))
                .Select(s=>JsonSerializer.Deserialize<SurveyRecord>(s)!).OrderBy(r=>r.Index).ToArray());
            await ChooseSurvey(ct=>Task.Run(()=>SurveyDirectory(args[1],ct),ct));
            var take=surveyTakes.First(s=>s.Files.Any(f=>f.Path.EndsWith("DSC_6301.NEF",StringComparison.OrdinalIgnoreCase)));
            int begin=Array.FindIndex(take.Files,f=>f.Path.EndsWith("DSC_6301.NEF",StringComparison.OrdinalIgnoreCase));
            var inputs=take.Files.Skip(begin).Take(1200).ToArray();
            check(records.Length==1200&&records.Select((r,i)=>r.Index==i&&r.Sample.Zones.Length==8&&r.Sample.Source=="NEF 14 位").All(ok=>ok)&&
                inputs.SequenceEqual(records.Select(r=>r.Input)),"1200 份分区结果与门涯文件夹逐帧核对路径、大小及修改时间，9600 区");
            SurveyTake.SelectedIndex=Array.IndexOf(surveyTakes,take);
            SurveyFirst.Value=begin+1;SurveyLast.Value=begin+1200;
            SurveyStep.Value=600;
            SurveyStart(this,e);
            await surveyJob!.Completion;await Task.Delay(90);
            check(surveyJob.State==JobState.Done&&surveyPoints.Length==3&&surveyPoints.All(p=>
                p.Sample.Zones.SequenceEqual(records[p.Index-begin].Sample.Zones)),"通过任务中心独立复算首中尾，逐区域读数一致 "+surveyJob.Detail);
            var points=await Task.Run(()=>SurveyAnalysis.Analyze(records.Select(r=>r with{Index=r.Index+begin}).ToArray()));
            SurveyReport(points,log);
            var controls=await Task.Run(()=>SurveyControls51(records));
            foreach(var p in controls)
                log.WriteLine($"受控退化 · {p.Status} · 星宽 {p.Minor:F3} 长轴 {p.Major:F3} 轴比 {p.Stretch:F3} 噪声 {p.Noise:F2} · {p.Sample.Count} 星");
            check(controls[0].Flags==SurveyFlag.Focus&&controls[1].Flags==SurveyFlag.Trail&&controls[2].Flags==SurveyFlag.Noise,
                "实拍像素副本分别加入扩散、定向拉长和随机噪声，识别三种变化，原始清单不含测试值");
            SurveyStep.Value=1;PublishSurvey(points);
            await Task.Delay(200);
            check(SurveyLines.Children.Count>4&&SurveyList.Items.Count>0&&surveyPoints.Length==1200,"1200 帧曲线、复查清单进入工作台");
            var hit=AtSurveyX(SurveyX(points[699]));
            SelectSurvey(hit);
            check(hit.Index==begin+699&&surveySelected!.Name=="DSC_7000.NEF","曲线按文件夹真实帧号准确选取区间第 700 帧");
            SurveyFilter.SelectedIndex=8;await Task.Delay(60);
            check(surveySelected==points.MaxBy(p=>p.Stretch),"按拉长程度排序选中最高帧");
            var target=points.FirstOrDefault(p=>p.Has(SurveyPoint.Alerts))??points.FirstOrDefault(p=>p.Has(SurveyFlag.Background));
            if(target!=null){SurveyFilter.SelectedIndex=0;SelectSurvey(target);}
            await surveyRendering;
            check(surveyPhoto!=null&&SurveyZones.Children.Count>=8,"门涯全图显示取样范围  "+SurveyEmpty.Text);
            await Snapshot("quality51.png");
            SurveyDetail(this,e);await surveyRendering;
            check(surveyPhoto is {Width:>8000}&&surveyDetail&&SurveyPhoto.Source!=null,"门涯指定原片 100% 回看  "+SurveySource.Text+"  "+SurveyEmpty.Text);
            await Snapshot("quality51-detail.png");
            SurveyFilter.SelectedIndex=9;await Task.Delay(60);await surveyRendering;
            check(surveySelected==points.MaxBy(p=>p.Noise)&&!surveyDetail&&surveyPhoto!=null,"快速切换后只显示最新帧，定位最高噪声 "+surveySelected!.Name);
            await Snapshot("quality51-noise.png");
        }
        HideSurvey();ResetSurvey();
        var folder=Directory.CreateDirectory(Path.Combine(App.Results,"巡检-"+Guid.NewGuid().ToString("N"))).FullName;
        string still=await SampleSequence(folder);
        var files=Directory.GetFiles(still,"*.tif").Order().ToArray();
        await OpenTime("",2,files);await timeStripTask;await timeSeekTask;
        var prior=keys;bool dirty=timeDirty;int history=timeHistory.Position;
        SurveyOpen(this,e);
        check(SurveyLinked&&surveyData!.Files.Length==8,"自动关联当前 TIFF 延时序列");
        jobs.Pause(true);
        SurveyStart(this,e);var pending=surveyJob!;
        SurveyStart(this,e);jobs.Pause(false);await pending.Completion;await Task.Delay(90);
        check(pending.State==JobState.Cancelled&&surveyPoints.Length==0&&!SurveyBusy,"取消排队任务，不发布部分结果");
        SurveyStart(this,e);HideSurvey();
        await surveyJob!.Completion;await Task.Delay(90);
        check(surveyJob.State==JobState.Done&&surveyPoints.Length==8&&!surveyOpen&&surveyPoints.All(p=>p.Has(SurveyFlag.Few)),
            "后台巡检完成，非星空帧不误报失焦或拖线  "+surveyJob.Detail);
        SurveyOpen(this,e);await Task.Delay(150);
        check(SurveyList.Items.Count==8&&TimeSurveyMarks.Children.Count==8,"重返巡检保留清单与时间线标记");
        SelectSurvey(surveyPoints[^1]);SurveyMove(SurveyAfterMark,e);
        check(surveySelected!.Index==0,"下一个标记循环定位首帧");
        SurveyMove(SurveyPriorMark,e);await surveyRendering;
        check(surveySelected.Index==7&&surveyPhoto!=null,"上一个标记循环回末帧");
        await LocateSurvey();
        check(!surveyOpen&&timeLoaded==7&&frameIndex==7&&ReferenceEquals(prior,keys)&&history==timeHistory.Position&&timeDirty==dirty,
            "定位到当前时间线，不改配方、历史和编辑状态");
        var old=clip;clip=clip! with{};RefreshSurveyEntry();
        check(surveyData==null&&surveyPoints.Length==0&&TimeSurveyMarks.Children.Count==0,"序列身份变化后清除旧标记和跳转");
        clip=old;
        var handoff=PrepareSequence(files,true,1,files.Select(StackInput.Read).ToArray());
        SurveyOpen(this,e);await timeProxy!.Completion;await Task.Delay(100);
        check(!handoff.IsCompleted&&ReferenceEquals(clip,old),"代理完成后在巡检期间保留原序列");
        HideSurvey();await handoff;await timeSeekTask;await timeStripTask;
        check(timeLoaded==1&&!ReferenceEquals(clip,old),"离开巡检后接入等待中的代理序列");
        var one=StackInput.Read(files[0]);
        var errors=await SurveyScan.Run([one,one with{Size=one.Size+1},one],[0,1,2],12,36,(_,_)=>{},default);
        check(errors[0].Sample.Error==null&&errors[1].Sample.Error!=null&&errors[2].Sample.Error==null,"素材变化仅标记对应帧，不阻断后续巡检");
        check(!SurveyBusy&&!surveyOpen&&jobs.ActiveCount==0,"画质巡检验收完成");
    }
}
