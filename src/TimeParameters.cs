using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed partial record TimeKeys
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public KeyChannels? Parameters {get;init;}
    internal static readonly string[] BasicNames=["曝光","冷暖","饱和度","渐变位置","渐变宽度"];
    internal bool HasIndependent=>Parameters!=null||Grades?.Any(g=>g?.Parameters!=null)==true;
    internal static int Lane(int layer,int field)=>5*layer+field;
    internal static float Basic(TimeGrade g,int field)=>field switch
    {
        0=>g.Ev,1=>g.Warmth,2=>g.Saturation,3=>g.Center,4=>g.Width,_=>throw new ArgumentException("基础参数无效")
    };
    static TimeGrade Basic(TimeGrade g,int field,float value)=>field switch
    {
        0=>g with{Ev=value},1=>g with{Warmth=value},2=>g with{Saturation=value},
        3=>g with{Center=value},4=>g with{Width=value},_=>throw new ArgumentException("基础参数无效")
    };
    internal bool Supports(int layer,int field)=>layer is >=0 and <5&&field switch
    {
        0=>true,1 or 2=>Mask!=null&&layer is 0 or 1 or 3,3 or 4=>layer is 2 or 4,_=>false
    };
    internal IEnumerable<int> BasicFrames()=>Tracks.SelectMany(t=>t.Keys)
        .Concat(Parameters?.Values.Values.SelectMany(t=>t.Keys)??[]);
    internal IEnumerable<int> EveryKey()=>BasicFrames().Concat(Grades?.SelectMany(t=>t.AllFrames())??[]);
    internal IList<int> BasicKeys(int layer,int field)
    {
        if(field==0)return Tracks[layer].Keys;
        if(Parameters?.Values.GetValueOrDefault(Lane(layer,field)) is {} own)return own.Keys;
        return HasLegacy(layer,field)?Tracks[layer].Keys:Array.Empty<int>();
    }
    bool HasLegacy(int layer,int field)=>Tracks[layer].Values.Any(g=>Basic(g,field)!=Basic(TimeGrade.Neutral,field));
    bool ValidParameters(int count)
    {
        bool Known(int id)=>id is >=0 and <25&&Supports(id/5,id%5);
        return Parameters==null||Parameters.Valid(count,id=>Known(id)&&id%5!=0,
            (id,value)=>Basic(TimeGrade.Neutral,id%5,value).Valid,
            id=>Known(id)?BasicKeys(id/5,id%5):null)&&
            Parameters.Easing.Keys.Where(id=>id%5==0).All(id=>Enumerable.Range(1,4).All(
                f=>!Supports(id/5,f)||Parameters.Values.ContainsKey(id+f)||!HasLegacy(id/5,f)));
    }

    internal TimeGrade At(int layer,int frame)
    {
        var point=BaseAt(layer,frame);
        if(Parameters==null)return point;
        for(int field=1;field<5;field++)
        {
            int id=Lane(layer,field);
            if(Parameters.Values.TryGetValue(id,out var row))
                point=Basic(point,field,row.Count==0?Basic(TimeGrade.Neutral,field):KeyChannels.Sample(row,id,frame,Smooth,Parameters));
        }
        return point;
    }
    KeyChannels PreserveBasic(int layer)
    {
        var changes=Parameters??KeyChannels.Empty;
        for(int field=1;field<5;field++)
        {
            int id=Lane(layer,field);
            if(!Supports(layer,field)||changes.Values.ContainsKey(id)||!HasLegacy(layer,field))continue;
            var row=new SortedList<int,float>(Tracks[layer].Count);
            foreach(var (frame,point) in Tracks[layer])row[frame]=Basic(point,field);
            changes=changes.WithRow(id,row,false);
        }
        return changes;
    }

    internal TimeKeys ChangeBasic(int layer,int field,int frame,float? value,int? moveFrom=null,bool copy=false)
    {
        if(!Supports(layer,field)||frame<0||value is float v&&!Basic(TimeGrade.Neutral,field,v).Valid)
            throw new ArgumentException("基础调色关键帧无效");
        int id=Lane(layer,field);
        var row=Tracks[layer];
        var changes=Parameters??KeyChannels.Empty;
        if(field==0)
        {
            changes=PreserveBasic(layer);
            if(value.HasValue&&moveFrom==null)changes=changes.Insert(id,row.Keys,frame);
            var primary=new SortedList<int,TimeGrade>(row);
            if(moveFrom is int from&&!copy&&from!=frame)primary.Remove(from);
            if(value is float ev)primary[frame]=row.GetValueOrDefault(frame,TimeGrade.Neutral) with{Ev=ev};
            else primary.Remove(frame);
            if(moveFrom is int previous&&previous!=frame&&changes.Easing.GetValueOrDefault(id)?.TryGetValue(previous,out var ease)==true)
                changes=changes.WithEase(id,frame,ease);
            changes=changes.TrimEase(id,primary.Keys);
            var tracks=Tracks.ToArray();tracks[layer]=primary;
            return this with{Tracks=tracks,Parameters=changes.Compact};
        }
        var updated=new SortedList<int,float>();
        if(changes.Values.TryGetValue(id,out var existing))updated=new(existing);
        else if(HasLegacy(layer,field))foreach(var (f,g) in row)updated.Add(f,Basic(g,field));
        if(value.HasValue)changes=changes.Insert(id,updated.Keys,frame);
        if(value.HasValue)updated[frame]=value.Value;else updated.Remove(frame);
        return this with{Parameters=changes.WithRow(id,updated,!HasLegacy(layer,field)).Compact};
    }

    internal TimeKeys EaseBasic(int layer,int field,int left,SegmentEase? ease)
    {
        if(!Supports(layer,field)||KeyChannels.Segment(BasicKeys(layer,field),left)!=left||left<0)
            throw new ArgumentException("请选择两个相邻的基础参数键之间的位置");
        int id=Lane(layer,field);
        var changes=field==0?PreserveBasic(layer):Parameters??KeyChannels.Empty;
        if(field!=0&&!changes.Values.ContainsKey(id))
        {
            var row=new SortedList<int,float>();
            foreach(var (f,point) in Tracks[layer])row.Add(f,Basic(point,field));
            changes=changes.WithRow(id,row,false);
        }
        return this with{Parameters=changes.WithEase(id,left,ease).Compact};
    }
}
