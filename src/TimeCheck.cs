using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckTimeline(string folder,string? singleTiff,bool export,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Time);
        check(inTime&&!stacking&&!TimeExport.IsEnabled&&!TimeKey.IsEnabled,"new time workspace");
        if(singleTiff!=null)
        {
            await OpenTime(singleTiff);await timeStripTask;
            check(clip?.Count==1&&clip.Scale==1&&timeLoaded==0&&!TimeScrub.IsEnabled&&timeBase?.Width==1280,
                "single TIFF window "+TimeNotice.Text);
        }
        await OpenTime(folder,59);await timeStripTask;
        check(timeLoaded==59&&frameIndex==59,"handoff preserves requested frame");
        SeekTime(0);await timeSeekTask;
        check(clip?.Count==120&&timeLoaded==0&&TimeStrip.Children.Count==14,"120 frames and strip "+TimeNotice.Text);
        var sourceClip=clip!;
        check(TimeClip.Code(119)=="00:00:03:29"&&TimeClip.Code(120)=="00:00:04:00","30 fps timecode");
        log.WriteLine($"{sourceClip.Centers[0]} to {sourceClip.Centers[^1]}, sky {sourceClip.Sky}, land {sourceClip.Land}");
        var first=timeBase!;
        check(first.Bgra.AsSpan().SequenceEqual(sourceClip.Grade(first,keys.Evaluate(0)).Bgra),"neutral proxy is exact");
        var both=keys.Evaluate(0);
        both[1]=both[3]=TimeGrade.Neutral with{Ev=1};
        var all=keys.Evaluate(0);all[0]=both[1];
        check(sourceClip.Grade(first,both).Bgra.AsSpan().SequenceEqual(sourceClip.Grade(first,all).Bgra),
            "equal sky and land exposure matches global across ridge");
        for(int k=1;k<=4;k++)
        {
            var settings=keys.Evaluate(0);settings[k]=new(1.5f,.5f,2);
            byte[] adjusted=sourceClip.Grade(first,settings).Bgra;
            int changed=0,leaked=0;
            for(int i=0;i<first.Width*first.Height;i++)
            {
                if(adjusted.AsSpan(i*4,4).SequenceEqual(first.Bgra.AsSpan(i*4,4)))continue;
                changed++;
                int x=(int)((i%first.Width+.5)*sourceClip.W/first.Width);
                bool sky=i/first.Width+.5<sourceClip.Ridge[x]*(double)first.Height/sourceClip.H;
                if(sky!=(k<=2))leaked++;
            }
            check(changed>0&&leaked==0,$"layer {k} adjusted {changed}, outside parent {leaked}");
        }
        void Add(int layerId,int frame,double ev,double middle=50,double width=60)
        {
            SelectTimeLayer(layerId);SeekTime(frame);
            if(!keys.Tracks[layerId].ContainsKey(frame))TimeKeyClick(TimeKey,new RoutedEventArgs());
            TimeEv.Value=ev;
            if(layerId is 2 or 4){TimeMid.Value=middle;TimeGradientWidth.Value=width;}
        }
        Add(0,0,0);Add(0,119,.15);
        Add(1,0,.15);Add(1,60,.65);Add(1,119,.25);
        Add(3,0,.75);Add(3,119,.25);
        Add(4,0,.1);Add(4,119,.3);
        Add(2,0,0,40,100);Add(2,60,.65,72,112);Add(2,119,0,80,90);
        await timeSeekTask;
        check(keys.Tracks[2].Count==3&&keys.Tracks[3].Count==2&&timeDirty,"independent keys");
        check(Math.Abs(keys.At(2,30).Ev-.325)<.001&&Math.Abs(keys.At(2,30).Center-.56)<.001,"mask geometry and intensity interpolate");
        float smooth=keys.At(2,15).Ev;
        TimeBlend.SelectedIndex=1;
        check(Math.Abs(keys.At(2,15).Ev-.1625)<.001&&keys.At(2,15).Ev>smooth,"linear and smooth differ");
        TimeBlend.SelectedIndex=0;
        TimeJump(TimePrevKey,new RoutedEventArgs());await timeSeekTask;
        check(frameIndex==60&&timeLoaded==60&&TimeImage.Source!=null,"jump to previous key");
        TimeKeyClick(TimeKey,new RoutedEventArgs());
        check(!keys.Tracks[2].ContainsKey(60)&&keys.At(2,60).Ev==0,"removed mask key fades out");
        Add(2,60,.65,72,112);await timeSeekTask;
        await Snapshot("timeline.png");
        TimeCompare(TimeMask,new RoutedEventArgs());await timeSeekTask;
        check(overlayTime&&timeLoaded==60,"clipped gradient overlay");
        await Snapshot("timeline-mask.png");
        TimeCompare(TimeMask,new RoutedEventArgs());
        var path=Path.Combine(App.Results,"keys-"+NewTimeName()+".json");
        keys.Write(path);
        var restored=TimeKeys.Read(path,sourceClip);
        check(Enumerable.Range(0,120).All(i=>keys.Evaluate(i).SequenceEqual(restored.Evaluate(i))),"key round trip all 120 frames");
        bool mismatch=false;
        try{TimeKeys.Read(path,sourceClip with{Id="wrong"});}catch(InvalidDataException){mismatch=true;}
        check(mismatch,"reject another sequence's keys");
        SeekTime(0);SeekTime(110);SeekTime(59);await timeSeekTask;
        check(timeLoaded==59&&TimeCenter.Text.Contains(sourceClip.Centers[59]),"last seek wins");
        await OpenTime(App.Results);
        check(clip==sourceClip&&timeDirty&&TimeNotice.Text.Contains("无法打开"),"reject incomplete sequence, retain edits");
        TimeMessage();
        TimePlayClick(this,new RoutedEventArgs());
        StopTimePlay();
        int paused=timeLoaded;
        await timePlayTask;
        check(paused==timeLoaded&&frameIndex==paused,"paused frame matches inspector");
        TimePlayClick(this,new RoutedEventArgs());
        SetWorkspace(true);
        check(stacking&&!timePlaying,"switching tabs pauses playback");
        SetWorkspace(Workbench.Time);await timeSeekTask;
        check(timeDirty&&keys.Tracks[2].Count==3&&timeLoaded==frameIndex,"return restores edits");
        SeekTime(0);await timeSeekTask;
        await PlayTime();
        check(timeLoaded==119&&TimeImage.Source!=null&&!timePlaying&&TimeNotice.Text=="","play all frames "+TimeNotice.Text);
        if(export)
        {
            var output=await ExportTime(App.Results);
            check(output!=null&&File.Exists(Path.Combine(output,"preview.json"))&&Directory.GetFiles(output,"frame-*.jpg").Length==120,
                "export preview and completion record "+TimeNotice.Text);
            log.WriteLine(output);
            var saved=TimeKeys.Read(Path.Combine(output!,"keyframes.json"),sourceClip);
            check(saved.Evaluate(60).SequenceEqual(keys.Evaluate(60)),"export includes matching keyframes");
        }
        await AnalyzeTime();await timeSeekTask;
        check(keys.Light?.Count==120&&keys.Tracks[2].Count==3&&TimeImage.Source!=null,
            "stack light analysis retains layered animation");
        LightEnable.IsOn=false;await timeSeekTask;
        check(keys.Light?.Ev(12)==0,"stack correction can be disabled");
    }
}
