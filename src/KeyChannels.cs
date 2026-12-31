using System.Text.Json.Serialization;

namespace TimeCraft;

// Timing belongs to the key at the start of an interval. These are normalized
// time / amount curves. Hold is explicit, including on a descending interval.
internal sealed record SegmentEase([property:JsonRequired]bool Hold,MotionEase? Curve=null,double From=0,double To=1)
{
    internal bool Valid=>Hold?Curve==null&&From==0&&To==1:Curve?.Valid==true&&From>=0&&To<=1&&From<To;
    internal float Map(float t)
    {
        if(t<=0||t>=1)return Math.Clamp(t,0,1);
        if(Hold)return 0;
        if(From==0&&To==1)return Curve==MotionEase.Smooth?t*t*(3-2*t):(float)Curve!.Map(t);
        double a=Curve!.Map(From),b=Curve.Map(To);
        return b-a<1e-14?t:(float)Math.Clamp((Curve.Map(From+t*(To-From))-a)/(b-a),0,1);
    }
}

// Primary key lists retain the old file representation. Only a channel edited
// separately (or detached to preserve its old path) gets a sparse override.
internal sealed record KeyChannels(Dictionary<int,SortedList<int,float>> Values,
    Dictionary<int,SortedList<int,SegmentEase>> Easing)
{
    internal static KeyChannels Empty=>new(new(),new());
    internal KeyChannels? Compact=>Values.Count==0&&Easing.Count==0?null:this;
    internal static float Map(KeyChannels? edits,int channel,int left,float t,bool smooth)=>
        edits?.Easing.GetValueOrDefault(channel)?.TryGetValue(left,out var rule)==true
            ?rule.Map(t):smooth?t*t*(3-2*t):t;
    internal static int LeftKey(IList<int> frames,int frame)
    {
        int lo=0,hi=frames.Count;
        while(lo<hi)
        {
            int m=lo+(hi-lo)/2;
            if(frames[m]<=frame)lo=m+1;else hi=m;
        }
        return lo-1;
    }
    internal static int Segment(IList<int> frames,int frame)
    {
        if(frames.Count<2||frame<frames[0]||frame>=frames[^1])return -1;
        return frames[LeftKey(frames,frame)];
    }
    internal static int EditSegment(IList<int> frames,int frame)=>
        frames.Count>=2&&frames[^1]==frame?frames[^2]:Segment(frames,frame);
    // Divide the original easing domain, not its handles. This also supports
    // crossed Bezier handles and an arbitrary number of later subdivisions.
    internal KeyChannels Insert(int id,IList<int> keys,int frame)
    {
        if(!Easing.TryGetValue(id,out var timing)||keys.Contains(frame))return this;
        int left=Segment(keys,frame);
        if(left<0||!timing.TryGetValue(left,out var rule))return this;
        if(rule.Hold||rule.Curve==MotionEase.Linear)return WithEase(id,frame,rule);
        int right=keys[keys.IndexOf(left)+1];
        double middle=rule.From+(frame-left)/(double)(right-left)*(rule.To-rule.From);
        if(!(middle>rule.From&&middle<rule.To))return WithEase(id,frame,rule);
        return WithEase(id,left,rule with{To=middle}).WithEase(id,frame,rule with{From=middle});
    }
    internal static float Sample(SortedList<int,float> row,int channel,int frame,bool smooth,
        KeyChannels? edits,bool hue=false)
    {
        int i=LeftKey(row.Keys,frame);
        if(i<0)return row.Values[0];
        if(i+1==row.Count||frame==row.Keys[i])return row.Values[i];
        float t=(float)(frame-row.Keys[i])/(row.Keys[i+1]-row.Keys[i]);
        t=Map(edits,channel,row.Keys[i],t,smooth);
        float a=row.Values[i],b=row.Values[i+1];
        if(t<=0)return a;if(t>=1)return b;
        if(!hue)return Math.Clamp(a+(b-a)*t,Math.Min(a,b),Math.Max(a,b));
        float delta=b-a;
        float angle=a+(delta>180?delta-360:delta< -180?delta+360:delta)*t;
        return angle>360?angle-360:angle<0?angle+360:angle;
    }

    internal KeyChannels WithRow(int id,SortedList<int,float> row,bool inheritOnClear)
    {
        var channels=new Dictionary<int,SortedList<int,float>>(Values);
        if(row.Count!=0||!inheritOnClear)channels[id]=row;else channels.Remove(id);
        return (this with{Values=channels}).TrimEase(id,row.Keys);
    }
    internal KeyChannels WithEase(int id,int left,SegmentEase? ease)
    {
        if(left<0||ease is {Valid:false})throw new ArgumentException("无效的缓动区间");
        var timing=new Dictionary<int,SortedList<int,SegmentEase>>(Easing);
        var row=timing.TryGetValue(id,out var previous)?new SortedList<int,SegmentEase>(previous):new();
        if(ease==null)row.Remove(left);else row[left]=ease;
        if(row.Count==0)timing.Remove(id);else timing[id]=row;
        return this with{Easing=timing};
    }
    internal KeyChannels TrimEase(int id,IList<int> keys)
    {
        if(!Easing.TryGetValue(id,out var row))return this;
        var last=keys.Count>0?keys[^1]:-1;
        var retained=new SortedList<int,SegmentEase>();
        foreach(var (left,rule) in row)if(left<last&&keys.Contains(left))retained.Add(left,rule);
        if(retained.Count==row.Count)return this;
        var copy=new Dictionary<int,SortedList<int,SegmentEase>>(Easing);
        if(retained.Count==0)copy.Remove(id);else copy[id]=retained;
        return this with{Easing=copy};
    }

    internal bool Valid(int count,Func<int,bool> scalar,Func<int,float,bool> allowed,
        Func<int,IList<int>?> frames)
    {
        if(Values==null||Easing==null||Values.Count>50||Easing.Count>74||Compact==null)return false;
        foreach(var (id,row) in Values)
            if(!scalar(id)||row==null||row.Count>count||row.Any(p=>p.Key<0||p.Key>=count||!allowed(id,p.Value)))return false;
        foreach(var (id,row) in Easing)
        {
            if(row==null||row.Count==0||row.Count>=count||frames(id) is not {Count:>=2} keys)return false;
            if(row.Any(p=>p.Value?.Valid!=true||p.Key>=keys[^1]||!keys.Contains(p.Key)))return false;
        }
        return true;
    }
    internal KeyChannels Copy()=>new(Values.ToDictionary(p=>p.Key,p=>new SortedList<int,float>(p.Value)),
        Easing.ToDictionary(p=>p.Key,p=>new SortedList<int,SegmentEase>(p.Value)));
    internal static bool Same(KeyChannels? a,KeyChannels? b)
    {
        if(ReferenceEquals(a,b))return true;
        static bool Rows<T>(Dictionary<int,SortedList<int,T>> x,Dictionary<int,SortedList<int,T>> y)=>
            x.Count==y.Count&&x.All(p=>y.TryGetValue(p.Key,out var row)&&row.SequenceEqual(p.Value));
        return a!=null&&b!=null&&Rows(a.Values,b.Values)&&Rows(a.Easing,b.Easing);
    }
    internal long Bytes(HashSet<object> seen)
    {
        if(!seen.Add(this))return 0;
        long size=128+64L*(Values.Count+Easing.Count);
        foreach(var c in Values.Values)if(seen.Add(c))size+=96+8L*c.Count;
        foreach(var c in Easing.Values)if(seen.Add(c))size+=96+112L*c.Count;
        return size;
    }
}
