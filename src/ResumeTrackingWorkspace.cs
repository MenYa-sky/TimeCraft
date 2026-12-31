using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    string SaveReviewHint=>BoundSource==null?"请保存关键帧，或加入剪辑并保存工程。":
        "请点「更新剪辑」并保存工程，或单独保存关键帧。";

    void ReviewNotice(TrackingSession s,bool resumed)
    {
        bool changed=resumed&&s.Member.Motion is {Review:{} record} current&&!current.Same(record.BeforeEdits);
        ReviewSource.Visibility=resumed||s.Member.Motion?.Review!=null?Visibility.Visible:Visibility.Collapsed;
        ReviewSource.Foreground=changed?Gold:Brush(118,208,194);
        ReviewSource.Text=changed?"组动画曾单独修改。这里显示原跟踪，应用会替换后续组键和缓动，取消保留现状。":
            resumed?$"已恢复跟踪记录  ·  参考帧 {s.Anchor+1}":"应用新跟踪将替换本组的上一份复核记录。";
        ReviewSaveHint.Visibility=Visibility.Visible;
        ReviewSaveHint.Text="应用后"+SaveReviewHint;
        TargetRun.Content=changed?"应用跟踪并替换后续组键":resumed?"应用复核修改":"应用并保留跟踪记录";
    }

    async void ResumeTrackingClick(object sender,RoutedEventArgs e)=>await ResumeReview();

    async Task ResumeReview()
    {
        if(tracking!=null||LocalGrade?.Motion is not {Review:{BeforeEdits:{} applied} saved})return;
        BeginTargetClick(this,new());
        if(tracking is not {} initial)return;
        using var job=new CancellationTokenSource();
        initial.Job=job;
        var ct=job.Token;
        TargetOptions.Visibility=Visibility.Collapsed;
        TargetRun.IsEnabled=false;
        TargetStatus.Text="正在恢复跟踪记录…";
        try
        {
            var clip=initial.Clip;
            var restored=await Task.Run(()=>saved.Data.Restore(applied,clip.Count,clip.Id),ct);
            ct.ThrowIfCancellationRequested();
            var track=restored.Track;
            // Only the reference and last inspected preview are needed. The
            // original matching and the confidence series travel with the recipe.
            var reference=track.Anchor==initial.Entry?initial.Reference:
                await Task.Run(()=>clip.Read(track.Anchor,1280,ct),ct);
            ct.ThrowIfCancellationRequested();
            var shown=restored.Showing==track.Anchor?reference:restored.Showing==initial.Entry?initial.Reference:
                await Task.Run(()=>clip.Read(restored.Showing,1280,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(tracking,initial))return;
            if(reference.Width!=track.Width||reference.Height!=track.Height||
                shown.Width!=track.Width||shown.Height!=track.Height)
                throw new InvalidDataException("预览尺寸与跟踪记录不一致，请检查序列");
            var s=new TrackingSession(clip,initial.Recipe,initial.Member,initial.Original,reference,track.Anchor,initial.Group)
            {
                Entry=initial.Entry,Showing=restored.Showing,Box=track.Box,Result=track,Motion=applied,
                First=restored.First,Last=restored.Last,Fixes=restored.Fixes
            };
            TargetModeChoice.SelectedIndex=(int)track.Mode;
            TargetScrub.Minimum=track.First;TargetScrub.Maximum=track.Last;TargetScrub.Value=s.Showing;
            TargetImage.Source=shown.ToImage();
            TargetTitle.Text=$"{clip.Centers[s.Showing]}   ·   跟踪复核";
            TargetOrdinal.Text=$"第 {s.Showing+1} 帧";
            RefreshQuality(s,restored.Quality);
            ReviewNotice(s,true);
            tracking=s;
            TargetReview.Visibility=QualityPanel.Visibility=Visibility.Visible;
            TargetScrub.IsEnabled=TargetRun.IsEnabled=true;
            DrawTarget();
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(!ct.IsCancellationRequested)
            {
                CloseTarget();
                TimeMessage("无法恢复跟踪记录，原组动画未更改。"+ex.Message);
            }
        }
        finally{initial.Job=null;}
    }
}
