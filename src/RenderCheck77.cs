using System.Diagnostics;
using System.Text;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static MeteorTrail EventLine77(EditSource source,int index)
    {
        var clip=source.Clip;
        int center=index+Math.Max(clip.Sky,clip.Land)/2;
        return clip.Origin!.Trails!.First(t=>t.Index==center);
    }

    async Task CheckRender77(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var wall=Stopwatch.StartNew();
        await OpenManagedProject(args[1],"open");
        await inputTask;await stripTask;await editSeekTask;await editThumbTask;await audioLoad;
        var project=film.Project;
        var folder=Directory.CreateDirectory(Path.GetFullPath(args[3])).FullName;
        check(vault is {Interrupted:false}&&inEdit&&film.Total==Total77&&editFrame!=null&&film.Cursor==Events77[0]&&
            batchLoaded==(NightFrames77+1)/2&&batchResult?.Reused==12&&afterStack!=null&&developed!=null&&
            libraryEntries.Length==384&&libraryEntries.Count(a=>a.Color==1)==2&&BoundSource==project.Sources[0]&&
            knownMedia.Count(x=>Reader.IsRaw(x.FileName))==382,"新进程重开统一工程，五工作台和两处候选选片标记均恢复");
        var bytes=File.ReadAllBytes(args[2]);
        check(project.Pack(ct).SequenceEqual(bytes)&&project.Music.Length==2&&project.Captions.Length==2&&project.HasCards&&
            project.Cuts.Length==2&&project.Cuts[1].Overlap==Overlap77&&project.Sources[1].Keys.Light!.Layers!.Options.DayNight&&
            project.Sources[1].Keys.Grades![0].Parameters!=null,"画面配方、手工节拍、音量键、字幕、片头片尾和编码参数与剪辑文件逐字节一致");
        SetWorkspace(Workbench.Time);await timeSeekTask;await timeStripTask;
        check(clip?.Count==NightFrames77&&timeLoaded==Events77[0]&&TimeOriginals==project.Sources[0].Originals&&
            Events77.All(i=>keys.Light!.LayerEv(i,true)==0),"编辑中的延时源保留原片关联和亮线补偿锁");
        await Snapshot("restored77.png");
        SetWorkspace(Workbench.Edit);await editSeekTask;await editThumbTask;
        SeekEdit(129);await editSeekTask;await audioLoad;
        check(editFrame!=null&&film.Cursor==129&&film.Project==project,"复查代理转场未改变工程");
        await Snapshot("transition77.png");
        FinishVault(vault!);vault=null;
        if(args.Length>4&&args[4]=="--open-only")return;
        var cache=new EditProxy();
        var scores=new List<StarMatch57>();
        var lines=new List<(double Preview,double Source)>();
        int encoded=0;
        string csv=Path.Combine(folder,"原片对照-"+Guid.NewGuid().ToString("N")[..8]+".csv");
        using var csvWriter=new StreamWriter(new FileStream(csv,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(true)){AutoFlush=true};
        csvWriter.WriteLine("片段,中心原片,成片序号从1起,像素宽,像素高,RGB平均绝对差,天空,地景,边界带,P95,亮度差EV,天空补偿EV,地景补偿EV,预览亮线,回算亮线,耗时秒");
        log.WriteLine(csv);
        void Inspect(int index,MasterImage image)
        {
            int track=scores.Count<NightFrames77?0:1;
            var cut=project.Cuts[track];
            var source=cut.Source;
            var current=source.Clip;
            int local=scores.Count-(track==0?0:NightFrames77);
            // RAW landscape metadata can describe the fast preview. Check
            // both known Z7 II sources against their developed 16-bit sizes.
            if(index!=cut.SourceAt(local)||image.Width!=8280||image.Height!=5512||image.Rgb16.LongLength!=6L*8280*5512)
                throw new IOException($"源帧顺序或尺寸不符 {index}  {image.Width}×{image.Height}");
            var sample=cache.Read(source,index,ct).GetAwaiter().GetResult();
            if(cut.Motion!=null)sample=cut.Motion.Apply(sample,local,cut.Count,ct);
            var reduced=Rebin(image,sample);
            // The ridge is a native-image coordinate. Only quote edge/zone
            // statistics on a shot without a virtual camera transformation.
            var score=Measure57(sample,reduced,cut.Motion==null?current.PreviewRidge(sample.Width,sample.Height):new float[sample.Width]);
            scores.Add(score);
            string zones=cut.Motion==null?FormattableString.Invariant($"{score.Sky:F4},{score.Ground:F4},{score.Edge:F4}"):",,";
            string contrast=",";
            if(track==0&&Events77.Contains(index))
            {
                var line=EventLine77(source,index);
                double p=GuardContrast(sample,line),q=GuardContrast(reduced,line);
                lines.Add((p,q));
                contrast=FormattableString.Invariant($"{p:F4},{q:F4}");
                log.WriteLine($"{current.Centers[index]} 亮线差 {p:F2} → {q:F2} / 255");
            }
            int filmIndex=index+(track==0?0:NightFrames77-Overlap77);
            var light=source.Keys.Light!;
            csvWriter.WriteLine(FormattableString.Invariant($"{track+1},{current.Centers[index]},{filmIndex+1},{image.Width},{image.Height},{score.Whole:F4},{zones},{score.P95},{score.Ev:F6},{light.LayerEv(index,true):F6},{light.LayerEv(index,false):F6},{contrast},{wall.Elapsed.TotalSeconds:F2}"));
            if(scores.Count%5==0||local==0||local==cut.Count-1)
                log.WriteLine($"原片 {scores.Count}/{NightFrames77+DayFrames77}  {current.Centers[index]}  {image.Width}×{image.Height}   差 {score.Whole:F3} / 255   视频已写入 {encoded} 帧   {wall.Elapsed.TotalSeconds:F1} s");
        }
        void Status(string message)
        {
            if(message.Contains("检查片段")||message.Contains("开始原片")||message.Contains("正在封装"))log.WriteLine(message);
        }
        var before=Directory.GetFiles(folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var movie=await Task.Run(()=>VideoExport.ExportTimeline(project,folder,Status,ct,n=>encoded=n,Inspect));
        log.WriteLine(movie);
        check(scores.Count==NightFrames77+DayFrames77&&encoded==Total77&&Directory.GetFiles(folder).Except(before).SequenceEqual([movie]),
            $"135 帧堆栈和 237 帧普通 RAW 各回算一次，直接编码 360 帧，新增一份 MP4，无中间 TIFF 或视频，{wall.Elapsed.TotalSeconds:F1} s");
        await InspectVideo(movie,Total77,project.Options,log,check);
        void Compare(string label,IEnumerable<StarMatch57> range)
        {
            var data=range.ToArray();
            check(data.Max(m=>m.Whole)<7,$"{label} 回算与代理，平均 {data.Average(m=>m.Whole):F4}，最高 {data.Max(m=>m.Whole):F4} / 255，最大绝对亮度差 {data.Max(m=>Math.Abs(m.Ev)):F4} EV");
        }
        Compare("星空",scores.Take(NightFrames77));
        Compare("晨光",scores.Skip(NightFrames77));
        var night=scores.Take(NightFrames77).ToArray();
        check(night.Max(s=>s.Edge)<8&&Math.Abs(night[12].Ev-night[11].Ev)<.10,
            $"星空天地边界带平均 {night.Average(s=>s.Edge):F4}，最高 {night.Max(s=>s.Edge):F4}/255，续算点亮度误差变化 {night[12].Ev-night[11].Ev:F5} EV");
        check(lines.Count==2&&lines.All(t=>t.Preview>1&&t.Source>1),"两帧重点亮线在调色代理和原片回算上均可量测");
    }
}
