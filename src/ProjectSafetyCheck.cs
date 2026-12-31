using System.Diagnostics;
using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckSafety42(string[] args,StreamWriter log,Action<bool,string> check)
    {
        if(args[0]=="--soak42"){await CheckSoak42(args,log,check);return;}
        if(args[0]=="--restore42"){await CheckRestore42(args,log,check);return;}
        var output=Directory.CreateDirectory(args[1]).FullName;
        var backup=Directory.CreateDirectory(args[2]).FullName;
        static bool Reject(Action act)
        {
            try{act();return false;}
            catch(Exception ex)when(ex is InvalidDataException or IOException or OperationCanceledException){return true;}
        }
        check(Reject(()=>ProjectBackup.Validate(output,output)),"同一卷被拒绝");
        if(args.Length==5)
        {
            bool partitionRejected=false;
            try{ProjectBackup.Validate(args[3],args[4]);}
            catch(InvalidDataException ex){partitionRejected=ex.Message.Contains("不同分区");}
            check(partitionRejected,"同一物理盘的两个盘符被拒绝");
        }
        ProjectBackup.Validate(output,backup);
        check(true,"已确认两块独立本地物理磁盘");
        check(ProjectSpace.Inspect(output,long.MaxValue).Low&&Reject(()=>ProjectSpace.Require(output,long.MaxValue)),
            "将预警值和预计写入量设为大于可用空间，预警与拦截均生效");
        var test=Path.Combine(App.Results,$"audit-{Guid.NewGuid():N}.tif");
        var pattern=new byte[2*1024*1024+1];
        Random.Shared.NextBytes(pattern);
        File.WriteAllBytes(test,pattern);
        var inputs=ProjectMedia.Capture([test],[]);
        var first=ProjectAudit.Run(inputs,[],new(),default);
        check(first.Errors.Length==0&&first.Established==1&&first.Digests[test]==Convert.ToHexString(SHA256.HashData(pattern)),"非整数块文件首次建立完整记录");
        var stamp=File.GetLastWriteTimeUtc(test);
        using(var file=File.OpenWrite(test)){file.Position=500000;file.WriteByte((byte)(pattern[500000]^1));}
        File.SetLastWriteTimeUtc(test,stamp);
        check(ProjectMedia.Verify(inputs,new()).Length==1,"修改样本外一个字节后旧抽样指纹保持相同");
        var failed=ProjectAudit.Run(inputs,[new(test+".offline",500,0)],first.Digests,default);
        check(failed.Errors.Length==2&&failed.Digests.Count==0,"全文校验识别样本外改动及缺失文件，不发布半份记录");
        var evidence=new ProjectSeal(DateTimeOffset.UtcNow,first.Digests);
        var oldState=blankScene!.Pack([]) with{Media=inputs};
        check(evidence.ForHistory(oldState,inputs)?.Digests[test]==first.Digests[test]&&
            evidence.ForHistory(oldState,[inputs[0] with{Digest="different"}])==null,
            "历史回退沿用相同素材的全文记录，不跨身份继承");
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        check(Reject(()=>ProjectAudit.Run(inputs,[],first.Digests,cancelled.Token)),"已取消的全文检查不会发布");
        await SaveProject("安全验证",true,output);
        var source=vault!;
        var destination=ProjectBackup.Destination(source,backup);
        await UpdatePolicy(source,new(backup,4096,2));
        check(safetyWarning.Contains("低于")&&Directory.Exists(destination),"人为调高阈值触发两盘预警，工程保存与异盘同步仍可进行");
        await UpdatePolicy(source,new(backup,1,2));
        check(safetyWarning==""&&LoadPolicy(source)==policy,"安全设置在本地按工程恢复");
        var authorized=policy;
        policy=authorized with{Volume="unrelated"};
        await ProtectProject(source);
        check(safetyWarning.Contains("卷已改变"),"相同盘符指向未授权卷时停止写入");
        policy=authorized;
        using(var locked=ProjectVault.Open(destination))
        {
            await SaveProject("备份盘占用期间",true);
            check(safetyWarning.Contains("未完成")&&source.History().Length==2&&locked.History().Length==1,"备份被占用，主工程仍可独立提交");
        }
        await AutoSaveProject();
        check(safetyWarning==""&&source.History().Length==2,"无新改动也会重试同步");
        for(int i=0;i<6;i++)
        {
            film.SetCaptions([new(0,12,"空间验证 "+i,48,0)]);
            await AutoSaveProject();
        }
        var plan=ProjectSpace.Plan(source,2);
        check(plan is {Count:8,Candidates.Length:4,Reclaimable:>0}&&plan.Candidates.All(x=>x.Label=="自动保存"),"保留手动及最近两份自动版本");
        using(var locked=ProjectVault.Open(destination))
        {
            check(locked.History().SequenceEqual(source.History()),"全部八个版本已同步");
            check(Reject(()=>ProjectSpace.Archive(source,backup,plan,default))&&source.History().Length==8,"无法独占备份时拒绝归档，主工程未变");
        }
        await SaveProject("手动保护",true);
        var old=plan.Candidates.Last();
        int moved=ProjectSpace.Archive(source,backup,ProjectSpace.Plan(source,2),default);
        check(moved==4&&source.History().Length==5&&source.History().Count(v=>v.Label=="自动保存")==2,"异盘归档完成，手动版本均保留");
        string copy=RestoreCopy(destination,old,output);
        using(var restored=ProjectVault.Open(copy))
        {
            var bytes=restored.Latest();
            var scene=await PrepareProject(DecodeProject(bytes.Data),new());
            check(bytes.Version.Sha256==old.Sha256&&scene.Scene.Film.Captions.Single().Text=="空间验证 0","归档后从备份还原最旧自动版至新工程");
        }
        await CloseProject();
        log.WriteLine("SOURCE="+source.Folder);
        log.WriteLine("BACKUP="+destination);
        // Isolated throwaway vault, never change a user backup.
        using var sample=ProjectVault.Create(output);
        var sampleRevision=sample.Save(pattern,"校验故障样本",true);
        ProjectBackup.Sync(sample,backup,default);
        string damaged=Path.Combine(ProjectBackup.Destination(sample,backup),sampleRevision.Id+".tcrev");
        var modified=File.GetLastWriteTimeUtc(damaged);
        using(var file=File.Open(damaged,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            file.Position=file.Length-8;
            int value=file.ReadByte();file.Position--;
            file.WriteByte((byte)(value^1));
        }
        File.SetLastWriteTimeUtc(damaged,modified);
        check(Reject(()=>ProjectBackup.Sync(sample,backup,default))&&sample.Read(sampleRevision).AsSpan().SequenceEqual(pattern),
            "异盘同长同时间副本损坏时报警，主工程仍可读");
    }

    async Task CheckSoak42(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var output=Directory.CreateDirectory(args[2]).FullName;
        var backup=Directory.CreateDirectory(args[3]).FullName;
        int minutes=Math.Clamp(int.Parse(args[4]),1,1440);
        ProjectBackup.Validate(output,backup);
        string folder=await Task.Run(()=>{
            using var original=ProjectVault.Open(args[1]);
            var initial=original.Latest();
            using var target=ProjectVault.Create(output);
            target.Save(initial.Data,"门涯稳定性起点",true);
            return target.Folder;
        });
        log.WriteLine("SOURCE="+folder);
        await OpenManagedProject(folder,"open");
        await timeSeekTask;
        var source=vault!;
        var destination=ProjectBackup.Destination(source,backup);
        log.WriteLine("BACKUP="+destination);
        await UpdatePolicy(source,new(backup,1,12));
        check(knownMedia.Length==1204&&batchInputs.Length==1200&&film.Total==1170&&timeLoaded==585&&
            safetyWarning=="","门涯独立工程已启用异盘备份 "+safetyWarning);
        var clock=Stopwatch.StartNew();
        using var process=Process.GetCurrentProcess();
        int iteration=0;
        long peak=0;
        int handles=0;
        activeAudit=RunIntegrityCheck();
        autosaveTimer.Start();
        try
        {
            while(clock.Elapsed<TimeSpan.FromMinutes(minutes)||!activeAudit.IsCompleted)
            {
                int i=++iteration;
                if(savingProject!=null)await savingProject;
                if(safetyWarning!="")throw new IOException(safetyWarning);
                if(activeAudit.IsCompleted&&projectSeal==null)throw new IOException(lastAudit);
                film.Seek((i*97)%film.Total);
                film.SetCaptions([new(0,120,"门涯 · 稳定性 "+i,64,0)]);
                int index=(i*89)%clip!.Count;
                SeekTime(index);await timeSeekTask;
                if(timeLoaded!=index)throw new InvalidDataException("延时预览跳帧失败 "+index);
                process.Refresh();
                peak=Math.Max(peak,process.PrivateMemorySize64);
                handles=Math.Max(handles,process.HandleCount);
                if(i==1||i%3==0)
                {
                    if(savingProject!=null)await savingProject;
                    var counts=await Task.Run(()=>{
                        using var mirror=ProjectVault.Open(destination);
                        var a=source.Latest();var b=mirror.Latest();
                        if(!a.Data.AsSpan().SequenceEqual(b.Data)||a.Version!=b.Version)
                            throw new InvalidDataException("异盘最新版本不一致");
                        return source.History().Length;
                    });
                    log.WriteLine($"T={clock.Elapsed.TotalSeconds:F1}s N={i} history={counts} privateMiB={process.PrivateMemorySize64/1048576} handles={process.HandleCount} {AuditMenu.Text}");
                }
                await Task.Delay(10000);
            }
        }
        finally{autosaveTimer.Stop();}
        await activeAudit;
        if(savingProject!=null)await savingProject;
        await AutoSaveProject();
        check(projectSeal?.Digests.Count==2374&&safetyWarning=="",lastAudit+" "+safetyWarning);
        var raws=projectSeal!.Digests.Where(x=>Reader.IsRaw(x.Key)).OrderBy(p=>p.Key).ToArray();
        check(raws.Length==1200&&raws.Select((p,i)=>Path.GetFileName(p.Key)==$"DSC_{6301+i}.NEF").All(x=>x),"全文清单按门涯选段覆盖 1200 张 NEF");
        var report=Path.Combine(output,"full-"+source.Identity.ToString("N")+".sha256");
        File.WriteAllLines(report,raws.Select(p=>p.Value+"  "+Path.GetFileName(p.Key)));
        log.WriteLine("REPORT="+report);
        var versions=source.History();
        int autos=versions.Count(x=>x.Label=="自动保存");
        check(autos>=Math.Max(1,minutes*2-2),$"连续运行 {clock.Elapsed.TotalSeconds:F1} 秒，{iteration} 轮编辑及跳帧，自动版本 {autos} 个，采样私有内存峰值 {peak/1048576} MiB，句柄峰值 {handles}");
        check(await CloseProject(),"正常结束连续制作会话");
        using var originalAgain=ProjectVault.Open(folder);
        using var backupAgain=ProjectVault.Open(destination);
        var all=originalAgain.History(true);
        check(!originalAgain.Interrupted&&all.SequenceEqual(backupAgain.History(true)),"关闭后双盘版本数量与头部相同 "+all.Length);
        await Task.Run(()=>{
            foreach(var revision in all)
            {
                var name=revision.Id+".tcrev";
                if(ProjectVault.VerifyRevisionFile(Path.Combine(folder,name),revision.Id,default)!=revision||
                    ProjectVault.VerifyRevisionFile(Path.Combine(destination,name),revision.Id,default)!=revision)
                    throw new InvalidDataException("历史内容校验失败");
            }
        });
        check(true,"主盘及异盘全部历史载荷校验通过");
    }

    async Task CheckRestore42(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var folder=args[1];
        ProjectRevision version;
        using(var backup=ProjectVault.Open(folder))version=backup.Latest().Version;
        string copy=await Task.Run(()=>RestoreCopy(folder,version,args[2]));
        await OpenManagedProject(copy,"open");
        await timeSeekTask;
        check(knownMedia.Length==1204&&projectSeal?.Digests.Count==2374&&batchInputs.Length==1200&&film.Total==1170&&
            CurrentRecipe==new Recipe(.25,4200,4)&&timeLoaded==frameIndex&&BoundSource!=null&&
            keys.Grades!.Any(g=>g.Motion?.Review?.Data.Fixes.Count==2)&&film.Project.Captions.Single().Text.StartsWith("门涯 · 稳定性"),
            "独立进程从备份还原四工作台、完整清单、字幕和双锚点");
        log.WriteLine("RESTORED="+copy);
        // Exercise repeat verification against the saved baselines, including
        // every completed JPEG and the RAW files at both ends and the centre.
        var restored=CaptureScene();
        var evidence=projectSeal!;
        var digest=await Task.Run(()=>{
            var input=IntegrityInput.Collect(restored,knownMedia,evidence,default);
            var selected=input.Files.Where(f=>!Reader.IsRaw(f.FileName)||Path.GetFileName(f.FileName) is
                "DSC_6301.NEF" or "DSC_6901.NEF" or "DSC_7500.NEF").ToArray();
            return ProjectAudit.Run(selected,input.Frames,input.Expected,default);
        });
        check(digest.Digests.Count==1177&&digest.Established==0&&digest.Errors.Length==0,
            "恢复后独立复核全部堆栈帧、首中尾三张原片及清单配乐，均使用已有摘要");
        check(policy.Parent==null&&await CloseProject(),"恢复工程独立，未继承自动写入授权");
    }
}
