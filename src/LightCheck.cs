using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckLight(string[] paths,bool export,bool layers,string? previous,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Time);
        int n=paths.Length;
        check(n>=5&&Landscape.Groups(paths).Single().Length==n,"one contiguous take");
        var mixes=paths.SelectMany(p=>new[]{Path.ChangeExtension(p,".nef"),Path.ChangeExtension(p,".tif")});
        check(Landscape.Groups(mixes).Count(g=>g.Length==n)==2,"separate same-name NEF and TIFF takes");
        var broken=paths.Where((_,i)=>i!=2).ToArray();
        check(Landscape.Groups(broken).All(g=>g.Length<broken.Length),"gap is not merged");
        await OpenTime("",0,broken);
        check(clip==null&&!timeBusy&&TimeNotice.Text.Contains("缺片"),"incomplete selection rejected");
        var cancel=OpenTime("",0,paths);
        await Task.Delay(120);
        CancelLight(this,new RoutedEventArgs());await cancel;
        check(clip==null&&!timeBusy&&LightProgress.Visibility==Visibility.Collapsed,"cancel leaves original state");
        await OpenTime("",0,paths.Reverse().ToArray());
        await timeStripTask;
        check(clip?.Count==n&&timeLoaded==0&&keys.Light?.Count==n&&TimeNotice.Text=="","ordinary sequence "+TimeNotice.Text);
        var current=clip!;
        var light=keys.Light!;
        check(current.Centers[0]==Path.GetFileName(paths[0])&&current.Centers[^1]==Path.GetFileName(paths[^1])&&
            activeLayer==0&&lanes[1].Visibility==Visibility.Visible&&keys.Mask!=null,"ordered range and layered tracks");
        check(light.Enabled&&LightEnable.IsOn&&LightPlot.Children.Count==7,"automatic correction and curves");
        check(light.Correction.All(x=>float.IsFinite(x)&&Math.Abs(x)<=.5),"bounded EV");
        log.WriteLine($"{current.Centers[0]} to {current.Centers[^1]}  {current.W} x {current.H}");
        if(current.Source!.Raw)
            check(current.Source.Capture.Zip(current.Source.Capture.Skip(1)).All(x=>x.Second>=x.First),"capture order");
        for(int i=0;i<n;i++)
            log.WriteLine(FormattableString.Invariant($"EV {i+1} {light.Original(i):F6} {light.Target(i):F6} {light.Ev(i):F6}"));
        double Rough(Func<int,float> value)=>Enumerable.Range(1,n-2).Average(i=>Math.Abs(value(i)-.5*(value(i-1)+value(i+1))));
        log.WriteLine($"Mean local deviation EV {Rough(light.Original):F6} -> {Rough(light.Target):F6}");
        int index=Enumerable.Range(0,n).MaxBy(i=>Math.Abs(light.Ev(i)));
        SeekTime(index);await timeSeekTask;
        var raw=timeBase!;
        var comparison=current.Apply(raw,keys,index);
        check(timeLoaded==index&&TimeImage.Source!=null,"seek strongest correction");
        LightEnable.IsOn=false;await timeSeekTask;
        check(current.Apply(raw,keys,index).Bgra.AsSpan().SequenceEqual(raw.Bgra),"disable restores neutral");
        LightEnable.IsOn=true;await timeSeekTask;
        check(current.Apply(raw,keys,index).Bgra.AsSpan().SequenceEqual(comparison.Bgra),"toggle restores correction");
        // Known alternating exposure injected in memory into the same real
        // photo. Re-meter rendered pixels rather than just fitting a curve.
        var alternate=new Frame[2];
        for(int i=0;i<2;i++)
        {
            var grade=keys.Evaluate(index);
            grade[0]=grade[0] with{Ev=i==0?-.12f:.12f};
            alternate[i]=current.Grade(raw,grade);
        }
        var flicker=LightCurve.Create(Enumerable.Range(0,21).Select(i=>LightCurve.Measure(alternate[i%2])).ToArray());
        var test=keys.WithLight(flicker);
        var before=Math.Abs(flicker.Original(10)-flicker.Original(11));
        var after=Math.Abs(LightCurve.Measure(current.Apply(alternate[0],test,10))[0]-
                           LightCurve.Measure(current.Apply(alternate[1],test,11))[0]);
        check(before>.05&&after<before*.35,$"re-meter alternating scene EV {before:F5} -> {after:F5}");
        TimeEv.Value=.45;await timeSeekTask;
        LightRegion.SelectedIndex=2;LightRadius.Value=4;LightStrength.Value=70;await timeSeekTask;
        check(keys.Light is {Region:2,Radius:4,Strength:70}&&keys.At(0,index).Ev>.4f&&keys.Light.Samples==light.Samples,
            "meter area, radius and strength preserve creative exposure");
        LightRegion.SelectedIndex=0;LightRadius.Value=6;LightStrength.Value=90;await timeSeekTask;
        var save=Path.Combine(App.Results,"landscape-"+NewTimeName()+".json");
        keys.Write(save);
        var restored=TimeKeys.Read(save,current);
        check(restored.Light!.Correction.SequenceEqual(light.Correction)&&restored.At(0,index)==keys.At(0,index),
            "settings, curve and keyframe round trip");
        TimeKeyClick(TimeKey,new RoutedEventArgs());await timeSeekTask;
        check(keys.Tracks[0].Count==0,"neutral grade for deflicker sample");
        SeekTime(n/2);await timeSeekTask;
        await Snapshot(current.Source.Raw?"landscape.png":"tiff.png");
        await CheckSky(current,log,check,layers,previous);
        SeekTime(0);await timeSeekTask;await PlayTime();
        check(timeLoaded==n-1&&!timePlaying,"play to last frame");
        if(export)
        {
            var output=await ExportTime(App.Results);
            check(output!=null&&Directory.GetFiles(output,"*.jpg").Length==n,"all corrected frames exported "+TimeNotice.Text);
            using var result=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output!,"preview.json")));
            var correction=result.RootElement.GetProperty("compensationEv").EnumerateArray().Select(x=>x.GetSingle());
            check(correction.SequenceEqual(keys.Light!.Correction)&&TimeKeys.Read(Path.Combine(output!,"keyframes.json"),current).Light!=null,
                "export matches active curve");
            var baked=TimeKeys.Read(Path.Combine(output!,"keyframes.json"),current);
            check(baked.Mask!.Weights.SequenceEqual(keys.Mask!.Weights)&&Enumerable.Range(0,n).All(i=>
                keys.Evaluate(i).SequenceEqual(baked.Evaluate(i))),"export recipe has exact matte and all animated tracks");
            var jpeg=current with{Source=null,Scale=4,Width=raw.Width*4,Height=raw.Height*4,
                Files=Enumerable.Range(1,n).Select(i=>StackInput.Read(Path.Combine(output!,$"frame-{i:D6}.jpg"))).ToArray()};
            var inputEv=new float[n];var exportedEv=new float[n];
            for(int i=0;i<n;i++)
            {
                inputEv[i]=LightCurve.Measure(await current.Read(i,1280,CancellationToken.None))[0];
                exportedEv[i]=LightCurve.Measure(await jpeg.Read(i,1280,CancellationToken.None))[0];
            }
            log.WriteLine($"Re-meter source vs exported JPEG (includes any creative grades) EV {Rough(i=>inputEv[i]):F6} -> {Rough(i=>exportedEv[i]):F6}");
            log.WriteLine(output);
        }
        current.ValidateFiles(CancellationToken.None);
        check(true,"input names, sizes and write times unchanged");
    }
}
