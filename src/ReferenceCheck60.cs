using System.Globalization;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckProof60(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        await Task.Run(()=>ColorProofCheck.Run(check));
        string src=args[1],control=args[2],dest=args[3];
        if(!Directory.Exists(dest))Directory.CreateDirectory(dest);
        static bool JsonEqual(PhotoRecipe left,PhotoRecipe right)=>System.Text.Json.JsonSerializer.Serialize(left)==System.Text.Json.JsonSerializer.Serialize(right);
        var rows=new List<string>{"原片,参照,方案,重叠百分比,控制点,对齐残差P95像素,中位色差,P95色差,平均亮度差,中间调EV,当前黑,参考黑,当前白,参考白,R,G,B"};
        var baseRecipe=new Recipe(.33,5100,10);
        var points=new List<(double Before,double After)>();
        GradePoint? style=null;
        static async Task SavePreview(Frame frame,string path)
        {
            var bytes=await Landscape.Pack(frame);
            if(File.Exists(path)&&new FileInfo(path).Length==bytes.Length&&File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))return;
            await using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            await file.WriteAsync(bytes);
        }
        async Task Report(ColorProofResult proof,string name,string format,string setting)
        {
            check(proof.Accepted,$"{name} · {format} · {setting}  {proof.Message}");
            var m=proof.Metrics!;var a=proof.Alignment!;var d=m.DeltaE76;var g=proof.Guidance!;
            var b=m.ChannelBias;
            rows.Add(FormattableString.Invariant($"{name},{format},{setting},{100*proof.Coverage:F3},{a.ControlPoints},{a.P95ResidualPixels:F3},{d.Median:F1},{d.P95:F1},{m.MeanDeltaL:F3},{g.MidtoneExposureEv:F2},{m.Current.ShadowClipPercent:F4},{m.Reference.ShadowClipPercent:F4},{m.Current.HighlightClipPercent:F4},{m.Reference.HighlightClipPercent:F4},{b.Red:F3},{b.Green:F3},{b.Blue:F3}"));
            log.WriteLine(rows.Last());
            string prefix=Path.Combine(dest,name+"-"+format+"-");
            await SavePreview(proof.Current!,prefix+setting+".jpg");
            await SavePreview(proof.Difference!,prefix+setting+"-de.jpg");
            if(setting=="基础")await SavePreview(proof.Reference!,prefix+"参考.jpg");
        }
        foreach(int n in new[]{9812,9845,9878,9911})
        {
            string name="DSC_"+n;
            string raw=Path.Combine(src,name+".NEF"),lr=Path.Combine(src,"1",$"1-{n-9811:0000}.tif");
            string rt=Path.Combine(control,name+".tif");
            Frame current;
            if(n==9812)
            {
                SetWorkspace(Workbench.Photo);await OpenAsync(raw);await photoGradeTask;
                var shot=CapturePhoto() with{Basic=baseRecipe};
                await ApplyPhoto(shot);
                await ReferenceAsync(lr);
                check(Proof60Button.Visibility==Microsoft.UI.Xaml.Visibility.Visible&&PhotoDeveloped!=null&&
                    CurrentRecipe==baseRecipe&&referencePath==lr&&!changed&&!photoGradeDirty,"载入真实参考 TIFF，使用当前预览与调色结果");
                current=CleanPhoto60(PhotoDeveloped!);
                await Snapshot("reference60.png");
                var wrong=await MeasureReference60(current,raw,Path.Combine(src,"1","1-0034.tif"),ct);
                check(wrong.Identity.Level==ColorProofPairLevel.Rejected&&wrong.Proof==null,"拒绝固定机位不同时间的相近画面");
            }
            else
            {
                await using var worker=new Develop(raw);
                current=(await worker.RunAsync(baseRecipe,2560,false,ct)).Image;
            }
            var measured=await Task.Run(()=>MeasureReference60(current,raw,lr,ct));
            check(measured.Identity.Verified,name+" · Lightroom  "+measured.Identity.Reason);
            var standard=measured.Proof!;
            await Report(standard,name,"LR","基础");
            if(n==9812)
            {
                var fit=await Task.Run(()=>ColorProof.FitCurves(standard,ct));
                _=ProofView60(measured.Identity,standard,fit);
                if(fit!=null)
                {
                    style=fit.Point;
                    var shot=CapturePhoto();
                    shot.Items[0]=shot.Items[0] with{Point=style};
                    await ApplyPhoto(shot);
                    await photoGradeTask;
                    check(!changed&&!photoGradeDirty&&CapturePhoto().Items[0].Point.SameValues(style),"RGB 建议在真实照片上可编辑");
                    var preset=Path.Combine(dest,"首帧参考曲线.tcphoto");
                    if(!File.Exists(preset))shot.Save(preset);
                    else check(JsonEqual(shot,PhotoRecipe.Read(preset)),"复用同一首帧配方");
                    log.WriteLine("首帧曲线 "+string.Join(" ",style.Curves.Select(v=>v.ToString("F4",CultureInfo.InvariantCulture))));
                    check(ReplayEdit(false),"参考曲线可撤销");await photoGradeTask;
                }
                else log.WriteLine("首帧保留区未达门槛，不生成曲线");
                ReleaseEngine(true);
            }
            if(style!=null)
            {
                var tuned=await Task.Run(()=>ColorProof.RenderCurves(current,style,ct));
                var paired=await Task.Run(()=>MeasureReference60(tuned,raw,lr,ct));
                await Report(paired.Proof!,name,"LR","首帧曲线");
                if(n!=9812)points.Add((standard.Metrics!.DeltaE76.Median,paired.Proof!.Metrics!.DeltaE76.Median));
            }
            using var stream=File.Open(rt,FileMode.Open,FileAccess.Read,FileShare.Read);
            var controlImage=await DecodeReference60(stream,ct);
            var sensor=ColorProofMetadata.Read(raw);var output=ColorProofMetadata.Read(rt);
            var pair=ColorProofMetadata.Pair(sensor,output);
            log.WriteLine("同源 CLI 参考 "+pair.Level+" · "+pair.Reason+" · "+output.IccProfileName);
            check(pair.Level is ColorProofPairLevel.SameSecond or ColorProofPairLevel.Verified&&controlImage.Width==2048&&
                output.Software?.StartsWith("RawTherapee")==true&&
                (await File.ReadAllTextAsync(Path.Combine(control,$"{n}-out.log"))).Contains("Processing: "+raw,StringComparison.OrdinalIgnoreCase),
                "RawTherapee 命令行日志核验同源，拍摄时间和机型一致");
            check(ColorProofMetadata.Pair(sensor,output with{Model="Z 7"}).Level==ColorProofPairLevel.Rejected,
                "保留尼康二代机型后缀，拒绝其他代次");
            await Report(await Task.Run(()=>ColorProof.Compare(current,controlImage,ct)),name,"RT","基础");
        }
        if(points.Count>0)log.WriteLine($"其余 {points.Count} 张固定使用首帧曲线，中位色差均值 {points.Average(t=>t.Before):F2} → {points.Average(t=>t.After):F2}");
        using(var csv=new StreamWriter(new FileStream(Path.Combine(dest,"同源色彩对照.csv"),FileMode.CreateNew,FileAccess.Write),new System.Text.UTF8Encoding(true)))
            foreach(var row in rows)await csv.WriteLineAsync(row);
        log.WriteLine("对照目录 "+dest);
    }
}
