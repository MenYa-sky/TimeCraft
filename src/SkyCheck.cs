using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckSky(TimeClip current,StreamWriter log,Action<bool,string> check,bool layers,string? previous)
    {
        var mask=keys.Mask!;
        var w=mask.Width;var h=mask.Height;
        int middle=current.Count/2,last=current.Count-1;
        check(mask.ValidFor(current.Source!.AutoMask)&&mask.Sky.Contains((byte)0)&&mask.Sky.Contains((byte)255),
            $"shared mask {w} x {h}, sky {mask.Sky.Count(p=>p==255)*100.0/(w*h):F2}%, review {mask.Uncertain}");
        var source=timeBase!;
        PlaceSkyPanel(true);
        check(TimeInspector.Children.Contains(SkyPanel),"mask controls available in compact layout");
        PlaceSkyPanel(false);
        check(TimeSources.Children.Contains(SkyPanel),"mask controls restored in wide layout");
        if(previous!=null)
        {
            var old=TimeKeys.Read(previous,current);
            check(old.Mask!=null&&old.Version==3&&old.Tracks.Skip(1).All(t=>t.Count==0),
                "V009 ordinary recipe loaded with new auto mask");
        }
        var baseline=keys.Snapshot();
        var badPath=Path.Combine(App.Results,"invalid-mask-"+NewTimeName()+".json");
        (keys with{Mask=mask.Edit([255])}).Write(badPath);
        bool malformed=false;
        try{TimeKeys.Read(badPath,current);}catch(InvalidDataException){malformed=true;}
        check(malformed,"reject invalid matte before rendering");
        var weights=mask.Weights;
        for(int k=1;k<=4;k++)
        {
            var settings=keys.Evaluate(0);
            settings[k]=new(1.3f,.5f,2);
            var p=current.Grade(source,settings,mask:mask).Bgra;
            int changed=0,leak=0;
            for(int i=0;i<weights.Length;i++)
            {
                if(source.Bgra.AsSpan(i*4,4).SequenceEqual(p.AsSpan(i*4,4)))continue;
                changed++;
                if(weights[i]==(k<=2?0:255))leak++;
            }
            check(changed>0&&leak==0,$"track {k}, changed {changed}, outside parent {leak}");
        }
        var still=keys.Snapshot() with{Light=null};
        still.Tracks[1][0]=new(1,.5f,.6f,-.35f,.75f);
        still.Tracks[3][0]=new(-.7f,.5f,.6f,.5f,-.4f);
        var reference=current.Apply(source,still,0).Bgra;
        check(await Task.Run(()=>Enumerable.Range(1,last).All(i=>
            current.Apply(source,still,i).Bgra.AsSpan().SequenceEqual(reference))),
            $"identical source and constant grades, {current.Count} frames pixel-identical");
        ChooseSkyBrush(SkyAdd,new RoutedEventArgs());await timeSeekTask;
        var rect=new Rect(20,30,w,h);
        var painted=PaintSky(mask,[new Point(25,30+h-3),new Point(43,30+h-3)],rect,2,true);
        ReplaceSky(painted);await timeSeekTask;
        check(brushLayer==1&&keys.Mask!.Corrected&&keys.Mask.Sky[(h-3)*w+12]==255&&
            baseline.Mask!.Sky.SequenceEqual(mask.Sky),"paint affects shared mask only, snapshot intact");
        var brushFile=Path.Combine(App.Results,"brush-"+NewTimeName()+".json");
        keys.Write(brushFile);
        var brushReloaded=TimeKeys.Read(brushFile,current);
        check(brushReloaded.Mask!.Corrected&&brushReloaded.Mask.Sky.SequenceEqual(painted.Sky),"brush pixels survive recipe reload");
        UndoSky(this,new RoutedEventArgs());await timeSeekTask;
        check(keys.Mask==mask,"undo restores original mask");
        ReplaceSky(painted);RestoreSky(this,new RoutedEventArgs());await timeSeekTask;
        check(keys.Mask!.Sky.SequenceEqual(mask.Sky),"reset to automatic contour");
        DoneSkyBrush(this,new RoutedEventArgs());
        async Task Set(int layer,int frame,double ev,double warmth=0,double saturation=0)
        {
            SelectTimeLayer(layer);SeekTime(frame);
            if(!keys.Tracks[layer].ContainsKey(frame))TimeKeyClick(TimeKey,new RoutedEventArgs());
            TimeEv.Value=ev;
            if(layer is 1 or 3){TimeWarm.Value=warmth;TimeSat.Value=saturation;}
            await timeSeekTask;
        }
        await Set(1,0,.1,-10,15);await Set(1,last,.5,14,25);
        await Set(3,0,.9,5,-5);await Set(3,last,.45,-8,12);
        await Set(2,0,0);await Set(2,middle,-.3);TimeMid.Value=67;TimeGradientWidth.Value=116;
        await Set(2,last,0);await Set(4,0,.25);await Set(4,last,.1);
        var mid=keys.At(1,middle);
        check(keys.Tracks[2].Count==3&&keys.Tracks[3].Count==2&&mid.Warmth is >-.1f and <.14f&&
            mid.Saturation is >.15f and <.25f&&keys.At(3,0).Ev>.85f,"independent layer grades and interpolation");
        LightEnable.IsOn=false;LightEnable.IsOn=true;await timeSeekTask;
        check(keys.Version==3&&keys.Mask!.Sky.SequenceEqual(mask.Sky),"toggle preserves locked matte");
        var path=Path.Combine(App.Results,"layers-"+NewTimeName()+".json");
        keys.Write(path);
        var restored=TimeKeys.Read(path,current);
        check(restored.Mask!.Weights.SequenceEqual(weights)&&Enumerable.Range(0,current.Count).All(i=>
            restored.Evaluate(i).SequenceEqual(keys.Evaluate(i)))&&
            current.Apply(source,restored,middle).Bgra.SequenceEqual(current.Apply(source,keys,middle).Bgra),
            "mask, all keys and rendered frame survive reload");
        keys=restored;
        SelectTimeLayer(1);SeekTime(middle);await timeSeekTask;
        string name=current.Source.Raw?"layers":"layers-tiff";
        await Snapshot(name+".png");
        TimeCompare(TimeMask,new RoutedEventArgs());await timeSeekTask;
        await Snapshot(name+"-mask.png");
        SeekTime(last);SeekTime(0);SeekTime(middle);await timeSeekTask;
        check(timeLoaded==middle&&keys.Mask!.Weights.SequenceEqual(weights),"random seeking keeps edge weights");
        TimeCompare(TimeMask,new RoutedEventArgs());await timeSeekTask;
        if(!layers){keys=baseline;SelectTimeLayer(0);await timeSeekTask;}
        log.WriteLine(layers?"sample with animated layers":"sample with global correction only");
    }
}
