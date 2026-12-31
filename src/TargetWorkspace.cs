using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record TrackingSession(TimeClip Clip,TimeKeys Recipe,GradeTrack Member,GroupMotion Original,
        Frame Reference,int Anchor,string Group)
    {
        internal int Entry=Anchor;
        internal TargetBox? Box;
        internal TargetTrack? Result;
        internal GroupMotion? Motion;
        internal Dictionary<int,(double X,double Y)> Fixes=new();
        internal readonly UndoHistory<ReviewState> Review=new();
        internal IReadOnlyList<UndoHistory<ReviewState>.Step> History=>Review.Before;
        internal TrackingQuality[] Quality=[];
        internal (int Start,int End)[] Warnings=[];
        internal int First,Last;
        internal CancellationTokenSource? Job,Seek;
        internal int Showing=Anchor;
        internal uint? Pointer;
        internal Point Start,End;
    }
    sealed record ReviewState(TargetTrack Track,GroupMotion Motion,Dictionary<int,(double X,double Y)> Fixes,int First,int Last);
    static ReviewState ReviewSnapshot(TrackingSession s)=>new(s.Result!,s.Motion!,s.Fixes,s.First,s.Last);
    TrackingSession? tracking;
    Task targetSeekTask=Task.CompletedTask;

    void BeginTargetClick(object sender,RoutedEventArgs e)
    {
        if(!CanEditGradeMask||timeMaskNaming||tracking!=null||gradePointer!=null||LocalGrade is not {} track||
            clip is not {} current||timeBase is not {} frame)return;
        CancelGradeMaskGesture();CancelMotionDrag();timeSurface.Cancel();timeRead.Cancel();
        var members=AllGrades.Where(t=>track.Group==null?t.Id==track.Id:t.Group==track.Group).Select(BaseCenterOf).ToArray();
        var motion=track.Motion??new GroupMotion(members.Average(p=>p.X),members.Average(p=>p.Y),frame.Width,frame.Height,new());
        int n=1;
        while(AllGrades.Any(t=>t.Group==$"跟踪组 {n}"))n++;
        string group=track.Group??$"跟踪组 {n}";
        var session=new TrackingSession(current,keys,track,motion with{Review=null},frame,frameIndex,group);
        TargetModeChoice.SelectedIndex=0;
        tracking=session;
        timeBusy=true;TimeControls();TimeMessage();
        TargetTitle.Text=$"{current.Centers[frameIndex]}   ·   跟踪参考帧";
        TargetScope.Text=track.Group==null?$"{TrackTitle(track)}   ·   应用后建立单独的「{group}」":
            $"「{group}」   ·   整组 {members.Length} 个蒙版";
        TargetPanel.Visibility=Visibility.Visible;
        TargetDirection.SelectedIndex=0;TargetReplace.IsChecked=false;
        TargetReplace.Visibility=motion.Frames.Count>0?Visibility.Visible:Visibility.Collapsed;
        ResetTarget(session);
        TargetCancel.Focus(FocusState.Programmatic);
    }

    void ResetTarget(TrackingSession s)
    {
        s.Seek?.Cancel();s.Result=null;
        ReviewSource.Visibility=ReviewSaveHint.Visibility=Visibility.Collapsed;
        QualityPanel.Visibility=Visibility.Collapsed;QualityGraph.Children.Clear();
        ResetTracking.IsEnabled=true;s.Motion=null;s.Fixes.Clear();s.Review.Clear();
        s.Showing=s.Anchor;s.Pointer=null;
        TargetImage.Source=s.Reference.ToImage();
        TargetTitle.Text=$"{s.Clip.Centers[s.Anchor]}   ·   跟踪参考帧";
        TargetOrdinal.Text=$"第 {s.Anchor+1} 帧";
        TargetScrub.IsEnabled=TargetNext.IsEnabled=TargetPrev.IsEnabled=false;
        TargetScrub.Minimum=0;TargetScrub.Maximum=s.Clip.Count-1;TargetScrub.Value=s.Anchor;
        TargetOptions.Visibility=Visibility.Visible;TargetModeChoice.IsEnabled=TargetDirection.IsEnabled=TargetReplace.IsEnabled=true;
        TargetReview.Visibility=TargetProgress.Visibility=Visibility.Collapsed;
        TargetCancel.Content="取消";TargetRun.Content="开始分析";TargetWarning.Text="";
        SyncTargetOptions();DrawTarget();
    }

    TargetMode SelectedTargetMode=>TargetModeChoice.SelectedIndex switch{1=>TargetMode.Points,2=>TargetMode.Stars,3=>TargetMode.Wide,_=>TargetMode.Translation};
    void TargetModeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(tracking is not {Job:null,Result:null} s)return;
        if(s.Box is {} box&&!box.Allowed(SelectedTargetMode))s.Box=null;
        TargetWarning.Text="";
        SyncTargetOptions();DrawTarget();
    }

    int TargetStepDirection=>TargetDirection.SelectedIndex switch{1=>1,2=>-1,_=>0};
    void TargetOptionChanged(object sender,SelectionChangedEventArgs e)=>SyncTargetOptions();
    void TargetReplaceClick(object sender,RoutedEventArgs e)=>SyncTargetOptions();
    void SyncTargetOptions()
    {
        if(tracking is not {Result:null,Job:null} s)return;
        bool replace=TargetReplace.IsChecked==true;
        TargetGuide.Text=SelectedTargetMode switch
        {
            TargetMode.Wide=>"从中间帧框选大片星空（至少 240 × 140 像素）。自动分区并校正广角形变，避开地景。遮挡后最多搜索 90 帧，重新定位成功才会补齐缺口。",
            TargetMode.Points=>"拖框选取同一物体上分散的清晰细节。自动估算位移、等比缩放和旋转。框宽高各 64 至 640 像素。",
            TargetMode.Stars=>"从中间帧开始，在蒙版附近框选至少 6 颗亮星，避开山脊和云层。建议宽高 100 至 200 像素，范围 64 至 640。跟随星群平移、缩放和旋转。",
            _=>"拖框选取轮廓清晰、纹理独特的目标。仅跟踪平移，保持初始缩放和角度。框宽高各 20 至 240 像素。"
        };
        var (a,b)=TargetTrack.Limits(s.Original,s.Anchor,s.Clip.Count,TargetStepDirection,replace);
        TargetBounds.Text=$"第 {a+1} 至 {b+1} 帧   ·   共 {b-a+1} 帧\n"+
            (replace?"应用时会替换实际跟踪区间的组键和缓动。":"遇到已有组键前停止，保留其姿态。");
        TargetStatus.Text=a==b?"当前方向无空帧，请调整方向或替换设置。":
            s.Box is {} box?$"目标   {box.Width} × {box.Height} 像素":"请拖框选择目标";
        TargetRun.IsEnabled=a<b&&s.Box!=null;
    }

    void TargetResetClick(object sender,RoutedEventArgs e)
    {
        if(tracking is {Job:null} s)ResetTarget(s);
    }
    void TargetCancelClick(object sender,RoutedEventArgs e)
    {
        if(tracking is {Result:not null,Job:{} job})job.Cancel();
        else CloseTarget();
    }
    void CloseTarget()
    {
        if(tracking is not {} s)return;
        tracking=null;
        s.Job?.Cancel();s.Seek?.Cancel();
        timeBusy=false;
        if(closed)return;
        TargetCanvas.ReleasePointerCaptures();TargetCanvas.Children.Clear();
        TargetImage.Source=null;TargetPanel.Visibility=Visibility.Collapsed;
        TimeControls();
    }

    async void TargetRunClick(object sender,RoutedEventArgs e)
    {
        if(tracking is not {Job:null,Box:not null} s||s.Pointer!=null)return;
        if(s.Result!=null){ApplyTarget(s);return;}
        await AnalyzeTarget(s);
    }

    async Task AnalyzeTarget(TrackingSession s)
    {
        if(s.Box is not {} box||s.Job!=null)return;
        using var job=new CancellationTokenSource();
        var ct=job.Token;
        s.Job=job;
        TargetRun.IsEnabled=TargetModeChoice.IsEnabled=TargetDirection.IsEnabled=TargetReplace.IsEnabled=false;
        TargetProgress.Value=0;TargetProgress.Visibility=Visibility.Visible;
        TargetStatus.Text="准备分析中性代理…";TargetWarning.Text="";
        int direction=TargetStepDirection;
        var mode=SelectedTargetMode;
        bool replace=TargetReplace.IsChecked==true;
        try
        {
            void Report(int done,int count,int i)
            {
                if(done!=1&&done!=count&&done%5!=0)return;
                DispatcherQueue.TryEnqueue(()=>{
                    if(!ReferenceEquals(s.Job,job)||!ReferenceEquals(tracking,s))return;
                    TargetStatus.Text=(mode==TargetMode.Wide&&done<=100?"估算镜头畸变 · ":"")+$"分析第 {i+1} 帧   ·   {done} / {count}";
                    TargetProgress.Value=100d*done/count;
                });
            }
            var track=await Task.Run(()=>TargetTrack.Analyze(s.Clip,s.Reference,box,s.Anchor,
                s.Original,s.Recipe.Smooth,direction,replace,Report,ct,mode),ct);
            if(!ReferenceEquals(tracking,s)||ct.IsCancellationRequested)return;
            s.Motion=track.Compose(s.Fixes);
            s.Result=track;
            s.First=track.First;s.Last=track.Last;
            RefreshQuality(s);QualityPanel.Visibility=Visibility.Visible;
            TargetOptions.Visibility=Visibility.Collapsed;TargetReview.Visibility=Visibility.Visible;
            TargetScrub.Minimum=track.First;TargetScrub.Maximum=track.Last;
            TargetScrub.IsEnabled=true;ReviewNotice(s,false);
            DrawTarget();
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex){if(ReferenceEquals(tracking,s))TargetWarning.Text=ex.Message;}
        finally
        {
            s.Job=null;
            if(ReferenceEquals(tracking,s))
            {
                TargetProgress.Visibility=Visibility.Collapsed;
                TargetRun.IsEnabled=TargetModeChoice.IsEnabled=TargetDirection.IsEnabled=TargetReplace.IsEnabled=true;
                SyncTargetOptions();
                if(s.Result!=null)DrawTarget();
            }
        }
    }

    void ApplyTarget(TrackingSession s)
    {
        if(s.Job!=null||s.Motion is not {} motion||s.Result==null||!ReferenceEquals(s,tracking)||s.Showing<0)return;
        if(!inTime||!ReferenceEquals(clip,s.Clip)||!ReferenceEquals(keys,s.Recipe)||frameIndex!=s.Entry||
            LocalGrade?.Id!=s.Member.Id){CloseTarget();TimeMessage("编辑状态已变化，跟踪结果未写入");return;}
        try
        {
            var data=TrackingArchive.Capture(s.Result,s.Fixes,s.Quality,s.First,s.Last,s.Showing,s.Clip.Count,s.Clip.Id);
            motion=motion with{Review=new SavedTracking(data,motion)};
        }
        catch(InvalidDataException ex){TargetWarning.Text=ex.Message;return;}
        var grades=AllGrades.Select(t=>(s.Member.Group==null?t.Id==s.Member.Id:t.Group==s.Group)?
            t with{Group=s.Group,Motion=motion}:t).ToArray();
        if(!GradeTrack.Valid(grades,s.Clip.Count)){TargetWarning.Text="组关键帧无效，保留原蒙版";return;}
        var next=keys.WithGrades(grades);
        RememberTimeMask("跟踪目标 · "+s.Group);
        keys=next;
        timeWarpGroup=s.Group;TimeWarp.IsChecked=TimeDots.IsChecked=MotionPathToggle.IsChecked=true;
        compareLight=overlayTime=false;
        frameIndex=s.Showing;
        CloseTarget();TimeEdited();
        TimeMessage($"已保留第 {s.Result.First+1} 至 {s.Result.Last+1} 帧的跟踪记录。"+SaveReviewHint);
    }

    void TargetStep(object sender,RoutedEventArgs e)=>TargetScrub.Value+=ReferenceEquals(sender,TargetNext)?1:-1;
    void TargetSeek(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(tracking is not {Result:not null,Job:null} s)return;
        targetSeekTask=ShowTarget(s,(int)Math.Round(e.NewValue));
    }

    async Task ShowTarget(TrackingSession s,int index)
    {
        if(s.Result is not {} path||index<path.First||index>path.Last)return;
        s.Seek?.Cancel();s.Pointer=null;TargetCanvas.ReleasePointerCaptures();
        using var seek=new CancellationTokenSource();
        s.Seek=seek;
        var ct=seek.Token;
        s.Showing=-1;TargetRun.IsEnabled=false;
        TargetWarning.Text="";TargetOrdinal.Text="读取中…";DrawTarget();
        try
        {
            var frame=index==s.Anchor?s.Reference:await Task.Run(()=>s.Clip.Read(index,1280,ct),ct);
            if(ct.IsCancellationRequested||!ReferenceEquals(tracking,s))return;
            TargetImage.Source=frame.ToImage();s.Showing=index;
            TargetTitle.Text=$"{s.Clip.Centers[index]}   ·   跟踪复核";
            TargetOrdinal.Text=$"第 {index+1} 帧";
            TargetRun.IsEnabled=true;
            DrawTarget();
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex){if(!ct.IsCancellationRequested)TargetWarning.Text=ex.Message;}
        finally{if(ReferenceEquals(s.Seek,seek))s.Seek=null;}
    }
}
