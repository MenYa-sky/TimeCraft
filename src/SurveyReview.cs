namespace TimeCraft;

internal enum SurveyDecision { Pending,Normal,Defect,Keep,Skip,Replace }
internal readonly record struct SurveyMark(int Index,SurveyDecision Decision,int Donor=-1);
internal readonly record struct SurveySpan(int First,int End);

internal sealed partial class SurveyReview
{
    readonly Dictionary<int,SurveyPoint> byIndex;
    readonly Dictionary<int,SurveyEvent> signals;
    readonly Dictionary<int,SurveyMark> marks=new();
    readonly Dictionary<MeteorTrail,TrailGuess> lineGuesses=new();
    internal TrailGuess GuessLine(MeteorTrail line)=>lineGuesses[line];
    internal int TrackCount=>lineGuesses.Values.Distinct(ReferenceEqualityComparer.Instance).Count();
    internal MeteorTrail? Primary(int i)=>Event(i).Lines().FirstOrDefault(t=>GuessLine(t).Kind==Guess(i).Kind);
    internal bool HasKind(int i,TrailKind kind)=>Guess(i).Kind==kind||Event(i).Lines().Any(t=>GuessLine(t).Kind==kind);
    internal MeteorTrail? FocusLine(int i,TrailKind focus)=>focus==TrailKind.None?Primary(i):
        Event(i).Lines().FirstOrDefault(t=>GuessLine(t).Kind==focus)??Primary(i);
    internal SurveyTrace? Measurement(int i,MeteorTrail? line)=>Event(i).Trail==line?Event(i).Trace:
        Event(i).Additional?.FirstOrDefault(s=>s.Line==line)?.Trace;
    readonly record struct PriorVote(int Index,BlindOrigin Origin,BlindVote? Vote);
    readonly record struct Change(int Index,SurveyMark? Old,TrailTag[]? Labels=null,PriorVote[]? Votes=null);
    readonly Stack<Change> undo=new();
    internal SurveyPoint[] Points {get;}
    internal SurveyEvent[] Events {get;}
    internal SurveyMark[] Marks=>marks.Values.OrderBy(m=>m.Index).ToArray();
    internal bool CanUndo=>undo.Count!=0;
    internal bool Dirty {get;private set;}
    internal void Saved()=>Dirty=false;
    internal SurveyPoint At(int i)=>byIndex[i];
    internal SurveyEvent Event(int i)=>signals[i];
    internal SurveyMark Mark(int i)=>marks.TryGetValue(i,out var m)?m:new(i,SurveyDecision.Pending);
    internal SurveyDecision Decision(int i)=>Mark(i).Decision;

