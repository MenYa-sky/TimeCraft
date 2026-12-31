using System.Diagnostics;

namespace TimeCraft;

internal enum JobState { Waiting, Running, Stopping, Done, Cancelled, Failed }

// Queue transitions and workbench callbacks run on the window dispatcher.
// Each attempt owns its token. Late progress can never reach a retry.
internal sealed class WorkItem
{
    internal required int Number { get; init; }
    internal required string Name { get; init; }
    internal required string Subject { get; init; }
    internal required int Total { get; set; }
    internal required Func<WorkItem,Task>? Execute { get; set; }
    internal Action? Retry;
    internal Action? Release;
    internal JobState State=JobState.Waiting;
    internal readonly Stopwatch Clock=new();
    internal readonly CancellationTokenSource Stop=new();
    internal readonly TaskCompletionSource Finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion=>Finished.Task;
    internal CancellationToken Token=>Stop.Token;
    internal bool Active=>State is JobState.Waiting or JobState.Running or JobState.Stopping;
    internal string Detail="";
    internal string? Output,CancelNote;
    internal int Count;
    internal long ProxyEstimate;
    internal void Report(string message,int? completed=null)
    {
        if(State!=JobState.Running)return;
        Detail=message;
        if(completed!=null)Count=Math.Clamp(completed.Value,Count,Total);
    }
}

internal sealed class JobQueue
{
    readonly List<WorkItem> waiting=[];
    readonly List<WorkItem> history=[];
    int serial;
    public WorkItem? Running {get;private set;}
    public IReadOnlyList<WorkItem> Waiting=>waiting;
    public IReadOnlyList<WorkItem> History=>history;
    public int ActiveCount=>waiting.Count+(Running==null?0:1);
    public bool Paused {get;private set;}
    public bool Closing {get;private set;}
    public event Action? Changed;

    public WorkItem Submit(string name,string subject,int total,Func<WorkItem,Task> execute,
        Action<WorkItem>? reserve=null,Action? retry=null)
    {
        var item=new WorkItem{Number=++serial,Name=name,Subject=subject,Total=total,Execute=execute};
        if(Closing)
        {
            Finish(item,JobState.Cancelled,"窗口正在关闭，未提交任务");
            return item;
        }
        item.Retry=retry??(()=>Submit(name,subject,total,execute,reserve,retry));
        try{reserve?.Invoke(item);}
        catch{item.Stop.Dispose();item.Release?.Invoke();throw;}
        waiting.Add(item);
        Dispatch();
        return item;
    }

    public void Pause(bool pause)
    {
        Paused=pause;
        Dispatch();
    }

    public void First(WorkItem item)
    {
        if(!waiting.Remove(item))return;
        waiting.Insert(0,item);
        Changed?.Invoke();
    }

    public void Clear()
    {
        history.Clear();
        Changed?.Invoke();
    }

    public void Cancel(WorkItem item)
    {
        if(waiting.Remove(item))
        {
            Finish(item,JobState.Cancelled,"已移出队列，未执行");
            Dispatch();
        }
        else if(item.State==JobState.Running&&item==Running)
        {
            item.State=JobState.Stopping;
            item.Stop.Cancel();
            Changed?.Invoke();
        }
    }

    public void Reopen()=>Closing=false;

    public async Task StopAll()
    {
        Closing=true;
        bool paused=Paused;
        Paused=true;
        try
        {
            var pending=waiting.ToArray();waiting.Clear();
            foreach(var item in pending)Finish(item,JobState.Cancelled,"退出时取消，未执行");
            if(Running is {} last){Cancel(last);await last.Completion;}
        }
        finally{Pause(paused);}
    }

    void Finish(WorkItem item,JobState state,string message)
    {
        item.Clock.Stop();
        item.State=state;
        item.Detail=message;
        if(state==JobState.Done){item.Count=item.Total;item.Retry=null;}
        item.Execute=null;
        item.Stop.Dispose();
        history.Insert(0,item);
        // Keep only a few heavyweight snapshots for retry. Successful items
        // hold labels and paths, never frame buffers or a project graph.
        if(history.Count>30)history.RemoveAt(30);
        foreach(var old in history.Skip(8))old.Retry=null;
        try{item.Release?.Invoke();}
        catch(Exception ex){App.Diagnostic(ex);}
        item.Release=null;
        item.Finished.TrySetResult();
    }

    void Dispatch()
    {
        if(!Closing&&!Paused&&Running==null&&waiting.Count>0)
        {
            Running=waiting[0];
            waiting.RemoveAt(0);
            Running.State=JobState.Running;
            Running.Clock.Start();
            _=Run(Running);
        }
        Changed?.Invoke();
    }

    async Task Run(WorkItem item)
    {
        await Task.Yield();
        try
        {
            item.Token.ThrowIfCancellationRequested();
            await item.Execute!(item);
            // Returning means the operation has committed. A cancellation that
            // arrived after e.g. the final MP4 rename must not undo success.
            Finish(item,JobState.Done,item.Detail);
        }
        catch(Exception)when(item.Token.IsCancellationRequested)
        {
            Finish(item,JobState.Cancelled,item.CancelNote??(item.Output==null?"已取消":"已取消，保留已写入的文件"));
        }
        catch(Exception ex){Finish(item,JobState.Failed,ex.Message);}
        finally{Running=null;Dispatch();}
    }
}
