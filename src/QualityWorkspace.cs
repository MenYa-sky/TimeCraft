using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace TimeCraft;

public sealed partial class MainWindow
{
    void RefreshQuality(TrackingSession s,TrackingQuality[]? restored=null)
    {
        var track=s.Result!;
        s.Quality=restored??TrackingQuality.Evaluate(track,s.Motion!);
        var runs=new List<(int Start,int End)>();
        foreach(var q in s.Quality.Where(q=>q.Warning))
        {
            if(runs.Count>0&&runs[^1].End==q.Frame-1)runs[^1]=(runs[^1].Start,q.Frame);
            else runs.Add((q.Frame,q.Frame));
        }
        s.Warnings=runs.ToArray();
        TargetStatus.Text=(track.Mode==TargetMode.Translation?"":(track.Mode==TargetMode.Wide?"广域星空":track.Mode==TargetMode.Stars?"星点群":"多点")+$"   ·   {track.Points.Length} 个参考点\n")+
            $"第 {track.First+1} 至 {track.Last+1} 帧   ·   {s.Motion!.Frames.Count(i=>i>=track.First&&i<=track.Last)} 个组键\n"+
            $"插补 {track.Bridged} 帧   ·   排除异常 {track.Excluded.Count} 帧"+
            (track.Mode==TargetMode.Wide?$"\n初次重定位 {track.Recovered} 次   ·   畸变系数 {track.Lens:0.00}":"")+
            (track.Replaced>0?$"\n将替换 {track.Replaced} 个已有组键":"")+
            (track.Partial?"\n部分区间失跟，仅写入可靠范围。":"");
    }

    void UpdateReview(TrackingSession s,TargetTrack track,Dictionary<int,(double X,double Y)> pins)
    {
        try
        {
            var motion=track.Compose(pins);
            s.Review.Record("修正跟踪结果",()=>ReviewSnapshot(s));
            s.Result=track;s.Motion=motion;s.Fixes=pins;
            RefreshQuality(s);
            TargetWarning.Text="";
        }
        catch(InvalidDataException ex){TargetWarning.Text=ex.Message;}
    }

    void TogglePin(object sender,RoutedEventArgs e)
    {
        if(tracking is not {Result:{} track,Job:null,Showing:>=0} s||s.Showing==s.Anchor)return;
        var next=new Dictionary<int,(double X,double Y)>(s.Fixes);
        if(!next.Remove(s.Showing))
        {
            var p=track.Automatic().At(s.Showing,track.Smooth);
            var current=s.Motion!.At(s.Showing,track.Smooth);
            next[s.Showing]=((current.X-p.X)*track.Width,(current.Y-p.Y)*track.Height);
        }
        UpdateReview(s,track,next);DrawTarget();
    }

    void SetReviewRange(object sender,RoutedEventArgs e)
    {
        if(tracking is not {Result:not null,Job:null,Showing:>=0} s)return;
        int first=ReferenceEquals(sender,RangeStart)?s.Showing:Math.Min(s.First,s.Showing);
        int last=ReferenceEquals(sender,RangeStart)?Math.Max(s.Showing,s.Last):s.Showing;
        SetReviewInterval(s,first,last);
    }
    void SetReviewInterval(TrackingSession s,int first,int last)
    {
        if(s.First==first&&s.Last==last)return;
        s.Review.Record("设置跟踪复核区间",()=>ReviewSnapshot(s));
        s.First=first;s.Last=last;
        UpdateQuality(s);DrawTarget();
    }

    void JumpWarning(object sender,RoutedEventArgs e)
    {
        if(tracking is not {Result:{} track,Job:null,Showing:>=0} s||s.Warnings.Length==0)return;
        var run=ReferenceEquals(sender,QualityForward)?s.Warnings.FirstOrDefault(r=>r.Start>s.Showing,s.Warnings[0]):
            s.Warnings.LastOrDefault(r=>r.End<s.Showing,s.Warnings[^1]);
        SetReviewInterval(s,Math.Max(track.First,run.Start-15),Math.Min(track.Last,run.End+15));
        TargetScrub.Value=run.Start;
    }

    void QualitySeek(object sender,PointerRoutedEventArgs e)
    {
        if(tracking is not {Result:{} path,Job:null}||QualityGraph.ActualWidth<=1)return;
        var point=e.GetCurrentPoint(QualityGraph);
        if(!point.Properties.IsLeftButtonPressed)return;
        TargetScrub.Value=path.First+Math.Round((path.Last-path.First)*point.Position.X/(QualityGraph.ActualWidth-1));
        e.Handled=true;
    }

    void QualitySize(object sender,SizeChangedEventArgs e)
    {
        if(tracking is {Result:not null} s)UpdateQuality(s);
    }

