using System.Security.Cryptography;

namespace TimeCraft;

internal enum BlindOrigin { Reviewer,Assistant }
internal enum BlindSet { Full, Holdout, Mixed }
internal sealed record BlindStroke(MeteorTrail Line,TrailKind Kind);
internal sealed record BlindVote(int Index,TrailKind Kind,BlindStroke[] Strokes,BlindOrigin Origin,BlindSet Set)
{
    internal string OriginName()=>Origin==BlindOrigin.Reviewer?"人工盲审":"助手看图";
    internal static TrailKind Aggregate(TrailKind selected,IEnumerable<BlindStroke> lines)
    {
        // A clear positive takes precedence. A disputed second trace must
        // never silently turn into a confident negative when drawing order changes.
        var kinds=lines.Select(l=>l.Kind).Append(selected).ToHashSet();
        foreach(var k in new[]{TrailKind.Meteor,TrailKind.Unsure,TrailKind.Light,TrailKind.Aircraft,TrailKind.Satellite})
            if(kinds.Contains(k))return k;
        return selected;
    }
    internal bool Protected=>Kind!=TrailKind.Other||Strokes.Any(s=>s.Kind!=TrailKind.Other);
}
internal readonly record struct BlindAudit(int Available,int Excluded,int Pending,int Unsure,int Hit,int Wrong,int Miss,int Negative)
{
    internal int Reviewed=>Hit+Wrong+Miss+Negative;
    static string Rate(int top,int bottom)=>bottom==0?"暂无样本":$"{top}/{bottom}（{(double)top/bottom:P1}）";
    internal string Report()=>
        $"可复核 {Available} 帧    待标 {Pending}    存疑 {Unsure}    排除 {Excluded}\n"+
        $"命中 {Hit}    误报 {Wrong}    漏检 {Miss}    一致非流星 {Negative}\n"+
        $"精确率   {Rate(Hit,Hit+Wrong)}      召回率   {Rate(Hit,Hit+Miss)}\n"+
        $"准确率   {Rate(Hit+Negative,Reviewed)}      F1   {Rate(Hit*2,2*Hit+Wrong+Miss)}";
}

internal sealed partial class SurveyReview
{
    readonly Dictionary<(int Index,BlindOrigin Origin),BlindVote> votes=new();
    internal BlindVote[] Samples=>votes.Values.OrderBy(s=>s.Index).ThenBy(s=>s.Origin).ToArray();
    internal BlindVote? SampleAt(int i,BlindOrigin origin=BlindOrigin.Reviewer)=>votes.GetValueOrDefault((i,origin));
    internal bool SampleLock(int i)=>SampleAt(i)?.Protected==true||SampleAt(i,BlindOrigin.Assistant)?.Protected==true;
    internal bool BlindMismatch(int i,BlindOrigin origin)=>
        SampleAt(i,origin) is {Kind:not TrailKind.Unsure} v&&((v.Kind==TrailKind.Meteor)!=(Guess(i).Kind==TrailKind.Meteor));
    internal string SampleInfo(int i)
    {
        if(votes.Count==0)return "";
        string Label(BlindOrigin o)=>SampleAt(i,o) is {} v?$"{v.OriginName()} · {KindName(v.Kind)}":"";
        return string.Join("    ",new[]{Label(BlindOrigin.Reviewer),Label(BlindOrigin.Assistant)}.Where(s=>s!=""));
    }
    internal int ReviewerCount=>votes.Values.Count(v=>v.Origin==BlindOrigin.Reviewer);

