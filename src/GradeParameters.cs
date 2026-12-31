using System.Text.Json.Serialization;

namespace TimeCraft;

internal sealed partial record GradeTrack
{
    // Geometry stays together to preserve the short rotation through ±180°.
    internal const int Geometry=0,Opacity=1,Feather=2,Exposure=3,Warmth=4,Saturation=5,
        Curve=6,Color=26,Limit=50,Tone=100,Selection=130;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public KeyChannels? Parameters {get;init;}
    internal bool AnyPoint=>Keys.Count>0||Parameters?.Values.Values.Any(row=>row.Count>0)==true;
    internal bool InUse=>AnyPoint||Tones!=null||Stellar;
    internal static string Label(int id)=>id switch
    {
        Geometry=>"位置与形状",Opacity=>"不透明度",Feather=>"羽化",Exposure=>"曝光",Warmth=>"冷暖",Saturation=>"饱和度",
        Selection=>"选区",>=Tone and <Tone+ToneCurves.Count=>ToneCurves.Labels[id-Tone],
        >=Curve and <Color=>new[]{"总","红","绿","蓝"}[(id-Curve)/5]+"曲线 "+(id-Curve)%5*25+"%",
        >=Color and <Limit=>new[]{"红","橙","黄","绿","青","蓝","紫","洋红"}[(id-Color)/3]+
            new[]{"色相","饱和度","明度"}[(id-Color)%3],_=>"参数"
    };
    internal static float Field(GradePoint g,int id)=>id switch
    {
        Opacity=>g.Opacity,Feather=>g.Feather,Exposure=>g.Ev,Warmth=>g.Warmth,Saturation=>g.Saturation,
        >=Curve and <Color=>g.Curves[id-Curve],>=Color and <Limit=>g.Hsl[id-Color],_=>throw new ArgumentException("调色参数无效")
    };
    internal static float DefaultValue(int id)=>id switch
    {
        Opacity=>1,Feather=>.65f,>=Curve and <Color=>(id-Curve)%5*.25f,_=>0
    };
    static bool ValidField(int id,float value)=>id switch
    {
        Opacity or >=Curve and <Color=>value is >=0 and <=1,Feather=>value is >=.01f and <=1,
        Exposure=>value is >=-3 and <=3,Warmth or Saturation=>value is >=-1 and <=1,
        >=Color and <Limit=>Math.Abs(value)<=((id-Color)%3==0?60:1),_=>false
    };
    internal static bool ShapeChanged(GradePoint a,GradePoint b)=>
        a.X!=b.X||a.Y!=b.Y||a.RadiusX!=b.RadiusX||a.RadiusY!=b.RadiusY||a.Angle!=b.Angle;
    internal static IEnumerable<int> Differences(GradePoint a,GradePoint b)
    {
        if(ShapeChanged(a,b))yield return Geometry;
        for(int id=1;id<Limit;id++)if(Field(a,id)!=Field(b,id))yield return id;
    }
    bool Inherited(int id)=>Keys.Values.Any(g=>Field(g,id)!=DefaultValue(id));
    internal IList<int> ParameterFrames(int id)=>id switch
    {
        Geometry=>Keys.Keys,Selection=>Masks?.Keys??Array.Empty<int>(),
        >=Tone and <Tone+ToneCurves.Count=>Frames(id-Tone),
        >Geometry and <Limit=>Parameters?.Values.GetValueOrDefault(id)?.Keys??
            (Inherited(id)?Keys.Keys:Array.Empty<int>()),
        _=>Array.Empty<int>()
    };
    bool ValidChannels(int count)=>Parameters==null||Parameters.Valid(count,
        id=>id is >Geometry and <Limit,ValidField,id=>ParameterFrames(id))&&
        (!Parameters.Easing.ContainsKey(Geometry)||Kind is 1 or 2&&
            Enumerable.Range(1,Limit-1).All(id=>Parameters.Values.ContainsKey(id)||!Inherited(id)));

