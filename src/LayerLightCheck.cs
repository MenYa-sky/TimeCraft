using Microsoft.UI.Xaml;
using System.Diagnostics;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckLayerLight(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Time);
        var ct=CancellationToken.None;
        var clock=Stopwatch.StartNew();
        void Mark(string step)=>log.WriteLine($"{step} ms={clock.ElapsedMilliseconds}");
        bool ordinary=args[0]=="--layer-day";
        if(ordinary)await OpenTime("",0,args[1..]);
        else await OpenTime(args[1]);
        await timeStripTask;await timeSeekTask;
        check(clip!=null&&timeLoaded==0,"open "+TimeNotice.Text);
        var current=clip!;
        if(args[0]=="--layer-original")
        {
            keys=TimeKeys.Read(args[3],current);
            int start=int.Parse(args[4])-1;
            var job=new MasterRender(current,keys.Snapshot(),start,start+2);
            var sample=new Frame[2];
            for(int j=0;j<2;j++)sample[j]=current.Apply(await current.Read(start+j,1280,ct),keys,start+j);
            await Task.Run(()=>job.Render(args[2],(i,image)=>{
                var p=sample[i-start];
                var q=Rebin(image,p);
                double err=0;
                for(int k=0;k<p.Bgra.Length;k++)if(k%4!=3)err+=Math.Abs(p.Bgra[k]-q.Bgra[k]);
                err/=3d*p.Width*p.Height;
                check(err<5&&image.Width==current.Width&&image.Height==current.Height,
                    $"NEF master {i+1} {image.Width}x{image.Height} sky={keys.Light!.LayerEv(i,true):F7} ground={keys.Light.LayerEv(i,false):F7} MAE={err:F4}");
            },_=>{},ct));
            Mark("raw replay");
            return;
        }
        if(!ordinary)
        {
            var plan=await Task.Run(()=>current.Origin!.Bind(current,args[2],ct));
            check(plan.Inputs.Length==1200&&current.Count==1170&&plan.Recipe.Sky==5&&plan.Recipe.Ground==15,
                "bind original 1200 NEF and 1170 windows");
        }
        Mark("open");
        // A pulse must not set its own noise floor on a very short clip.
        LightBand Synthetic(float[] values,bool patch=false)
        {
            var meter=new LayerLight.Meter(values.Length,0);
            float[]? previous=null;
            for(int i=0;i<values.Length;i++)
            {
                var row=Enumerable.Repeat(patch?-4f:values[i],770).ToArray();
                row[0]=values[i];row[^1]=row[^2]=0;
                meter.Add(i,row,previous);previous=row;
            }
            return meter.Finish(1);
        }
        foreach(bool patch in new[]{true,false})
            check(Synthetic([-4,-3,-4],patch).Locked(1)&&Synthetic([-4,-4,-3,-4],patch).Locked(2),
                $"short flash protected single tile={patch}");
        foreach(int n in new[]{4,5,21})
        {
            var periodic=Synthetic(Enumerable.Range(0,n).Select(i=>i%2==0?-4f:-3.8f).ToArray());
            check(periodic.Events.All(v=>v==0)&&Math.Abs(periodic.Ev(n/2))>.05,$"periodic exposure is corrected {n}");
        }
        var before=keys;
        var cancel=AnalyzeTime();
        CancelLight(this,new RoutedEventArgs());await cancel;await timeSeekTask;
        check(ReferenceEquals(keys,before)&&!timeBusy,"cancel keeps edits");
        await AnalyzeTime();await timeSeekTask;
        Mark("meter");
        check(keys is {Version:5,Light.Layers.Split:true}&&keys.Light.Matches(current.Count),"layer curves "+TimeNotice.Text);
        var initial=keys.Snapshot();
        var light=keys.Light!;
        var pair=light.Layers!;
        void Range(LightBand b,string name)
        {
            log.WriteLine($"{name} n={b.Levels.Length} protected={b.Events.Count(v=>v!=0)} line={b.Events.Count(v=>(v&2)!=0)} ev={b.Correction.Min():F7}..{b.Correction.Max():F7}");
            check(Enumerable.Range(0,b.Levels.Length).All(i=>!b.Locked(i)||b.Ev(i)==0),"zero compensation for protected "+name);
        }
        Range(pair.Sky,"sky");Range(pair.Ground,"ground");
        check(pair.Sky.Available&&pair.Ground.Available,"two usable regions");
        SelectMeter(MeterGround,new RoutedEventArgs());
        LightStrength.Value=60;LightRadius.Value=4;await timeSeekTask;
        check(keys.Light!.Layers!.Ground is {Strength:60,Radius:4}&&keys.Light.Layers.Sky==(pair.Sky with{Rendered=null,Correction=keys.Light.Layers.Sky.Correction})
            &&keys.Light.Layers.Sky.Correction.SequenceEqual(pair.Sky.Fit().Correction),
            "edit ground only");
        PinClick(PinEvent,new RoutedEventArgs());await timeSeekTask;
        check(SelectedBand!.Manual[0]==1&&SelectedBand.Ev(0)==0,"manual frame protection");
        LightSplit.IsChecked=false;SplitClick(LightSplit,new RoutedEventArgs());await timeSeekTask;
        check(keys.Light!.LayerEv(0,false)==light.Correction[0]&&keys.Light.LayerEv(0,true)==light.Correction[0],"global fallback");
        keys=initial;SelectTimeLayer(1);await timeSeekTask;
        LightEnable.IsOn=false;await timeSeekTask;
        check(current.Apply(timeBase!,keys,0).Bgra.SequenceEqual(timeBase!.Bgra),"master bypass");
        LightEnable.IsOn=true;await timeSeekTask;
        if(ordinary)
        {
            ReplaceSky(keys.Mask!.Edit(softEdge:!keys.Mask.Soft));await timeSeekTask;
            check(keys.Light?.Layers?.Stale==true&&keys.Light.LayerEv(0,true)==0,"changing mask pauses correction");
            UndoSky(SkyUndo,new RoutedEventArgs());await timeSeekTask;
            check(keys.Light?.Layers?.Stale==false&&TimeKeys.Validate(keys,current).Version==5,"undo restores measured mask");
            check(TimeKeys.Validate(before,current).Version==3,"legacy global recipe");
            return;
        }
        string output=Path.GetFullPath(args[3]);
        foreach(var start in new[]{127,289,482,1047,1058})
            log.WriteLine($"line candidate {start} protected="+Enumerable.Range(start-1,11).Count(i=>(pair.Sky.Events[i]&2)!=0));
        check(Enumerable.Range(481,11).All(i=>(pair.Sky.Events[i]&2)!=0),"brief sky trail 482..492");
        check(Enumerable.Range(352,11).All(pair.Sky.Locked)&&Enumerable.Range(201,31).All(pair.Ground.Locked)&&
            Enumerable.Range(459,31).All(pair.Ground.Locked),"protect full sky and terrain light windows");
        SeekTime(481);await timeSeekTask;
        await Snapshot("layer-light.png");
        var source=new EditSource(current,keys.Snapshot(),Path.GetFullPath(args[2]));
        var project=new EditProject([source],[new(source,0,current.Count)],new(true,false));
        var saved=project.Save(output,ct);
        log.WriteLine(saved);
        var reloaded=await EditProject.Load(saved,_=>{},ct);
        check(reloaded.Cuts.Single().Source.Keys.Light!.Layers!.Sky.Correction.SequenceEqual(pair.Sky.Correction)&&
            reloaded.Sources[0].Keys.Light!.Layers!.Ground.Correction.SequenceEqual(pair.Ground.Correction),"edit round trip");
        byte[]? matte=null;
        var sky=new LayerLight.Meter(current.Count,0);
        var land=new LayerLight.Meter(current.Count,1);
        var folder=await ExportTime(output,(i,raw,image)=>{
            matte??=LayerLight.Matte(current,null,raw.Width,raw.Height);
            var row=LayerLight.Measure(image,null,matte);
            sky.Add(i,row,null);land.Add(i,row,null);
            if(pair.Sky.Locked(i)||pair.Ground.Locked(i))
                for(int j=0;j<matte.Length;j++)
                    if((matte[j]==255?pair.Sky:pair.Ground).Locked(i)&&
                        !raw.Bgra.AsSpan(4*j,4).SequenceEqual(image.Bgra.AsSpan(4*j,4)))
                        throw new IOException($"Protected pixels changed {i+1}");
        });
        check(folder!=null,"protected pixels identical before JPEG "+TimeNotice.Text);
        var restored=TimeKeys.Read(Path.Combine(folder!,"keyframes.json"),current);
        check(restored.Light!.Layers!.Ground.Events.SequenceEqual(pair.Ground.Events),"keyframe round trip");
        void Report(LightBand band,float[] rendered,string label)
        {
            var free=Enumerable.Range(1,current.Count-2).Where(i=>!band.Locked(i-1)&&!band.Locked(i)&&!band.Locked(i+1)).ToArray();
            double Rough(float[] a)=>Math.Sqrt(free.Average(i=>Math.Pow(a[i-1]-2*a[i]+a[i+1],2)));
            double raw=Rough(band.Levels),after=Rough(rendered);
            check(free.Length>current.Count/2&&after<raw,$"{label} unprotected triples {free.Length} RMS {raw:F8} -> {after:F8}");
        }
        Report(pair.Sky,sky.Levels,"sky");Report(pair.Ground,land.Levels,"ground");
        Mark("export");
        log.WriteLine(folder);
    }
}
