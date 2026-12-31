namespace TimeCraft;

// A human classification and a quality/edit decision answer different
// questions. Neither may erase the measured event or rewrite its prediction.
internal enum TrailKind { None,Meteor,Aircraft,Satellite,Light,Other,Unsure }
internal readonly record struct TrailTag(int Index,TrailKind Kind);
internal sealed record TrailGuess(TrailKind Kind,int First,int End,string Reason)
{
    internal int Count=>End-First;
}
internal readonly record struct TrailAudit(int Lines,int Tracks,int Predicted,int Pending,int Unsure,
    int Hit,int FalseAlarm,int Miss,int Negative,int Aircraft,int Satellite,int Light,int Other)
{
    internal int Reviewed=>Hit+FalseAlarm+Miss+Negative;
    static string Ratio(int num,int den)=>den==0?"暂无样本":$"{num}/{den}（{(double)num/den:P1}）";
    internal string Summary()=>
        $"检测到 {Lines} 帧亮线，按轨迹归为 {Tracks} 组。\n"+
        $"流星候选 {Predicted} 帧，未标注 {Pending} 帧，人工存疑 {Unsure} 帧。\n\n"+
        $"已明确分类 {Reviewed} 帧   ·   流星吻合 {Hit}   ·   误报 {FalseAlarm}   ·   补记流星 {Miss}\n"+
        $"已复核流星候选中的误报占比    {Ratio(FalseAlarm,Hit+FalseAlarm)}\n"+
        $"已标注非流星中的误报率    {Ratio(FalseAlarm,FalseAlarm+Negative)}\n"+
        $"误报去向    飞机 {Aircraft}    卫星 {Satellite}    光照 {Light}    其他 {Other}\n\n"+
        "按帧比较自动候选与人工分类，未标注和存疑不计入分母。补记包括未检出亮线和被分到其他类别的流星。筛选复核的样本不能代表全段准确率。";
}

internal sealed partial class SurveyReview
{
    readonly Dictionary<int,TrailKind> labels=new();
    internal int LabelCount=>labels.Count;
    Dictionary<int,TrailGuess> predictions;
    internal TrailTag[] Tags=>labels.OrderBy(k=>k.Key).Select(k=>new TrailTag(k.Key,k.Value)).ToArray();
    internal TrailKind Human(int i)=>labels.GetValueOrDefault(i);
    internal TrailGuess Guess(int i)=>predictions[i];
    internal bool FalseAlarm(int i)=>Guess(i).Kind==TrailKind.Meteor&&Human(i) is not (TrailKind.None or TrailKind.Unsure or TrailKind.Meteor);
    internal bool Missed(int i)=>Guess(i).Kind!=TrailKind.Meteor&&Human(i)==TrailKind.Meteor;
    internal static string KindName(TrailKind kind)=>kind switch
    {
        TrailKind.Meteor=>"流星",TrailKind.Aircraft=>"飞机",TrailKind.Satellite=>"卫星",
        TrailKind.Light=>"短时光照",TrailKind.Other=>"其他 / 非事件",TrailKind.Unsure=>"存疑",_=>"未标注"
    };
    internal string Prediction(int index)=>Prediction(Guess(index));
    internal static string Prediction(TrailGuess g)
    {
        return g.Kind switch
        {
            TrailKind.None=>"无候选",TrailKind.Light=>"光照变化",
            TrailKind.Unsure=>"待判定",_=>KindName(g.Kind)+"候选"
        };
    }
    void PutLabels(TrailTag[] changes)
    {
        foreach(var t in changes)
        {
            if(t.Kind==TrailKind.None)labels.Remove(t.Index);
            else labels[t.Index]=t.Kind;
        }
    }
    internal void Classify(int i,TrailKind kind,bool group=false)
    {
        if(!byIndex.ContainsKey(i)||!Enum.IsDefined(kind))throw new InvalidDataException("分类或受检帧无效");
        var g=Guess(i);
        if(group&&Enumerable.Range(g.First,g.Count).Any(j=>Event(j).Additional!=null))
            throw new InvalidOperationException("轨迹中有多条同帧亮线，请按帧或在盲审中分别标记");
        var indices=group?Enumerable.Range(g.First,g.Count):Enumerable.Repeat(i,1);
        var old=indices.Where(j=>Human(j)!=kind).Select(j=>new TrailTag(j,Human(j))).ToArray();
        if(old.Length==0)return;
        if(old.Any(t=>At(t.Index).Has(SurveyFlag.Failed))&&kind!=TrailKind.None)
            throw new InvalidOperationException("读取失败的画面无法人工分类");
        PutLabels(old.Select(t=>t with{Kind=kind}).ToArray());
        try{Validate();}
        catch{PutLabels(old);throw;}
        undo.Push(new(i,null,old));Dirty=true;
    }
    internal TrailAudit Audit()
    {
        int lines=0,meteor=0,pending=0,unsure=0,hit=0,miss=0,negative=0;
        int[] fp=new int[Enum.GetValues<TrailKind>().Length];
        foreach(var p in Points)
        {
            int i=p.Index;
            var g=Guess(i);var human=Human(i);
            if(Event(i).Trail!=null)lines++;
            if(g.Kind==TrailKind.Meteor)
            {
                meteor++;
                if(human==TrailKind.None)pending++;
                else if(human==TrailKind.Unsure)unsure++;
                else if(human==TrailKind.Meteor)hit++;
                else fp[(int)human]++;
            }
            else if(human==TrailKind.Meteor)miss++;
            else if(human is not (TrailKind.None or TrailKind.Unsure))negative++;
        }
        return new(lines,TrackCount,meteor,pending,unsure,hit,fp.Sum(),miss,negative,
            fp[(int)TrailKind.Aircraft],fp[(int)TrailKind.Satellite],fp[(int)TrailKind.Light],fp[(int)TrailKind.Other]);
    }
}
