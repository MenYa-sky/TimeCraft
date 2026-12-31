using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool gradeSelectionView=true,gradePicking,gradeMaskSync,gradeErasing;
    GradeStroke? gradeStroke;
    Polyline? gradeStrokeLine;

    sealed record GradeStroke(Guid Track,int FrameIndex,Frame Source,Rect Area,PhotoPart Tip,List<float> Path);

    bool GradeSelectionActive=>gradeSelectionView&&LocalGrade is {Kind:>=3};
    bool CanEditGradeMask=>ready&&inTime&&clip!=null&&!timeBusy&&!timePlaying&&!originalTime&&!compareLight&&
        brushLayer==0&&lightReferenceLayer==0&&timeBase!=null&&timeLoaded==frameIndex;

    static string GradeKindName(int kind)=>kind switch
    {
        1=>"线性渐变",2=>"径向渐变",3=>"画笔",4=>"亮度范围",5=>"颜色范围",_=>"调色"
    };

    void SyncGradeMaskTools()
    {
        var track=LocalGrade;
        bool precise=track is {Kind:>=3};
        GradeMaskTabs.Visibility=precise?Visibility.Visible:Visibility.Collapsed;
        GradeSelectionTools.Visibility=GradeSelectionActive?Visibility.Visible:Visibility.Collapsed;
        if(!precise)return;
        Highlight(GradeSelectionTab,GradeSelectionActive);Highlight(GradeAdjustmentTab,!GradeSelectionActive);
        bool brush=track!.Kind==3,luma=track.Kind==4;
        string gesture=brush?"在画面涂抹，松手提交。":"点「画面取样」后在预览中取样。";
        GradeHelp.Text=GradeSelectionActive
            ?gesture+"修改选区会在当前帧写键。固定机位的中间帧按选区覆盖权重过渡。"
            :"调色与选区分开写键。蒙版叠加显示选区，不受调色不透明度影响。";
        if(!GradeSelectionActive)return;

        bool enabled=CanEditGradeMask;
        GradeBrushTools.Visibility=brush?Visibility.Visible:Visibility.Collapsed;
        GradeRangeTools.Visibility=brush?Visibility.Collapsed:Visibility.Visible;
        GradeLow.Visibility=GradeHigh.Visibility=luma?Visibility.Visible:Visibility.Collapsed;
        GradeTolerance.Visibility=GradeSample.Visibility=luma?Visibility.Collapsed:Visibility.Visible;
        GradeLow.IsEnabled=GradeHigh.IsEnabled=GradeTolerance.IsEnabled=GradeSoft.IsEnabled=enabled;
        GradePick.IsEnabled=GradeInvert.IsEnabled=GradePaint.IsEnabled=GradeErase.IsEnabled=enabled;
        GradePick.Content=gradePicking&&enabled?"取消取样":"画面取样";
        Highlight(GradePick,gradePicking&&enabled);
        Highlight(GradePaint,!gradeErasing);Highlight(GradeErase,gradeErasing);
        GradeInvert.Content=track.MaskInvertedAt(frameIndex,keys.Smooth)?"取消反选":"反选";

        gradeMaskSync=true;
        try
        {
            GradeOverlay.IsChecked=overlayTime;
            if(brush)return;
            var selection=track.SelectionAt(frameIndex,keys.Smooth);
            GradeLow.Value=selection.Low*100;GradeHigh.Value=selection.High*100;
            GradeTolerance.Value=selection.Tolerance*100;GradeSoft.Value=selection.Soft*100;
            var color=selection.Color;
            GradeSample.Text=$"取样色  #{(int)Math.Round(color.R*255):X2}{(int)Math.Round(color.G*255):X2}{(int)Math.Round(color.B*255):X2}";
        }
        finally{gradeMaskSync=false;}
    }

    void GradeMaskTabClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||LocalGrade is not {Kind:>=3})return;
        CancelGradeMaskGesture();
        gradeSelectionView=ReferenceEquals(sender,GradeSelectionTab);
        if(gradeSelectionView)UseTimeSource();
        TimeControls();
    }

    void CreateGradeMask(int kind,int anchor)
    {
        if(!CanEditGradeMask||timeBase is not {} source){TimeMessage("请等待当前帧加载后再新增精细蒙版");return;}
        try
        {
            CancelGradeMaskGesture();
            var selection=kind==5?new PhotoSelection(Color:GradeMaskGuide(source).Pick(.5,.5)):new PhotoSelection();
            var mask=TimeSelection.Range(source,kind,selection);
            var track=GradeTrack.Create(GradeLayer,kind,frameIndex,GradePoint.Neutral,anchor)
                with{Masks=new(){{frameIndex,mask}}};
            keys.Edge?.CheckBudget([..AllGrades,track]);
            RememberTimeMask("新建 · "+GradeKindName(kind));
            SelectedGrade=track.Id;gradeSelectionView=true;
            keys=keys.WithGrades([..AllGrades,track]);overlayTime=true;compareLight=false;
            TimeMessage();TimeEdited();
        }
        catch(Exception ex){TimeMessage(ex.Message);}
    }

    void GradeMaskKey()
    {
        if(!CanEditGradeMask||LocalGrade is not {} track||track.Masks is not {} masks)return;
        CancelGradeMaskGesture();
        TryGradeMaskEdit(track,()=>
        {
            if(!masks.ContainsKey(frameIndex))return track.MaskAt(frameIndex,keys.Smooth);
            return null;
        },allowRemoval:masks.Count>1,retain:true,action:"选区关键帧");
    }

    void GradeInvertClick(object sender,RoutedEventArgs e)
    {
        if(!CanEditGradeMask||!GradeSelectionActive||LocalGrade is not {} track)return;
        CancelGradeMaskGesture();
        TryGradeMaskEdit(track,()=>
        {
            var key=track.MaskAt(frameIndex,keys.Smooth);
            return key with{Inverted=!key.Inverted};
        },retain:true,action:"反选");
    }

    void GradeOverlayChanged(object sender,RoutedEventArgs e)
    {
        if(!ready||timeUpdating||gradeMaskSync||timeBusy||!GradeSelectionActive||
           overlayTime==(GradeOverlay.IsChecked==true))return;
        CancelGradeMaskGesture();
        TimeCompare(TimeMask,e);
    }

    void GradePickClick(object sender,RoutedEventArgs e)
    {
        if(!CanEditGradeMask||!GradeSelectionActive||LocalGrade is not {Kind:4 or 5})return;
        UseTimeSource();TimeWarp.IsChecked=false;gradePicking=!gradePicking;
        SyncGradeMaskTools();DrawGradeGuide();
    }

    void GradeRangeChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(timeUpdating||gradeMaskSync||!CanEditGradeMask||!GradeSelectionActive||
           LocalGrade is not {Kind:4 or 5} track||timeBase is not {} source)return;
        var selection=track.SelectionAt(frameIndex,keys.Smooth);
        float low=(float)(GradeLow.Value/100),high=(float)(GradeHigh.Value/100);
        if(ReferenceEquals(sender,GradeLow))low=Math.Min(low,high);
        else high=Math.Max(low,high);
        var changed=track.Kind==4
            ?selection with{Low=low,High=high,Soft=(float)(GradeSoft.Value/100)}
            :selection with{Tolerance=(float)(GradeTolerance.Value/100),Soft=(float)(GradeSoft.Value/100)};
        if(changed!=selection)SetGradeRange(track,source,changed);
        else if(track.Kind==4&&GradeLow.Value>GradeHigh.Value)SyncGradeMaskTools();
    }

    void SetGradeRange(GradeTrack track,Frame source,PhotoSelection selection)
    {
        TryGradeMaskEdit(track,()=>MotionMember.Range(track,frameIndex,keys.Smooth,source,selection),
            action:"选区范围",group:"range");
    }

    static PhotoGuide GradeMaskGuide(Frame source)=>new(source.Bgra,source.Width,source.Height);

    void GradeMaskDown(GradeTrack track,PointerRoutedEventArgs e)
    {
        if(!GradeSelectionActive||!CanEditGradeMask||timeBase is not {} source)return;
        var pt=e.GetCurrentPoint(GradeCanvas);
        if(gradePointer!=null)
        {
            if(pt.Properties.IsRightButtonPressed){CancelGradeMaskGesture();e.Handled=true;}
            return;
        }
        var area=GradeArea();
        if(!pt.Properties.IsLeftButtonPressed||area.Width<=0||area.Height<=0||!area.Contains(pt.Position))return;
        var (x,y)=GradeMaskCoordinates(area,pt.Position);
        if(track.Kind is 4 or 5)
        {
            if(!gradePicking)return;
            gradePicking=false;e.Handled=true;
            var color=GradeMaskGuide(source).Pick(x,y);
            var selection=track.SelectionAt(frameIndex,keys.Smooth);
            selection=track.Kind==4
                ?selection with{Low=Math.Max(0,color.Light-.03f),High=Math.Min(1,color.Light+.03f)}
                :selection with{Color=color};
            SetGradeRange(track,source,selection);
            SyncGradeMaskTools();DrawGradeGuide();
            return;
        }

        if(!GradeCanvas.CapturePointer(e.Pointer))return;
        var tip=GradePoint.Neutral with{Feather=(float)(GradeBrushFeather.Value/100),Opacity=(float)(GradeBrushFlow.Value/100)};
        PhotoSelection? edge=GradeEdge.IsChecked==true
            ?new(Color:GradeMaskGuide(source).Pick(x,y),Tolerance:(float)(GradeEdgeTolerance.Value/100)):null;
        var part=new PhotoPart(gradeErasing?2:1,edge==null?3:6,tip,(float)(GradeBrushSize.Value/200),[],edge);
        gradePointer=e.Pointer.PointerId;
        gradeStroke=new(track.Id,frameIndex,source,area,part,[x,y]);
        GradeCancelStroke.Visibility=Visibility.Visible;
        DrawGradeStroke(track,area);
        e.Handled=true;
    }

    static (float X,float Y) GradeMaskCoordinates(Rect area,Point p)=>
        ((float)Math.Clamp((p.X-area.X)/area.Width,0,1),(float)Math.Clamp((p.Y-area.Y)/area.Height,0,1));

    bool GradeStrokeMatches(GradeStroke stroke,GradeTrack track,Rect area)=>GradeSelectionActive&&CanEditGradeMask&&
        track.Id==stroke.Track&&frameIndex==stroke.FrameIndex&&ReferenceEquals(timeBase,stroke.Source)&&area.Equals(stroke.Area);

    void DrawGradeStroke(GradeTrack track,Rect area)
    {
        if(gradeStroke is not {} stroke)return;
        if(!GradeStrokeMatches(stroke,track,area)){EndGradeDrag();return;}
        gradeStrokeLine=new Polyline
        {
            Stroke=stroke.Tip.Op==1?Gold:Brush(244,123,115),
            StrokeThickness=Math.Max(2,2*stroke.Tip.Radius*Math.Min(area.Width,area.Height)),
            StrokeLineJoin=PenLineJoin.Round,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,
            Opacity=.6,IsHitTestVisible=false,Points=new PointCollection()
        };
        for(int i=0;i<stroke.Path.Count;i+=2)
            gradeStrokeLine.Points.Add(new Point(area.X+stroke.Path[i]*area.Width,area.Y+stroke.Path[i+1]*area.Height));
        GradeCanvas.Children.Add(gradeStrokeLine);
    }

    void MoveGradeStroke(GradeTrack track,Rect area,Point point)
    {
        if(gradeStroke is not {} stroke)return;
        if(!GradeStrokeMatches(stroke,track,area)){CancelGradeMaskGesture();return;}
        // Stop at the first exit so dragging across the letterbox cannot
        // draw a chord on re-entry or paint an artificial border.
        if(!area.Contains(point)){CommitGradeStroke();return;}
        var (x,y)=GradeMaskCoordinates(area,point);
        var path=stroke.Path;
        if(path[^2]==x&&path[^1]==y)return;
        if(path.Count>=8192)return;
        path.Add(x);path.Add(y);
        gradeStrokeLine?.Points.Add(new Point(area.X+x*area.Width,area.Y+y*area.Height));
    }

    void CommitGradeStroke()
    {
        var stroke=gradeStroke;
        EndGradeDrag();DrawGradeGuide();
        if(stroke==null||LocalGrade is not {} track||!GradeStrokeMatches(stroke,track,GradeArea()))return;
        var part=stroke.Tip with{Path=stroke.Path.ToArray()};
        if(track.Motion!=null)
        {
            motionPaintTask=PaintMotionMember(track,stroke.FrameIndex,stroke.Source,part);
            return;
        }
        TryGradeMaskEdit(track,()=>track.MaskAt(frameIndex,keys.Smooth).Paint(stroke.Source,part),
            retain:true,guide:stroke.Source,stroke:part);
    }

    Task motionPaintTask=Task.CompletedTask;

    async Task PaintMotionMember(GradeTrack track,int frame,Frame guide,PhotoPart stroke)
    {
        if(!CanEditGradeMask||clip is not {} current)return;
        var prior=keys;
        StopTimePlay();timeBusy=true;TimeControls();
        try
        {
            var next=await Task.Run(()=>{
                var selection=MotionMember.Paint(track,frame,prior.Smooth,guide,stroke,prior.Edge);
                var updated=track.SetMask(frame,selection);
                var candidate=prior.WithGrades(prior.Grades!.Select(t=>t.Id==track.Id?updated:t).ToArray());
                prior.Edge?.Validate(current,candidate);
                if(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(candidate.ForStorage()).Length>
                    (prior.Edge==null?40_000_000:TimeKeys.EdgeLimit))
                    throw new InvalidDataException("画笔结果超过配方上限，保留原蒙版");
                return candidate;
            });
            if(closed||!inTime||!ReferenceEquals(keys,prior)||frameIndex!=frame||LocalGrade?.Id!=track.Id)return;
            RememberTimeMask((stroke.Op==1?"添加画笔 · ":"擦除画笔 · ")+TrackTitle(track));
            keys=next;timeDirty=true;compareLight=originalTime=false;
            TimeMessage();
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
        finally
        {
            timeBusy=false;
            if(!closed){TimeControls();if(inTime&&!ReferenceEquals(keys,prior))SeekTime(frame);}
        }
    }

    async void TryGradeMaskEdit(GradeTrack track,Func<TimeSelection?> getValue,bool allowRemoval=false,
        bool retain=false,Frame? guide=null,PhotoPart? stroke=null,string action="画笔",string? group=null)
    {
        try
        {
            var value=getValue();
            if(value==null&&!allowRemoval)return;
            if(retain&&value!=null&&keys.Edge is {} edge&&(stroke!=null||!track.Masks!.ContainsKey(frameIndex)))
            {
                var source=keys;
                int frame=frameIndex;
                StopTimePlay();timeBusy=true;TimeControls();TimeMessage("正在保留原片选区细节…");
                try
                {
                    var input=value;
                    value=await Task.Run(()=>edge.Retain(track,frame,source.Smooth,input,guide,stroke));
                    if(closed||!inTime||!ReferenceEquals(source,keys)||frame!=frameIndex)return;
                    var updated=track.SetMask(frame,value);
                    var candidate=source.WithGrades(AllGrades.Select(t=>t.Id==track.Id?updated:t).ToArray());
                    var current=clip!;
                    await Task.Run(()=>{
                        edge.Validate(current,candidate);
                        if(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(candidate.ForStorage()).Length>TimeKeys.EdgeLimit)
                            throw new InvalidDataException("细化选区超过配方上限，已保留原有编辑");
                    });
                    if(closed||!inTime||!ReferenceEquals(source,keys)||frame!=frameIndex)return;
                }
                finally{timeBusy=false;if(!closed)TimeControls();}
            }
            ReplaceGrade(track.SetMask(frameIndex,value),action,group);
            TimeMessage();
        }
        catch(Exception ex){TimeMessage(ex.Message);SyncGradeMaskTools();}
    }

    void GradeBrushModeClick(object sender,RoutedEventArgs e)
    {
        CancelGradeMaskGesture();
        ExitWarp(false);
        UseTimeSource();gradeErasing=ReferenceEquals(sender,GradeErase);
        SyncGradeMaskTools();
    }

    void GradeEdgeChanged(object sender,RoutedEventArgs e)
    {
        if(!ready)return;
        CancelGradeMaskGesture();
        GradeEdgeTolerance.Visibility=GradeEdge.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
    }

    void GradeCancelStrokeClick(object sender,RoutedEventArgs e)=>CancelGradeMaskGesture();

    void CancelGradeMaskGesture()
    {
        if(gradeStroke==null&&!gradePicking)return;
        gradePicking=false;
        EndGradeDrag();
        SyncGradeMaskTools();DrawGradeGuide();
    }
}
