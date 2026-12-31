using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Assemble a real two-location short from two raw-backed sources. The
    // standalone cut and the complete five-workspace project are both delivered.
    async Task CheckPrepare77(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var watch=Stopwatch.StartNew();
        var root=Directory.CreateDirectory(Path.GetFullPath(args[3])).FullName;
        var night=(await Task.Run(()=>EditProject.Load(args[1],_=>{},ct))).Sources.Single();
        var raw=night.Originals??throw new InvalidDataException("星空尚未关联原片");
        var plan=await Task.Run(()=>night.Clip.Origin!.Bind(night.Clip,raw,ct));
        check(night.Clip.Count==NightFrames77&&plan.Inputs.Length==NightFrames77+10&&
            Events77.All(i=>night.Clip.MeteorProtected(i)&&night.Keys.Light!.Layers!.Sky.Manual[i]==1),
            "独立进程读到 135 帧星空序列、保护及去闪配方");
        SetWorkspace(Workbench.Time);
        var files=Enumerable.Range(9687,DayFrames77).Select(i=>Path.Combine(args[2],$"DSC_{i}.NEF")).ToArray();
        var progress=new Progress<int>(i=>{if(i%40==0||i==DayFrames77)log.WriteLine($"晨光代理 {i} / {DayFrames77}  {watch.Elapsed.TotalSeconds:F1} s");});
        var scene=await Task.Run(()=>Landscape.Import(files,progress,ct));
        await OpenTime("",0,files,prepared:scene);await timeStripTask;await timeSeekTask;
        var dawn=clip??throw new IOException(TimeNotice.Text);
        check(dawn.Count==DayFrames77&&dawn.Source?.Raw==true&&timeLoaded==0&&keys.Light!=null,
            $"晨光 DSC_9687–9923 连续 237 张 NEF，{dawn.Source!.ProxySummary}");
        DayNightOption.IsChecked=true;
        LightSkyRounds.SelectedIndex=1;LightGroundRounds.SelectedIndex=1;
        await AnalyzeTime();await timeSeekTask;
        var pair=keys.Light!.Layers!;
        check(pair?.Options.DayNight==true&&pair.Split&&pair.Sky.Rendered?.Length==2&&pair.Ground.Rendered?.Length==2&&
            pair.Sky.ExposureMarkers.Count(v=>v)==24,"晨光天地分层各重测两轮，保留 24 次曝光变化标记");
        int last=dawn.Count-1;
        var sky=GradeTrack.Create(1,0,0,GradePoint.Neutral with{Warmth=.017f,Saturation=.08f},0)
            .SetTone(0,0,-.035f).SetTone(0,last,-.085f).EaseField(GradeTrack.Tone,0,new(false,MotionEase.SlowStart));
        var city=GradeTrack.Create(2,0,0,GradePoint.Neutral with{Ev=.12f},0)
            .SetTone(1,0,.14f).SetTone(1,last,.095f).EaseField(GradeTrack.Tone+1,0,new(false,MotionEase.SlowEnd));
        var clouds=GradeTrack.Create(1,1,0,GradePoint.Neutral with{Y=.28f,Ev=-.055f,Saturation=.045f},0);
        keys=keys.WithGrades([sky,city,clouds]);
        TimeControls();SeekTime(57);await timeSeekTask;
        await Snapshot("dawn77.png");
        var day=new EditSource(dawn,keys.Snapshot(),null);
        var music=await Task.Run(()=>Score77(root));
        foreach(var track in music)log.WriteLine("配乐 "+track.Path);
        var small=new CaptionStyle(0,false,0xfff5e2,2,0,9);
        var project=new EditProject([night,day],[
            new(night,0,NightFrames77,Fade:ShotFade.Create(14,0,NightFrames77)),
            new(day,0,DayFrames77,BlendKind.Dissolve,Overlap77,new(100,false,1,1.075,.5,.5,.51,.49,true),
                ShotFade.Create(0,26,DayFrames77))],new(true,true,15,0)){
                Music=music,
                Opening=new("星 野 与 晨 光",49,14,168,new(1,false,0xfff3d7,2,0,13)),
                Closing=new("山 海 之 间",43,54,112,new(1,false,0xfff3d7,2,0,12)),
                Captions=[new(55,112,"门涯     /     星空",70,0,small),new(161,230,"上海     /     晨光",70,0,small)]
            };
        var path=await Task.Run(()=>project.Save(root,ct));
        log.WriteLine("剪辑工程 "+path);
        var assets=await Task.Run(()=>Library.Read([..plan.Inputs.Select(i=>i.Path),..files,..music.Select(t=>t.Path)],[],false,ct));
        check(assets.Added.Length==NightFrames77+10+DayFrames77+2&&assets.Skipped==0,
            $"素材库读取 {assets.Added.Length} 项，含 382 张 RAW 和 2 轨本地 WAV");
        int focus=Array.FindIndex(assets.Added,a=>a.Name=="DSC_7378.NEF");
        if(focus<0)throw new InvalidDataException("找不到选片");
        for(int i=0;i<assets.Added.Length;i++)
            if(assets.Added[i].Name is "DSC_7378.NEF" or "DSC_7426.NEF")
                assets.Added[i]=assets.Added[i] with{Color=1};
        var photo=new StillPhoto(files[125],null,new(3,new(.1,5200,1),PhotoBases()),
            0,(int)Layer.Developed,0,0,0,.5,0,false,0,-1){Strip=files[120..131]};
        var still=await Task.Run(()=>PrepareStill(WithCompletedBatch41(new(photo),night.Clip.Folder,raw),p=>p));
        var view=new ProjectView(Workbench.Edit,129,Events77[0],1,0,[Guid.Empty,Guid.Empty,Guid.Empty],0);
        await ApplyScene(new(view,still,project,night){LibraryData=LibraryState.Capture(assets.Added,focus)});
        await inputTask;await stripTask;await editSeekTask;await editThumbTask;
        ShowStudio(1);await audioLoad;
        check(film.Total==Total77&&film.Cursor==129&&editFrame!=null&&Wave(1)?.Beats.Any(b=>b.TimelineFrame==129)==true,
            "主轨交叠 12 帧，合成 360 帧，溶解中点对齐第二音轨第 129 帧琴声");
        check(developed!=null&&batchResult!=null&&afterStack!=null&&batchInputs.Length==NightFrames77+10&&
            BoundSource!=null&&BoundSource.Clip.Id==night.Clip.Id,"单张显影、已完成的堆栈、分层延时与剪辑同时就绪");
        await Snapshot("music77.png");
        SeekEdit(Events77[0]);await editSeekTask;
        await Snapshot("edit77.png");
        await SaveProject("星野与晨光",true,root);
        log.WriteLine("统一工程 "+vault!.Folder);
        var lastCopy=DecodeProject(vault.Latest().Data);
        check(knownMedia.Count(x=>Reader.IsRaw(x.FileName))==382&&lastCopy.LibraryData?.Items.Length==384&&
            lastCopy.Film.SequenceEqual(File.ReadAllBytes(path)),"五工作台统一存档，382 张原片去重，独立剪辑文件逐字节一致");
        FinishVault(vault);vault=null;
        log.WriteLine($"完成 {watch.Elapsed.TotalSeconds:F2} s");
    }
}
