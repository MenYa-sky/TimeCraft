using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckMusic75(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var root=Directory.CreateDirectory(Path.Combine(App.Results,"节拍-"+Guid.NewGuid().ToString("N")[..8])).FullName;
        await Task.Run(()=>AudioCheck.RunAsync(root,check,ct),ct);
        string pulses=Path.Combine(root,"每十五帧.wav");
        AudioCheck.WriteWave(pulses,125,15,10);
        var info=new FileInfo(pulses);
        var track=new MusicTrack(pulses,info.Length,info.LastWriteTimeUtc.Ticks,20,7,95,.7,false,[]);
        var narrow=await AudioAnalysis.AnalyzeAsync(track,53,69,ct);
        var broad=await AudioAnalysis.AnalyzeAsync(track,20,115,ct);
        check(narrow.Beats(track,53,69).SequenceEqual(broad.Beats(track,53,69))&&narrow.Beats(track,53,69).Length==2,
            "窄窗独立分析与宽窗缓存逐拍同帧，包含两个边界节拍");
        var source=await EditProject.Load(args[1],_=>{},ct);
        var repeated=Enumerable.Repeat(source.Cuts[0],5).ToArray();
        var project=source with{Cuts=repeated,Music=[track]};
        film.Reset(project);film.Seek(53);SetWorkspace(Workbench.Edit);ShowStudio(1);
        await audioLoad;await editSeekTask;await editThumbTask;
        check(film.Total==110&&Wave(0)?.Beats.Length==6&&Wave(0)?.Beats[2].TimelineFrame==53&&
            Wave(0)?.Result?.BeatsPerMinute==120&&BeatInfo.Text.Contains("120"),"倒放着色工程按成片时间绘制波形并检测 120 BPM");
        await BeatCommand("previous");
        check(film.Cursor==38&&beatPick?.SourceFrame==25,"上一拍按实际裁头移动");
        await BeatCommand("next");await editSeekTask;
        check(film.Cursor==53&&beatPick?.SourceFrame==40,"下一拍定位拍点原始帧号");
        SeekEdit(70);await BeatCommand("align");await audioLoad;
        check(film.Cursor==70&&film.Project.Music[0].Start==37&&Wave(0)!.Beats.Any(b=>b.TimelineFrame==70),
            "将源第 41 帧对齐成片第 71 帧，不改变音量键或裁头");
        await BeatCommand("mark");await audioLoad;
        check(Wave(0)!.Beats.All(b=>b.TimelineFrame!=70)&&film.Project.Music[0].Marks!.Removed.SequenceEqual([40]),"撤去误判拍点");
        SeekEdit(71);await BeatCommand("mark");await audioLoad;await editSeekTask;await editThumbTask;
        check(Wave(0)!.Beats.Any(b=>b.TimelineFrame==71)&&SnapPoints(LaneKind.Title,0).Contains(71)&&
            !SnapPoints(LaneKind.Audio,0).Contains(55),"手工拍点加入视频和字幕吸附，不让选中的音轨吸附到自身");
        // The cursor itself is a snap target even when beat snapping is disabled.
        SeekEdit(73);audioSnapping=false;
        check(!SnapPoints(LaneKind.Main,0).Contains(71),"关闭节拍吸附后仍可使用一般时间线磁吸");
        audioSnapping=true;
        film.History(true);check(film.Project.Music[0].Marks!.Added.Length==0,"手工拍点一步撤销");
        film.History(false);
        var mod=film.Project.Music[0];
        var shifted=mod with{Start=5,Offset=35,Length=30};
        var hits=BeatMarks.Visible(shifted,broad,0,110);
        check(hits.Any(b=>b.TimelineFrame==11)&&hits.All(b=>b.TimelineFrame!=10),"裁切或移动后修正记录跟随声音源位置");
        var projectPath=film.Project.Save(root,ct);
        var restored=await EditProject.Load(projectPath,_=>{},ct);
        using var parsed=JsonDocument.Parse(restored.Pack(ct));
        check(parsed.RootElement.GetProperty("Version").GetInt32()==5&&restored.Music[0].Marks!.Added.SequenceEqual([41])&&
            restored.Music[0].Marks!.Removed.SequenceEqual([40]),"v5 工程保留手工节拍标记和移除记录");
        bool reject=false;
        try{_=restored with{Music=[mod with{Marks=new([41],[41])}]};}catch(InvalidDataException){reject=true;}
        check(reject,"拒绝自相矛盾的节拍存档");
        film.Reset(restored);film.Seek(71);RefreshEdit();ShowStudio(1);await audioLoad;await editSeekTask;await editThumbTask;
        await Snapshot("music75.png");
        log.WriteLine(projectPath);
        await Task.Run(()=>CheckSync75(root,track,log,check,ct),ct);
    }

    static ProcessStartInfo MixTool(params string[] args)
    {
        var start=new ProcessStartInfo(VideoExport.Encoder){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=AppContext.BaseDirectory,RedirectStandardError=true,RedirectStandardOutput=true};
        start.Environment.Remove("FFREPORT");
        foreach(var s in new[]{"-v","error","-nostdin","-xerror","-n"}.Concat(args))start.ArgumentList.Add(s);
        return start;
    }
    static async Task<byte[]> MixRead(ProcessStartInfo input,CancellationToken ct)
    {
        using var group=new RenderGroup();
        using var process=Process.Start(input)!;
        try{group.Attach(process);}catch when(process.HasExited){}catch{process.Kill(true);throw;}
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var kill=timeout.Token.Register(group.Dispose);
        var detail=process.StandardError.ReadToEndAsync();
        using var data=new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(data,timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        string error=await detail;
        if(process.ExitCode!=0)throw new IOException(error);
        return data.ToArray();
    }
    static async Task CheckSync75(string root,MusicTrack track,StreamWriter log,Action<bool,string> check,CancellationToken ct)
    {
        string resampled=Path.Combine(root,"44k.wav");
        await MixRead(MixTool("-i",track.Path,"-ar","44100",resampled),ct);
        var second=new FileInfo(resampled);
        var tracks=new[]{track with{Keys=[new(0,.6),new(60,.75)]},
            new MusicTrack(resampled,second.Length,second.LastWriteTimeUtc.Ticks,8,4,98,.45,false,[])};
        const int count=106;
        const int frame=SoundMix.SamplesPerFrame;
        var start=MixTool("-f","lavfi","-i","color=s=160x90:r=30:d=4");
        if(!SoundMix.AddInputs(start,tracks,count,ct))throw new IOException("没有混音输出");
        foreach(var v in new[]{"-map","[mix]","-c:a","pcm_f32le","-f","f32le","pipe:1"})start.ArgumentList.Add(v);
        var samples=await MixRead(start,ct);
        int expected=count*frame;
        check(samples.Length==expected*8,"混音裁切到 106 个画面、169600 个立体声样本");
        int FirstSample(byte[] bytes,int center)
        {
            var data=MemoryMarshal.Cast<byte,float>(bytes);
            for(int i=center-frame/3;i<center+frame/3;i++)if(Math.Abs(data[i*2])>.05)return i;
            throw new IOException("缺少同步脉冲 "+center);
        }
        int[] beat=[14,23,29,38,44,53,59,68,74,83,89,98,104];
        int Measure(byte[] bytes)=>beat.Max(b=>Math.Abs(FirstSample(bytes,b*frame)-b*frame));
        int lossless=Measure(samples);
        check(lossless<12,$"双轨 44.1/48 kHz 重采样、延时和裁头，13 个脉冲最大起始偏差 {lossless} 样本");
        string trial=Path.Combine(root,"同步验收.mp4");
        var encode=MixTool("-f","lavfi","-i","color=s=160x90:r=30:d=3.533333");
        SoundMix.AddInputs(encode,tracks,count,ct);
        encode.ArgumentList.Add("-map");encode.ArgumentList.Add("0:v");
        VideoExport.AacOutput(encode);
        foreach(var v in new[]{"-c:v","libx264",trial})encode.ArgumentList.Add(v);
        await MixRead(encode,ct);
        var data=await MixRead(MixTool("-i",trial,"-map","0:a:0","-c:a","pcm_f32le","-f","f32le","pipe:1"),ct);
        int aac=Measure(data);
        log.WriteLine(trial);
        check(data.Length>=expected*8&&data.Length<(expected+1024)*8&&aac<48,
            $"AAC 封装再解码，13 处起音偏差最大 {aac} 样本，尾部补齐 {data.Length/8-expected} 样本");
    }
}
