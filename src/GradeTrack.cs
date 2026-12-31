namespace TimeCraft;

// Geometry is stored against the original image, independent of the preview viewport.
internal sealed record GradePoint(float X,float Y,float RadiusX,float RadiusY,float Angle,float Feather,
    float Opacity,float Ev,float Warmth,float Saturation,float[] Curves,float[] Hsl)
{
    public static GradePoint Neutral=>new(.5f,.5f,.24f,.3f,0,.65f,1,0,0,0,
        Enumerable.Range(0,20).Select(i=>i%5*.25f).ToArray(),new float[24]);
    internal bool SameValues(GradePoint other)=>
        (this with{Curves=other.Curves,Hsl=other.Hsl})==other&&Curves.SequenceEqual(other.Curves)&&Hsl.SequenceEqual(other.Hsl);
    internal GradePoint Copy()=>this with{Curves=(float[])Curves.Clone(),Hsl=(float[])Hsl.Clone()};
    internal bool Valid=>X is >=0 and <=1 && Y is >=0 and <=1 &&
        RadiusX is >=.01f and <=2 && RadiusY is >=.01f and <=2 && Angle is >=-180 and <=180 &&
        Feather is >=.01f and <=1 && Opacity is >=0 and <=1 && Ev is >=-3 and <=3 &&
        Warmth is >=-1 and <=1 && Saturation is >=-1 and <=1 &&
        Curves is {Length:20}&&Curves.All(x=>x is >=0 and <=1)&&
        Hsl is {Length:24}&&Hsl.Select((x,i)=>Math.Abs(x)<=(i%3==0?60:1)).All(ok=>ok);

    internal static GradePoint Mix(GradePoint a,GradePoint b,float t)
    {
        if(t<=0)return a;
        if(t>=1)return b;
        float Lerp(float x,float y)=>Math.Clamp(x+(y-x)*t,Math.Min(x,y),Math.Max(x,y));
        // A crossing at ±180° should move through the seam, not spin almost a full turn.
        float delta=b.Angle-a.Angle;
        float angle=a.Angle+(delta>180?delta-360:delta< -180?delta+360:delta)*t;
        return new(Lerp(a.X,b.X),Lerp(a.Y,b.Y),Lerp(a.RadiusX,b.RadiusX),Lerp(a.RadiusY,b.RadiusY),
            angle>180?angle-360:angle< -180?angle+360:angle,Lerp(a.Feather,b.Feather),
            Lerp(a.Opacity,b.Opacity),Lerp(a.Ev,b.Ev),Lerp(a.Warmth,b.Warmth),Lerp(a.Saturation,b.Saturation),
            a.Curves.Zip(b.Curves,Lerp).ToArray(),a.Hsl.Zip(b.Hsl,Lerp).ToArray());
    }
}