    internal SurveyReview(SurveyPoint[] points,SurveyEvent[] events,SurveyMark[]? saved=null,TrailTag[]? tags=null,BlindVote[]? samples=null)
    {
        if(points.Length==0||events.Length!=points.Length)throw new InvalidDataException("巡检帧表不完整");
        Points=points;Events=events;
        byIndex=new(points.Length);signals=new(points.Length);
        int previous=-1;
        for(int k=0;k<points.Length;k++)
        {
            var p=points[k];var e=events[k];
            if(p.Index<=previous||e==null||p.Index!=e.Index||
                (e.Risk&~(SurveyRisk.Line|SurveyRisk.Pulse|SurveyRisk.Unknown|SurveyRisk.Crowded))!=0||
                e.Trail is {} t&&(t.Index!=p.Index||!e.Risk.HasFlag(SurveyRisk.Line))||
                e.Trace!=null&&(e.Trail==null||!e.Trace.Valid)||
                e.Additional!=null&&(e.Trace==null||e.Additional.Length is <1 or >7||
                    e.Additional.Any(s=>s?.Line==null||s.Line.Index!=e.Index||s.Trace==null||!s.Trace.Valid||
                        s.Trace.PreviewWidth!=e.Trace.PreviewWidth||s.Trace.PreviewHeight!=e.Trace.PreviewHeight)))
                throw new InvalidDataException("帧号或事件记录不匹配");
            previous=p.Index;byIndex.Add(p.Index,p);signals.Add(p.Index,e);
        }
        foreach(var e in events.Where(e=>e.Trail!=null))MeteorTrail.Validate(e.Lines().ToArray(),previous+1);
        predictions=TrailClassifier.Analyze(points,events,lineGuesses);
        foreach(var tag in tags??[])
            if(!byIndex.ContainsKey(tag.Index)||At(tag.Index).Has(SurveyFlag.Failed)||
                !Enum.IsDefined(tag.Kind)||tag.Kind==TrailKind.None||!labels.TryAdd(tag.Index,tag.Kind))
                throw new InvalidDataException("人工分类重复、无效或超出巡检区间");
        foreach(var v in samples??[])
        {
            CheckVote(v);
            if(!votes.TryAdd((v.Index,v.Origin),v))throw new InvalidDataException("同一帧存在同一来源的重复盲审样本");
        }
        foreach(var m in saved??[])
            if(!byIndex.ContainsKey(m.Index)||!Enum.IsDefined(m.Decision)||m.Decision==SurveyDecision.Pending||
               m.Decision!=SurveyDecision.Replace&&m.Donor!=-1||!marks.TryAdd(m.Index,m))
                throw new InvalidDataException("复核记录存在重复、未知或越界的决定");
        Validate();
    }
    internal bool Locked(int i)=>signals[i].Risk!=SurveyRisk.None||SampleLock(i)||Human(i) is not (TrailKind.None or TrailKind.Other)||
        byIndex[i].Has(SurveyFlag.Background|SurveyFlag.Failed)||Decision(i)==SurveyDecision.Keep;
    internal bool Tagged(SurveyPoint p)=>p.Flags!=0||SampleAt(p.Index)!=null||SampleLock(p.Index)||signals[p.Index].Risk!=0||Decision(p.Index)!=SurveyDecision.Pending||Human(p.Index)!=TrailKind.None;
    internal bool Normal(SurveyPoint p)=>!Locked(p.Index)&&
        (Decision(p.Index)==SurveyDecision.Normal||Decision(p.Index)==SurveyDecision.Pending&&p.Flags==0);

