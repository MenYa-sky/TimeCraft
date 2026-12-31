namespace TimeCraft;

// A step holds the state *before* its named action. On replay, the current
// state replaces it on the opposite side with the same action name.
internal interface IEditHistory
{
    int Position { get; }
    int Count { get; }
    long Revision { get; }
    string? Next(bool forward);
    string[] Labels();
    void EndGroup();
    void ExpireGroup();
}

internal sealed class UndoHistory<T> : IEditHistory
{
    internal sealed record Step(string Title,T State);
    internal readonly List<Step> Before=[],After=[];
    internal bool Trimmed {get;private set;}
    internal bool Grouped=>group!=null;
    public int Position=>Before.Count;
    public int Count=>Before.Count+After.Count;
    public long Revision {get;private set;}
    public string? Next(bool forward)=>(forward?After:Before).LastOrDefault()?.Title;
    public string[] Labels()=>[Trimmed?"最早保留状态":"初始状态",
        ..Before.Select(s=>s.Title),..After.AsEnumerable().Reverse().Select(s=>s.Title)];

    string? group;
    long last;
    Step[]? pendingBranch;
    Step? displaced;
    bool previouslyTrimmed;

    public void EndGroup()
    {
        group=null;pendingBranch=null;displaced=null;
    }

    public void ExpireGroup()
    {
        if(group!=null&&Environment.TickCount64-last>550)EndGroup();
    }

    public void Clear()
    {
        EndGroup();Before.Clear();After.Clear();Trimmed=false;Revision++;
    }

    // Keep references only until a project switch has succeeded. A failed
    // switch must bring back both sides, including a partially undone edit.
    internal Action Checkpoint()
    {
        Step[] past=[..Before],future=[..After];
        bool clipped=Trimmed;
        return ()=>{
            Clear();
            Before.AddRange(past);After.AddRange(future);Trimmed=clipped;
        };
    }

    internal void Record(string title,Func<T> capture,string? key=null,bool dragging=false)
    {
        long now=Environment.TickCount64;
        if(key!=null&&group==key&&(dragging||now-last<=550))
        {
            last=now;
            return;
        }
        var step=new Step(title,capture());
        EndGroup();
        group=key;last=now;
        previouslyTrimmed=Trimmed;
        // Track-clicks can change a Slider before its press bubbles to the root.
        // Keep the old branch until release or expiration of the keyboard group.
        if(key!=null&&After.Count!=0)pendingBranch=After.ToArray();
        After.Clear();Before.Add(step);Revision++;
        if(Before.Count>32)
        {
            if(key!=null)displaced=Before[0];
            TrimOldest();
        }
    }

    void TrimOldest()
    {
        Before.RemoveAt(0);Trimmed=true;
    }
    internal void TrimFarthest()
    {
        if(After.Count>Before.Count)After.RemoveAt(0);
        else TrimOldest();
        Revision++;
    }

    // A slider returned to its starting value must not destroy a redo branch.
    internal void FinishDrag(Func<T,bool> unchanged)
    {
        if(group!=null&&Before.Count>0&&unchanged(Before[^1].State))
        {
            Before.RemoveAt(Before.Count-1);
            if(displaced!=null)Before.Insert(0,displaced);
            if(pendingBranch!=null)After.AddRange(pendingBranch);
            Trimmed=previouslyTrimmed;
            Revision++;
        }
        EndGroup();
    }

    internal T MoveTo(int index,T current)
    {
        if(index<0||index>Count)throw new ArgumentOutOfRangeException(nameof(index));
        EndGroup();
        var (from,to)=index<Position?(Before,After):(After,Before);
        while(Position!=index)
        {
            var target=from[^1];
            to.Add(new(target.Title,current));
            from.RemoveAt(from.Count-1);
            current=target.State;
            Revision++;
        }
        return current;
    }
}
