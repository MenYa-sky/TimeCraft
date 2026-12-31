using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static readonly SolidColorBrush SurveyRed=Brush(247,132,115);
    TrailKind FocusKind=>SurveyFilter.SelectedIndex switch{16=>TrailKind.Meteor,17=>TrailKind.Aircraft,
        18=>TrailKind.Satellite,19=>TrailKind.Unsure,_=>TrailKind.None};
    string TrailRow(SurveyPoint p)
    {
        if(surveyReview is not {} r)return p.Status;
        string auto=r.Guess(p.Index).Kind==TrailKind.None?ReviewLabel(p):r.Prediction(p.Index);
        if(r.Event(p.Index).Additional!=null)
            auto=string.Join(" / ",r.Event(p.Index).Lines().Select(t=>r.GuessLine(t).Kind).Distinct()
                .OrderBy(k=>k==FocusKind?0:1).Select(k=>k==TrailKind.Unsure?"待判定":SurveyReview.KindName(k)+"候选"));
        return r.Human(p.Index)==TrailKind.None?auto:auto+" → "+SurveyReview.KindName(r.Human(p.Index));
    }
    const string SurveyGuidance="点击定位    ·    蓝色保护    红色异常或处理    黄色待复查";
    void PublishSurvey(SurveyPoint[] points,SurveyReview? review=null,int? selected=null)
    {
        surveyReview=review??new SurveyReview(points,points.Select(p=>new SurveyEvent(p.Index,SurveyRisk.Unknown)).ToArray());
        surveyPoints=points;
        LoadSections();
        int Count(SurveyFlag flag)=>points.Count(p=>p.Has(flag));
        int marked=points.Count(ReviewTagged),alerts=Count(SurveyPoint.Alerts);
        int few=Count(SurveyFlag.Few),failed=Count(SurveyFlag.Failed),other=Count(SurveyFlag.NoReference);
        SurveyStats.Text=$"已检查 {points.Length} 帧   ·   疑似异常 {alerts} 帧\n"+
            $"失焦 {Count(SurveyFlag.Focus)}    拖线 {Count(SurveyFlag.Trail)}    噪声 {Count(SurveyFlag.Noise)}    背景变化 {Count(SurveyFlag.Background)}\n"+
            $"星点不足 {few}    参考不足 {other}    失败 {failed}\n"+
            $"亮线候选 {surveyReview.Events.Count(s=>s.Risk.HasFlag(SurveyRisk.Line))}    短时增亮 {surveyReview.Events.Count(s=>s.Risk.HasFlag(SurveyRisk.Pulse))}";
        SurveyTrend.Text=$"星点质量变化    ·    取样带 {surveyUpper}% / {surveyLower}%    ·    {points.Length} 帧";
        SurveyCaption.Text=$"{surveyData!.Title}    ·    {points[0].Name} 至 {points[^1].Name}";
        SurveyStatus.Text=$"{surveyData!.Title}    ·    {string.Join("、",points.Select(p=>p.Sample.Source).Distinct())}   ·   读数取各区域中位数。背景波动也可能来自云、光照或曝光变化。";
        SurveyTip.Text=SurveyGuidance;
        SurveyAxisStart.Text=$"第 {points[0].Index+1} 帧";
        SurveyAxisEnd.Text=$"第 {points[^1].Index+1} 帧";
        surveySync=true;
        try
        {
            SurveyFilter.ItemsSource=new[]{$"所有标记    {marked}",$"疑似失焦    {Count(SurveyFlag.Focus)}",
                $"疑似拖线    {Count(SurveyFlag.Trail)}",$"噪声升高    {Count(SurveyFlag.Noise)}","星点不足 / 参考不足",
                $"读取失败    {failed}","全部受检帧 · 按帧号","星点最宽优先","拉长最明显优先","背景波动最高优先",
                $"背景变化    {Count(SurveyFlag.Background)}","亮线候选","短时光照与背景变化","受保护的帧","已人工复核","跳过与替换",
                "流星候选","飞机候选","卫星候选","待判定","流星候选 · 尚未标注","已人工分类","流星误报","人工补记流星","人工确认的流星","人工存疑",
                "同帧多条亮线","人工盲审 · 流星分歧","助手看图 · 流星分歧","助手看图 · 流星可能","盲审存疑","已手画轨迹"};
            SurveyFilter.SelectedIndex=marked==0?6:0;
        }
        finally{surveySync=false;}
        DrawSurveyGraph();DrawSurveyMarks();FilterSurvey();
        SelectSurvey(points.FirstOrDefault(p=>p.Index==selected)??points.FirstOrDefault(p=>p.Has(SurveyPoint.Alerts))??
            points.FirstOrDefault(ReviewTagged)??points.MinBy(p=>Math.Abs(p.Index-(SurveyLinked?frameIndex:0)))!);
    }
    void SurveyRefilter(object sender,SelectionChangedEventArgs e)
    {
        if(surveySync||surveyPoints.Length==0||SurveyFilter.SelectedIndex<0)return;
        FilterSurvey();
        if(surveyMatches.Length>0)SelectSurvey(surveyMatches[0]);
    }
    void FilterSurvey()
    {
        var items=surveyPoints;
        int filter=SurveyFilter.SelectedIndex;
        IEnumerable<SurveyPoint> matches=filter switch
        {
            0=>items.Where(ReviewTagged),1=>items.Where(p=>p.Has(SurveyFlag.Focus)),2=>items.Where(p=>p.Has(SurveyFlag.Trail)),
            3=>items.Where(p=>p.Has(SurveyFlag.Noise)),4=>items.Where(p=>p.Has(SurveyFlag.Few|SurveyFlag.NoReference)),
            5=>items.Where(p=>p.Has(SurveyFlag.Failed)),7=>items.Where(p=>p.Minor>0).OrderByDescending(p=>p.Minor),
            8=>items.Where(p=>p.Stretch>0).OrderByDescending(p=>p.Stretch),9=>items.Where(p=>p.Noise>0).OrderByDescending(p=>p.Noise),
            10=>items.Where(p=>p.Has(SurveyFlag.Background)),
            11=>items.Where(p=>surveyReview!.Event(p.Index).Risk.HasFlag(SurveyRisk.Line)),
            12=>items.Where(p=>p.Has(SurveyFlag.Background)||surveyReview!.Event(p.Index).Risk.HasFlag(SurveyRisk.Pulse)),
            13=>items.Where(p=>surveyReview!.Locked(p.Index)),
            14=>items.Where(p=>surveyReview!.Decision(p.Index)!=SurveyDecision.Pending||surveyReview.Human(p.Index)!=TrailKind.None),
            15=>items.Where(p=>surveyReview!.Decision(p.Index) is SurveyDecision.Skip or SurveyDecision.Replace),
            16=>items.Where(p=>surveyReview!.HasKind(p.Index,TrailKind.Meteor)),
            17=>items.Where(p=>surveyReview!.HasKind(p.Index,TrailKind.Aircraft)),
            18=>items.Where(p=>surveyReview!.HasKind(p.Index,TrailKind.Satellite)),
            19=>items.Where(p=>surveyReview!.HasKind(p.Index,TrailKind.Unsure)),
            20=>items.Where(p=>surveyReview!.Guess(p.Index).Kind==TrailKind.Meteor&&surveyReview.Human(p.Index)==TrailKind.None),
            21=>items.Where(p=>surveyReview!.Human(p.Index)!=TrailKind.None),
            22=>items.Where(p=>surveyReview!.FalseAlarm(p.Index)),
            23=>items.Where(p=>surveyReview!.Missed(p.Index)),
            24=>items.Where(p=>surveyReview!.Human(p.Index)==TrailKind.Meteor),
            25=>items.Where(p=>surveyReview!.Human(p.Index)==TrailKind.Unsure),
            26=>items.Where(p=>surveyReview!.Event(p.Index).Additional!=null),
            27=>items.Where(p=>surveyReview!.BlindMismatch(p.Index,BlindOrigin.Reviewer)),
            28=>items.Where(p=>surveyReview!.BlindMismatch(p.Index,BlindOrigin.Assistant)),
            29=>items.Where(p=>surveyReview!.SampleAt(p.Index,BlindOrigin.Assistant)?.Kind==TrailKind.Meteor),
            30=>items.Where(p=>surveyReview!.SampleAt(p.Index)?.Kind==TrailKind.Unsure||
                surveyReview!.SampleAt(p.Index,BlindOrigin.Assistant)?.Kind==TrailKind.Unsure),
            31=>items.Where(p=>surveyReview!.SampleAt(p.Index)?.Strokes.Length>0),
            _=>items
        };
        surveyMatches=matches.ToArray();
        string Row(SurveyPoint p)
        {
            string text=filter switch{7=>$"{p.Minor:F3} px",8=>$"{p.Stretch:F2}×",9=>$"{p.Noise:F2}",
                >=27=>surveyReview!.SampleInfo(p.Index),11 or >=16=>TrailRow(p),0 when surveyReview!.Event(p.Index).Trail!=null=>TrailRow(p),_=>ReviewLabel(p)};
            return $"{p.Index+1}    {p.Name}    {text}";
        }
        surveySync=true;
        try{SurveyList.ItemsSource=surveyMatches.Select(Row).ToArray();}
        finally{surveySync=false;}
        SurveyListHint.Text=surveyMatches.Length==0?"此类没有结果，可切换筛选条件":$"共 {surveyMatches.Length} 帧    ·    选择一行查看照片";
        SurveyPriorMark.Content=filter<6||filter>=10?"上一个标记":"上一项";
        SurveyAfterMark.Content=filter<6||filter>=10?"下一个标记":"下一项";
        SurveyPriorMark.IsEnabled=SurveyAfterMark.IsEnabled=surveyMatches.Length>0;
    }
    void SurveyChoose(object sender,SelectionChangedEventArgs e)
    {
        int index=SurveyList.SelectedIndex;
        if(!surveySync&&index>=0&&index<surveyMatches.Length)SelectSurvey(surveyMatches[index]);
    }
    void SurveyMove(object sender,RoutedEventArgs e)
    {
        if(surveySelected is not {} selected)return;
        bool next=ReferenceEquals(sender,SurveyNext)||ReferenceEquals(sender,SurveyAfterMark);
        bool frames=ReferenceEquals(sender,SurveyNext)||ReferenceEquals(sender,SurveyBack);
        var list=frames?surveyPoints:surveyMatches;
        if(list.Length==0)return;
        int current=Array.IndexOf(list,selected);
        if(current<0&&SurveyFilter.SelectedIndex is <7 or >=10)
        {
            SelectSurvey(next?list.FirstOrDefault(p=>p.Index>selected.Index,list[0]):list.LastOrDefault(p=>p.Index<selected.Index,list[^1]));
            return;
        }
        int index=current<0?(next?0:list.Length-1):(current+(next?1:-1)+list.Length)%list.Length;
        SelectSurvey(list[index]);
    }
    void SelectSurvey(SurveyPoint point,bool playback=false)
    {
        if(!playback)
        {
            int failed=failedSection;
            StopSection();TrackSection(point.Index);
            if(failed>=0&&failed==EventSection.SelectedIndex&&sections[failed].Includes(point.Index))
            {
                failedSection=failed;resumeSection=point.Index;
                SurveyStatus.Text=$"已选择从第 {point.Index+1} 帧继续回看，原片及处理决定不变。";
            }
        }
        surveySelected=point;
        surveySync=true;
        try
        {
            int i=Array.IndexOf(surveyMatches,point);
            SurveyList.SelectedIndex=i;
            if(i>=0&&surveyOpen)SurveyList.ScrollIntoView(SurveyList.Items[i]);
        }
        finally{surveySync=false;}
        var sample=point.Sample;
        SurveyName.Text=$"第 {point.Index+1} 帧     {point.Name}";
        SurveyLabel.Text=ReviewLabel(point);
        SurveyLabel.Foreground=ReviewColor(point);
        static string Change(double value,double usual)=>value>0&&usual>0?$"{value/usual-1:+0.0%;-0.0%;0.0%}":"—";
        string evidence=string.Join("   ",new[]{point.Has(SurveyFlag.Focus)?$"{point.Wider} 区变宽":null,
            point.Has(SurveyFlag.Trail)?$"{point.Longer} 区同向拉长":null,point.Has(SurveyFlag.Noise)?$"{point.Noisier} 区波动升高":null}.Where(s=>s!=null));
        SurveyWhy.Text=sample.Error??$"{sample.Source}   ·   选取 {sample.Count} 颗星\n"+
            $"相对邻帧    星宽 {Change(point.Minor,point.UsualMinor)}   拉长 {Change(point.Stretch,point.UsualStretch)}\n"+
            $"背景波动 {Change(point.Noise,point.UsualNoise)}    电平 {Change(point.Sky,point.UsualSky)}"+
            (point.Has(SurveyFlag.Background)?$"\n{point.Brighter} 区同步变亮，建议核对光照":"")+(evidence==""?"":"\n"+evidence);
        UpdateSurveyButtons();DrawSurveyCursor();
        if(surveyOpen&&!playback)
        {
            if(comparingSurvey)StartComparison(point);
            else if(!reviewRefreshing)RequestSurveyPhoto(point,false);
        }
    }
    async void SurveyJump(object sender,RoutedEventArgs e)=>await LocateSurvey();
    async Task LocateSurvey()
    {
        if(PlayingSection||!SurveyLinked||timeBusy||timeProxy!=null||!inTime||surveySelected is not {} point)return;
        var owner=clip;
        HideSurvey();SeekTime(point.Index);
        await timeSeekTask;
        if(ReferenceEquals(clip,owner)&&timeLoaded==point.Index&&frameIndex==point.Index&&inTime&&!closed)
            TimeMessage($"画质巡检   ·   {point.Name}   ·   {ReviewLabel(point)}");
    }

    static void SurveyLine(Canvas area,double x,double y,double w,double h,SolidColorBrush color)
    {
        var rect=new Rectangle{Width=w,Height=h,Fill=color,IsHitTestVisible=false};
        Canvas.SetLeft(rect,x);Canvas.SetTop(rect,y);area.Children.Add(rect);
    }
    void SurveyMarksResize(object sender,SizeChangedEventArgs e)=>DrawSurveyMarks();
    void DrawSurveyMarks()
    {
        var area=TimeSurveyMarks;
        area.Children.Clear();
        if(!SurveyLinked||area.ActualWidth<=20)return;
        foreach(var p in surveyPoints.Where(ReviewTagged))
            SurveyLine(area,9+(area.ActualWidth-20)*p.Index/Math.Max(1,clip!.Count-1),0,3,4,ReviewColor(p));
    }
    void SurveyResize(object sender,SizeChangedEventArgs e)
    {
        if(!surveyOpen)return;
        if(ReferenceEquals(sender,SurveyLines))DrawSurveyGraph();else ArrangeSurveyPhoto();
    }
    double SurveyX(SurveyPoint p)=>surveyPoints.Length<2?SurveyLines.ActualWidth/2:
        2+(SurveyLines.ActualWidth-4)*(p.Index-surveyPoints[0].Index)/(surveyPoints[^1].Index-surveyPoints[0].Index);
    SurveyPoint AtSurveyX(double x)=>surveyPoints.MinBy(p=>Math.Abs(SurveyX(p)-x))!;
    void SurveySeek(object sender,PointerRoutedEventArgs e)
    {
        var position=e.GetCurrentPoint(SurveyLines);
        if(surveyPoints.Length==0||!position.Properties.IsLeftButtonPressed)return;
        SelectSurvey(AtSurveyX(position.Position.X));e.Handled=true;
    }
    void SurveyHover(object sender,PointerRoutedEventArgs e)
    {
        if(surveyPoints.Length==0)return;
        var p=AtSurveyX(e.GetCurrentPoint(SurveyLines).Position.X);
        SurveyTip.Text=$"第 {p.Index+1} 帧    {p.Name}    ·    {ReviewLabel(p)}";
    }
    void SurveyHoverExit(object sender,PointerRoutedEventArgs e)=>SurveyTip.Text=surveyPoints.Length>0?SurveyGuidance:"";
    static readonly string[] SurveyKeys=["星宽","长轴","长短轴比","背景波动"];
    readonly SolidColorBrush[] surveyColors=[Brush(126,200,242),Brush(125,212,187),Brush(190,167,244),Gold];
    static double SurveyValue(SurveyPoint p,int i)=>i switch{0=>p.Minor,1=>p.Major,2=>p.Stretch,_=>p.Noise};
    void DrawSurveyCursor()
    {
        SurveyCursor.Children.Clear();SurveyLabels.Children.Clear();
        if(surveySelected is not {} p||SurveyLines.ActualWidth<5)return;
        double h=SurveyLines.ActualHeight;
        SurveyLine(SurveyCursor,SurveyX(p),0,1,h,WhiteText);
        for(int k=0;k<4;k++)
        {
            double value=SurveyValue(p,k);
            string reading=value<=0?"—":k<2?$"{value:F2} px":k==2?$"{value:F2}×":$"{value:F2}";
            var label=new TextBlock{Text=SurveyKeys[k]+"   "+reading,FontSize=12,Foreground=surveyColors[k]};
            Canvas.SetTop(label,(k+.5)*h/4-8);SurveyLabels.Children.Add(label);
        }
    }
    void DrawSurveyGraph()
    {
        var chart=SurveyLines;
        chart.Children.Clear();DrawSurveyCursor();
        double w=chart.ActualWidth,h=chart.ActualHeight/4;
        if(surveyPoints.Length==0||w<5||h<10)return;
        for(int k=0;k<4;k++)
        {
            var color=surveyColors[k];
            double top=k*h;
            SurveyLine(chart,0,top,w,1,Brush(53,59,66));
            var valid=surveyPoints.Select(p=>SurveyValue(p,k)).Where(v=>v>0).ToArray();
            if(valid.Length==0)continue;
            double lo=valid.Min(),hi=valid.Max(),mid=(lo+hi)*.5,range=Math.Max(hi-lo,mid*.12);
            Polyline? line=null;
            SurveySample? last=null;
            foreach(var p in surveyPoints)
            {
                double value=SurveyValue(p,k);
                var s=p.Sample;
                if(value<=0){line=null;continue;}
                double x=SurveyX(p),y=top+h*.5-(value-mid)*(h-10)/range;
                if(line==null||last==null||last.Source!=s.Source||last.Width!=s.Width||last.Height!=s.Height)
                {
                    line=new Polyline{Points=new PointCollection(),Stroke=color,StrokeThickness=1.2,IsHitTestVisible=false};
                    chart.Children.Add(line);
                    SurveyLine(chart,x-1,y-1,2,2,color);
                }
                line.Points.Add(new Windows.Foundation.Point(x,y));
                last=s;
            }
        }
        foreach(var p in surveyPoints.Where(ReviewTagged))
            SurveyLine(chart,SurveyX(p)-1.5,0,3,6,ReviewColor(p));
    }
}
