using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    ReviewSection[] sections=[];
    bool changingSection;
    int resumeSection=-1;
    int failedSection=-1;
    CancellationTokenSource? sectionStop;
    bool PlayingSection=>sectionStop!=null;
    Task sectionTask=Task.CompletedTask;
    void LoadSections()
    {
        StopSection();
        sections=surveyReview==null?[]:ReviewSection.Build(surveyReview);
        changingSection=true;
        try
        {
            EventSection.ItemsSource=sections.Select((s,k)=>$"{k+1} / {sections.Length}   ·   "+
                (s.First+1==s.End?$"第 {s.End} 帧":$"第 {s.First+1}–{s.End} 帧   ·   {s.End-s.First} 张")).ToArray();
            EventSection.SelectedIndex=sections.Length==0?-1:0;
            EventBar.Visibility=surveyReview==null?Visibility.Collapsed:Visibility.Visible;
        }
        finally{changingSection=false;}
    }

    void TrackSection(int index)
    {
        if(sections.Length==0)return;
        int left=0,right=sections.Length-1;
        while(left<right)
        {
            int mid=(left+right)/2;
            if(sections[mid].End<=index)left=mid+1;else right=mid;
        }
        if(left>0&&index-sections[left-1].End+1<sections[left].First-index)left--;
        changingSection=true;
        try{EventSection.SelectedIndex=left;}
        finally{changingSection=false;}
    }
    void UpdateSectionControls(bool ready)
    {
        bool any=ready&&sections.Length>0;
        EventPrev.IsEnabled=EventNext.IsEnabled=any&&sections.Length>1;
        EventSection.IsEnabled=EventRate.IsEnabled=EventLoop.IsEnabled=any;
        EventPlay.IsEnabled=PlayingSection||any;
        EventPlay.Content=PlayingSection?"暂停":resumeSection<0?"播放区间":"继续播放";
    }
    void SectionMove(object sender,RoutedEventArgs e)
    {
        if(sections.Length==0||SurveyBusy)return;
        int k=EventSection.SelectedIndex+(ReferenceEquals(sender,EventPrev)?-1:1);
        EventSection.SelectedIndex=(k+sections.Length)%sections.Length;
    }
    void SectionChanged(object sender,SelectionChangedEventArgs e)
    {
        int k=EventSection.SelectedIndex;
        if(changingSection||k<0||k>=sections.Length||surveyReview==null||SurveyBusy||!surveyOpen)return;
        var s=sections[k];
        SelectSurvey(surveyReview.At(s.First));
        SurveyStatus.Text=$"第 {s.First+1}–{s.End} 帧    ·    含前后参照，播放第 {s.PlayFirst+1}–{s.PlayEnd} 帧。抽检断点不会跨段播放。";
    }
    void StopSection(bool reset=true)
    {
        if(reset)resumeSection=failedSection=-1;
        var stop=sectionStop;
        sectionStop=null;
        stop?.Cancel();
    }
    void SectionPlay(object sender,RoutedEventArgs e)
    {
        if(PlayingSection)
        {
            StopSection(false);
            if(surveyPhoto==null&&surveySelected is {} last)RequestSurveyPhoto(last,false);
            UpdateSurveyButtons();
            SurveyStatus.Text="已暂停，可在当前画面分类、放大或对照。";
            return;
        }
        int k=EventSection.SelectedIndex;
        if(!surveyOpen||closed||SurveyBusy||surveyReview==null||k<0||k>=sections.Length)return;
        var s=sections[k];
        int start=s.Includes(resumeSection)?resumeSection:s.PlayFirst;
        failedSection=-1;
        if(surveyPhoto==null||surveyDetail||comparingSurvey)
        {
            ClearSurveyPhoto();
            SurveyEmpty.Text="正在读取区间预览…";SurveySource.Text="";
        }
        else surveyRead.Cancel();
        SurveyStatus.Text=$"播放第 {s.PlayFirst+1}–{s.PlayEnd} 帧，含前后参照。按空格可暂停，慢盘读取时逐帧等候。";
        sectionStop=new();
        UpdateSurveyButtons();
        sectionTask=PlaySection(surveyReview,s,start,sectionStop);
    }
    async Task PlaySection(SurveyReview review,ReviewSection section,int index,CancellationTokenSource stop)
    {
        var ct=stop.Token;
        bool Active()=>sectionStop==stop&&!ct.IsCancellationRequested&&surveyOpen&&!closed&&surveyReview==review;
        // Cache only this playback. A long run streams at bounded memory cost.
        Dictionary<int,Frame> frames=[];
        long bytes=0;
        var clock=new Stopwatch();
        try
        {
            await Task.Yield();
            while(Active())
            {
                var point=review.At(index);
                var input=point.Record.Input;
                if(!frames.TryGetValue(index,out var f))
                {
                    await surveyGate.WaitAsync(ct);
                    try
                    {
                        f=await Task.Run(async ()=>
                        {
                            using var hold=Landscape.Lock(input);
                            return point.Sample.Source=="NEF 14 位"?await MeteorScan.Preview(input,8280,5512,ct):
                                Reader.Preview(input.Path,1440,ct);
                        },ct);
                    }
                    finally{surveyGate.Release();}
                    if(!Active())return;
                    if(bytes+f.Bgra.Length<=112_000_000)
                    {
                        frames.Add(index,f);bytes+=f.Bgra.Length;
                    }
                }
                int delay=EventRate.SelectedIndex switch{0=>1000,2=>167,3=>83,_=>333};
                if(clock.IsRunning&&clock.ElapsedMilliseconds<delay)
                    await Task.Delay(Math.Max(1,delay-(int)clock.ElapsedMilliseconds),ct);
                if(!Active())return;
                // Commit the image, selected row and cursor together. Never
                // schedule a debounced full-resolution read during playback.
                surveyPhoto=f;SurveyPhoto.Source=null;SurveyEmpty.Text="";
                SelectSurvey(point,true);
                ArrangeSurveyPhoto();
                SurveySource.Text=(section.Contains(index)?"区间":"参照")+$"   ·   {point.Name}   ·   {index-section.PlayFirst+1}/{section.PlayEnd-section.PlayFirst}";
                clock.Restart();
                if(++index==section.PlayEnd)
                {
                    if(EventLoop.IsChecked!=true)
                    {
                        resumeSection=-1;
                        SurveyStatus.Text="本段已播完，可再播一次或选择下一段。";
                        break;
                    }
                    index=section.PlayFirst;
                }
                resumeSection=index;
            }
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(Active())
            {
                resumeSection=index;failedSection=EventSection.SelectedIndex;
                if(surveyPhoto==null&&surveySelected is {} last)RequestSurveyPhoto(last,false);
                SurveyStatus.Text=$"第 {index+1} 帧未读到，可重试或选择段内另一张继续播放。{ex.Message}";
            }
        }
        finally
        {
            if(sectionStop==stop)
            {
                sectionStop=null;
                if(surveyOpen&&!closed)UpdateSurveyButtons();
            }
            stop.Dispose();
        }
    }
}