    internal GradePoint At(int frame,bool smooth)
    {
        var sample=BasePoint(frame,smooth);
        if(Parameters is not {Values.Count:>0} changes)return sample;
        // Copy-on-write protects the cached point and all earlier history.
        var curves=sample.Curves;var hsl=sample.Hsl;
        float opacity=sample.Opacity,feather=sample.Feather,ev=sample.Ev,warmth=sample.Warmth,saturation=sample.Saturation;
        foreach(var (id,row) in changes.Values)
        {
            float value=row.Count==0?DefaultValue(id):KeyChannels.Sample(row,id,frame,smooth,changes);
            switch(id)
            {
                case Opacity:opacity=value;break;
                case Feather:feather=value;break;
                case Exposure:ev=value;break;
                case Warmth:warmth=value;break;
                case Saturation:saturation=value;break;
                case >=Curve and <Color:
                    if(curves==sample.Curves)curves=(float[])curves.Clone();
                    curves[id-Curve]=value;break;
                case >=Color and <Limit:
                    if(hsl==sample.Hsl)hsl=(float[])hsl.Clone();
                    hsl[id-Color]=value;break;
            }
        }
        return sample with{Opacity=opacity,Feather=feather,Ev=ev,Warmth=warmth,Saturation=saturation,Curves=curves,Hsl=hsl};
    }

    SortedList<int,float> Project(int id)
    {
        var row=new SortedList<int,float>();
        if(Inherited(id))foreach(var (frame,point) in Keys)row.Add(frame,Field(point,id));
        return row;
    }
    KeyChannels PreserveShape()
    {
        var changes=Parameters??KeyChannels.Empty;
        for(int id=1;id<Limit;id++)
        {
            if(changes.Values.ContainsKey(id)||!Inherited(id))continue;
            changes=changes.WithRow(id,Project(id),false);
        }
        return changes;
    }

    internal GradeTrack EditPoint(int id,int frame,GradePoint? value)
    {
        if(id is <0 or >=Limit||frame<0||value is {Valid:false})throw new ArgumentOutOfRangeException();
        if(id==Geometry)
        {
            if(Kind is not (1 or 2))throw new ArgumentException("此蒙版没有渐变几何");
            if(value==null&&Keys.Count<=1)return this;
            var changes=PreserveShape();
            if(value!=null)changes=changes.Insert(id,Keys.Keys,frame);
            var points=new SortedList<int,GradePoint>(Keys);
            if(value==null)points.Remove(frame);
            else
            {
                var prior=Keys.GetValueOrDefault(frame)??GradePoint.Neutral;
                points[frame]=prior with{X=value.X,Y=value.Y,RadiusX=value.RadiusX,RadiusY=value.RadiusY,Angle=value.Angle};
            }
            return this with{Keys=points,Parameters=changes.TrimEase(id,points.Keys).Compact};
        }
        var state=Parameters??KeyChannels.Empty;
        var row=state.Values.TryGetValue(id,out var old)?new SortedList<int,float>(old):Project(id);
        if(value!=null)state=state.Insert(id,row.Keys,frame);
        if(value==null)row.Remove(frame);else row[frame]=Field(value,id);
        return this with{Parameters=state.WithRow(id,row,!Inherited(id)).Compact};
    }

    internal GradeTrack EditPoint(int frame,GradePoint before,GradePoint after)
    {
        var track=this;
        foreach(int id in Differences(before,after))track=track.EditPoint(id,frame,after);
        return track;
    }
    internal GradeTrack EaseField(int id,int left,SegmentEase? ease)
    {
        if(left<0||KeyChannels.Segment(ParameterFrames(id),left)!=left)throw new ArgumentException("请选择相邻参数键之间的位置");
        var changes=id==Geometry?PreserveShape():Parameters??KeyChannels.Empty;
        if(id is >Geometry and <Limit&&!changes.Values.ContainsKey(id))changes=changes.WithRow(id,Project(id),false);
        return this with{Parameters=changes.WithEase(id,left,ease).Compact};
    }
}
