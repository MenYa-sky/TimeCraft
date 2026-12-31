namespace TimeCraft;

// Offset and Span keep a cut inside a fade identical before and after splitting.
internal sealed record ShotFade(int In,int Out,int Offset,int Span)
{
    internal bool Valid(int length)=>In>=0&&Out>=0&&(In>0||Out>0)&&In<=1800&&Out<=1800&&
        Span>In+Out&&Span<=400000&&Offset>=0&&length>=1&&Offset<=Span-length;
    internal double At(int local)
    {
        int time=Offset+local;
        return Math.Clamp(Math.Min(In==0?1:time/(double)In,Out==0?1:(Span-1-time)/(double)Out),0,1);
    }
    internal ShotFade? Slice(int from,int length,int prior)=>Offset+from>=0&&Offset+from<=Span-length
        ?this with{Offset=Offset+from}:Resize(length,prior);
    internal ShotFade? Resize(int length,int prior)
    {
        if(length<2)return null;
        int enter=Math.Max(0,In-Offset),leave=Math.Max(0,Out-(Span-Offset-prior));
        if(enter+leave>=length)
        {
            enter=(int)Math.Round((length-1d)*enter/(enter+leave));
            leave=length-1-enter;
        }
        return Create(enter,leave,length);
    }
    internal static ShotFade? Create(int enter,int leave,int length)
    {
        if(enter==0&&leave==0)return null;
        var fade=new ShotFade(enter,leave,0,length);
        return fade.Valid(length)?fade:throw new InvalidDataException("淡入与淡出各为 0–1800 帧，合计至少留一帧完整画面");
    }
}
internal sealed partial record EditCut
{
    internal double OpacityAt(int local)=>Fade?.At(local)??1;
    internal EditCut SetFade(int enter,int leave)=>this with{Fade=ShotFade.Create(enter,leave,Count)};
}

internal sealed record VideoLayer(Guid Id,int Track,int Start,EditCut Shot,VideoPlacement Place,bool Hidden=false)
{
    internal int End=>checked(Start+Shot.Count);
    internal bool Contributes(int total)
    {
        if(Hidden||Place.Opacity<=0||Start>=total)return false;
        int last=Math.Min(total,End)-1-Start;
        return last>1||Shot.OpacityAt(0)>0||Shot.OpacityAt(last)>0;
    }
    internal bool Active(int i)=>!Hidden&&Start<=i&&i<End&&Place.Opacity>0;
    internal VideoPlacement Location(int i)=>Place with{Opacity=Place.Opacity*Shot.OpacityAt(i-Start)};
    internal static bool ValidPosition(VideoPlacement p)=>p.X is >=0 and <=1&&p.Y is >=0 and <=1&&
        p.Scale is >=.05 and <=4&&p.Opacity is >=0 and <=1;
    internal static void Validate(Guid id,int lane,int start,int length,VideoPlacement place)
    {
        if(id==Guid.Empty||lane is <2 or >4||start<0||length<=0||start>int.MaxValue-length||!ValidPosition(place))
            throw new InvalidDataException("叠加轨的轨号、入点、缩放或透明度无效");
    }
}

internal sealed partial record EditProject
{
    // Layer editing uses the absolute film clock just like music and captions.
    // Store disjoint shots ordered by track and start; never trim to the V1
    // duration on save. A later edit can expose the hidden tail again.
    VideoLayer[] overlays=[];
    public VideoLayer[] Overlays
    {
        get=>overlays;
        init=>overlays=CheckOverlays(value);
    }
    internal int ExtraLanes=>Overlays.Length==0?0:Overlays[^1].Track-1;
    internal int Uses(EditSource source)=>Cuts.Count(c=>ReferenceEquals(c.Source,source))+
        Overlays.Count(c=>ReferenceEquals(c.Shot.Source,source));
    internal IEnumerable<VideoLayer> At(int time)
    {
        for(int lane=2;lane<=ExtraLanes+1;lane++)
        {
            int lo=0,hi=Overlays.Length;
            while(lo<hi)
            {
                int m=(lo+hi)/2;
                var item=Overlays[m];
                if(item.Track<lane||item.Track==lane&&item.Start<=time)lo=m+1;
                else hi=m;
            }
            if(lo>0&&Overlays[lo-1] is {} layer&&layer.Track==lane&&layer.Active(time))yield return layer;
        }
    }
    static VideoLayer[] CheckOverlays(VideoLayer[]? items)
    {
        if(items==null||items.Length>MaxCuts||items.Any(i=>i?.Shot==null))throw new InvalidDataException("视频叠加轨内容无效");
        if(items.Length==0)return [];
        var ordered=items.OrderBy(i=>i.Track).ThenBy(i=>i.Start).ToArray();
        var ids=new HashSet<Guid>();
        int lane=0,end=0;
        foreach(var item in ordered)
        {
            var shot=item.Shot;
            if(shot.Start<0||shot.End<=shot.Start||shot.End>shot.Source.Clip.Count||shot.Overlap!=0||
                shot.Blend!=BlendKind.Cut||shot.Fade?.Valid(shot.Count)==false||!ids.Add(item.Id))
                throw new InvalidDataException("叠加片段的源范围、淡入淡出或标识无效");
            VideoLayer.Validate(item.Id,item.Track,item.Start,shot.Count,item.Place);
            if(lane==item.Track&&end>item.Start)throw new InvalidDataException($"V{lane} 已有画面，请换一条轨道或调整时间");
            lane=item.Track;end=item.End;
        }
        return ordered;
    }
}
internal sealed partial class EditTimeline
{
    internal void SetFade(int enter,int leave)
    {
        if(Selected is {} cut)CommitTiming(cut.SetFade(enter,leave),"视频淡入淡出",Position.Local);
    }
    internal VideoLayer AddLayer(EditSource source,int start,int lane=0,EditCut? selected=null)
    {
        if(!Contains(source)||start<0||start>=Total)throw new InvalidDataException("请先添加主视频并定位到插入位置");
        var shot=selected==null?new EditCut(source,0,Math.Min(source.Clip.Count,Total-start)):
            selected with{Overlap=0,Blend=BlendKind.Cut};
        if(!ReferenceEquals(shot.Source,source))throw new InvalidDataException("视频素材已更改");
        if(lane==0)
        {
            lane=Enumerable.Range(2,3).FirstOrDefault(i=>!Project.Overlays.Any(v=>v.Track==i&&start<v.End&&start+(long)shot.Count>v.Start));
            if(lane==0)throw new InvalidDataException("此处三条叠加轨都在使用，调整播放头再添加");
        }
        var item=new VideoLayer(Guid.NewGuid(),lane,start,shot,new(.77,.75,.38,1));
        Commit($"添加 V{lane} 画面",Project with{Overlays=[..Project.Overlays,item]},Cursor);
        return item;
    }
    internal void EditLayer(VideoLayer earlier,VideoLayer? next)
    {
        if(!Project.Overlays.Any(t=>ReferenceEquals(t,earlier))||next!=null&&(earlier.Id!=next.Id||!Contains(next.Shot.Source)))
            throw new InvalidDataException("视频片段已改变，请重新选择");
        if(earlier==next)return;
        var items=Project.Overlays.Where(t=>t.Id!=earlier.Id).ToList();
        if(next!=null)items.Add(next);
        Commit(next==null?"移除叠加视频":$"调整 V{next.Track} 画面",Project with{Overlays=items.ToArray()},Cursor);
    }
}
