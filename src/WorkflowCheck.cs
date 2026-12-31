using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // These are new, local musical test cues. Their different note patterns
    // also make the relative timing of the two tracks measurable after AAC.
    static string WorkflowCue(bool second,string id)
    {
        string path=Path.Combine(App.Results,(second?"星光":"暮色")+"-"+id+".wav");
        using var w=new BinaryWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write));
        const int rate=48000,n=rate*3;
        w.Write("RIFF"u8);w.Write(n*2+36);w.Write("WAVEfmt "u8);w.Write(16);
        w.Write((short)1);w.Write((short)1);w.Write(rate);w.Write(rate*2);
        w.Write((short)2);w.Write((short)16);w.Write("data"u8);w.Write(n*2);
        double[] notes=second?[587.33,739.99,880,1174.66,987.77]:[146.83,220,293.66,369.99,440];
        for(int i=0;i<n;i++)
        {
            double t=i/(double)rate,value=0;
            for(int j=0;j<notes.Length;j++)
            {
                double dt=t-j*(second?.20:.31);
                if(dt<=0)continue;
                double phase=2*Math.PI*notes[j]*dt;
                value+=(Math.Sin(phase)+.17*Math.Sin(2*phase)+.04*Math.Sin(3*phase))*
                    (1-Math.Exp(-dt*85))*Math.Exp(-dt*(second?3.5:1.6));
            }
            w.Write((short)Math.Clamp(Math.Round(value*6400),-32000,32000));
        }
        return path;
    }
    async Task WorkflowCheck(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var sw=Stopwatch.StartNew();
        void Mark(string label){log.WriteLine($"{label} {sw.ElapsedMilliseconds} ms");sw.Restart();}
        bool resume=args[0]=="--resume";
        if(args.Length!=(resume?48:80))throw new IOException("请明确指定 35 张星空与 45 张风光 NEF，或指定既有任务和 45 张风光 NEF");
        var sky=resume?Array.Empty<string>():args[..35];
        var day=args[(resume?3:35)..];
        string originals=resume?args[2]:Path.GetDirectoryName(Path.GetFullPath(sky[0]))!;
        check(day.Length==45&&day.Concat(sky).All(Reader.IsRaw),"explicit NEF selection");
        string folder;
        if(!resume)
        {
            log.WriteLine($"sky {Path.GetFileName(sky[0])}..{Path.GetFileName(sky[^1])} day {Path.GetFileName(day[0])}..{Path.GetFileName(day[^1])}");
            SetWorkspace(Workbench.Stack);
            ChangeStackMode(StackBatch,new RoutedEventArgs());
            SkyRadius.Value=5;GroundRadius.Value=7;
            await SelectBatch(sky);await inputTask;
            check(beforeStack!=null&&BatchCount==21&&BatchScale==4&&StartStack.IsEnabled,"sky 11 ground 15 "+stackError);
            await Snapshot("workflow-mask-"+Path.GetFileNameWithoutExtension(sky[0])+".png");
            Mark("batch import");
            await ProcessBatch(App.Results,n=>log.WriteLine($"stack {n}/21"));
            check(batchResult!=null&&afterStack!=null,"fresh stack "+stackError+" "+StackTipText.Text);
            folder=batchResult!.Folder;
            log.WriteLine(folder);Mark("batch stack");
            CheckPerformance(batchResult,21,check);
            log.WriteLine(batchResult);
            BatchCursor.Value=11;await seekTask;
            await OpenBatchTime();
        }
        else
        {
            folder=args[1];SetWorkspace(Workbench.Time);await OpenTime(folder,10);
        }
        await timeStripTask;await timeSeekTask;
        check(inTime&&clip?.Folder==folder&&clip.Count==21&&frameIndex==10&&clip.Sky==11&&clip.Land==15,
            "stack to time at middle frame "+TimeNotice.Text);
        check(TimeOriginals==(resume?null:originals),
            (resume?"reopened stack has no session binding":"fresh stack reaches time with verified originals")+" "+TimeNotice.Text);
        var lines=File.ReadAllLines(Path.Combine(folder,"frames.jsonl"));
        double p95=0;int weak=0;
        for(int i=0;i<lines.Length;i++)
        {
            using var doc=JsonDocument.Parse(lines[i]);
            var row=doc.RootElement;
            int center=i+7;
            string Name(int j)=>clip!.Origin!.Inputs[j].Path;
            bool Range(string field,int radius)=>row.GetProperty(field)[0].GetString()==Name(center-radius)&&
                row.GetProperty(field)[1].GetString()==Name(center+radius);
            if(row.GetProperty("pts").GetInt32()!=i||row.GetProperty("center").GetString()!=Name(center)||
                !Range("sky",clip!.Origin!.SkyRadii[i])||!Range("ground",7))throw new IOException("Incorrect window "+i);
            p95=Math.Max(p95,row.GetProperty("maxP95").GetDouble());
            weak+=row.GetProperty("weakInputs").GetInt32();
        }
        check(lines.Length==21,$"moving window metadata maxP95={p95:F4} weak={weak}");
        await AnalyzeTime();await timeSeekTask;Mark("handoff and light");
        async Task Grade(bool night)
        {
            var c=clip!;
            var light=keys.Light!;
            check(light?.Enabled==true&&light.Matches(c.Count),"light active "+TimeNotice.Text);
            double Rms(Func<int,float> get)=>Math.Sqrt(Enumerable.Range(1,c.Count-2)
                .Average(i=>Math.Pow(get(i-1)-2*get(i)+get(i+1),2)));
            log.WriteLine($"light second difference raw={Rms(light!.Original):F7} target={Rms(light.Target):F7} min={light.Correction.Min():F6} max={light.Correction.Max():F6}");
            async Task Key(int layer,int index,double ev)
            {
                SelectTimeLayer(layer);SeekTime(index);await timeSeekTask;
                TimeEv.Value=ev;await timeSeekTask;
                if(!keys.Tracks[layer].ContainsKey(index))throw new IOException("No key registered "+layer+" / "+index);
            }
            await Key(1,0,night?.55:-.15);await Key(1,c.Count-1,night?.95:.2);
            if(!night){TimeWarm.Value=8;TimeSat.Value=12;await timeSeekTask;}
            await Key(3,0,night?.4:.5);await Key(3,c.Count-1,night?.7:.25);
            await Key(2,0,night?.25:-.25);TimeMid.Value=30;await timeSeekTask;
            await Key(4,c.Count-1,.15);
            SeekTime(c.Count/2);await timeSeekTask;
            check(keys.Tracks[1].Count==2&&keys.Tracks[3].Count==2&&keys.Tracks[2].Count==1&&keys.Tracks[4].Count==1&&keys.At(1,c.Count/2).Ev>keys.At(1,0).Ev&&
                timeLoaded==frameIndex&&TimeToEdit.IsEnabled,"sky ground keys and gradients");
            await Snapshot(night?"workflow-night.png":"workflow-day.png");
            EditAddClick(TimeToEdit,new RoutedEventArgs());await editSeekTask;await editThumbTask;
            check(inEdit&&film.Selected?.Source.Clip==c&&editFrame!=null,"add graded sequence "+EditNotice.Text);
        }
        await Grade(true);
        var stack=film.Cuts[0].Source;
        if(resume)
        {
            check(stack.Originals==null,"unlinked stack reaches edit without guessing originals");
            check(await LinkEdit(stack,originals),"explicit binding for reopened stack "+EditNotice.Text);
        }
        else check(stack.Originals==originals,"fresh stack reaches edit with verified originals "+EditNotice.Text);
        Mark("night grade and link");
        SetWorkspace(Workbench.Time);
        await OpenTime("",0,day);await timeStripTask;await timeSeekTask;
        check(clip?.Source?.Raw==true&&clip.Count==45&&keys.Mask!=null&&TimeOriginals==null,"daylight import "+TimeNotice.Text);
        log.WriteLine(clip!.Source!.ProxySummary);Mark("day raw import");
        await Grade(false);
        film.Move(1,0);film.Seek(45);RefreshEdit();
        BlendList.SelectedIndex=1;BlendFrames.Value=6;ApplyBlend(BlendApply,new RoutedEventArgs());
        check(film.Total==60&&film.Index==1&&film.Position.Frame==0&&film.Cursor==39,"six frame dissolve");
        film.SetOptions(new(true,true));
        string id=NewTimeName();
        film.Seek(0);
        check(await AddSound(WorkflowCue(false,id)),"music A1 "+EditNotice.Text);
        film.Seek(24);
        check(await AddSound(WorkflowCue(true,id)),"music A2 "+EditNotice.Text);
        var t=film.Project.Music;
        film.SetMusic([t[0] with{Length=60,Keys=[new(0,0),new(5,.85),new(35,.65),new(59,0)]},
            t[1] with{Length=36,Keys=[new(0,0),new(4,.75),new(23,.7),new(35,0)]}]);
        film.SetCaptions([new(2,33,"上海 · 日落",88,0),new(43,59,"夜空 · 繁星",88,0)]);
        film.Seek(46);studioPage=2;titleIndex=1;RefreshEdit();await editSeekTask;await editThumbTask;
        await Snapshot("workflow-edit.png");
        var saved=Directory.GetFiles(App.Results,"*.tcedit");
        check(await SaveEdit(App.Results)&&!editDirty,"save edit "+EditNotice.Text);
        var project=Directory.GetFiles(App.Results,"*.tcedit").Except(saved).Single();
        log.WriteLine(project);Mark("day grade edit and save");
        await CheckWorkflowFrames(log,check);
    }
    async Task CheckWorkflowFrames(StreamWriter log,Action<bool,string> check)
    {
        var clock=Stopwatch.StartNew();
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var thumb=new FileStream(Path.Combine(App.Results,"workflow-preview.bgra"),FileMode.Create,FileAccess.Write);
        var pixels=new byte[160*90*4];
        for(int i=0;i<film.Total;i++)
        {
            SeekEdit(i);await editSeekTask;
            var pos=film.Position;
            if(editFrame==null||pos.Index!=(i<39?0:1)||pos.Frame!=(i<39?i:i-39))
                throw new InvalidDataException($"Frame map {i}: "+EditNotice.Text);
            digest.AppendData(editFrame.Bgra);
            var frame=editFrame;
            await Task.Run(()=>{
                var view=EditPixels.Preview(frame,null,BlendKind.Cut,1,null,film.Project.Options.Fill);
                for(int y=0;y<90;y++)for(int x=0;x<160;x++)
                {
                    int offset=(y*8*1280+x*8)*4;
                    for(int c=0;c<3;c++)
                    {
                        int sum=0;
                        for(int v=0;v<8;v++)for(int u=0;u<8;u++)sum+=view.Bgra[offset+(v*1280+u)*4+c];
                        pixels[(y*160+x)*4+c]=(byte)((sum+32)/64);
                    }
                    pixels[(y*160+x)*4+3]=255;
                }
                thumb.Write(pixels);
            });
        }
        log.WriteLine("proxy "+Convert.ToHexString(digest.GetHashAndReset()));
        log.WriteLine($"seek all {clock.ElapsedMilliseconds} ms");
        SeekEdit(0);await editSeekTask;
        var order=new List<int>();
        void Seen(object sender,Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)=>order.Add(film.Cursor);
        EditScrub.ValueChanged+=Seen;
        clock.Restart();
        try{EditPlayClick(this,new RoutedEventArgs());await editSeekTask;}
        finally{EditScrub.ValueChanged-=Seen;}
        log.WriteLine($"play {clock.ElapsedMilliseconds} ms");
        check(!editPlaying&&order.SequenceEqual(Enumerable.Range(1,59)),"play all 60 frames across dissolve");
    }
    void CheckTailVolumeKey(Action<bool,string> check)
    {
        var original=film.Project;
        int cursor=film.Cursor;
        film.Seek(film.Total-1);
        var last=film.Selected!;
        int total=film.Total;
        check(total>=3&&last.Count-last.Overlap>=2,"tail probe has enough independent picture");
        int page=studioPage,trackIndexBefore=trackIndex;
        var first=new VolumeKey(0,.8);
        var tail=new VolumeKey(total-1,0);
        var testTrack=new MusicTrack(Path.Combine(App.Results,"tail-key.wav"),1,1,0,0,total,1,false,[first,tail]);
        film.SetMusic([testTrack]);
        film.Trim(last.Start,last.End-1);
        film.Seek(0);
        var trimmed=film.Project;
        trackIndex=0;studioPage=1;RefreshEdit();
        check(film.Total==total-1&&film.Project.Music[0].Keys.SequenceEqual(new[]{first,tail}),
            "shortening picture preserves audio automation");
        TrackLength.Value=film.Total;
        MusicAction(new Microsoft.UI.Xaml.Controls.Button{Tag="apply"},new RoutedEventArgs());
        check(ReferenceEquals(film.Project,trimmed)&&EditNotice.Text.Contains("请先移除"),
            "trim audio requires explicit removal of out-of-range keys");
        KeyList.SelectedIndex=1;
        check(KeyList.SelectedIndex==1&&film.Cursor==0&&RemoveKey.IsEnabled&&ReferenceEquals(film.Project,trimmed),
            "select tail key without moving the playhead");
        MusicAction(RemoveKey,new RoutedEventArgs());
        check(film.Project.Music[0].Keys.SequenceEqual(new[]{first})&&film.Project.Music[0].Length==total&&film.Total==total-1,
            "remove only the explicitly selected tail key");
        film.History(true);
        check(ReferenceEquals(film.Project,trimmed)&&film.Project.Music[0].Keys.SequenceEqual(new[]{first,tail}),
            "undo restores deleted tail key");
        film.History(true);film.History(true);
        check(ReferenceEquals(film.Project,original),"tail probe restores original project");
        studioPage=page;trackIndex=trackIndexBefore;film.Seek(cursor);RefreshEdit();
    }
    async Task WorkflowExport(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Edit);
        var clock=Stopwatch.StartNew();
        await OpenEditProject(args[0]);await editSeekTask;await editThumbTask;
        check(film.Total==60&&film.Cuts.Length==2&&film.Project.Music.Length==2&&film.Project.Captions.Length==2&&
            film.Cuts[1].Source.Originals!=null&&film.Cuts.All(c=>c.Source.Keys.Light?.Enabled==true),
            "cold open "+EditNotice.Text);
        log.WriteLine($"open {clock.ElapsedMilliseconds} ms   {film.Cuts[0].Source.Clip.Source?.ProxySummary}");
        await CheckWorkflowFrames(log,check);
        CheckTailVolumeKey(check);
        check(!film.Dirty,"tail probe restored saved project");
        await editSeekTask;await editThumbTask;
        if(!args.Contains("--export"))return;
        var before=Directory.GetFiles(App.Results);
        clock.Restart();
        var watch=ExportEdit(App.Results);
        while(await Task.WhenAny(watch,Task.Delay(15000))!=watch)
            log.WriteLine($"{clock.Elapsed.TotalSeconds:F1}s {EditNotice.Text}");
        var movie=await watch;
        check(movie!=null&&Directory.GetFiles(App.Results).Except(before).SequenceEqual(new[]{movie}),
            "one movie from raw "+EditNotice.Text);
        log.WriteLine($"export {clock.ElapsedMilliseconds} ms");
        await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
    }
}
