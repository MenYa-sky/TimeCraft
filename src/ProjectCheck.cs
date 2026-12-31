using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckProject41(string[] args,StreamWriter log,Action<bool,string> check)
    {
        if(args[0]=="--basic41")
        {
            await Task.Run(()=>ProjectVaultCheck.Run(App.Results));
            check(true,"独占写、重复跳过、强制历史、截断、坏内容、残留临时文件、回退和会话标记");
            await SaveProject("空白",true,App.Results);
            await Snapshot("project41.png");
            string root=vault!.Folder;
            check(await CloseProject()&&vault==null,"正常退出完成最后保存并释放工程锁");
            await OpenManagedProject(root,"open");
            check(vault is {Interrupted:false}&&!inEdit&&source==null&&clip==null&&film.Total==0,"空白工程重开");
            var temp=StudioTone(333);
            var info=new FileInfo(temp);
            film.SetMusic([new(temp,info.Length,info.LastWriteTimeUtc.Ticks,0,0,120,1,false,[])]);
            await SaveProject("配乐初版",true);
            var old=vault!.Latest();
            var mapped=Directory.CreateDirectory(Path.Combine(App.Results,"music-"+Guid.NewGuid().ToString("N"))).FullName;
            var moved=Path.Combine(mapped,info.Name);
            File.Copy(temp,moved);
            File.SetLastWriteTimeUtc(moved,info.LastWriteTimeUtc.AddHours(-1));
            var links=new ProjectLinks();
            links.Add(info.DirectoryName!,mapped);
            await OpenManagedProject(root,"link",mappings:links);
            var music=film.Project.Music.Single();
            check(music.Path==moved&&music.Modified==File.GetLastWriteTimeUtc(moved).Ticks,"内容相同但时间改变的配乐可重新链接");
            using(var stream=File.OpenWrite(moved)){stream.Position=800;stream.WriteByte(83);stream.WriteByte(87);}
            File.SetLastWriteTimeUtc(moved,info.LastWriteTimeUtc.AddHours(-2));
            film.SetMusic([music with{Modified=File.GetLastWriteTimeUtc(moved).Ticks}]);
            await SaveProject("同路径重新导入",true);
            var current=DecodeProject(vault.Latest().Data);
            var verified=await Task.Run(()=>PrepareProject(current,new()));
            check(verified.Media.Single().Digest!=DecodeProject(old.Data).Media.Single().Digest,"同路径重新导入后采用新指纹，仍可恢复");
            await CloseProject();
            if(args.Length>1)
            {
                var legacy=await Task.Run(()=>EditProject.Load(args[1],_=>{},default));
                var entryDay=legacy.Sources.Single();
                var day=blankScene! with{Time=entryDay};
                var loaded=await Task.Run(()=>PrepareProject(day.Pack([]),new()));
                check(loaded.Scene.Time?.Clip.Source!=null&&loaded.Scene.Film.Sources.Length==0&&
                    loaded.Scene.Standalone!.Pack(default).SequenceEqual(day.Standalone!.Pack(default)),
                    "独立风光延时七帧恢复，原有蒙版和动画配方往返一致");
            }
            return;
        }
        if(args[0]=="--recheck41")
        {
            var sw=Stopwatch.StartNew();
            await RunProjectCommand("open",args[1]+Path.DirectorySeparatorChar);
            await timeSeekTask;
            check(vault!=null&&inTime&&film.Cursor==288&&batchLoaded==585&&timeLoaded==585&&
                vault.History().Length==4&&knownMedia.Length==1204&&BoundSource!=null&&batchInputs.Length==1200,
                $"工程菜单路径重开历史恢复后的四工作台 {sw.Elapsed.TotalSeconds:F2} s · {ProjectNotice.Text}");
            var digest=vault!.Latest().Version.Sha256;
            await AutoSaveProject();
            check(vault.History().Length==4&&vault.Latest().Version.Sha256==digest,"无修改再次自动保存不增加版本");
            await CloseProject();
            return;
        }
        if(args[0]=="--recover41")
        {
            await CheckRecover41(args[1],log,check);
            return;
        }
        var watch=Stopwatch.StartNew();
        var folder=Directory.CreateDirectory(args[4]).FullName;
        var project=await Task.Run(()=>EditProject.Load(args[1],_=>{},default));
        var entry=project.Sources.Single();
        check(entry.Clip.Count==1170&&entry.Originals==args[3],"载入 1170 帧、已关联门涯原片的旧版剪辑工程");
        var sound=StudioTone(441);
        var musicFolder=Directory.CreateDirectory(Path.Combine(folder,"配乐-"+Guid.NewGuid().ToString("N"))).FullName;
        string path=Path.Combine(musicFolder,"样例.wav");
        File.Copy(sound,path);
        var toneFile=new FileInfo(path);
        var movie=project with{Music=[new(path,toneFile.Length,toneFile.LastWriteTimeUtc.Ticks,3,0,150,.8,false,[new(0,.2),new(140,1)])]};
        var photo=new StillPhoto(Path.Combine(args[3],"DSC_6901.NEF"),null,new(3,new(.25,4200,4),PhotoBases()),
            0,(int)Layer.Developed,0,0,0,.5,0,false,0,-1);
        var still=await Task.Run(()=>PrepareStill(WithCompletedBatch41(new(photo),args[2],args[3]),p=>p));
        var member=entry.Keys.Grades!.Single(t=>t.Motion?.Review!=null);
        var view=new ProjectView(Workbench.Time,288,585,1,2,[Guid.Empty,member.Id,Guid.Empty],0);
        await ApplyScene(new(view,still,movie,entry));
        await timeSeekTask;await timeStripTask;await inputTask;await stripTask;
        check(batchInputs.Length==1200&&batchResult!=null&&afterStack!=null&&batchLoaded==585&&
            original!=null&&developed!=null&&CurrentRecipe==photo.Recipe.Basic&&timeLoaded==585&&BoundSource!=null,
            $"四工作台就绪，单张已显影，堆栈参考及第 {batchLoaded} 帧可见，延时第 {timeLoaded+1} 帧，剪辑游标 {film.Cursor}");
        var start=watch.Elapsed;
        await SaveProject("门涯初版",true,folder);
        log.WriteLine("PROJECT="+vault!.Folder);
        check(knownMedia.Count(x=>Reader.IsRaw(x.FileName))==1200&&vault.History().Length==1,
            $"原片按路径去重，{knownMedia.Length} 项登记和保存 {(watch.Elapsed-start).TotalSeconds:F2} s");
        keys=keys with{Smooth=!keys.Smooth};timeDirty=true;
        film.SetCaptions([new(12,68,"门涯 · 英仙座",72,0)]);
        film.Seek(726);
        var tick=watch.Elapsed;
        autosaveTimer.Interval=TimeSpan.FromMilliseconds(200);
        autosaveTimer.Start();
        await Task.Delay(500);
        autosaveTimer.Stop();
        if(savingProject!=null)await savingProject;
        check(vault.History() is [{Label:"自动保存"},{Label:"门涯初版"}],
            $"计时器自动保存完成（测试间隔 200 ms），含等待 {(watch.Elapsed-tick).TotalSeconds:F2} s · {ProjectNotice.Text}");
        await AutoSaveProject();
        check(vault.History().Length==2&&RecentProjects().Any(p=>p.Pending&&p.Folder==vault.Folder),
            "无修改跳过，写入待恢复索引");
        log.WriteLine("模拟异常退出，跳过正常关闭与释放会话");
        log.Flush();
        Environment.Exit(0);
    }

    async Task CheckRecover41(string folder,StreamWriter log,Action<bool,string> check)
    {
        var watch=Stopwatch.StartNew();
        check(RecentProjects().Any(p=>p.Pending&&p.Folder==folder),"新进程识别待恢复索引");
        await OpenManagedProject(folder,"recover");
        log.WriteLine($"已安装工作台 {watch.Elapsed.TotalSeconds:F2} s");
        await timeSeekTask;await timeStripTask;
        var movie=film.Project;
        var media=knownMedia;
        var v=vault!;
        var initial=v.History().Last();
        var prior=v.Read(initial);
        var member=keys.Grades!.Single(t=>t.Motion?.Review!=null);
        check(v.Interrupted&&inTime&&timeLoaded==585&&film.Cursor==726&&BoundSource!=null&&
            keys.Smooth!=BoundSource.Keys.Smooth&&movie.Captions.Single().Text=="门涯 · 英仙座"&&
            movie.Music.Single().Keys.Length==2&&member.Motion!.Review!.Data.Quality.Length==1170&&
            member.Motion.Review.Data.Fixes.Count==2&&batchInputs.Length==1200&&batchResult!=null&&batchLoaded==585&&afterStack!=null&&
            CurrentRecipe==new Recipe(.25,4200,4)&&developed!=null,
            $"跨进程恢复 {watch.Elapsed.TotalSeconds:F2} s，四工作台、独立延时改动、1170 点曲线、字幕及音量键均保留");
        check(CaptureScene().Film.Pack(default).SequenceEqual(DecodeProject(v.Latest().Data).Film),
            "重开剪辑序列化一致，保留人工锚点和已应用跟踪");
        var audio=movie.Music.Single();
        var original=Path.GetDirectoryName(audio.Path)!;
        var other=Directory.CreateDirectory(Path.Combine(App.Results,"mismatch-"+Guid.NewGuid().ToString("N"))).FullName;
        var wrong=Path.Combine(other,Path.GetFileName(audio.Path));
        File.Copy(audio.Path,wrong);
        using(var s=File.OpenWrite(wrong)){s.Position=800;s.WriteByte(123);s.WriteByte(94);}
        File.SetLastWriteTimeUtc(wrong,File.GetLastWriteTimeUtc(audio.Path));
        var links=new ProjectLinks();
        links.Add(original,other);
        bool refused=false;
        try{await OpenManagedProject(folder,"link",mappings:links);}
        catch(ProjectMediaError){refused=true;}
        check(refused&&ReferenceEquals(film.Project,movie)&&v.History().Length==2,"同名同长度同时间的错误配乐被拒，工作台及历史未变");
        var mapped=Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!,"重链-"+Guid.NewGuid().ToString("N"))).FullName;
        File.Copy(audio.Path,Path.Combine(mapped,Path.GetFileName(audio.Path)));
        links.Add(original,mapped);
        await OpenManagedProject(folder,"link",mappings:links);
        check(Path.GetDirectoryName(film.Project.Music.Single().Path)==mapped&&v.History().Length==3&&
            v.Read(initial).SequenceEqual(prior),"正确目录批量重链后发布独立版本，旧版字节不变");
        await OpenManagedProject(folder,"history",initial);
        check(film.Cursor==288&&BoundSource!=null&&BoundSource.Keys.Smooth==keys.Smooth&&film.Project.Captions.Length==0&&
            v.History().Length==4&&v.Read(initial).SequenceEqual(prior),"历史版本恢复为新版本，恢复初始光标、配方、字幕和路径");
        await timeSeekTask;
        check(await CloseProject()&&!RecentProjects().Any(p=>p.Pending&&p.Folder==folder),"正常关闭清除该工程待恢复状态");
        using var verify=ProjectVault.Open(folder);
        check(!verify.Interrupted&&verify.Read(initial).SequenceEqual(prior),"正常关闭后锁可重新获取，最初版本仍可读取");
        log.WriteLine($"总耗时 {watch.Elapsed.TotalSeconds:F2} s · {media.Length} 个素材 · {verify.History().Length} 个版本");
    }
}
