using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    int basicField;
    int[] basicChoices=[];
    bool selectingBasic;
    int CurrentBasic=>keys.Supports(activeLayer,basicField)?basicField:0;
    int CurrentParameter=>GradeSelectionActive?GradeTrack.Selection:timeGradeEditor.ParameterIndex;
    void InitializeParameters()
    {
        foreach(var (slider,field) in new[]{(TimeEv,0),(TimeWarm,1),(TimeSat,2),(TimeMid,3),(TimeGradientWidth,4)})
        {
            int selected=field;
            slider.GotFocus+=(_,_)=>SelectBasic(selected);
            slider.AddHandler(UIElement.PointerPressedEvent,new Microsoft.UI.Xaml.Input.PointerEventHandler((_,_)=>SelectBasic(selected)),true);
        }
        timeGradeEditor.ParameterSelected+=()=>{
            if(!ready||clip==null||gradeTab==0||timeUpdating||timeBusy)return;
            SyncGradeKeys();DrawGradeLane();
        };
    }
    void SelectBasic(int field)
    {
        if(timeUpdating||selectingBasic||clip==null||!inTime||timeBusy||gradeTab!=0||!keys.Supports(activeLayer,field))return;
        if(basicField==field)return;
        basicField=field;
        SyncBasicSelector();TimeSync();DrawTimeTracks();
    }
    void SelectBasicField(object sender,SelectionChangedEventArgs e)
    {
        if(!selectingBasic&&BasicField.SelectedIndex>=0&&BasicField.SelectedIndex<basicChoices.Length)
            SelectBasic(basicChoices[BasicField.SelectedIndex]);
    }
    void SyncBasicSelector()
    {
        selectingBasic=true;
        try
        {
            var valid=Enumerable.Range(0,5).Where(i=>keys.Supports(activeLayer,i)).ToArray();
            if(!basicChoices.SequenceEqual(valid))
            {
                basicChoices=valid;
                BasicField.ItemsSource=valid.Select(i=>TimeKeys.BasicNames[i]).ToArray();
            }
            basicField=CurrentBasic;
            BasicField.SelectedIndex=Array.IndexOf(valid,basicField);
            BasicField.IsEnabled=!timeBusy&&valid.Length>1;
            SyncEase(true);
        }
        finally{selectingBasic=false;}
    }
    void ApplyBasic(int field,float? value,string label,string? group=null)
    {
        if(clip==null||timeBusy||!keys.Supports(activeLayer,field))return;
        bool exists=keys.BasicKeys(activeLayer,field).Contains(frameIndex);
        if(value==null?!exists:exists&&TimeKeys.Basic(keys.At(activeLayer,frameIndex),field)==value)return;
        var next=keys.ChangeBasic(activeLayer,field,frameIndex,value);
        RememberTimeMask($"{TimeNames[activeLayer]} · {label} · 第 {frameIndex+1} 帧",group);
        keys=next;TimeEdited();
    }
    void AdjustGrade(GradePoint prior,GradePoint point)
    {
        if(timeBusy||timeUpdating||clip==null||gradeTab==0||!point.Valid||point.SameValues(prior))return;
        var label=GradeField(prior,point);
        int id=GradeTrack.Differences(prior,point).First();
        string gesture="point/"+id;
        if(ActiveGrade is {} track)ReplaceGrade(track.EditPoint(frameIndex,prior,point),label,gesture);
        else if(gradeTab==1)
            AddBaseGrade(new GradeTrack(Guid.NewGuid(),GradeLayer,0,new()).EditPoint(frameIndex,prior,point),label,gesture);
    }
    void ToggleGradeField()
    {
        int field=CurrentParameter;
        var current=ActiveGrade;
        bool keyed=GradeFrames.Contains(frameIndex);
        var label=(keyed?"移除":"添加")+GradeTrack.Label(field)+"键";
        if(current!=null)
        {
            if(field==GradeTrack.Geometry&&keyed&&GradeFrames.Count<=1)return;
            ReplaceGrade(current.EditPoint(field,frameIndex,keyed?null:current.At(frameIndex,keys.Smooth)),label);
        }
        else if(gradeTab==1&&field!=GradeTrack.Geometry)
            AddBaseGrade(new GradeTrack(Guid.NewGuid(),GradeLayer,0,new()).EditPoint(field,frameIndex,GradePoint.Neutral),label,null);
    }
    static string EaseLabel(SegmentEase? ease)=>ease switch
    {
        null=>"跟随全局",{Hold:true}=>"保持",
        {From:>0} or {To:<1}=>"曲线分段",
        {Curve:{} c} when c==MotionEase.Linear=>"线性",
        {Curve:{} c} when c==MotionEase.Smooth=>"平滑",
        {Curve:{} c} when c==MotionEase.SlowStart=>"缓入",
        {Curve:{} c} when c==MotionEase.SlowEnd=>"缓出",
        _=>"贝塞尔"
    };
    (int Channel,IList<int> Frames,KeyChannels? Edits,string Label) EaseLane(bool basic)
    {
        int id=basic?TimeKeys.Lane(activeLayer,CurrentBasic):CurrentParameter;
        return basic?(id,keys.BasicKeys(activeLayer,CurrentBasic),keys.Parameters,TimeKeys.BasicNames[CurrentBasic]):
            (id,GradeFrames,ActiveGrade?.Parameters,GradeTrack.Label(id));
    }
    void SyncEase(bool basic)
    {
        var button=basic?TimeEase:GradeEase;
        if(!basic&&(MotionLane||gradeTab==0||gradeTab==2&&LocalGrade==null))
        {
            button.Visibility=Visibility.Collapsed;return;
        }
        button.Visibility=Visibility.Visible;
        var (channel,frames,edits,label)=EaseLane(basic);
        int left=KeyChannels.EditSegment(frames,frameIndex);
        var rule=left<0?null:edits?.Easing.GetValueOrDefault(channel)?.GetValueOrDefault(left);
        button.Content=left<0?"区间插值":EaseLabel(rule);
        button.IsEnabled=!timeBusy&&left>=0&&(!GradeSelectionActive||basic||CanEditGradeMask);
        ToolTipService.SetToolTip(button,left<0?"在同一参数的两个键之间调整过渡":$"{label}   第 {left+1} 帧到第 {frames[frames.IndexOf(left)+1]+1} 帧");
    }
    void SetSegment(bool basic,SegmentEase? rule)
    {
        if(timeBusy||clip==null||!inTime||rule is {Valid:false})return;
        var (id,frames,edits,label)=EaseLane(basic);
        int left=KeyChannels.EditSegment(frames,frameIndex);
        if(left<0||edits?.Easing.GetValueOrDefault(id)?.GetValueOrDefault(left)==rule)return;
        string title=$"{label} · {EaseLabel(rule)} · 第 {left+1} 帧起";
        if(basic)
        {
            var next=keys.EaseBasic(activeLayer,CurrentBasic,left,rule);
            RememberTimeMask(title);keys=next;TimeEdited();
        }
        else if(ActiveGrade is {} current)ReplaceGrade(current.EaseField(id,left,rule),title);
    }

    async void EditInterpolation(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null||!inTime||commandOpen||projectCommand||closePrompt)return;
        bool basic=ReferenceEquals(sender,TimeEase);
        var (id,frames,edits,label)=EaseLane(basic);
        int left=KeyChannels.EditSegment(frames,frameIndex);
        if(left<0)return;
        var current=edits?.Easing.GetValueOrDefault(id)?.GetValueOrDefault(left);
        var recipe=keys;var track=ActiveGrade;
        var at=frameIndex;
        StopTimePlay();
        commandOpen=true;
        try
        {
            var panel=SegmentDialog(label,left,frames[frames.IndexOf(left)+1],current,out var settings);
            var result=await panel.ShowAsync();
            if(result!=ContentDialogResult.Primary||closed)return;
            if(!inTime||keys!=recipe||frameIndex!=at||ActiveGrade!=track||EaseLane(basic).Channel!=id)
            {TimeMessage("参数或时间位置已变更，未覆盖旧设置");return;}
            SetSegment(basic,settings());
        }
        catch(Exception ex){if(!closed)TimeMessage("区间插值未更新  ·  "+ex.Message);}
        finally{commandOpen=false;}
    }

    ContentDialog SegmentDialog(string label,int left,int right,SegmentEase? current,out Func<SegmentEase?> settings)
    {
        SegmentEase?[] choices=[null,new(false,MotionEase.Linear),new(false,MotionEase.Smooth),
            new(false,MotionEase.SlowStart),new(false,MotionEase.SlowEnd),new(true)];
        var stack=new StackPanel{Spacing=10,MinWidth=288};
        var title=new TextBlock{Text=$"{label}   ·   第 {left+1} – {right+1} 帧",Foreground=Gold};
        if(current is {From:>0} or {To:<1})choices=[..choices,current];
        var combo=new ComboBox{ItemsSource=choices.Select(EaseLabel).Append("自定义贝塞尔").ToArray(),HorizontalAlignment=HorizontalAlignment.Stretch,
            SelectedIndex=Array.IndexOf(choices,current) is int n&&n>=0?n:choices.Length};
        var graph=new Canvas{Width=300,Height=160,Background=Brush(20,23,26),HorizontalAlignment=HorizontalAlignment.Center};
        var controls=new Grid{ColumnSpacing=8};
        var initial=current?.Curve??MotionEase.Smooth;
        var numbers=new List<NumberBox>();
        foreach(var (name,value) in new[]{("X1",initial.X1),("Y1",initial.Y1),("X2",initial.X2),("Y2",initial.Y2)})
        {
            var field=new NumberBox{Header=name,Minimum=0,Maximum=1,SmallChange=.05,Value=value};
            Grid.SetColumn(field,numbers.Count);controls.ColumnDefinitions.Add(new());
            controls.Children.Add(field);numbers.Add(field);
        }
        stack.Children.Add(title);stack.Children.Add(combo);stack.Children.Add(graph);stack.Children.Add(controls);
        stack.Children.Add(new TextBlock{Text="横轴表示时间，纵轴表示从起点到终点的进度。设置只影响这一段。",TextWrapping=TextWrapping.Wrap,MaxWidth=350,Foreground=Muted,FontSize=12});
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="区间插值",PrimaryButtonText="应用",CloseButtonText="取消",
            Content=new ScrollViewer{Content=stack,MaxHeight=Math.Clamp(Root.ActualHeight-224,160,434),VerticalScrollBarVisibility=ScrollBarVisibility.Auto}};
        SegmentEase? Value()=>combo.SelectedIndex>=0&&combo.SelectedIndex<choices.Length?choices[combo.SelectedIndex]:
            new(false,new MotionEase(numbers[0].Value,numbers[1].Value,numbers[2].Value,numbers[3].Value));
        void Redraw()
        {
            controls.Visibility=combo.SelectedIndex==choices.Length?Visibility.Visible:Visibility.Collapsed;
            var rule=Value();
            graph.Children.Clear();
            if(!(dialog.IsPrimaryButtonEnabled=rule?.Valid!=false))return;
            void Path(SolidColorBrush color,double thickness,Func<float,float> map)
            {
                var curve=new Polyline{Stroke=color,StrokeThickness=thickness,Points=new PointCollection()};
                for(int i=0;i<=120;i++)
                {
                    float f=i/120f;
                    curve.Points.Add(new Point(10+280*f,150-140*map(f)));
                }
                graph.Children.Add(curve);
            }
            Path(Brush(72,78,87),1,t=>t);
            Path(Gold,2,t=>rule?.Map(t)??(keys.Smooth?t*t*(3-2*t):t));
        }
        combo.SelectionChanged+=(_,_)=>Redraw();
        foreach(var field in numbers)field.ValueChanged+=(_,_)=>Redraw();
        Redraw();settings=Value;return dialog;
    }
}
