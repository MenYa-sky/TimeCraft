namespace TimeCraft;

internal sealed partial record EditCut
{
    internal static readonly ShotMotion Normal=new();
    internal ShotMotion Camera=>Motion??Normal;
    internal int SourceAt(int local)=>Motion?.Source(Start,End,local)??(local>=0&&local<Count?Start+local:throw new ArgumentOutOfRangeException(nameof(local)));
    internal int First=>SourceAt(0);
    internal int Last=>SourceAt(Count-1);
    internal int Low=>Math.Min(First,Last);
    internal int High=>Math.Max(First,Last)+1;
    internal string Interval=>$"{First+1}–{Last+1}";
    internal string Playback=>Motion is {} motion
        ?$"{motion.Speed}%{(motion.Reverse?" 倒放":"")}{(motion.Zoom0>1||motion.Zoom1>1?" · 运镜":"")}":"100%";
    internal int LeftRoom=>Motion==null?Start:Camera.WindowStart+Math.Min(0,Camera.ViewOffset);
    internal int RightRoom=>Motion==null?Source.Clip.Count-End:Camera.WindowTotal==0?0:Camera.WindowTotal-Camera.WindowEnd-Math.Max(0,Camera.ViewOffset);

    internal EditCut Window(int from,int until)
    {
        if(from==0&&until==Count)return this;
        if(from< -LeftRoom||until>Count+RightRoom||until<=from)throw new InvalidDataException("修剪超出片段范围");
        var fade=Fade?.Slice(from,until-from,Count);
        if(Motion==null)return this with{Start=Start+from,End=Start+until,Fade=fade};
        if(from>=0&&until<=Count)return this with{Motion=Motion.Slice(End-Start,from,until),Fade=fade};
        return this with{Motion=Motion with{WindowStart=Motion.WindowStart+from,WindowEnd=Motion.WindowStart+until},Fade=fade};
    }
    internal (int Start,int End,ShotMotion Camera) Editable=>Camera.Compact(Start,End);
    internal EditCut Retime(ShotMotion settings)
    {
        if(!settings.Valid||settings.WindowTotal!=0)throw new InvalidDataException("运镜或变速设置无效");
        var (a,b,initial)=Editable;
        if(initial==settings)return this;
        if(initial with{Reverse=settings.Reverse}==settings)
        {
            var flipped=Camera.Flip();
            return this with{Motion=flipped==Normal?null:flipped};
        }
        if(initial.Speed==settings.Speed&&Camera.WindowTotal!=0)
        {
            // Changing the view on a trimmed shot must not shift its selected samples.
            return this with{Motion=Camera.WithView(settings)};
        }
        return this with{Start=a,End=b,Motion=settings==Normal?null:settings,Fade=Fade?.Resize(settings.Count(b-a),Count)};
    }
    internal int Nearest(int frame,int previous)
    {
        if(previous>=0&&previous<Count&&SourceAt(previous)==frame)return previous;
        int first=0,last=Count-1;
        while(first<last)
        {
            int mid=(first+last)/2;
            if(Camera.Reverse?SourceAt(mid)>frame:SourceAt(mid)<frame)first=mid+1;
            else last=mid;
        }
        return first>0&&Math.Abs(SourceAt(first-1)-frame)<Math.Abs(SourceAt(first)-frame)?first-1:first;
    }
}

internal sealed partial class EditTimeline
{
    internal bool CanSplit=>Selected is {} cut&&Position.Local>cut.Overlap&&
        Position.Local<cut.Count-(Index+1<Cuts.Length?Cuts[Index+1].Overlap:0);
    internal void Retime(ShotMotion motion)
    {
        if(Selected is not {} cut)return;
        CommitTiming(cut.Retime(motion),"变速与运镜");
    }
    void CommitTiming(EditCut edit,string title,int? focus=null)
    {
        if(Selected is not {} cut||cut==edit)return;
        var clips=Cuts.ToArray();clips[Index]=edit;
        int local=focus??edit.Nearest(Position.Frame,Position.Local);
        CommitCuts(title,clips,Index,local);
    }
    internal void TrimLocal(int start,int end)
    {
        if(Selected is {} cut)CommitTiming(cut.Window(start,end),"修剪片段",Position.Local-start);
    }
}