    void CheckVote(BlindVote v)
    {
        if(v==null||!byIndex.ContainsKey(v.Index)||At(v.Index).Has(SurveyFlag.Failed)||v.Strokes==null||
            v.Strokes.Length>8||!Enum.IsDefined(v.Kind)||v.Kind==TrailKind.None||!Enum.IsDefined(v.Origin)||!Enum.IsDefined(v.Set)||
            v.Strokes.Any(s=>s?.Line==null||s.Line.Index!=v.Index||!Enum.IsDefined(s.Kind)||s.Kind==TrailKind.None)||
            BlindVote.Aggregate(v.Kind,v.Strokes)!=v.Kind)
            throw new InvalidDataException("盲审样本存在无效帧、类别或轨迹");
        MeteorTrail.Validate(v.Strokes.Select(s=>s.Line).ToArray(),Points[^1].Index+1);
    }
    void SetSample(int i,BlindOrigin origin,BlindVote? v)
    {
        if(v==null)votes.Remove((i,origin));else votes[(i,origin)]=v;
    }
    internal void RecordBlind(int i,BlindVote? vote)
    {
        if(vote!=null){CheckVote(vote);if(vote.Index!=i)throw new InvalidDataException("盲审帧号不匹配");}
        var origin=vote?.Origin??BlindOrigin.Reviewer;
        var previous=SampleAt(i,origin);
        if(previous==vote)return;
        SetSample(i,origin,vote);
        try{Validate();}
        catch{SetSample(i,origin,previous);throw;}
        undo.Push(new(i,null,null,[new(i,origin,previous)]));Dirty=true;
    }

    // A saved survey is also a reusable, source-checked sample library. Import
    // labels only. Never replace measurements, actions or current predictions.
    internal int MergeSamples(SurveyReview old)
    {
        var incoming=old.Samples.Where(v=>byIndex.ContainsKey(v.Index)&&!votes.ContainsKey((v.Index,v.Origin))).ToArray();
        if(incoming.Length==0)return 0;
        foreach(var v in incoming)
        {
            if(old.At(v.Index).Record.Input!=At(v.Index).Record.Input)throw new InvalidDataException("盲审素材与当前巡检不匹配");
            CheckVote(v);
        }
        foreach(var v in incoming)votes.Add((v.Index,v.Origin),v);
        try{Validate();}
        catch{foreach(var v in incoming)votes.Remove((v.Index,v.Origin));throw;}
        undo.Push(new(incoming[0].Index,null,null,incoming.Select(v=>new PriorVote(v.Index,v.Origin,null)).ToArray()));
        Dirty=true;
        return incoming.Length;
    }

    internal int[] BlindIndices(BlindSet set,bool shuffle=true)
    {
        var pool=Points.Where(p=>!p.Has(SurveyFlag.Failed)).Select(p=>p.Index).ToArray();
        if(set==BlindSet.Holdout&&pool.Length>0)
        {
            int boundary=pool[pool.Length*4/5];
            // Keep a multi-frame object on one side of a temporal split.
            pool=pool.Where(i=>i>=boundary&&Event(i).Lines().All(t=>GuessLine(t).First>=boundary)).ToArray();
        }
        else if(set==BlindSet.Mixed)
        {
            int split=pool.Length==0?0:pool[pool.Length*4/5];
            var train=pool.Where(i=>i<split&&Event(i).Lines().All(t=>GuessLine(t).End<=split)).ToArray();
            var groups=train.GroupBy(i=>Guess(i).First).Select(g=>g.ElementAt(g.Count()/2))
                .GroupBy(i=>Guess(i).Kind==TrailKind.Meteor?0:Guess(i).Kind==TrailKind.None?2:1);
            List<int> selected=[];
            foreach(var g in groups)
            {
                // Stable spread over each stratum, randomised viewing order.
                var a=g.ToArray();int n=Math.Min(a.Length,48);
                for(int j=0;j<n;j++)selected.Add(a[j*a.Length/n]);
            }
            pool=selected.Order().ToArray();
        }
        if(shuffle)RandomNumberGenerator.Shuffle<int>(pool);
        return pool;
    }
    internal BlindAudit BlindStats(BlindOrigin origin,BlindSet set)
    {
        var ids=BlindIndices(set,false);
        int pending=0,unsure=0,hit=0,wrong=0,miss=0,negative=0;
        foreach(int i in ids)
        {
            if(SampleAt(i,origin) is not {} v){pending++;continue;}
            if(v.Kind==TrailKind.Unsure){unsure++;continue;}
            if(Guess(i).Kind==TrailKind.Meteor)
            {
                if(v.Kind==TrailKind.Meteor)hit++;else wrong++;
            }
            else if(v.Kind==TrailKind.Meteor)miss++;
            else negative++;
        }
        return new(ids.Length,Points.Length-ids.Length,pending,unsure,hit,wrong,miss,negative);
    }
}
