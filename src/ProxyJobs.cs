namespace TimeCraft;

public sealed partial class MainWindow
{
    WorkItem? timeProxy,editProxyItem;
    long timeSelection,editSelection;

    WorkItem QueueProxy(StackInput[] inputs,Action<TimeClip,LightCurve>? receive=null,string destination="",RawStyle? color=null)
    {
        var subject=$"{Path.GetFileName(inputs[0].Path)} ～ {Path.GetFileName(inputs[^1].Path)}  ·  {inputs.Length:N0} 张";
        long estimate=CacheUsage.Estimate(inputs.Length,Reader.IsRaw(inputs[0].Path));
        return jobs.Submit("生成代理"+destination,subject+"  ·  预计 "+CacheUsage.Size(estimate),inputs.Length,async item=>{
            var ct=item.Token;
            var progress=new Progress<int>(n=>item.Report($"核对指纹、代理与亮度  ·  第 {n:N0} 帧",n-1));
            IProgress<CacheUsage> inspected=new Progress<CacheUsage>(usage=>{
                if(closed||item.State!=JobState.Running)return;
                string forecast=CacheUsage.Forecast(estimate,usage.Available);
                item.Report(forecast);
                if(estimate>usage.Available&&!projectCommand&&!closePrompt&&safetyWarning=="")
                    ProjectStatus($"代理任务 #{item.Number}  ·  {forecast}。可在任务中心查看缓存。");
            });
            IProgress<string> checking=new Progress<string>(s=>item.Report(s));
            var (movie,light)=await Task.Run(()=>Landscape.Import(inputs.Select(f=>f.Path).ToArray(),progress,ct,inputs,
                receive==null,inspected.Report,(n,total)=>checking.Report($"回收前核对本段已有代理  ·  {n:N0} / {total:N0}"),color:color),ct);
            ct.ThrowIfCancellationRequested();
            var source=movie.Source!;
            item.Detail=source.ProxySummary;
            if(receive==null&&source.PersistedCount!=inputs.Length)
                throw new IOException(source.ProxySummary+"。请检查缓存可用空间和写入权限后重试");
            receive?.Invoke(movie,light);
        },item=>item.ProxyEstimate=estimate,retry:()=>QueueProxy(inputs,color:color));
    }

    // Only the caller awaiting this attempt can consume its prepared sequence.
    // Leaving the target workbench invalidates that handoff, not the disk cache.
    async Task PrepareSequence(string[] paths,bool time,int target=0,StackInput[]? inputs=null,RawStyle? frozen=null,bool retry=false)
    {
        var color=retry?frozen:paths.Length>0&&Reader.IsRaw(paths[0])?sequenceColor:null;
        long session=film.Session;
        long editRequest=time?editSelection:++editSelection;
        var priorClip=clip;
        var priorKeys=keys;
        long selection=timeSelection;
        if(inputs==null)
        {
            if(paths.Length is <3 or >100000)throw new IOException("请选择至少 3 张连续 NEF 或 TIFF");
            inputs=await Task.Run(()=>paths.Select(StackInput.Read).ToArray());
        }
        if(closed||jobsClosing||closePrompt||projectCommand||time&&(!inTime||selection!=timeSelection))return;
        TimeClip? movie=null;
        LightCurve? light=null;
        var item=QueueProxy(inputs,(c,l)=>{movie=c;light=l;},time?"  ·  延时":"  ·  剪辑",color);
        bool Eligible()=>!closed&&!jobsClosing&&!closePrompt&&!projectCommand&&!projectFault&&
            (time?inTime&&!framingOpen&&!surveyOpen&&!timeBusy&&!proofBusy&&timeSelection==selection&&ReferenceEquals(clip,priorClip)&&ReferenceEquals(keys,priorKeys):
                inEdit&&!editBusy&&editRequest==editSelection&&session==film.Session);
        async void Resend()
        {
            try
            {
                if(Eligible())await PrepareSequence(paths,time,target,inputs,color,true);
                else
                {
                    QueueProxy(inputs,color:color);
                    ProjectStatus("工作台已变更，本次只重试生成代理。可在素材库重新发送。");
                }
            }
            catch(Exception ex){if(!closed)ProjectStatus(ex.Message,true);}
        }
        item.Retry=Resend;
        string message=$"任务 #{item.Number} 正在准备代理。切换工作台后仍会缓存，重新发送可复用。";
        if(time){timeProxy=item;TimeMessage(message);}
        else{editProxyItem=item;EditMessage(message);}
        await item.Completion;
        // Keep the prepared take until the inspection overlay is dismissed.
        // Still validate the original workbench and request after the wait.
        if(time&&timeProxy==item&&surveyDismissed is {} modal)await modal.Task;
        bool requested=time?timeProxy==item:editProxyItem==item;
        if(time&&requested)timeProxy=null;
        if(!time&&requested)editProxyItem=null;
        if(!requested||!Eligible())
        {
            if(!closed&&item.State==JobState.Done)
            {
                item.Detail+="。工作台已变化，仅缓存代理，可从素材库重新发送。";
                if(time&&TimeNotice.Text==message)TimeMessage(item.Detail);
                if(!time&&EditNotice.Text==message)EditMessage(item.Detail);
                RefreshJobs();
            }
            return;
        }
        if(item.State!=JobState.Done||movie==null||light==null)
        {
            if(time)TimeMessage(item.Detail);else EditMessage(item.Detail);
            return;
        }
        if(time)
        {
            await OpenTime("",target,ordinary:paths,prepared:(movie,light));
            return;
        }
        StopEditPlayback();
        var recipe=TimeKeys.Create(movie.Id).WithLight(light) with{
            Version=3,Mask=movie.Source!.AutoMask,ContentId=movie.Source.ContentId};
        film.Append(new EditSource(movie,recipe,null));
        movie.Source.ReleasePreviews();
        RefreshEdit();
        EditMessage($"已在片尾添加 {paths.Length:N0} 张原片对应的序列");
    }
}
