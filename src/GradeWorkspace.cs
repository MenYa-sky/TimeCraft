using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly GradeInspector timeGradeEditor=new();
    readonly Canvas gradeLane=new();
    readonly Button gradeLabel=new();
    int gradeTab;
    readonly Guid[] gradeSelections=new Guid[3];
    Guid SelectedGrade
    {
        get=>gradeSelections[GradeLayer];
        set=>gradeSelections[GradeLayer]=value;
    }
    Guid[] gradeChoices=[];
    uint? gradePointer;
    int GradeLayer=>activeLayer==0?0:activeLayer<=2?1:2;
    GradeTrack[] AllGrades=>keys.Grades??[];
    GradeTrack? LocalGrade=>gradeTab==2?AllGrades.FirstOrDefault(t=>t.Kind!=0&&t.Parent==GradeLayer&&t.Id==SelectedGrade):null;
    GradeTrack? ActiveGrade=>gradeTab==1?AllGrades.FirstOrDefault(t=>t.Kind==0&&t.Parent==GradeLayer):LocalGrade;
    int ToneIndex=>GradeSelectionActive?-1:timeGradeEditor.ToneIndex;
    IList<int> GradeFrames=>ActiveGrade?.ParameterFrames(CurrentParameter)??Array.Empty<int>();
    string GradeTitle=>TimeNames[GradeLayer==2?3:GradeLayer];

    void InitializeGrades()
    {
        InitializeTimeManager();
        var cancel=new KeyboardAccelerator{Key=Windows.System.VirtualKey.Escape};
        cancel.Invoked+=(_,e)=>{
            if(!inTime||gradeStroke==null&&!gradePicking)return;
            CancelGradeMaskGesture();e.Handled=true;
        };
        TimeWorkspace.KeyboardAccelerators.Add(cancel);
        GradeHost.Content=timeGradeEditor;
        timeGradeEditor.Adjusted+=AdjustGrade;
        timeGradeEditor.ToneChanged+=GradeToneChange;
        timeGradeEditor.StellarChanged+=SetTimeStellar;
        timeGradeEditor.ToneSelected+=_=>{
            if(!ready||clip==null||gradeTab==0||timeUpdating||timeBusy)return;
            SyncGradeKeys();DrawGradeLane();
        };
        gradeLabel.Style=(Style)Application.Current.Resources["Tool"];
        gradeLabel.FontSize=12;gradeLabel.MinHeight=18;gradeLabel.Padding=new Thickness(8,0,0,0);
        gradeLabel.HorizontalAlignment=HorizontalAlignment.Stretch;gradeLabel.HorizontalContentAlignment=HorizontalAlignment.Left;
        gradeLabel.IsHitTestVisible=false;gradeLabel.IsTabStop=false;
        TimeLabels.RowDefinitions.Add(new RowDefinition{Height=new GridLength(0)});
        TimePaths.RowDefinitions.Add(new RowDefinition{Height=new GridLength(0)});
        TimeLabels.Children.Add(gradeLabel);Grid.SetRow(gradeLabel,5);
        TimePaths.Children.Add(gradeLane);Grid.SetRow(gradeLane,5);
        gradeLane.SizeChanged+=(_,_)=>DrawGradeLane();
        InitializeMotionEditing();
        gradeLane.Tapped+=(_,e)=>{
            if(MotionLane&&SuppressMotionTap())return;
            if(clip==null||timeBusy)return;
            double x=e.GetPosition(gradeLane).X;
            int target=(int)Math.Round((x-10)*(clip.Count-1)/Math.Max(1,gradeLane.ActualWidth-20));
            if((MotionLane?LocalGrade?.Motion?.Frames:GradeFrames) is {Count:>0} frames)
            {
                int closest=frames.MinBy(f=>Math.Abs(f-target));
                if(Math.Abs(TimeX(closest)-x)<7)target=closest;
            }
            SeekTime(target);
        };
        Highlight(GradeBasic,true);
    }

    void ResetGradeSelection(bool newSource=true)
    {
        timeSourceView=false;
        if(newSource){timeRenderedCrop=null;ClearMaskSteps();}
        timeWarpGroup=null;TimeWarp.IsChecked=false;
        Array.Clear(gradeSelections);gradeTab=0;gradeSelectionView=true;gradePicking=false;EndGradeDrag();
    }
    void GradeTabClick(object sender,RoutedEventArgs e)
    {
        if(clip==null||timeBusy)return;
        CancelGradeMaskGesture();
        gradeTab=ReferenceEquals(sender,GradeColor)?1:ReferenceEquals(sender,GradeLocal)?2:0;
        overlayTime=originalTime=compareLight=false;
        SelectTimeLayer(gradeTab==0?activeLayer:GradeLayer==2?3:GradeLayer);
    }
    void GradeParentChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||timeUpdating||timeBusy||clip==null||GradeParent.SelectedIndex<0)return;
        CancelGradeMaskGesture();
        SelectTimeLayer(GradeParent.SelectedIndex==2?3:GradeParent.SelectedIndex);
    }
    void GradeListChanged(object sender,SelectionChangedEventArgs e)
    {
        int index=GradeList.SelectedIndex;
        if(!ready||timeUpdating||timeBusy||clip==null||index<0||index>=gradeChoices.Length)return;
        CancelGradeMaskGesture();
        timeWarpGroup=null;timeHistory.EndGroup();SelectedGrade=gradeChoices[index];
        StopTimePlay();TimeControls();SeekTime(frameIndex);
    }

    void SyncGrades()
    {
        bool advanced=gradeTab!=0,local=gradeTab==2;
        Highlight(GradeBasic,!advanced);Highlight(GradeColor,gradeTab==1);Highlight(GradeLocal,local);
        GradeLegacy.Visibility=advanced?Visibility.Collapsed:Visibility.Visible;
        GradeEnabled.Visibility=GradeAdvanced.Visibility=advanced?Visibility.Visible:Visibility.Collapsed;
        GradeMasks.Visibility=local?Visibility.Visible:Visibility.Collapsed;
        if(!advanced){SyncGradeMaskTools();DrawGradeGuide();return;}
        GradeParent.SelectedIndex=GradeLayer;
        if(local)
        {
            var list=AllGrades.Where(t=>t.Parent==GradeLayer&&t.Kind!=0).ToArray();
            int n=Array.FindIndex(list,t=>t.Id==SelectedGrade);
            if(n<0&&list.Length>0)n=0;
            SelectedGrade=n<0?Guid.Empty:list[n].Id;
            if(!gradeChoices.SequenceEqual(list.Select(t=>t.Id)))
            {
                gradeChoices=list.Select(t=>t.Id).ToArray();
                GradeList.ItemsSource=list.Select((t,i)=>$"{i+1:00}   {GradeKindName(t.Kind)}").ToArray();
            }
            GradeList.SelectedIndex=n;
            SyncMaskShelf();
            TimeMask.IsEnabled=!timeBusy&&(n>=0||activeLayer!=0||keys.Mask!=null||keys.Edge!=null);
            bool canAdd=AllGrades.Count(t=>t.Kind!=0)<32;
            GradeLinear.IsEnabled=GradeRadial.IsEnabled=canAdd;
            GradeBrush.IsEnabled=GradeLuma.IsEnabled=GradeChroma.IsEnabled=canAdd&&CanEditGradeMask;
            GradeHelp.Text="拖渐变中心、边缘和旋转点调整当前帧。开启「整体变换」可修改所有关键帧。";
        }
        else GradeHelp.Text="选择曲线控制点或滑杆，单独设置关键帧和区间插值。";
        var track=ActiveGrade;
        bool empty=local&&track==null;
        GradeNavigation.Visibility=empty?Visibility.Collapsed:Visibility.Visible;
        GradeHost.Visibility=empty||GradeSelectionActive?Visibility.Collapsed:Visibility.Visible;
        GradeActions.Visibility=local&&!empty?Visibility.Visible:Visibility.Collapsed;
        GradeFade.Visibility=GradeSelectionActive?Visibility.Collapsed:Visibility.Visible;
        GradeActions.ColumnDefinitions[0].Width=new GridLength(GradeSelectionActive?0:1,GridUnitType.Star);
        SyncGradeMaskTools();
        if(track?.GroupHidden==true)GradeHelp.Text="整组调色已隐藏。点击组名旁的眼睛恢复整组显示。";
        else if(track?.IsHidden==true)GradeHelp.Text="已隐藏调色。仍可编辑和检查选区，点眼睛图标恢复效果。";
        if(HasDisplacement(track)&&!MotionLane)
            GradeHelp.Text="正在编辑组内蒙版 · 画布操作跟随当前组姿态，点组名调整动画。";
        if(!empty)
        {
            timeGradeEditor.Sync(track?.At(frameIndex,keys.Smooth)??GradePoint.Neutral,Math.Min(3,track?.Kind??0));
            timeGradeEditor.SyncTone(track?.ToneValues(frameIndex,keys.Smooth)??new float[ToneCurves.Count],track?.Stellar==true);
        }
        SyncGradeKeys();
        DrawGradeGuide();
    }

    void SyncGradeKeys()
    {
        SyncEase(false);
        if(gradeTab==2&&LocalGrade==null)
        {
            GradeStatus.Text=$"新增局部蒙版，作用于{GradeTitle}";
            return;
        }
        var frames=GradeFrames;
        bool keyed=frames.Contains(frameIndex);
        GradeKey.Content=keyed?"移除关键帧":"添加关键帧";
        GradeKey.IsEnabled=!timeBusy&&(!GradeSelectionActive||CanEditGradeMask)&&
            !(CurrentParameter is GradeTrack.Geometry or GradeTrack.Selection&&gradeTab==2&&keyed&&frames.Count==1);
        GradePrev.IsEnabled=frames.Count>0&&frames[0]<frameIndex;
        GradeNext.IsEnabled=frames.Count>0&&frames[^1]>frameIndex;
        string label=GradeTrack.Label(CurrentParameter);
        GradeStatus.Text=$"{label}  ·  {(keyed?"当前关键帧":frames.Count==0?"未设关键帧":"自动过渡")}  ·  共 {frames.Count} 个";
    }

    void GradeToneChange(int channel,float value)
    {
        if(timeBusy||timeUpdating||clip==null||gradeTab==0||!ToneCurves.Valid(channel,value))return;
        if(ActiveGrade is {} track)
        {
            if(track.Tones?.TryGetValue(channel,out var points)==true&&points.TryGetValue(frameIndex,out var old)&&old==value)return;
            ReplaceGrade(track.SetTone(channel,frameIndex,value),ToneCurves.Labels[channel],"tone"+channel);
        }
        else if(gradeTab==1)
            AddBaseGrade(new GradeTrack(Guid.NewGuid(),GradeLayer,0,new()).SetTone(channel,frameIndex,value),
                ToneCurves.Labels[channel],"tone"+channel);
    }

    void SetTimeStellar(bool enabled)
    {
        if(timeUpdating||timeBusy||clip==null||gradeTab==0)return;
        if(ActiveGrade is {} track)
        {
            if(track.Stellar!=enabled)ReplaceGrade(track with{Stellar=enabled},"星空细节保护");
        }
        else if(gradeTab==1&&enabled)
            AddBaseGrade(new GradeTrack(Guid.NewGuid(),GradeLayer,0,new()){Stellar=true},"星空细节保护",null);
    }

    void AddBaseGrade(GradeTrack color,string action,string? group)
    {
        RememberTimeMask($"{GradeTitle} · {action} · 第 {frameIndex+1} 帧",group);
        // Keep the V6 creation order within base grades, then apply local masks.
        keys=keys.WithGrades([..AllGrades.Where(t=>t.Kind==0),color,..AllGrades.Where(t=>t.Kind!=0)]);
        TimeEdited();
    }

    void GradeAdd(object sender,RoutedEventArgs e)
    {
        if(clip==null||timeBusy||gradeTab!=2||AllGrades.Count(t=>t.Kind!=0)>=32)return;
        UseTimeSource();
        int anchor=AllGrades.Where(t=>t.Parent==GradeLayer).SelectMany(t=>t.AllFrames())
            .Concat(Enumerable.Range(0,5).Where(field=>keys.Supports(activeLayer,field)).SelectMany(field=>keys.BasicKeys(activeLayer,field))).Where(f=>f<frameIndex).DefaultIfEmpty(0).Max();
        int kind=ReferenceEquals(sender,GradeLinear)?1:ReferenceEquals(sender,GradeRadial)?2:
            ReferenceEquals(sender,GradeBrush)?3:ReferenceEquals(sender,GradeLuma)?4:5;
        if(kind>=3){CreateGradeMask(kind,anchor);return;}
        CancelGradeMaskGesture();
        var p=GradePoint.Neutral with{Y=GradeLayer switch{1=>.33f,2=>.78f,_=>.5f}};
        if(kind==1&&GradeLayer==2)p=p with{Angle=180};
        var track=GradeTrack.Create(GradeLayer,kind,frameIndex,p,anchor);
        RememberTimeMask("新建 · "+GradeKindName(kind));
        SelectedGrade=track.Id;
        keys=keys.WithGrades([..AllGrades,track]);overlayTime=true;compareLight=false;
        TimeEdited();
    }
    void GradeChange(GradePoint point)
    {
        if(timeBusy||timeUpdating||clip==null||gradeTab==0||!point.Valid)return;
        if(ActiveGrade is {} track)
        {
            var old=track.At(frameIndex,keys.Smooth);
            if(track.Keys.ContainsKey(frameIndex)&&old.SameValues(point))return;
            string label=GradeField(old,point);
            ReplaceGrade(track.Set(frameIndex,point),label,label);
        }
        else if(gradeTab==1)
        {
            var label=GradeField(GradePoint.Neutral,point);
            AddBaseGrade(GradeTrack.Create(GradeLayer,0,frameIndex,point,frameIndex),label,label);
        }
    }
    string GradeField(GradePoint old,GradePoint point)=>gradePointer!=null?"渐变控制点":
        old.Opacity!=point.Opacity?"不透明度":old.Ev!=point.Ev?"曝光":old.Warmth!=point.Warmth?"冷暖":
        old.Saturation!=point.Saturation?"饱和度":!old.Curves.SequenceEqual(point.Curves)?"曲线":
        !old.Hsl.SequenceEqual(point.Hsl)?"HSL":"渐变参数";
    void ReplaceGrade(GradeTrack track,string action="调整关键帧",string? group=null)
    {
        RememberTimeMask($"{(track.Kind==0?GradeTitle:TrackTitle(track))} · {action} · 第 {frameIndex+1} 帧",group);
        keys=keys.WithGrades(AllGrades.Select(t=>t.Id==track.Id?track:t).Where(t=>t.InUse).ToArray());
        // A drag changes only the selected track. Avoid rebuilding the five basic lanes
        // and the entire deflicker plot for every pointer event.
        if(!timeDirty||originalTime||!track.InUse){TimeEdited();return;}
        timeSelection++;
        if(track.Kind!=0)SyncTimeHistory();
        EdgeControls(!timeBusy);
        SeekTime(frameIndex);DrawGradeLane();
    }
    void GradeRemoveClick(object sender,RoutedEventArgs e)
    {
        GradeRemove.Flyout?.Hide();
        if(timeBusy||LocalGrade is not {} t)return;
        CancelGradeMaskGesture();
        RememberTimeMask("移除 · "+TrackTitle(t));
        overlayTime=false;SelectedGrade=Guid.Empty;
        keys=keys.WithGrades(AllGrades.Where(g=>g.Id!=t.Id).ToArray());
        TimeEdited();
    }
    void GradeFadeClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||LocalGrade is not {} t||t.At(frameIndex,keys.Smooth).Opacity==0)return;
        timeGradeEditor.SelectLocalField(GradeTrack.Opacity);
        if(t.ParameterFrames(GradeTrack.Opacity).Count==0&&frameIndex>0)
        {
            int begin=t.Keys.Keys.LastOrDefault(k=>k<frameIndex);
            t=t.EditPoint(GradeTrack.Opacity,begin,t.At(begin,keys.Smooth));
        }
        ReplaceGrade(t.EditPoint(GradeTrack.Opacity,frameIndex,t.At(frameIndex,keys.Smooth) with{Opacity=0}),"淡出");
    }
    void GradeKeyClick(object sender,RoutedEventArgs e)
    {
        if(clip==null||timeBusy)return;
        if(GradeSelectionActive){GradeMaskKey();return;}
        if(ToneIndex>=0)
        {
            var target=ActiveGrade;
            if(target!=null&&GradeFrames.Contains(frameIndex))
                ReplaceGrade(target.SetTone(ToneIndex,frameIndex,null),"移除参数键");
            else if(target!=null)ReplaceGrade(target.SetTone(ToneIndex,frameIndex,target.ToneAt(ToneIndex,frameIndex,keys.Smooth)),"添加参数键");
            else GradeToneChange(ToneIndex,0);
            return;
        }
        ToggleGradeField();
    }
    void GradeJump(object sender,RoutedEventArgs e)
    {
        var frames=GradeFrames;
        SeekTime(ReferenceEquals(sender,GradePrev)?frames.LastOrDefault(i=>i<frameIndex,frameIndex):frames.FirstOrDefault(i=>i>frameIndex,frameIndex));
    }
    void DrawGradeLane()
    {
        if(TimeLabels.RowDefinitions.Count<6)return;
        bool show=clip!=null&&gradeTab!=0;
        gradeLane.Children.Clear();
        gradeLabel.Visibility=gradeLane.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        TimeLabels.RowDefinitions[5].Height=TimePaths.RowDefinitions[5].Height=new GridLength(show?1:0,GridUnitType.Star);
        if(!show)return;
        gradeLane.Background=Brush(66,52,40);gradeLabel.Foreground=Gold;
        if(MotionLane){DrawMotionLane();return;}
        bool selection=GradeSelectionActive;
        int channel=ToneIndex;
        string scope=gradeTab==1?GradeTitle:LocalGrade is {} g?
            $"{GradeTitle} · {TrackTitle(g)}":"局部蒙版";
        int field=CurrentParameter;
        gradeLabel.Content=$"{scope} · {GradeTrack.Label(field)}";
        ToolTipService.SetToolTip(gradeLabel,gradeLabel.Content);
        var frames=GradeFrames;
        if(ActiveGrade is not {} t||frames.Count==0)return;
        bool hue=ToneCurves.IsHue(channel);
        float Value(int f)=>selection||field==GradeTrack.Geometry?.5f:
            channel>=0?t.ToneAt(channel,f,keys.Smooth):GradeTrack.Field(t.At(f,keys.Smooth),field);
        double Y(float value)
        {
            double u=channel>=0?(ToneCurves.IsUnsigned(channel)?value:hue?value/360:(value+1)/2):field switch
            {
                GradeTrack.Exposure=>.5+value/6,
                GradeTrack.Warmth or GradeTrack.Saturation=>.5+value/2,
                >=GradeTrack.Color and <GradeTrack.Limit=>.5+value/((field-GradeTrack.Color)%3==0?120:2),
                _=>value
            };
            return gradeLane.ActualHeight/2+(.5-u)*Math.Max(0,gradeLane.ActualHeight-10);
        }
        Polyline Segment()
        {
            var line=new Polyline{Stroke=Gold,StrokeThickness=1.3,Points=new PointCollection()};
            gradeLane.Children.Add(line);
            return line;
        }
        var rule=Segment();
        int steps=Math.Clamp((int)gradeLane.ActualWidth/4,2,clip!.Count+1);
        float lastValue=Value(0);
        for(int n=0;n<steps;n++)
        {
            int f=(int)Math.Round((double)n*(clip.Count-1)/(steps-1));
            float value=Value(f);
            if(hue&&Math.Abs(value-lastValue)>180)rule=Segment();
            rule.Points.Add(new Point(TimeX(f),Y(value)));
            lastValue=value;
        }
        double last=-10;
        foreach(int f in frames)
        {
            double x=TimeX(f);
            if(x-last<3)continue;
            last=x;
            float value=Value(f);
            var mark=new Border{Background=Gold,Width=8,Height=8,RenderTransformOrigin=new Point(.5,.5),
                RenderTransform=new RotateTransform{Angle=45}};
            Canvas.SetLeft(mark,x-4);Canvas.SetTop(mark,Y(value)-4);gradeLane.Children.Add(mark);
            string detail=selection?"  ·  选区关键帧":channel>=0?$"  ·  {ToneCurves.Labels[channel]} {ToneCurves.Format(channel,value)}":
                field==GradeTrack.Geometry?"  ·  位置与形状":$"  ·  {GradeTrack.Label(field)} {value:0.00}";
            ToolTipService.SetToolTip(mark,$"第 {f+1} 帧"+detail);
        }
    }

    Rect GradeArea()
    {
        if(timeBase==null)return default;
        double w=TimeSurface.ActualWidth,h=TimeSurface.ActualHeight;
        double s=Math.Min(w/timeBase.Width,h/timeBase.Height);
        return new((w-s*timeBase.Width)/2,(h-s*timeBase.Height)/2,s*timeBase.Width,s*timeBase.Height);
    }
    void GradeResize(object sender,SizeChangedEventArgs e){if(ready)DrawGradeGuide();}
    void DrawGradeGuide()
    {
        DrawTimeSurface();
        GradeCanvas.Children.Clear();
        if(!TimeSourceSpace||timeRenderedCrop!=null||TimeWarp.IsChecked==true||timePlaying||originalTime||compareLight||timeBusy||brushLayer!=0||lightReferenceLayer!=0||
           timeBase==null||timeLoaded!=frameIndex||LocalGrade is not {} track||
           (track.Kind>=3&&(!GradeSelectionActive||(track.Kind!=3&&!gradePicking))))
        {
            if(gradePicking)
            {
                gradePicking=false;
                SyncGradeMaskTools();
            }
            EndGradeDrag();GradeCanvas.Visibility=Visibility.Collapsed;return;
        }
        GradeCanvas.Visibility=Visibility.Visible;
        Rect a=GradeArea();
        if(a.Width<=0||a.Height<=0)return;
        GradeCanvas.Clip=new RectangleGeometry{Rect=a};
        if(track.Kind>=3){DrawGradeStroke(track,a);return;}
        if(TimeDots.IsChecked!=true){GradeCanvas.Visibility=Visibility.Collapsed;return;}
        GradeCanvas.Children.Add(timeHandleLayer);
        if(track.Motion?.Map(frameIndex,keys.Smooth) is {Perspective:true} placement)
            timeHandles.Draw(timeHandleLayer,a,track.Kind,track.At(frameIndex,keys.Smooth),placement);
        else timeHandles.Draw(timeHandleLayer,a,track.Kind,MotionMember.Display(track,frameIndex,keys.Smooth));
    }
    readonly Canvas timeHandleLayer=new(){IsHitTestVisible=false};
    readonly PhotoHandles timeHandles=new();
    int timeHandle;
    Point timeDown;
    GradePoint? timeShape;

    void EndGradeDrag()
    {
        if(gradePointer==null)return;
        gradePointer=null;
        gradeStroke=null;gradeStrokeLine=null;timeShape=null;
        GradeCancelStroke.Visibility=Visibility.Collapsed;
        GradeCanvas.ReleasePointerCaptures();
    }
    void GradeDown(object sender,PointerRoutedEventArgs e)
    {
        if(LocalGrade is not {} track)return;
        if(track.Kind>=3){GradeMaskDown(track,e);return;}
        var pt=e.GetCurrentPoint(GradeCanvas);
        if(gradePointer!=null||!pt.Properties.IsLeftButtonPressed||!GradeArea().Contains(pt.Position)||
            !GradeCanvas.CapturePointer(e.Pointer))return;
        timeHandle=timeHandles.Hit(pt.Position);timeDown=pt.Position;
        timeShape=track.At(frameIndex,keys.Smooth);
        gradePointer=e.Pointer.PointerId;
        if(timeHandle<0)GradeMove(sender,e);
        e.Handled=true;
    }
    void GradeMove(object sender,PointerRoutedEventArgs e)
    {
        if(gradePointer!=e.Pointer.PointerId||LocalGrade is not {} t)return;
        var a=GradeArea();
        if(a.Width<=0||a.Height<=0)return;
        var pos=e.GetCurrentPoint(GradeCanvas).Position;
        if(gradeStroke!=null){MoveGradeStroke(t,a,pos);e.Handled=true;return;}
        if(t.Kind>=3)return;
        if(timeShape==null)return;
        DragGradeHandle(t,a,timeShape,timeHandle,timeDown,pos,e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift));
        e.Handled=true;
    }
    void DragGradeHandle(GradeTrack t,Rect area,GradePoint start,int handle,Point down,Point position,bool shift)
    {
        var next=MotionMember.Drag(t,frameIndex,keys.Smooth,area,start,handle,down,position,shift);
        var before=t.At(frameIndex,keys.Smooth);
        bool feather=handle==PhotoHandles.Feather;
        int id=feather?GradeTrack.Feather:GradeTrack.Geometry;
        if(feather?before.Feather==next.Feather:!GradeTrack.ShapeChanged(before,next))return;
        if(CurrentParameter!=id)timeGradeEditor.SelectLocalField(id);
        ReplaceGrade(t.EditPoint(id,frameIndex,next),feather?"羽化":"渐变控制点","point/"+id);
    }
    void GradeUp(object sender,PointerRoutedEventArgs e)
    {
        if(gradePointer!=e.Pointer.PointerId)return;
        GradeMove(sender,e);
        if(gradeStroke!=null){CommitGradeStroke();return;}
        EndGradeDrag();DrawGradeGuide();
    }
    void GradeLost(object sender,PointerRoutedEventArgs e)
    {
        if(gradePointer!=e.Pointer.PointerId)return;
        EndGradeDrag();DrawGradeGuide();
    }
}
