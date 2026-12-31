using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckJobs45(StreamWriter log,Action<bool,string> check)
    {
        // Keep the dispatcher live while the current job is winding down.
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold=jobs.Submit("等待取消","测试",1,async job=>{
            entered.SetResult();
            try{await Task.Delay(Timeout.Infinite,job.Token);}
            finally{await release.Task;}
        });
        await entered.Task;
        bool ran=false;
        var next=jobs.Submit("排队","测试",1,_=>{ran=true;return Task.CompletedTask;});
        jobs.Cancel(hold);jobs.Pause(true);
        check(!ran&&hold.State==JobState.Stopping&&!hold.Completion.IsCompleted,"取消后等待实际清理");
        release.SetResult();await hold.Completion;
        check(hold.State==JobState.Cancelled&&next.State==JobState.Waiting&&!ran,"暂停只影响下一项");
        jobs.Cancel(next);jobs.Pause(false);
        check(!ran&&next.State==JobState.Cancelled&&jobs.ActiveCount==0,"等待中的任务取消后从未执行");
        var committed=jobs.Submit("发布","测试",1,job=>{jobs.Cancel(job);return Task.CompletedTask;});
        await committed.Completion;
        check(committed.State==JobState.Done,"最终文件已发布时仍认定为完成");
        jobs.Clear();

        string temp=Directory.CreateDirectory(Path.Combine(App.Results,"任务验收-"+Guid.NewGuid().ToString("N"))).FullName;
        var still=await SampleSequence(temp);
        SetWorkspace(Workbench.Library);
        await ImportLibrary([still]);
        SelectAssetRange(1,4);
        var originals=PickedAssets().Select(a=>a.FileName).ToArray();
        jobs.Pause(true);
        await TransferLibrary("proxy");
        var changed=jobs.Waiting.Single();
        var stamp=File.GetLastWriteTimeUtc(originals[0]);
        File.SetLastWriteTimeUtc(originals[0],stamp.AddMinutes(1));
        SelectAssetRange(5,8);
        var pending=TransferLibrary("time");
        for(int i=0;i<100&&jobs.Waiting.Count<2;i++)await Task.Delay(20);
        check(inTime&&!timeBusy&&jobs.Waiting.Count==2&&!librarySending,"普通序列交接已排队，工作台可用");
        var detached=jobs.Waiting.Last();
        SetWorkspace(Workbench.Library);SelectAssetRange(2,2);
        MarkLibrary(a=>a with{Stars=4});
        jobs.First(detached);
        check(jobs.Waiting[0]==detached&&CurrentAsset?.Stars==4,"调序后仍可独立选片");
        jobs.Pause(false);
        await pending;await changed.Completion;
        check(clip==null&&detached.State==JobState.Done&&detached.Count==4,"切页保留代理生成，未覆盖延时工作台 "+detached.Detail);
        check(changed.State==JobState.Failed&&changed.Detail.Contains("变化"),"排队期间被替换的素材不参与计算");
        File.SetLastWriteTimeUtc(originals[0],stamp);
        changed.Retry!();
        var retried=jobs.Running!;
        await retried.Completion;
        check(retried.Number!=changed.Number&&retried.State==JobState.Done,"恢复素材后重新提交原选区 "+retried.Detail);
        SelectAssetRange(1,4);
        await TransferLibrary("time");
        check(clip?.Source?.Hits==4&&clip.Count==4,"代理全部复用 "+TimeNotice.Text);
        await timeStripTask;
        jobs.Clear();
        keys.Tracks[0][0]=TimeGrade.Neutral with{Ev=.5f};
        var settings=new VideoSettings(false,false);
        jobs.Pause(true);
        var full=ExportMaster(temp,null,0,1);
        var video=ExportMaster(temp,null,0,3,settings);
        keys.Tracks[0][0]=TimeGrade.Neutral with{Ev=-1};
        TimeEdited();
        EditAddClick(TimeToEdit,new());
        film.SetOptions(settings);
        var movie=ExportEdit(temp);
        film.Trim(0,2);
        film.SetOptions(new(true,true));
        check(film.Total==2&&jobs.Waiting.Count==3&&!timeBusy&&!editBusy,"两路视频和 TIFF 等待时可修改曝光、剪辑长度和编码设置");
        SetWorkspace(Workbench.Library);
        await SaveProject("任务验收",true,temp);
        var audit=QueueAudit();
        jobs.Cancel(audit);
        check(auditItem==null&&audit.State==JobState.Cancelled&&projectSeal==null,"取消等待中的校验不写入基线");
        audit=QueueAudit();
        jobs.First(audit);
        jobs.Pause(false);
        await audit.Completion;
        check(audit.State==JobState.Done&&projectSeal?.Digests.Count==8,"完整素材基线写回 "+audit.Detail);
        string? folder=await full;
        check(folder!=null&&TimeKeys.Read(Path.Combine(folder,"keyframes.json"),clip!).At(0,0).Ev==.5f&&keys.At(0,0).Ev==-1,
            "导出使用入队时的曝光，不回写后来修改的参数 "+TimeNotice.Text);
        string? first=await video;
        string? second=await movie;
        check(first!=null&&second!=null&&first!=second&&jobs.ActiveCount==0,"两个 MP4 已分别发布 "+TimeNotice.Text+" "+EditNotice.Text);
        await InspectVideo(first!,3,settings,log,check);
        await InspectVideo(second!,4,settings,log,check);
        check(!Directory.EnumerateFiles(temp,"*.part").Any()&&film.Total==2,"原时间线长度和最终快照彼此独立，无编码临时文件");
        jobs.Pause(true);
        SelectAssetRange(5,8);
        var appending=TransferLibrary("edit");
        for(int i=0;i<100&&editProxyItem==null;i++)await Task.Delay(20);
        check(inEdit&&!editBusy&&editProxyItem!=null,"剪辑交接排队期间时间线可编辑");
        film.Trim(0,3);
        jobs.Pause(false);await appending;
        check(film.Total==7&&film.Cuts[0].Count==3&&film.Cuts[1].Count==4,"同一工程在最新剪辑点后追加代理");
        var stop=jobs.Submit("退出","测试",1,job=>Task.Delay(10000,job.Token));
        var never=jobs.Submit("退出","测试",1,_=>throw new Exception("不应启动"));
        await jobs.StopAll();
        check(stop.State==JobState.Cancelled&&never.State==JobState.Cancelled&&jobs.ActiveCount==0,"退出取消运行和等待任务，完成收尾后保存");
        var late=jobs.Submit("退出","延迟提交",1,_=>throw new Exception("不应在关停后执行"));
        check(late.State==JobState.Cancelled&&jobs.ActiveCount==0,"退出保存期间拒绝迟到的提交");
        jobs.Clear();
        check(jobs.History.Count==0&&File.Exists(first)&&File.Exists(second)&&await CloseProject(),"清除历史保留文件，正常保存并关闭工程");
    }

    async Task CheckStack45(string root,StreamWriter log,Action<bool,string> check)
    {
        var paths=Enumerable.Range(6799,7).Select(i=>Path.Combine(root,$"DSC_{i}.NEF")).ToArray();
        SetWorkspace(Workbench.Library);
        await ImportLibrary(paths);
        check(libraryEntries.Length==7&&takes.Single().Length==7,"门涯 7 张连续 NEF");
        SetWorkspace(Workbench.Stack);
        ChangeStackMode(StackBatch,new());
        SkyRadius.Value=2;GroundRadius.Value=1;
        await SelectBatch(paths);
        check(BatchCount==3&&beforeStack!=null,"三帧堆栈计划 "+stackError);
        WorkItem? first=null;
        var run=ProcessBatch(App.Results,n=>{if(n==1)jobs.Cancel(first!);});
        first=jobs.Running!;
        SetWorkspace(Workbench.Library);
        SelectAssetRange(3,5);
        await TransferLibrary("proxy");
        var proxy=jobs.Waiting.Single();
        SelectAssetRange(6,6);
        MarkLibrary(a=>a with{Stars=5});
        ToggleJobs(this,new());
        await viewerTask;
        await Snapshot("jobs45.png");
        check(CurrentAsset is {Stars:5,Name:"DSC_6804.NEF"}&&JobsList.Children.Count>=2,"真实堆栈运行中仍可标星、排代理和查看任务中心");
        await run;
        check(first.State==JobState.Cancelled&&first.Count==1&&first.Output==retryFolder&&retryFolder!=null&&
            File.Exists(Path.Combine(retryFolder,"incomplete.json")),"取消只留下已写入帧和断点 "+first.Detail);
        var old=retryFolder!;
        string FrameOne(string dir)=>Path.Combine(dir,"frame-000001.jpg");
        byte[] hash=SHA256.HashData(File.ReadAllBytes(FrameOne(old)));
        await proxy.Completion;
        check(proxy.State==JobState.Done&&proxy.Count==3,"失败或取消后自动执行下一项，NEF 代理 "+proxy.Detail);
        jobs.Pause(true);
        first.Retry!();
        var resumed=jobs.Waiting.Single();
        jobs.Pause(false);
        await resumed.Completion;
        log.WriteLine($"原断点 {old}\n续算目录 {resumed.Output}");
        check(resumed.State==JobState.Done&&resumed.Count==3&&batchResult is {Reused:1}&&resumed.Output!=old&&
            File.Exists(Path.Combine(resumed.Output!,"complete.json"))&&!File.Exists(Path.Combine(old,"complete.json"))&&
            hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(FrameOne(resumed.Output!)))),"新目录续算复用首帧，原断点不变 "+resumed.Detail);
        await Snapshot("jobs45-done.png");
        jobs.Pause(true);
        var detached=ProcessBatch(App.Results);
        var pending=jobs.Waiting.Single();
        SkyRadius.Value=1;
        check(stackItem==null&&pending.State==JobState.Waiting&&BatchCount==5,"排队期间调整参数，原任务保留独立快照");
        var mode=ProcessBatch(App.Results);
        var changeMode=jobs.Waiting.Last();
        ChangeStackMode(StackSingle,new());
        check(changeMode!=pending&&!batchMode&&stackItem==null&&!StackLocked,"切换到单张后解绑等待中的批量任务");
        jobs.Cancel(changeMode);await mode;
        jobs.Pause(false);
        await detached;
        check(pending.State==JobState.Done&&pending.Count==3&&batchResult==null&&!batchMode&&!StackLocked&&
            TimeClip.Open(pending.Output!,default).Count==3,"按旧窗口生成 3 帧，未把结果挂到新选片 "+pending.Detail);
    }
}
