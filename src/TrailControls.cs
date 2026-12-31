using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool settingClass;
    void ReviewSideResize(object sender,SizeChangedEventArgs e)
    {
        bool small=e.NewSize.Height<620;
        ReviewSide.RowSpacing=small?4:9;
        SurveyStats.Visibility=small?Visibility.Collapsed:Visibility.Visible;
        SurveyWhy.Visibility=e.NewSize.Height<500?Visibility.Collapsed:Visibility.Visible;
        ReviewHeading.Text=small?"复查清单  ⓘ":"复查清单";
        ToolTipService.SetToolTip(ReviewHeading,SurveyStats.Text);
    }
    void UpdateTrailControls(bool loaded)
    {
        var r=surveyReview;var point=surveySelected;
        bool selected=r!=null&&point!=null;
        int i=point?.Index??-1;
        var primary=selected?r!.FocusLine(i,FocusKind):null;
        var g=selected?(primary==null||primary==r!.Primary(i)?r!.Guess(i):r!.GuessLine(primary)):null;
        TrailReport.IsEnabled=loaded;
        TrailGroup.IsEnabled=loaded&&g?.Count>1&&r!.Human(i)!=TrailKind.None&&
            !Enumerable.Range(g.First,g.Count).Any(j=>r.Event(j).Additional!=null);
        TrailLabel.IsEnabled=loaded&&!point!.Has(SurveyFlag.Failed);
        settingClass=true;
        try{TrailLabel.SelectedIndex=selected?(int)r!.Human(i):0;}
        finally{settingClass=false;}
        var samples=selected?r!.SampleInfo(i):"";
        TrailTitle.Visibility=TrailWhy.Visibility=g==null||g.Kind==TrailKind.None&&samples.Length==0?Visibility.Collapsed:Visibility.Visible;
        if(g==null)return;
        if(SurveyStats.Visibility==Visibility.Collapsed)ToolTipService.SetToolTip(ReviewHeading,SurveyStats.Text);
        ToolTipService.SetToolTip(SurveyLabel,SurveyWhy.Text);
        string outcome=r!.FalseAlarm(i)?"    ·    已判误报":r.Missed(i)?"    ·    人工补记":"";
        TrailTitle.Text=SurveyReview.Prediction(g)+(g.Count>1?$"    ·    第 {g.First+1}–{g.End} 帧":"")+outcome;
        TrailWhy.Text=samples.Length==0?g.Reason:samples+(g.Kind==TrailKind.None?"":"\n"+g.Reason);
        var t=r.Measurement(i,primary);
        ToolTipService.SetToolTip(TrailWhy,t==null?g.Reason:
            $"预览线长 {t.Length} px    ·    峰值 {t.Peak}    ·    覆盖 {t.Coverage}%\n"+
            $"端部亮度 {t.Edge}%    ·    闪点 {t.Flashes}    ·    邻帧延伸 {t.Extension}%");
    }
    void TrailLabelChanged(object sender,SelectionChangedEventArgs e)
    {
        if(settingClass||TrailLabel.SelectedIndex<0||!surveyOpen||SurveyBusy||PlayingSection||
            surveyReview is not {} r||surveySelected is not {} point)return;
        MarkTrail(r,point,(TrailKind)TrailLabel.SelectedIndex,false);
    }
    void MarkTrail(SurveyReview r,SurveyPoint point,TrailKind kind,bool track)
    {
        try
        {
            int i=point.Index;
            r.Classify(i,kind,track);
            RefreshDecision(r,i,point);
            var g=r.Guess(i);
            string range=track?$"第 {g.First+1}–{g.End} 帧":$"第 {i+1} 帧";
            SurveyStatus.Text=$"{range}    ·    人工分类  {SurveyReview.KindName(kind)}    ·    自动判断和事件保护保留。请保存巡检以便下次继续。";
        }
        catch(Exception ex)
        {
            UpdateSurveyButtons();
            SurveyStatus.Text=ex.Message+" 请先还原与此分类冲突的跳过或替换。";
        }
    }
    async void TrailGroupClick(object sender,RoutedEventArgs e)
    {
        if(SurveyBusy||PlayingSection||surveyReview is not {} r||surveySelected is not {} p)return;
        var g=r.Guess(p.Index);var kind=r.Human(p.Index);
        if(g.Count<2||kind==TrailKind.None)return;
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="将人工分类应用到同一条轨迹？",
            Content=$"第 {g.First+1}–{g.End} 帧共 {g.Count} 帧将标为「{SurveyReview.KindName(kind)}」。原有人工分类会被覆盖，可一次撤销。其余异常和保护保持不变。",
            PrimaryButtonText="应用整轨",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        if(await dialog.ShowAsync()==ContentDialogResult.Primary&&surveyOpen&&!closed&&!PlayingSection&&!SurveyBusy&&
            ReferenceEquals(r,surveyReview)&&p==surveySelected)MarkTrail(r,p,kind,true);
    }
    async void TrailReportClick(object sender,RoutedEventArgs e)
    {
        if(SurveyBusy||PlayingSection||surveyReview is not {} r)return;
        var audit=r.Audit();
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="流星误报分析",Content=audit.Summary(),
            PrimaryButtonText="导出逐帧 CSV…",CloseButtonText="关闭",DefaultButton=ContentDialogButton.Close};
        if(audit.FalseAlarm>0)dialog.SecondaryButtonText="查看误报";
        var action=await dialog.ShowAsync();
        if(!surveyOpen||closed||r!=surveyReview||SurveyBusy||PlayingSection)return;
        if(action==ContentDialogResult.Secondary){SurveyFilter.SelectedIndex=22;return;}
        if(action!=ContentDialogResult.Primary)return;
        await ReviewOperation(async ct=>
        {
            if(await TimeFolder() is not string folder)return;
            var path=await Task.Run(()=>TrailReportFile.Save(folder,r,ct),ct);
            if(!ct.IsCancellationRequested)SurveyStatus.Text="已导出本次巡检全部受检帧的分类明细    "+path;
        });
    }
    void EventOutlineClick(object sender,RoutedEventArgs e)=>ArrangeSurveyPhoto();
    void DrawTrailLocator(Rect box,SurveyPoint point)
    {
        if(EventOutline.IsChecked!=true||surveyReview==null)return;
        var focus=surveyReview.FocusLine(point.Index,FocusKind);
        foreach(var line in surveyReview.Event(point.Index).Lines())
            DrawLineLocation(box,line,(surveyReview.GuessLine(line).Kind==TrailKind.Meteor?Gold:reviewBlue),focus==line ? .95 : .61);
        foreach(var stroke in surveyReview.SampleAt(point.Index)?.Strokes??[])DrawLineLocation(box,stroke.Line,reviewGreen,.88);
    }
    void DrawLineLocation(Rect box,MeteorTrail line,Microsoft.UI.Xaml.Media.SolidColorBrush color,double opacity)
    {
        // Draw parallel guide rails outside the streak, keeping its core visible.
        double x=box.X+box.Width*line.X1,y=box.Y+box.Height*line.Y1;
        double dx=box.Width*(line.X2-line.X1),dy=box.Height*(line.Y2-line.Y1);
        double length=Math.Sqrt(dx*dx+dy*dy);
        if(length<1)return;
        foreach(int sign in new[]{-1,1})
        {
            double u=-dy/length*sign*5,v=dx/length*sign*5;
            SurveyZones.Children.Add(new Line{X1=x+u,Y1=y+v,X2=x+dx+u,Y2=y+dy+v,
                Stroke=color,Opacity=opacity,StrokeThickness=1});
        }
    }
}
