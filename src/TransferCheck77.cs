using System.Diagnostics;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckTransfer77(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var clip77=await Task.Run(()=>TimeClip.Open(args[1],ct));
        string raw=Path.GetFullPath(args[2]);
        using(var cancel=new CancellationTokenSource())
        {
            var still=WithCompletedBatch41(new(),args[1],raw);
            int seen=0;
            bool interrupted=false;
            try
            {
                PrepareStill(still,p=>p,path=>{
                    var file=StackInput.Read(path);
                    if(++seen==2)cancel.Cancel();
                    return file;
                },cancel.Token);
            }
            catch(OperationCanceledException ex) when(ex.CancellationToken==cancel.Token){interrupted=true;}
            check(interrupted&&seen==2,"恢复堆栈时取消，不再继续核对余下原片");
        }
        var data=TimeKeys.Create(clip77.Id);
        var shot=new EditSource(clip77,data,null);
        var project=new EditProject([shot],[new(shot,0,clip77.Count)],new(true,true));
        var view=new ProjectView(Workbench.Time,0,0,0,0,[Guid.Empty,Guid.Empty,Guid.Empty],0);
        var current=new ProjectScene(view,new(),project,shot with{Originals=raw,Keys=data with{Smooth=!data.Smooth}});
        var stored=await Task.Run(()=>current.Pack([]));
        byte[] Encode(ProjectData p)=>JsonSerializer.SerializeToUtf8Bytes(p,ProjectJson);
        check(stored.Version==5&&stored.LinkedOriginals==raw&&
            stored.Media.Count(x=>Reader.IsRaw(x.FileName))==clip77.Origin!.Inputs.Length,
            "绑定延时单独记住原片目录，并登记完整原片清单");
        var reopened=await Task.Run(()=>PrepareProject(DecodeProject(Encode(stored)),new()));
        check(reopened.Scene.Time?.Originals==raw&&reopened.Scene.Film.Sources.Single().Originals==null&&
            reopened.Scene.Time.Keys.Smooth!=reopened.Scene.Film.Sources.Single().Keys.Smooth,
            "重新打开未更新到剪辑的原片目录与配方，剪辑仍是原先快照");
        bool Reject(ProjectData p)
        {
            try{DecodeProject(Encode(p));return false;}
            catch(InvalidDataException){return true;}
        }
        check(Reject(stored with{Version=1})&&Reject(stored with{LinkedOriginals=null})&&Reject(stored with{LinkedOriginals="relative"}),
            "拒绝缺失目录、相对路径和低版本伪装");
        var folder=Directory.CreateDirectory(Path.Combine(App.Results,"异地复制-"+Guid.NewGuid().ToString("N"))).FullName;
        foreach(var name in new[]{"plan.json","complete.json","frames.jsonl"}.Concat(clip77.Files.Select(f=>Path.GetFileName(f.Path))))
        {
            var sourceFile=Path.Combine(clip77.Folder,name);
            var target=Path.Combine(folder,name);
            File.Copy(sourceFile,target);
            File.SetLastWriteTimeUtc(target,File.GetLastWriteTimeUtc(sourceFile).AddHours(-2));
        }
        var links=new ProjectLinks();
        links.Add(clip77.Folder,folder);
        var restored=await Task.Run(()=>PrepareProject(stored,links));
        var moved=restored.Scene.Time!;
        check(moved.Clip.Id!=clip77.Id&&moved.Clip.Folder==folder&&moved.Clip.VerifiedPrior==clip77.Id&&
            moved.Keys.Sequence==moved.Clip.Id&&restored.Scene.Film.Sources[0].Keys.Sequence==moved.Clip.Id&&
            moved.Originals==raw&&restored.Scene.Film.Sources[0].Originals==null,
            $"副本时间改变，逐张核对 {clip77.Count} 帧完整摘要和原清单，延时和剪辑分别重绑");
        var again=await Task.Run(()=>PrepareProject(restored.Scene.Pack(restored.Media),new()));
        check(again.Scene.Time!.Clip.VerifiedPrior==null&&again.Scene.Time.Clip.Id==moved.Clip.Id,
            "重链后保存新身份，再开无需重复迁移");
        var twin=shot with{Keys=shot.Keys with{Smooth=!shot.Keys.Smooth}};
        var two=new EditProject([shot,twin],[new(shot,0,3),new(twin,3,6)],project.Options);
        var both=await Task.Run(()=>EditProject.Unpack(two.Pack(ct),links.Map,_=>{},ct));
        check(ReferenceEquals(both.Sources[0].Clip,both.Sources[1].Clip)&&both.Sources[0].Keys.Smooth!=both.Sources[1].Keys.Smooth,
            "同一重链堆栈的两份配方共用一次完整帧校验，调色独立");
        var targetFile=moved.Clip.Files[^1].Path;
        foreach(var file in clip77.Files)
            File.SetLastWriteTimeUtc(Path.Combine(folder,Path.GetFileName(file.Path)),new DateTime(file.Modified,DateTimeKind.Utc));
        var mixed=System.Text.Json.Nodes.JsonNode.Parse(two.Pack(ct))!;
        mixed["Sources"]![0]!.AsObject().Remove("StackTimes");
        var legacy=await Task.Run(()=>EditProject.Unpack(JsonSerializer.SerializeToUtf8Bytes(mixed),links.Map,_=>{},ct));
        check(ReferenceEquals(legacy.Sources[0].Clip,legacy.Sources[1].Clip)&&legacy.Sources[0].Clip.Id==clip77.Id,
            "保留时间的重链副本兼容新旧时间记录混合的素材引用");
        foreach(var file in moved.Clip.Files)
            File.SetLastWriteTimeUtc(file.Path,new DateTime(file.Modified,DateTimeKind.Utc));
        using(var stream=new FileStream(targetFile,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            stream.Position=stream.Length/2;
            int value=stream.ReadByte();stream.Position--;stream.WriteByte((byte)(value^1));
        }
        bool refused=false;
        try{await Task.Run(()=>PrepareProject(stored,links));}
        catch(IOException ex) when(ex.Message.Contains("堆栈记录")){refused=true;log.WriteLine(ex.Message);}
        check(refused,"副本最后一帧同长度单字节损坏被拒，原目录不受影响");
        foreach(var file in clip77.Files)
            File.SetLastWriteTimeUtc(Path.Combine(folder,Path.GetFileName(file.Path)),new DateTime(file.Modified,DateTimeKind.Utc));
        refused=false;
        try{await Task.Run(()=>PrepareProject(stored,links));}
        catch(IOException ex) when(ex.Message.Contains("堆栈记录")){refused=true;}
        check(refused,"异地副本即使保留全部修改时间，也能发现最后一帧损坏");

        var requested=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing=ReadProjectStep(async token=>{
            requested.SetResult(true);
            await Task.Delay(Timeout.Infinite,token);
            return false;
        });
        await requested.Task;
        bool active=ProjectReadCancel.IsEnabled&&ProjectReadCancel.Visibility==Microsoft.UI.Xaml.Visibility.Visible;
        CancelProjectRead(this,new());
        bool halted=false;
        try{await preparing;}catch(OperationCanceledException){halted=true;}
        check(active&&halted&&projectRead==null&&ProjectReadCancel.Visibility==Microsoft.UI.Xaml.Visibility.Collapsed&&
            ProjectReadClose.Visibility==Microsoft.UI.Xaml.Visibility.Visible,"取消打开只中断读取阶段，关闭按钮与令牌均恢复");
        var race=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked=ReadProjectStep<bool>(async token=>{
            race.SetResult(true);
            try{await Task.Delay(Timeout.Infinite,token);}
            catch(OperationCanceledException){throw new ProjectMediaError(raw,new IOException("模拟离线"));}
            return false;
        });
        await race.Task;
        CancelProjectRead(this,new());
        halted=false;
        try{await blocked;}catch(OperationCanceledException){halted=true;}
        check(halted&&projectRead==null,"取消与素材离线同时发生时不再请求重链");

        var player=new EditPlaybackClock();
        int pauses=0;
        void Pause()=>pauses++;
        var gate=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=await player.Next(Task.FromResult(128),128,Pause,ct);
        var pending=player.Next(gate.Task,129,Pause,ct);
        await Task.Delay(250);
        check(first==128&&pauses==1&&!pending.IsCompleted,"转场帧延迟 250 毫秒，慢帧就绪前已收到一次暂停通知");
        gate.SetResult(129);
        var frame=await pending;
        var timer=Stopwatch.StartNew();
        int following=await player.Next(Task.FromResult(130),130,Pause,ct);
        check(frame==129&&following==130&&timer.ElapsedMilliseconds>=22,
            $"从转场帧重置时钟，下一帧等待 {timer.ElapsedMilliseconds} 毫秒，不追赶跳帧");
        using var stop=new CancellationTokenSource();
        int before=pauses;
        var wait=player.Next(new TaskCompletionSource<int>().Task,131,Pause,stop.Token);
        stop.Cancel();
        bool canceled=false;
        try{await wait;}catch(OperationCanceledException){canceled=true;}
        check(canceled&&pauses==before,"切换播放任务后，旧等待不能暂停新音轨");
    }
}