    void UpdateQuality(TrackingSession s)
    {
        if(s.Result is not {} track||s.Quality.Length==0)return;
        bool ready=s.Job==null&&s.Showing>=0;
        bool pinned=s.Fixes.ContainsKey(s.Showing);
        PinFrame.Content=pinned?"移除当前锚点及修正":"锁定当前帧";
        PinFrame.IsEnabled=ready&&s.Showing!=s.Anchor;
        RangeStart.IsEnabled=RangeEnd.IsEnabled=ready;
        RangeRun.IsEnabled=ready&&s.First<s.Last;
        AutoCorrect.IsEnabled=ready&&s.Warnings.Length>0;
        QualityRange.Text=$"第 {s.First+1} – {s.Last+1} 帧   ·   共 {s.Last-s.First+1} 帧";
        QualityBack.IsEnabled=QualityForward.IsEnabled=ready&&s.Warnings.Length!=0;
        if(s.Showing>=0)
        {
            var q=s.Quality[s.Showing-track.First];
            QualityCaption.Text=$"置信度  {q.Confidence:P0}   ·   {q.Reason}"+(pinned?"   ·   人工锚点":"")+
                $"      异常 {s.Warnings.Length} 处 / {s.Warnings.Sum(r=>r.End-r.Start+1)} 帧";
            QualityCaption.Foreground=q.Warning?Brush(255,158,142):WhiteText;
        }
        else QualityCaption.Text="正在读取所选帧…";
        if(s.Pointer!=null)return;
        var graph=QualityGraph;
        double width=graph.ActualWidth-1,height=graph.ActualHeight;
        if(width<=0||height<=0)return;
        graph.Children.Clear();
        double X(int i)=>width*(i-track.First)/(track.Last-track.First);
        void Bar(double x,double y,double w,double h,SolidColorBrush color)
        {
            var rect=new Rectangle{Width=Math.Min(w,width+1-x),Height=h,Fill=color,IsHitTestVisible=false};
            Canvas.SetLeft(rect,x);Canvas.SetTop(rect,y);graph.Children.Add(rect);
        }
        Bar(X(s.First),0,Math.Max(1,X(s.Last)-X(s.First)),height,Brush(35,61,65));
        Bar(0,height*.5,width,1,Brush(67,82,86));
        var red=Brush(244,119,100);
        foreach(var run in s.Warnings)Bar(X(run.Start),height-6,Math.Max(2,X(run.End)-X(run.Start)+1),5,red);
        var points=new PointCollection();
        foreach(var q in s.Quality)points.Add(new(X(q.Frame),5+(height-13)*(1-q.Confidence)));
        graph.Children.Add(new Polyline{Points=points,Stroke=Brush(118,208,194),StrokeThickness=1.5,IsHitTestVisible=false});
        foreach(int f in s.Fixes.Keys.Append(s.Anchor))Bar(Math.Max(0,X(f)-2),0,5,7,Gold);
        if(s.Showing>=0)Bar(X(s.Showing),0,1,height,WhiteText);
    }

    async void RetrackClick(object sender,RoutedEventArgs e)
    {
        if(tracking is {Result:not null,Job:null,Showing:>=0,Pointer:null} s)await RetrackRange(s,ReferenceEquals(sender,AutoCorrect));
    }

    static async Task<TargetTrack> CorrectWarnings(TrackingSession s,Action<int,int,int> report,CancellationToken ct)
    {
        var track=s.Result!;
        var windows=new List<(int Start,int End)>();
        foreach(var run in s.Warnings)
        {
            int start=Math.Max(track.First,run.Start-15),end=Math.Min(track.Last,run.End+15);
            if(windows.Count>0&&start<=windows[^1].End+1)windows[^1]=(windows[^1].Start,end);
            else windows.Add((start,end));
        }
        var quality=s.Quality;
        foreach(var (start,end) in windows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var candidate=await track.Retrack(s.Clip,s.Reference,start,end,s.Fixes.Keys,report,ct).ConfigureAwait(false);
                var next=TrackingQuality.Evaluate(candidate,candidate.Compose(s.Fixes));
                // Never trade an existing warning for a new one in automatic mode.
                if(next.Where((q,i)=>q.Warning&&!quality[i].Warning).Any()||
                    !next.Where((q,i)=>!q.Warning&&quality[i].Warning).Any())continue;
                track=candidate;quality=next;
            }
            catch(InvalidDataException){ /* Keep the existing path if this window cannot be matched. */ }
        }
        return track;
    }

    async Task RetrackRange(TrackingSession s,bool auto=false)
    {
        var track=s.Result!;
        using var job=new CancellationTokenSource();
        var ct=job.Token;
        s.Job=job;
        TargetRun.IsEnabled=ResetTracking.IsEnabled=TargetScrub.IsEnabled=false;
        TargetProgress.Value=0;TargetProgress.Visibility=Visibility.Visible;
        TargetCancel.Content="停止重跟踪";TargetWarning.Text="";
        DrawTarget();
        try
        {
            void Report(int done,int total,int index)
            {
                if(done!=1&&done!=total&&done%5!=0)return;
                DispatcherQueue.TryEnqueue(()=>{
                    if(!ReferenceEquals(tracking,s)||s.Job!=job)return;
                    TargetProgress.Value=100d*done/total;
                    TargetStatus.Text=$"重跟踪第 {index+1} 帧   ·   {done} / {total}";
                });
            }
            var updated=await Task.Run(()=>auto?CorrectWarnings(s,Report,ct):
                track.Retrack(s.Clip,s.Reference,s.First,s.Last,s.Fixes.Keys,Report,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(s,tracking))return;
            if(ReferenceEquals(track,updated))TargetWarning.Text="没有更可靠的匹配，已保留原轨迹。可尝试人工锚点。";
            else UpdateReview(s,updated,s.Fixes);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested)
        {if(ReferenceEquals(s,tracking))TargetWarning.Text="已停止重跟踪，保留先前结果";}
        catch(Exception ex){if(ReferenceEquals(s,tracking))TargetWarning.Text=ex.Message;}
        finally
        {
            s.Job=null;
            if(ReferenceEquals(s,tracking))
            {
                TargetCancel.Content="取消";TargetProgress.Visibility=Visibility.Collapsed;
                TargetRun.IsEnabled=ResetTracking.IsEnabled=TargetScrub.IsEnabled=true;
                RefreshQuality(s);DrawTarget();
            }
        }
    }
}
