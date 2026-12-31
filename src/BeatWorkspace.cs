using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record AudioView(AudioAnalysisResult? Result, AudioBeat[] Beats, string Error);
    sealed record BeatPick(int Index,string Path,long Size,long Modified,int SourceFrame);
    AudioView?[] audioView=[];
    CancellationTokenSource audioRead=new();
    Task audioLoad=Task.CompletedTask;
    BeatPick? beatPick;
    (int Start,int End) beatRange;
    MusicTrack[]? audioTracks;
    bool audioSnapping=true;
    long audioSession=-1;

    (int Start,int End) MusicWindow()
    {
        const int size=AudioAnalysis.MaxWindowFrames;
        if(film.Total<=size)return(0,film.Total);
        double x=EditScroll.HorizontalOffset;
        int first=FrameAt(x);
        int end=Math.Min(film.Total,FrameAt(x+EditScroll.ViewportWidth)+1);
        // Overlap successive one-hour ranges. Small scrolls reuse the current range.
        if(end-first>size)
        {
            int focus=film.Cursor>=first&&film.Cursor<end?film.Cursor:first+(end-first)/2;
            first=focus;end=focus+1;
        }
        if(beatRange.End<=film.Total&&beatRange.End-beatRange.Start==size&&
            first>=beatRange.Start&&end<=beatRange.End)return beatRange;
        int start=Math.Clamp(first+(end-first)/2-size/2,0,film.Total-size);
        return(start,start+size);
    }
    AudioView? Wave(int index)=>(uint)index<(uint)audioView.Length?audioView[index]:null;
    void QueueBeats(bool force=false)
    {
        if(!ready||closed||!inEdit)return;
        var tracks=film.Project.Music;
        if(audioSession!=film.Session){audioSession=film.Session;beatPick=null;force=true;}
        var range=MusicWindow();
        if(!force&&ReferenceEquals(audioTracks,tracks)&&range==beatRange&&!audioRead.IsCancellationRequested)return;
        var ct=Renew(ref audioRead);
        audioTracks=tracks;beatRange=range;
        audioView=new AudioView?[tracks.Length];
        if(beatPick is {} pick&&((uint)pick.Index>=(uint)tracks.Length||!IsPickedTrack(pick,tracks[pick.Index],pick.Index)))beatPick=null;
        audioLoad=AnalyzeMusic(tracks,range.Start,range.End,ct);
        SyncBeats();
    }
    async Task AnalyzeMusic(MusicTrack[] tracks,int from,int end,CancellationToken ct)
    {
        if(tracks.Length==0||end<=from)return;
        try
        {
            await Task.Delay(90,ct);
            async Task<AudioView> Read(MusicTrack item)
            {
                try
                {
                    if(item.Muted||item.Start>=end||item.Start+item.Length<=from)return new(null,[],"");
                    var result=await AudioAnalysis.AnalyzeAsync(item,from,end,ct);
                    var beats=BeatMarks.Visible(item,result,from,end);
                    return new(result,beats,"");
                }
                catch(Exception ex)when(!ct.IsCancellationRequested){return new(null,[],ex.Message);}
            }
            var views=await Task.WhenAll(tracks.Select(Read));
            if(ct.IsCancellationRequested||!inEdit||closed||!ReferenceEquals(film.Project.Music,tracks))return;
            audioView=views;SyncBeats();
            if(editPointer==null)DrawEditLane();
        }
        catch(Exception)when(ct.IsCancellationRequested){}
        catch(Exception ex){if(inEdit&&!closed)EditMessage("配乐分析失败  ·  "+ex.Message);}
    }
    static bool IsPickedTrack(BeatPick pick,MusicTrack t,int index)=>
        pick.Index==index&&pick.Path==t.Path&&pick.Size==t.Size&&pick.Modified==t.Modified;
    void SyncBeats()
    {
        if(!ready||CurrentMusic is not {} track)return;
        if(film.Total>AudioAnalysis.MaxWindowFrames&&(film.Cursor<beatRange.Start||film.Cursor>=beatRange.End)&&!editPlaying)QueueBeats();
        var view=Wave(trackIndex);
        var beats=view?.Beats??[];
        var pick=beatPick!=null&&IsPickedTrack(beatPick,track,trackIndex)?beatPick:null;
        int local=film.Cursor-track.Start;
        bool available=local>=0&&local<track.Length&&film.Cursor>=beatRange.Start&&film.Cursor<beatRange.End;
        bool readyToEdit=view?.Result!=null&&!track.Muted;
        BeatSnap.IsChecked=audioSnapping;
        PreviousBeat.IsEnabled=NextBeat.IsEnabled=beats.Length>0;
        MarkBeat.IsEnabled=readyToEdit&&available&&AudioAnalysisResult.Audible(track,local);
        MarkBeat.Content=Array.BinarySearch(beats,new AudioBeat(0,film.Cursor,0),TimeOrder)>=0?"移除此拍":"添加节拍";
        int chosen=pick?.SourceFrame??-1;
        int frame=chosen>=track.Offset&&chosen-track.Offset<track.Length?track.Start+(chosen-track.Offset):-1;
        int index=Array.BinarySearch(beats,new AudioBeat(0,frame,0),TimeOrder);
        AlignBeat.IsEnabled=index>=0;
        PickBeat.IsEnabled=beats.Length>0;
        string status=track.Muted?"已静音":film.Total==0||track.Start>=film.Total?"超出片尾":
            view==null?"正在分析波形与节拍…":view.Error.Length>0?view.Error:
            view.Result==null?"当前范围没有声音":$"{beats.Length} 个节拍"+
            (view.Result.BeatsPerMinute is double bpm?$"   ·   约 {bpm:0.#} BPM":"")+
            (film.Total>AudioAnalysis.MaxWindowFrames?$"   ·   {TimeClip.Code(beatRange.Start)} – {TimeClip.Code(beatRange.End)}":"");
        if(index>=0)status+=$"\n已选第 {frame+1} 帧，移动播放头后可对齐";
        if(BeatInfo.Text!=status)BeatInfo.Text=status;
    }
    static readonly IComparer<AudioBeat> TimeOrder=Comparer<AudioBeat>.Create((a,b)=>a.TimelineFrame.CompareTo(b.TimelineFrame));
    async Task BeatCommand(string command)
    {
        if(!inEdit||editBusy||CurrentMusic is not {} track||closed)return;
        if(command=="reload"){QueueBeats(true);DrawEditLane();return;}
        int index=trackIndex,cursor=film.Cursor;
        var project=film.Project;
        var view=Wave(index);
        if(view?.Result is not {} analysis)return;
        StopEditPlayback();
        bool valid=await Task.Run(()=>analysis.IsCurrent(track));
        if(closed||!inEdit||editBusy||index!=trackIndex||film.Cursor!=cursor||
            !ReferenceEquals(project,film.Project)||!ReferenceEquals(Wave(index),view))return;
        if(!valid){beatPick=null;QueueBeats(true);EditMessage("配乐文件已发生变化，请重新导入确认");return;}
        var beats=view.Beats;
        var tracks=project.Music.ToArray();
        if(command=="align"||command=="mark")
        {
            if(command=="mark")tracks[index]=BeatMarks.Toggle(track,cursor,analysis);
            else
            {
                if(beatPick is not {} chosen||!IsPickedTrack(chosen,track,index))return;
                tracks[index]=BeatMarks.Align(track,analysis,chosen.SourceFrame,cursor,film.Total);
            }
            ModifyFilm(()=>film.SetMusic(tracks));
            return;
        }
        if(beats.Length==0)return;
        int pos=Array.BinarySearch(beats,new AudioBeat(0,cursor,0),TimeOrder);
        int target=command switch
        {
            "previous"=>pos<0?~pos-1:pos-1,
            "next"=>pos<0?~pos:pos+1,
            _=>pos>=0?pos:~pos==beats.Length?beats.Length-1:~pos==0?0:
                cursor-beats[~pos-1].TimelineFrame<=beats[~pos].TimelineFrame-cursor?~pos-1:~pos
        };
        if((uint)target>=(uint)beats.Length){EditMessage("已到当前范围的节拍边界");return;}
        var beat=beats[target];
        beatPick=new(index,track.Path,track.Size,track.Modified,beat.SourceFrame);
        SeekEdit(beat.TimelineFrame);SyncBeats();DrawEditLane();
    }
    async void BeatAction(object sender,RoutedEventArgs e)
    {
        try{await BeatCommand((string)((Button)sender).Tag);}
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
    }
    void BeatSnapClick(object sender,RoutedEventArgs e)=>audioSnapping=BeatSnap.IsChecked==true;
    void DrawWave(int index,MusicTrack track,double y,Action<FrameworkElement,double,double> put)
    {
        if(!ReferenceEquals(audioTracks,film.Project.Music)||Wave(index) is not { Result:{} result } view)return;
        var window=AudioFrameWindow.Intersect(track,beatRange.Start,beatRange.End);
        if(window.Count==0)return;
        int columns=Math.Clamp((int)Math.Ceiling(EditX(window.Count)),1,4096);
        var samples=result.Waveform(track,beatRange.Start,beatRange.End,columns);
        if(samples.Length==0)return;
        var polygon=new Microsoft.UI.Xaml.Shapes.Polygon{Fill=Brush(91,203,177),Opacity=.6};
        double origin=EditX(window.TimelineStart);
        void Edge(AudioWaveBucket sample,bool upper)
        {
            double py=14-12*Math.Clamp(upper?sample.Max:sample.Min,-1,1);
            var left=new Windows.Foundation.Point(EditX(sample.StartFrame)-origin,py);
            var right=new Windows.Foundation.Point(EditX(sample.EndFrame)-origin,py);
            polygon.Points.Add(upper?left:right);polygon.Points.Add(upper?right:left);
        }
        foreach(var sample in samples)Edge(sample,true);
        for(int i=samples.Length-1;i>=0;i--)Edge(samples[i],false);
        put(polygon,origin,y);
        double last=-10;
        foreach(var beat in view.Beats)
        {
            bool picked=beatPick is {} p&&IsPickedTrack(p,track,index)&&p.SourceFrame==beat.SourceFrame;
            double left=EditX(beat.TimelineFrame);
            if(!picked&&left-last<5)continue;
            last=left;
            bool manual=track.Marks!=null&&Array.BinarySearch(track.Marks.Added,beat.SourceFrame)>=0;
            put(new Border{Width=picked?2:1,Height=picked?29:manual?12:7,Background=manual?WhiteText:Gold},left,y);
        }
    }
}