    internal SurveyPoint? Neighbour(int index,int direction)
    {
        if(direction is not (-1 or 1))throw new ArgumentOutOfRangeException(nameof(direction));
        // Use the nearest *inspected* safe exposure. Never manufacture a
        // reference for an edge or borrow an already replaced frame.
        int lo=0,hi=Points.Length;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(Points[mid].Index<index)lo=mid+1;else hi=mid;
        }
        for(int k=lo+direction;k>=0&&k<Points.Length;k+=direction)
            if(Normal(Points[k]))return Points[k];
        return null;
    }
    internal string Describe(SurveyPoint p)
    {
        int i=p.Index;
        var risk=signals[i].Risk;
        string decision=Decision(i) switch
        {
            SurveyDecision.Normal=>"确认正常",SurveyDecision.Defect=>"确认异常",
            SurveyDecision.Keep=>"人工保护",SurveyDecision.Skip=>"已跳过",
            SurveyDecision.Replace=>$"替换为第 {Mark(i).Donor+1} 帧",_=>""
        };
        return string.Join(" · ",new[]{
            SampleLock(i)?"盲审保护":null,(risk&SurveyRisk.Line)!=0?"亮线候选":null,(risk&SurveyRisk.Pulse)!=0?"光照事件":null,
            (risk&SurveyRisk.Unknown)!=0?"事件缺测":null,(risk&SurveyRisk.Crowded)!=0?"亮点过密":null,
            p.Flags!=0?p.Status:null,decision}.Where(s=>!string.IsNullOrEmpty(s))) is {Length:>0} label?label:p.Status;
    }
    internal int Suspended {get;private set;}
    internal bool AddProtection(Func<int,SurveyRisk> known)
    {
        bool changed=false;
        for(int k=0;k<Events.Length;k++)
        {
            var e=Events[k];
            var risk=e.Risk|known(e.Index);
            if(risk==e.Risk)continue;
            signals[e.Index]=Events[k]=e with{Risk=risk};
            changed=true;
        }
        if(!changed)return false;
        predictions=TrailClassifier.Analyze(Points,Events,lineGuesses);
        undo.Clear();
        foreach(var m in Marks)
        {
            if(m.Decision is not (SurveyDecision.Skip or SurveyDecision.Replace))continue;
            if(!Locked(m.Index)&&(m.Donor<0||!Locked(m.Donor)))continue;
            marks[m.Index]=new(m.Index,Locked(m.Index)?SurveyDecision.Keep:SurveyDecision.Defect);
            Suspended++;Dirty=true;
        }
        Validate();return true;
    }
    void Validate()
    {
        foreach(var m in marks.Values)
        {
            if(m.Decision==SurveyDecision.Normal&&At(m.Index).Has(SurveyFlag.Failed))
                throw new InvalidDataException("读取失败的照片无法确认正常");
            if(m.Decision is not (SurveyDecision.Skip or SurveyDecision.Replace))continue;
            if(Locked(m.Index))throw new InvalidDataException("受保护的照片不能跳过或替换");
            if(m.Decision==SurveyDecision.Replace&&
               (m.Index==m.Donor||!byIndex.TryGetValue(m.Donor,out var donor)||!Normal(donor)))
                throw new InvalidDataException("替换来源必须是未被保护、未处理的正常帧。请先还原引用它的替换。");
        }
    }
    void Set(int index,SurveyMark? value)
    {
        if(value.HasValue)marks[index]=value.Value;else marks.Remove(index);
    }
    internal void Decide(int index,SurveyDecision action,int donor=-1)
    {
        if(!byIndex.ContainsKey(index)||!Enum.IsDefined(action))throw new InvalidOperationException("请先选择受检帧");
        var prior=Decision(index);
        if(action is SurveyDecision.Skip or SurveyDecision.Replace)
        {
            if(Locked(index))throw new InvalidOperationException("此帧已保护，仅供复查");
            if(prior!=SurveyDecision.Defect)throw new InvalidOperationException("请先确认异常");
            if(action==SurveyDecision.Replace&&(donor<0||donor==index||Neighbour(index,Math.Sign(donor-index))?.Index!=donor))
                throw new InvalidOperationException("请使用前后最近的正常帧");
        }
        if(prior==SurveyDecision.Keep&&action!=SurveyDecision.Pending)
            throw new InvalidOperationException("请先还原人工保护标记");
        SurveyMark? old=marks.TryGetValue(index,out var existing)?existing:null;
        SurveyMark? next=action==SurveyDecision.Pending?null:new(index,action,action==SurveyDecision.Replace?donor:-1);
        if(next==old)return;
        Set(index,next);
        try{Validate();}
        catch{Set(index,old);throw;}
        undo.Push(new(index,old));Dirty=true;
    }
    internal int Undo()
    {
        var (i,mark,tags,previous)=undo.Pop();
        if(previous!=null){foreach(var s in previous)SetSample(s.Index,s.Origin,s.Vote);}
        else if(tags==null)Set(i,mark);else PutLabels(tags);
        Dirty=true;
        return i;
    }

    // Existing cuts already preserve the source's keyframes, masks, deflicker,
    // stack windows and timecode. Collapse only adjacent increasing ranges.
    internal SurveySpan[] Plan(int first,int end)
    {
        Validate();
        if(first<0||first>Points[0].Index||end<=Points[^1].Index||end-first>100_000)
            throw new InvalidDataException("巡检处理区间越界");
        List<SurveySpan> spans=[];
        for(int i=first;i<end;i++)
        {
            var m=Mark(i);
            if(m.Decision==SurveyDecision.Skip)continue;
            int s=m.Decision==SurveyDecision.Replace?m.Donor:i;
            if(spans.Count>0&&spans[^1].End==s)spans[^1]=spans[^1] with{End=s+1};
            else spans.Add(new(s,s+1));
        }
        if(spans.Count==0)throw new InvalidOperationException("请至少保留一帧");
        return spans.ToArray();
    }
}