internal sealed partial record GradeTrack(Guid Id,int Parent,int Kind,SortedList<int,GradePoint> Keys,
    Dictionary<int,SortedList<int,float>>? Tones=null,SortedList<int,TimeSelection>? Masks=null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GradientRepair? Repair {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Name {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Stellar {get;init;}

    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Group {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool GroupHidden {get;init;}
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsHidden=>Hidden||GroupHidden;

    // Shared immutable group motion is serialized once per group by TimeKeys.
    [System.Text.Json.Serialization.JsonIgnore]
    public GroupMotion? Motion {get;init;}

    internal bool HasGroup=>Group!=null||GroupHidden;
    internal bool HasMaskMetadata=>Name!=null||Hidden||HasGroup;

    static bool ValidName(string name)=>name.Length is >=1 and <=40&&!name.Any(char.IsControl);

    internal static string NormalizeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        name=name.Trim();
        if(!ValidName(name))throw new ArgumentException("蒙版名称须为 1–40 个字符，且不能包含控制字符",nameof(name));
        return name;
    }

    internal static bool Valid(GradeTrack[]? tracks,int count)
    {
        if(tracks is not {Length:>0 and <=35})return false;
        var ids=new HashSet<Guid>();
        var bases=new HashSet<int>();
        var animations=new Dictionary<string,GroupMotion?>(StringComparer.Ordinal);
        int local=0;
        foreach(var t in tracks)
        {
            if(t==null||t.Id==Guid.Empty||!ids.Add(t.Id)||t.Parent is <0 or >2||t.Kind is <0 or >5||t.Repair!=null&&t.Kind is not (1 or 2)||
               (t.Kind==0&&t.HasMaskMetadata)||(t.Name is {} name&&(!ValidName(name)||name!=name.Trim()))||
               (t.Kind>=3?t.Masks is not {Count:>0}||t.Masks.Any(m=>m.Key<0||m.Key>=count||m.Value==null):t.Masks!=null)||
               (t.Kind==0?local!=0||!bases.Add(t.Parent):++local>32)||
               !ToneCurves.Valid(t.Tones,count)||t.Keys==null||(t.Keys.Count==0&&t.Kind!=0)||
               t.Keys.Any(k=>k.Key<0||k.Key>=count||k.Value?.Valid!=true)||!t.ValidChannels(count)||!t.InUse)return false;
            if(t.Group==null){if(t.Motion!=null)return false;}
            else if(animations.TryGetValue(t.Group,out var previous))
            {
                if(!ReferenceEquals(previous,t.Motion)&&
                    (previous?.Same(t.Motion)!=true||!ReferenceEquals(previous.Review,t.Motion?.Review)))return false;
            }
            else
            {
                if(t.Motion?.Valid(count)==false)return false;
                animations.Add(t.Group,t.Motion);
            }
        }
        return MaskGroups.Valid(tracks.Select(t=>(t.Group,t.GroupHidden)));
    }

    internal GradeTrack SetMask(int frame,TimeSelection? value)
    {
        if(Kind<3||frame<0||Masks==null)throw new InvalidOperationException("请先选择精细蒙版");
        var next=new SortedList<int,TimeSelection>(Masks);
        if(value==null)
        {
            if(next.Count==1)return this;
            next.Remove(frame);
        }
        else next[frame]=value;
        return this with{Masks=next,Parameters=(value==null?Parameters:Parameters?.Insert(Selection,Masks.Keys,frame))?.TrimEase(Selection,next.Keys).Compact};
    }

    internal (TimeSelection Left,TimeSelection Right,float Amount) MaskPair(int frame,bool smooth)
    {
        var keys=Masks!;
        int lo=0,hi=keys.Count;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(keys.Keys[mid]<=frame)lo=mid+1;else hi=mid;
        }
        if(lo==0||lo==keys.Count)
        {
            var held=keys.Values[lo==0?0:lo-1];
            return (held,held,0);
        }
        float t=(float)(frame-keys.Keys[lo-1])/(keys.Keys[lo]-keys.Keys[lo-1]);
        t=KeyChannels.Map(Parameters,Selection,keys.Keys[lo-1],t,smooth);
        var left=keys.Values[lo-1];var right=keys.Values[lo];
        return t<=0?(left,left,0f):t>=1?(right,right,0f):(left,right,t);
    }

    internal bool MaskInvertedAt(int frame,bool smooth)
    {
        var (a,b,t)=MaskPair(frame,smooth);
        return t==0?a.Inverted:a.Inverted&&b.Inverted;
    }
    internal PhotoSelection SelectionAt(int frame,bool smooth)
    {
        var (left,right,t)=MaskPair(frame,smooth);
        var a=left.Selection;var b=right.Selection;
        if(t==0)return a;
        float Mix(float x,float y)=>Math.Clamp(x+(y-x)*t,Math.Min(x,y),Math.Max(x,y));
        return new(Mix(a.Low,b.Low),Mix(a.High,b.High),Mix(a.Soft,b.Soft),
            new(Mix(a.Color.R,b.Color.R),Mix(a.Color.G,b.Color.G),Mix(a.Color.B,b.Color.B)),
            Mix(a.Tolerance,b.Tolerance));
    }

    internal TimeSelection MaskAt(int frame,bool smooth)
    {
        var (a,b,t)=MaskPair(frame,smooth);
        var selection=SelectionAt(frame,smooth);
        // A newly inserted member key inherits a common static mapping.
        // Blend in the original grid so a fractional offset is never baked in.
        if(Motion!=null&&t>0&&t<1&&a.Pose is {} pose&&pose==b.Pose)
            return TimeSelection.Between(a.SourceKey(),b.SourceKey(),t,selection).Mapped(pose);
        return TimeSelection.Between(a,b,t,selection);
    }

    GradePoint BasePoint(int frame,bool smooth)
    {
        if(Keys.Count==0)return GradePoint.Neutral;
        var (a,b,t)=Interval(frame,smooth);
        return GradePoint.Mix(a,b,t);
    }
    internal float OpacityAt(int frame,bool smooth)
    {
        if(Parameters?.Values.GetValueOrDefault(Opacity) is {} channel)
            return channel.Count==0?1:KeyChannels.Sample(channel,Opacity,frame,smooth,Parameters);
        if(Keys.Count==0)return 1;
        var (a,b,t)=Interval(frame,smooth);
        return a.Opacity+(b.Opacity-a.Opacity)*t;
    }
    (GradePoint Left,GradePoint Right,float Fraction) Interval(int frame,bool smooth)
    {
        int lo=0,hi=Keys.Count;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(Keys.Keys[mid]<frame)lo=mid+1;
            else hi=mid;
        }
        if(lo==Keys.Count)return (Keys.Values[^1],Keys.Values[^1],0);
        if(lo==0||Keys.Keys[lo]==frame)return (Keys.Values[lo],Keys.Values[lo],0);
        float t=(float)(frame-Keys.Keys[lo-1])/(Keys.Keys[lo]-Keys.Keys[lo-1]);
        return (Keys.Values[lo-1],Keys.Values[lo],KeyChannels.Map(Parameters,Geometry,Keys.Keys[lo-1],t,smooth));
    }

    internal GradeTrack Copy()=>this with{
        Parameters=Parameters?.Copy(),
        Keys=new(Keys.ToDictionary(k=>k.Key,k=>k.Value.Copy())),
        Masks=Masks==null?null:new(Masks.ToDictionary(k=>k.Key,k=>k.Value.Copy())),
        Tones=Tones?.ToDictionary(k=>k.Key,k=>new SortedList<int,float>(k.Value))};

    internal GradeTrack Duplicate(string name)
    {
        if(Kind==0)throw new InvalidOperationException("只能复制局部蒙版");
        name=NormalizeName(name);
        return Copy() with{Id=Guid.NewGuid(),Name=name};
    }

    internal IEnumerable<int> AllFrames()=>Keys.Keys.Concat(Parameters?.Values.Values.SelectMany(c=>c.Keys)??[]).Concat(Tones?.Values.SelectMany(c=>c.Keys)??[]).Concat(Masks?.Keys??Array.Empty<int>()).Concat(Motion?.Frames??Array.Empty<int>());
    internal IList<int> Frames(int channel)=>channel<0?Keys.Keys:
        Tones?.GetValueOrDefault(channel)?.Keys??Array.Empty<int>();

    internal float ToneAt(int channel,int frame,bool smooth)=>
        Tones?.GetValueOrDefault(channel) is {} curve?KeyChannels.Sample(curve,Tone+channel,frame,smooth,Parameters,ToneCurves.IsHue(channel)):0;

    internal float[] ToneValues(int frame,bool smooth)
    {
        var values=new float[ToneCurves.Count];
        if(Tones!=null)
            foreach(var (id,curve) in Tones)values[id]=KeyChannels.Sample(curve,Tone+id,frame,smooth,Parameters,ToneCurves.IsHue(id));
        return values;
    }
    internal GradeTrack SetTone(int channel,int frame,float? value)
    {
        if(!ToneCurves.Valid(channel,value??0)||frame<0)throw new ArgumentOutOfRangeException();
        var channels=Tones==null?new Dictionary<int,SortedList<int,float>>():new(Tones);
        var curve=channels.TryGetValue(channel,out var previous)?new SortedList<int,float>(previous):new();
        if(value.HasValue)curve[frame]=value.Value;
        else curve.Remove(frame);
        if(curve.Count>0)channels[channel]=curve;
        else channels.Remove(channel);
        return this with{Tones=channels.Count>0?channels:null,Parameters=(value==null?Parameters:Parameters?.Insert(Tone+channel,Frames(channel),frame))?.TrimEase(Tone+channel,curve.Keys).Compact};
    }

    internal static GradeTrack Create(int parent,int kind,int frame,GradePoint point,int anchor)
    {
        var list=new SortedList<int,GradePoint>{{frame,point}};
        if(kind!=0&&frame>anchor)list.Add(anchor,point with{Opacity=0});
        return new(Guid.NewGuid(),parent,kind,list);
    }
    internal GradeTrack Set(int frame,GradePoint? point)
    {
        var list=new SortedList<int,GradePoint>(Keys);
        if(point==null)list.Remove(frame);
        else list[frame]=point;
        return this with{Keys=list};
    }
}
