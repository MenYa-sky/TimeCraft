namespace TimeCraft;

// Manual edits belong to the source audio clock. Trimming or moving a track
// only changes their visibility, so extending a trim can recover them.
internal sealed record BeatMarks(int[] Added,int[] Removed)
{
    const int MaxEdits=100000;
    internal BeatMarks Validate()
    {
        if(Added==null||Removed==null||Added.Length+(long)Removed.Length is <1 or >MaxEdits)
            throw new InvalidDataException("手工节拍记录数量无效");
        static bool Ordered(int[] items)
        {
            int last=-1;
            foreach(int frame in items)
            {
                if(frame<=last||frame==int.MaxValue)return false;
                last=frame;
            }
            return true;
        }
        if(!Ordered(Added)||!Ordered(Removed)||Added.Intersect(Removed).Any())throw new InvalidDataException("手工节拍记录重复或顺序有误");
        return this;
    }
    internal static MusicTrack Toggle(MusicTrack track,int time,AudioAnalysisResult? analysis)
    {
        int local=time-track.Start;
        if(local<0||local>=track.Length)throw new InvalidDataException("请先将播放头移到这条音轨内");
        int frame=checked(track.Offset+local);
        var added=new SortedSet<int>(track.Marks?.Added??[]);
        var removed=new SortedSet<int>(track.Marks?.Removed??[]);
        bool automatic=analysis?.Matches(track)==true&&analysis.HasBeat(frame);
        if(!added.Remove(frame)&&!removed.Remove(frame))
        {
            if(automatic)removed.Add(frame);
            else added.Add(frame);
        }
        return track with{Marks=added.Count+removed.Count==0?null:new BeatMarks([..added],[..removed]).Validate()};
    }

    internal static AudioBeat[] Visible(MusicTrack track,AudioAnalysisResult? result,int start,int end)
    {
        if(track.Muted||start>=end)return [];
        var beats=result?.Beats(track,start,end)??[];
        if(track.Marks==null)return beats;
        var items=new SortedDictionary<int,AudioBeat>();
        foreach(var beat in beats)
            if(Array.BinarySearch(track.Marks.Removed,beat.SourceFrame)<0)items.Add(beat.SourceFrame,beat);
        var range=AudioFrameWindow.Intersect(track,start,end);
        foreach(int frame in track.Marks.Added)
        {
            if(frame>=range.SourceEnd)break;
            if(frame<range.SourceStart||!AudioAnalysisResult.Audible(track,frame-track.Offset))continue;
            items[frame]=new(frame,range.TimelineStart+(frame-range.SourceStart),1);
        }
        return [..items.Values];
    }

    internal static MusicTrack Align(MusicTrack track,AudioAnalysisResult? analysis,int selected,int cursor,int total)
    {
        if(cursor<0||cursor>=total||!Visible(track,analysis,0,total).Any(b=>b.SourceFrame==selected))
            throw new InvalidDataException("请选择当前音轨内的可听节拍");
        long start=(long)cursor-(selected-track.Offset);
        if(start<0||start>int.MaxValue-track.Length)throw new InvalidDataException("对齐会越过时间线起点或终点，请先修剪音轨");
        return track with{Start=(int)start};
    }
}
