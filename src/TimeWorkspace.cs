using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using Windows.Storage.Pickers;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static readonly string[] TimeNames=["全局调整","天空","天空 · 线性渐变","地景","地景 · 线性渐变"];
    readonly SolidColorBrush[] timeColors=[Brush(136,189,236),Gold,Brush(199,170,244),Brush(105,208,189),Brush(138,193,203)];
    readonly Button[] layerButtons=new Button[5],trackButtons=new Button[5];
    readonly Canvas[] lanes=new Canvas[5];
    TimeClip? clip;
    string? timeBatchOriginals;
    string? TimeOriginals=>BoundSource?.Originals??timeBatchOriginals;
    TimeKeys keys=TimeKeys.Create("");
    int frameIndex,activeLayer,timeLoaded=-1;
    bool timeUpdating,timeBusy,timePlaying,overlayTime,originalTime,timeExporting,compareLight;
    // Transferring edits only hands responsibility to the film while that
    // revision is still in its bin. Undoing the transfer restores the warning.
    bool timeChanged,timeTransferred;
    bool timeDirty
    {
        get=>timeChanged&&!(timeTransferred&&BoundSource!=null);
        set{timeChanged=value;timeTransferred=false;if(value)timeSelection++;}
    }
    Frame? timeBase;
    CancellationTokenSource timeRead=new(),timeThumbs=new(),timePlayback=new(),timeImport=new(),timeExportJob=new();
    Task timeSeekTask=Task.CompletedTask,timeStripTask=Task.CompletedTask,timePlayTask=Task.CompletedTask;
    readonly SemaphoreSlim timeGate=new(1,1);

    void InitializeTime()
    {
        for(int i=0;i<5;i++)
        {
            int layerId=i;
            Button MakeButton(bool left)
            {
                var button=new Button{Style=(Style)Application.Current.Resources["Tool"],HorizontalAlignment=HorizontalAlignment.Stretch,
                    HorizontalContentAlignment=HorizontalAlignment.Left,Padding=new Thickness(i is 2 or 4?24:8,0,0,0),
                    MinHeight=left?32:18,FontSize=13,Content=TimeNames[i]};
                button.Click+=(_,_)=>SelectTimeLayer(layerId);
                return button;
            }
            TimeLayers.Children.Add(layerButtons[i]=MakeButton(true));
            TimeLabels.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
            TimePaths.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
            var label=trackButtons[i]=MakeButton(false);
            TimeLabels.Children.Add(label);Grid.SetRow(label,i);
            var lane=lanes[i]=new Canvas();
            TimePaths.Children.Add(lane);Grid.SetRow(lane,i);
            lane.Tapped+=(_,e)=>{
                if(clip==null||timeBusy)return;
                SelectTimeLayer(layerId);
                double pos=(e.GetPosition(lane).X-10)/Math.Max(1,lane.ActualWidth-20);
                int target=(int)Math.Round(pos*(clip.Count-1));
                var indices=keys.BasicKeys(layerId,CurrentBasic);
                int closest=indices.Count==0?-1:indices.MinBy(k=>Math.Abs(k-target));
                if(closest>=0&&Math.Abs(closest-pos*(clip.Count-1))*Math.Max(1,lane.ActualWidth-20)/Math.Max(1,clip.Count-1)<7)
                    target=closest;
                SeekTime(target);
            };
        }
        InitializeParameters();
        InitializeGrades();
        AppWindow.Closing+=TimeWindowClosing;
        Highlight(TimeTab,false);
        TimeControls();
    }

    bool closePrompt,allowClose;
    async void TimeWindowClosing(Microsoft.UI.Windowing.AppWindow sender,Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if(allowClose||verifying)return;
        args.Cancel=true;
        if(closePrompt||projectCommand)return;
        if(libraryScan!=null){libraryScan.Cancel();LibraryMessage("正在取消导入，完成后可退出");return;}
        if(librarySending){LibraryMessage("正在交接素材，请稍后退出");return;}
        closePrompt=true;
        try
        {
            StopTimePlay();StopEditPlayback();
            if(framingOpen||jobs.ActiveCount>0||StackLocked||editBusy||timeBusy||proofBusy||repairStrokes.Count>0||photoSaving||surveyReview?.Dirty==true||reviewWorking)
            {
                var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="保存工程并退出？",
                    Content=(surveyReview?.Dirty==true?"尚未另存的巡检复核标记会丢失。\n":"")+
                        $"只保存已应用的编辑。退出将取消任务中心的 {jobs.ActiveCount} 项任务、中止其他计算并丢弃未应用的取景、修正和跟踪草稿。已写入的堆栈断点会保留。",
                    PrimaryButtonText="继续退出",CloseButtonText="返回",DefaultButton=ContentDialogButton.Close};
                if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
            }
            if(framingOpen)CloseFraming(FramingCancel,new());
            if(surveyOpen)HideSurvey();
            FreezeProject(true);
            await DrainSurvey();
            await DrainInspection();
            await jobs.StopAll();
            await reviewPending;
            if(!await CloseProject())return;
            if(editBusy)
            {
                editJob.Cancel();
                await Task.WhenAny(editPending,Task.Delay(TimeSpan.FromSeconds(5)));
            }
            allowClose=true;
            DispatcherQueue.TryEnqueue(()=>Close());
        }
        catch(Exception ex){if(!closed)ProjectStatus(ex.Message,true,true);}
        finally{closePrompt=false;if(!allowClose){jobs.Reopen();FreezeProject(false);}}
    }

    void TimeShortcut(VirtualKey key,VirtualKeyModifiers mods)
    {
        if(key==VirtualKey.O&&mods==VirtualKeyModifiers.Control)TimePick(this,new RoutedEventArgs());
    }
    void TimeMessage(string message="")
    {
        TimeNotice.Text=message;
        TimeAlert.Visibility=message.Length==0?Visibility.Collapsed:Visibility.Visible;
    }
    void LeaveTime()
    {
        CancelCurve();timeProxy=null;timeSelection++;
        CloseTarget();
        proofJob.Cancel();
        CancelGradeMaskGesture();EndLightReference();EndBrush();StopTimePlay();timeRead.Cancel();timeThumbs.Cancel();timeImport.Cancel();
    }
    void EnterTime()
    {
        TimeControls();
        if(clip==null||timeBusy)return;
        DrawTimeTracks();
        if(!timePlaying)SeekTime(frameIndex);
        if(TimeStrip.Children.Count<Math.Min(14,clip.Count))timeStripTask=FillTimeStrip(clip);
    }

    void TimeControls()
    {
        ShowRawLabels();
        RefreshReview();RefreshHistory();
        RefreshSurveyEntry();
        bool has=clip!=null,enabled=has&&!timeBusy;
        TimeFraming.IsEnabled=TimeCoordinates.IsEnabled=enabled;
        TimeCoordinates.Visibility=keys.Crop==null?Visibility.Collapsed:Visibility.Visible;
        TimeCoordinates.Content=TimeSourceSpace?"查看成片":"原图定位";
        Highlight(TimeFraming,keys.Crop!=null);
        TimeWelcome.Visibility=has||timeBusy?Visibility.Collapsed:Visibility.Visible;
        foreach(var button in layerButtons.Concat(trackButtons).Concat(TimeTransport.Children.OfType<Button>()))button.IsEnabled=enabled;
        TimeScrub.IsEnabled=TimeKey.IsEnabled=TimeEv.IsEnabled=TimeMid.IsEnabled=TimeGradientWidth.IsEnabled=TimeBlend.IsEnabled=enabled;
        TimePrevKey.IsEnabled=TimeNextKey.IsEnabled=false;
        LoadTimeKeys.IsEnabled=SaveTimeKeys.IsEnabled=TimeOriginal.IsEnabled=enabled;
        EdgeControls(enabled);
        TimeExport.IsEnabled=enabled||timeExporting&&!edgeBusy;
        TimeExport.Content=timeExporting&&!edgeBusy?"取消导出":"导出预览";
        if(inEdit&&!editBusy)
        {
            EditAdd.IsEnabled=enabled;
            EditGrade.IsEnabled=EditExport.IsEnabled=film.Total>0&&!timeBusy;
        }
        ProofOpen.IsEnabled=TimeMaster.IsEnabled=TimeVideo.IsEnabled=enabled&&!editBusy;
        TimeToEdit.IsEnabled=enabled&&!editBusy;
        TimeUpdateEdit.IsEnabled=enabled&&BoundSource!=null&&!editBusy;
        ProxyStatus.Visibility=has?Visibility.Visible:Visibility.Collapsed;
        ProxyStatus.Text=clip?.Source?.ProxySummary??(clip?.Scale==4?
            (TimeOriginals==null?"堆栈代理  ·  回算需原始 NEF":"堆栈代理  ·  已关联原始 NEF"):"全尺寸堆栈  ·  可直接回算");
        ToolTipService.SetToolTip(ProxyStatus,TimeOriginals);
        GradeBasic.IsEnabled=GradeColor.IsEnabled=GradeLocal.IsEnabled=GradeEnabled.IsEnabled=enabled;
        TimeMask.IsEnabled=enabled&&(LocalGrade!=null||activeLayer!=0||keys.Mask!=null||keys.Edge!=null);
        CompareLight.IsEnabled=enabled&&keys.Light!=null;
        if(originalTime||overlayTime||keys.Light==null)compareLight=false;
        Highlight(CompareLight,compareLight);
        TimeNeedle.Visibility=has?Visibility.Visible:Visibility.Collapsed;
        BatchToTime.IsEnabled=!StackLocked&&!timeBusy;
        Highlight(TimeMask,overlayTime);Highlight(TimeOriginal,originalTime);
        LightControls();
        if(!has)return;
        TimeTitle.Text=$"{clip!.Centers[0]}  –  {clip.Centers[^1]}";
        ToolTipService.SetToolTip(TimeTitle,clip.Folder);
        TimeSource.Text=$"{clip.Count} 帧   ·   {clip.Count/30.0:F2} 秒   ·   30 fps\n{clip.W} × {clip.H}   ·   {(clip.Scale==4?"JPEG":"TIFF")}";
        if(clip.Source is {} sourceData)
        {
            TimeSource.Text=$"{clip.Count} 帧   ·   {clip.Count/30.0:F2} 秒   ·   30 fps\n{(sourceData.Raw?"NEF 显影预览":"TIFF 原片")}  ·  {clip.W} × {clip.H}";
            TimeDetails.Text=sourceData.Raw?"首帧白平衡   ·   RAW 线性测光":"TIFF   ·   sRGB 预览测光";
        }
        if((clip.Source?.Color??clip.Origin?.Color) is {} selected)TimeSource.Text+="\n显影  ·  "+selected.Label;
        TimeBackend.Text=timeDirty?"延时编辑未保存":"30 fps  ·  预览";
        TimeSync();
        DrawTimeTracks();
    }
    void TimeSync()
    {
        if(clip==null)return;
        timeUpdating=true;
        try
        {
            SyncBasicSelector();
            var track=keys.BasicKeys(activeLayer,CurrentBasic);
            bool keyed=track.Contains(frameIndex);
            TimeScrub.Maximum=Math.Max(1,clip.Count-1);
            TimeScrub.Value=frameIndex;
            TimeScrub.IsEnabled=!timeBusy&&clip.Count>1;
            TimeBlend.SelectedIndex=keys.Smooth?0:1;
            TimeCode.Text=TimeClip.Code(frameIndex);
            TimeOrdinal.Text=$"第 {frameIndex+1} / {clip.Count} 帧";
            TimeCenter.Text=keys.Crop!=null&&timeSourceView?"原图定位 · 蒙版与测光":compareLight?"左  去闪前     |     右  当前配方":
                $"{clip.Centers[frameIndex]}   ·   {(originalTime?"调整前":overlayTime?(activeLayer==0&&LocalGrade==null?"天空蒙版预览":"蒙版预览"):"调色预览")}";
            if(clip.Origin is {} origin)
            {
                int sky=2*origin.SkyRadii[frameIndex]+1;
                string range=sky==clip.Sky?$"{sky} 张":$"{sky} 张（计划 {clip.Sky} 张）";
                int kept=origin.GroundMasks is {} masks?System.Numerics.BitOperations.PopCount((uint)masks[frameIndex]):clip.Land;
                string land=kept==clip.Land?$"{kept} 张":$"{kept} 张（计划 {clip.Land} 张）";
                TimeDetails.Text=$"天空 {range}   ·   地景 {land}\n固定分界   ·   合成图调色预览";
            }
            TimeLayerName.Text=TimeNames[activeLayer];
            TimeStatus.Text=$"{TimeKeys.BasicNames[CurrentBasic]}  ·  {(keyed?"当前为关键帧":track.Count==0?"未设置关键帧":"自动过渡值")}   ·   共 {track.Count} 个";
            TimeKey.Content=keyed?"移除关键帧":"添加关键帧";
            TimePrevKey.IsEnabled=!timeBusy&&track.Count>0&&track[0]<frameIndex;
            TimeNextKey.IsEnabled=!timeBusy&&track.Count>0&&track[^1]>frameIndex;
            TimeColor.Visibility=keys.Mask!=null&&activeLayer is 0 or 1 or 3?Visibility.Visible:Visibility.Collapsed;
            TimeGradient.Visibility=activeLayer is 2 or 4?Visibility.Visible:Visibility.Collapsed;
            TimeDirection.Text=activeLayer==2?"上方最强，向下减弱。曝光归零时渐变淡出。":"下方最强，向上减弱。曝光归零时渐变淡出。";
            var grade=keys.At(activeLayer,frameIndex);
            TimeWarm.Value=grade.Warmth*100;TimeSat.Value=grade.Saturation*100;
            TimeWarmLabel.Text=$"{grade.Warmth*100:+0;-0;0}";
            TimeSatLabel.Text=$"{grade.Saturation*100:+0;-0;0}";
            TimeEv.Value=grade.Ev;TimeMid.Value=grade.Center*100;TimeGradientWidth.Value=grade.Width*100;
            TimeEvLabel.Text=$"{grade.Ev:+0.00;-0.00;0.00} EV";
            TimeMidLabel.Text=$"{grade.Center*100:0}%";
            TimeSpanLabel.Text=$"{grade.Width*100:0}%";
            LightFrame();DrawLightReferences();SyncGrades();MoveNeedle();
        }
        finally{timeUpdating=false;}
    }
    double TimeX(int i)=>10+Math.Max(0,TimePaths.ActualWidth-20)*i/Math.Max(1,clip!.Count-1);
    void MoveNeedle()
    {
        if(clip==null)return;
        Canvas.SetLeft(TimeNeedle,TimeX(frameIndex)-1);
        TimeNeedle.Height=TimeCursor.ActualHeight;
        MoveCurveFocus();
    }
    void TimeResized(object sender,SizeChangedEventArgs e){if(ready)DrawTimeTracks();}
    void DrawTimeTracks()
    {
        for(int i=0;i<5;i++)
        {
            var lane=lanes[i];
            lane.Children.Clear();
            bool selected=activeLayer==i;
            var color=timeColors[i];
            Highlight(layerButtons[i],selected);Highlight(trackButtons[i],selected);
            if(!selected)trackButtons[i].Foreground=color;
            lane.Background=selected?Brush(58,49,40):i%2==0?Brush(26,30,34):Brush(30,34,38);
            if(clip==null)continue;
            int field=selected?CurrentBasic:0;
            IList<int> track=keys.BasicKeys(i,field);
            if(!selected)
            {
                var union=Enumerable.Range(0,5).Where(c=>keys.Supports(i,c)).SelectMany(c=>keys.BasicKeys(i,c)).Distinct().Order().ToArray();
                track=union;
            }
            layerButtons[i].Content=TimeNames[i]+(track.Count==0?"":$"     ◆  {track.Count}");
            if(track.Count==0)continue;
            double y=lane.ActualHeight/2;
            float Sample(int index)=>TimeKeys.Basic(keys.At(i,index),field);
            double Y(int index)=>y-Math.Max(0,y-7)*(field switch{0=>Sample(index)/3,1 or 2=>Sample(index),4=>Sample(index)-1,_=>Sample(index)*2-1});
            var rule=new Microsoft.UI.Xaml.Shapes.Polyline{Points=new PointCollection(),Stroke=color,StrokeThickness=1.25,Opacity=.82};
            int samples=Math.Min(clip.Count,Math.Max(2,(int)lane.ActualWidth));
            for(int k=0;k<samples;k++)
            {
                int index=(int)Math.Round((double)k*(clip.Count-1)/Math.Max(1,samples-1));
                rule.Points.Add(new Windows.Foundation.Point(TimeX(index),Y(index)));
            }
            lane.Children.Add(rule);
            double last=-10;
            foreach(int frame in track)
            {
                double x=TimeX(frame);
                if(x-last<3)continue;
                last=x;
                var mark=new Border{Background=color,Width=9,Height=9,RenderTransformOrigin=new Windows.Foundation.Point(.5,.5),
                    RenderTransform=new RotateTransform{Angle=45}};
                Canvas.SetLeft(mark,x-4.5);Canvas.SetTop(mark,Y(frame)-4.5);lane.Children.Add(mark);
                ToolTipService.SetToolTip(mark,selected?$"第 {frame+1} 帧   ·   {TimeKeys.BasicNames[field]} {Sample(frame):0.00}":
                    $"第 {frame+1} 帧   ·   "+string.Join(" / ",Enumerable.Range(0,5).Where(c=>keys.Supports(i,c)&&keys.BasicKeys(i,c).Contains(frame)).Select(c=>TimeKeys.BasicNames[c])));
            }
        }
        DrawGradeLane();PositionReviewBand();DrawExposureCurve();
        MoveNeedle();
    }
    void SelectTimeLayer(int i)
    {
        StopTimePlay();
        EndBrush();EndLightReference();
        if(i is 2 or 4)gradeTab=0;
        if(gradeTab!=0)overlayTime=false;
        if(activeLayer!=i)basicField=0;
        activeLayer=i;
        if(i!=0)meterGround=i>=3;
        if(i==0)overlayTime=false;
        TimeControls();
        SeekTime(frameIndex);
    }
    void TimeKeyClick(object sender,RoutedEventArgs e)
    {
        if(clip==null||timeBusy)return;
        int id=CurrentBasic;
        bool remove=keys.BasicKeys(activeLayer,id).Contains(frameIndex);
        ApplyBasic(id,remove?null:TimeKeys.Basic(keys.At(activeLayer,frameIndex),id),(remove?"移除":"添加")+TimeKeys.BasicNames[id]+"键");
    }
    void TimeJump(object sender,RoutedEventArgs e)
    {
        var indices=keys.BasicKeys(activeLayer,CurrentBasic);
        SeekTime(ReferenceEquals(sender,TimePrevKey)?indices.LastOrDefault(k=>k<frameIndex,frameIndex):indices.FirstOrDefault(k=>k>frameIndex,frameIndex));
    }
    void TimeAdjust(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!ready||clip==null||timeUpdating||timeBusy)return;
        var grade=keys.At(activeLayer,frameIndex);
        var next=ReferenceEquals(sender,TimeEv)?grade with{Ev=(float)e.NewValue}:
            ReferenceEquals(sender,TimeWarm)?grade with{Warmth=(float)e.NewValue/100}:
            ReferenceEquals(sender,TimeSat)?grade with{Saturation=(float)e.NewValue/100}:
            ReferenceEquals(sender,TimeMid)?grade with{Center=(float)(e.NewValue/100)}:grade with{Width=(float)(e.NewValue/100)};
        int id=ReferenceEquals(sender,TimeEv)?0:ReferenceEquals(sender,TimeWarm)?1:ReferenceEquals(sender,TimeSat)?2:ReferenceEquals(sender,TimeMid)?3:4;
        string field=TimeKeys.BasicNames[id];
        ApplyBasic(id,TimeKeys.Basic(next,id),field,"basic/"+field);
    }
    void SetTimeKey(TimeGrade? value,string label,string? group=null)
    {
        if(clip==null||timeBusy)return;
        var tracks=keys.Tracks.ToArray();
        var prior=tracks[activeLayer];
        if(prior.TryGetValue(frameIndex,out var old)?old==value:value==null)return;
        var track=tracks[activeLayer]=new SortedList<int,TimeGrade>(prior);
        if(value is {} grade)track[frameIndex]=grade;
        else track.Remove(frameIndex);
        RememberTimeMask($"{TimeNames[activeLayer]} · {label} · 第 {frameIndex+1} 帧",group);
        keys=keys with{Tracks=tracks};
        TimeEdited();
    }
    void TimeBlendChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||clip==null||timeUpdating||timeBusy)return;
        if(TimeBlend.SelectedIndex<0||keys.Smooth==(TimeBlend.SelectedIndex==0))return;
        RememberTimeMask("改变关键帧插值");
        keys=keys with{Smooth=TimeBlend.SelectedIndex==0};
        TimeEdited();
    }
    void TimeEdited()
    {
        timeDirty=true;originalTime=false;
        StopTimePlay();TimeControls();SeekTime(frameIndex);
    }
    void TimeCompare(object sender,RoutedEventArgs e)
    {
        EndLightReference();EndBrush();
        if(ReferenceEquals(sender,CompareLight)){compareLight=!compareLight;originalTime=overlayTime=false;}
        else if(ReferenceEquals(sender,TimeMask)){overlayTime=!overlayTime;originalTime=false;}
        else{originalTime=!originalTime;overlayTime=false;}
        TimeControls();SeekTime(frameIndex);
    }
    void TimeStep(object sender,RoutedEventArgs e)
    {
        if(clip==null)return;
        SeekTime(((Button)sender).Tag switch{"first"=>0,"last"=>clip.Count-1,"prev"=>frameIndex-1,_=>frameIndex+1});
    }
    void TimeSeek(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(ready&&!timeUpdating&&!timeBusy)SeekTime((int)e.NewValue);
    }
    void SeekTime(int index)
    {
        if(clip==null||!inTime||timeBusy)return;
        StopTimePlay();
        timeSeekTask=ShowTimeFrame(Math.Clamp(index,0,clip.Count-1));
    }

    async Task ShowTimeFrame(int index)
    {
        var current=clip!;
        var ct=Renew(ref timeRead);
        bool playback=timePlaying;
        if(!playback)
        {
            frameIndex=index;
            TimeSync();
            if(timeLoaded!=index){
                TimeCenter.Text=$"{current.Centers[index]}   ·   正在读取";
                TimeImage.Opacity=.4;
            }
        }
        var sourceFrame=timeLoaded==index?timeBase:null;
        var recipe=keys;
        var crop=TimeSourceSpace?null:recipe.Crop;
        bool before=originalTime,compare=compareLight;
        int overlay=!overlayTime?0:LocalGrade is {} local?5+Array.IndexOf(recipe.Grades!,local):
            activeLayer==0&&(recipe.Mask!=null||recipe.Edge!=null)?1:activeLayer;
        if(overlay!=0)overlay+=100*timeLook;
        bool showPins=!playback&&gradeTab==2&&TimeDots.IsChecked==true;
        try
        {
            await timeGate.WaitAsync(ct);
            try
            {
                var pair=await Task.Run(async ()=>{
                    var raw=sourceFrame??await current.Read(index,1280,ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if(showPins)PrimePins(recipe,index,ct);
                    var image=compare?LightComparison(current,raw,recipe with{Crop=crop},index,ct):
                        (before?raw:InspectTime(current,raw,recipe,index,overlay,ct)).Framed(crop,ct,overlay!=0);
                    return (raw,image);
                },ct);
                ct.ThrowIfCancellationRequested();
                if(closed||!inTime||current!=clip)return;
                timeRenderedCrop=crop;timeBase=pair.raw;timeLoaded=frameIndex=index;
                TimeImage.Source=pair.image.ToImage();
                TimeImage.Opacity=1;
                if(!playback&&recipe.Edge is {} edge&&TimeSelection.EncodedSize(recipe.Grades)+4L*edge.Sky.Packed.Length/3>100_000_000)
                    TimeMessage("原片选区接近配方容量上限。细化配方上限 112 MB，剪辑工程上限 128 MB。");
                if(!playback&&recipe.Version==9&&TimeSelection.EncodedSize(recipe.Grades)>32_000_000)
                    TimeMessage("选区数据已超过 32 MB。关键帧文件上限 40 MB，建议先加入剪辑保存工程或减少选区键。");
                TimeSync();
            }
            finally{timeGate.Release();}
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested||closed)return;
            StopTimePlay();timeLoaded=-1;TimeImage.Source=null;DrawGradeGuide();TimeMessage(ex.Message);
        }
    }

    // Both views use the same source frame, grade, mask and presentation time.
    // Only the light correction differs. Export never uses this preview surface.
    static Frame LightComparison(TimeClip current,Frame raw,TimeKeys recipe,int index,CancellationToken ct=default)
    {
        var left=current.Output(raw,recipe with{Light=null},index,ct);
        var right=current.Output(raw,recipe,index,ct);
        int stride=left.Width*4;
        var data=new byte[left.Bgra.Length*2];
        for(int y=0;y<left.Height;y++)
        {
            Buffer.BlockCopy(left.Bgra,y*stride,data,2*y*stride,stride);
            Buffer.BlockCopy(right.Bgra,y*stride,data,(2*y+1)*stride,stride);
        }
        return left with{Bgra=data,Width=2*left.Width};
    }

    void StopTimePlay()
    {
        bool stopped=timePlaying;
        if(stopped)timeRead.Cancel();
        timePlayback.Cancel();
        timePlaying=false;
        TimePlayIcon.Glyph="\uE768";
        if(ready&&stopped&&gradeTab!=0)TimeSync();
    }
    void TimePlayClick(object sender,RoutedEventArgs e)
    {
        if(timePlaying)StopTimePlay();
        else if(clip!=null&&!timeBusy)timePlayTask=PlayTime();
    }
    async Task FillTimeStrip(TimeClip current)
    {
        var ct=Renew(ref timeThumbs);
        TimeStrip.Children.Clear();TimeStrip.ColumnDefinitions.Clear();
        int n=Math.Min(14,current.Count);
        for(int i=0;i<n;i++)TimeStrip.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        try
        {
            for(int i=0;i<n;i++)
            {
                int index=(int)Math.Round(i*(current.Count-1.0)/Math.Max(1,n-1));
                var frame=await Task.Run(()=>current.Read(index,224,ct),ct);
                if(ct.IsCancellationRequested||closed)return;
                var thumb=new Image{Stretch=Stretch.UniformToFill,Source=frame.ToImage(),Margin=new Thickness(1,0,0,0)};
                thumb.Tapped+=(_,_)=>{if(!timeBusy&&clip==current)SeekTime(index);};
                ToolTipService.SetToolTip(thumb,$"第 {index+1} 帧   ·   {current.Centers[index]}");
                if(i==0)TimePoster.Source=thumb.Source;
                Grid.SetColumn(thumb,i);TimeStrip.Children.Add(thumb);
            }
        }
        catch(Exception ex){if(!ct.IsCancellationRequested&&!closed)TimeMessage(ex.Message);}
    }
    async Task<bool> ReplaceTimeEdits()
    {
        if(!timeDirty)return true;
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="当前延时编辑尚未保存",
            Content="继续会放弃当前编辑。可以先返回工作台保存关键帧。",PrimaryButtonText="放弃并继续",
            CloseButtonText="返回",DefaultButton=ContentDialogButton.Close};
        return await dialog.ShowAsync()==ContentDialogResult.Primary;
    }
    async Task<string?> TimeFolder()
    {
        var picker=new FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        return (await picker.PickSingleFolderAsync())?.Path;
    }
    async void FromBatch(object sender,RoutedEventArgs e)=>await OpenBatchTime();
    async Task OpenBatchTime()
    {
        if(batchResult==null||StackLocked||timeBusy)return;
        string folder=batchResult.Folder;
        int target=(int)BatchCursor.Value-1;
        var inputs=batchInputs;
        SetWorkspace(Workbench.Time);
        await OpenTime(folder,target,batch:inputs);
    }
    static string VerifyBatchOriginals(TimeClip current,StackInput[] inputs,CancellationToken ct)
    {
        if(inputs.Length==0||current.Origin is not {} origin)throw new IOException("没有本次堆栈的选片记录");
        string root=Path.GetDirectoryName(inputs[0].Path)!;
        var verified=origin.Bind(current,root,ct);
        if(!verified.Inputs.SequenceEqual(inputs))throw new IOException("原片与本次堆栈的选片记录不匹配");
        return root;
    }
    async void TimePick(object sender,RoutedEventArgs e)
    {
        if(timeBusy)return;
        StopTimePlay();
        try{if(await TimeFolder() is string folder&&inTime&&!closed)await OpenTimeFolder(folder);}
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }
    async Task OpenTime(string folder,int target=0,string[]? ordinary=null,StackInput[]? batch=null,
        (TimeClip Clip,LightCurve Light)? prepared=null)
    {
        if(timeBusy||!inTime||closed||framingOpen||surveyOpen)return;
        timeSelection++;
        if(ordinary!=null&&prepared==null)
        {
            StopTimePlay();
            try{await PrepareSequence(ordinary,true,target);}
            catch(Exception ex){if(inTime&&!closed)TimeMessage($"无法打开序列   {ex.Message}");}
            return;
        }
        StopTimePlay();timeRead.Cancel();
        var ct=Renew(ref timeImport);
        timeBusy=true;TimeControls();TimeMessage("核对中心原片、时码与输出帧…");
        try
        {
            var existing=batch!=null&&clip?.Source==null&&clip?.Folder==folder?clip:null;
            TimeClip current;
            LightCurve? light=null;
            if(existing!=null)current=existing;
            else if(prepared!=null)(current,light)=prepared.Value;
            else current=await Task.Run(()=>TimeClip.Open(folder,ct),ct);
            target=Math.Clamp(target,0,current.Count-1);
            string? originals=null;
            string notice="";
            if(batch!=null&&current.Scale==4)
            {
                TimeMessage("正在核对本次堆栈的原始 NEF…");
                try{originals=await Task.Run(()=>VerifyBatchOriginals(current,batch,ct),ct);}
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException)
                {
                    notice=$"未能继承本次堆栈的原片   ·   {ex.Message}";
                }
            }
            ct.ThrowIfCancellationRequested();
            if(existing!=null)
            {
                timeBatchOriginals=originals;frameIndex=target;
                TimeMessage(notice);
                return;
            }
            var first=await Task.Run(()=>current.Read(target,1280,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(!await ReplaceTimeEdits()){TimeMessage();return;}
            ct.ThrowIfCancellationRequested();
            var fresh=TimeKeys.Create(current.Id);
            if(light!=null)fresh=fresh.WithLight(light) with{Version=3,Mask=current.Source!.AutoMask,ContentId=current.Source.ContentId};
            var bitmap=(light==null?first:current.Apply(first,fresh,target)).ToImage();
            EndBrush();undoSky=null;
            ResetGradeSelection();editBound=null;clip=current;keys=fresh;timeBatchOriginals=originals;
            meterGround=false;basicField=0;activeLayer=ordinary==null?1:0;timeDirty=originalTime=overlayTime=compareLight=false;
            frameIndex=timeLoaded=target;timeBase=first;TimeImage.Opacity=1;
            TimeImage.Source=bitmap;TimePoster.Source=null;
            timeStripTask=FillTimeStrip(current);
            TimeMessage(notice);
        }
        catch(Exception)when(ct.IsCancellationRequested){if(!closed)TimeMessage("已取消导入，原有序列未更改");}
        catch(Exception ex){if(!closed)TimeMessage($"无法打开序列   {ex.Message}");}
        finally
        {
            timeBusy=false;
            if(!closed){
                LightProgress.Visibility=Visibility.Collapsed;
                TimeControls();
                if(inTime&&clip!=null&&timeLoaded!=frameIndex)SeekTime(frameIndex);
            }
        }
    }
    static string NewTimeName()=>DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+"_"+Guid.NewGuid().ToString("N")[..8];
    async void TimeSaveClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null)return;
        StopTimePlay();
        try{await SaveKeysToFolder();}
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }
    async Task<bool> SaveKeysToFolder()
    {
        var current=clip;
        if(await TimeFolder() is not string root||closed||clip!=current||timeBusy)return false;
        var path=Path.Combine(root,$"TimeCraft-Keys-{NewTimeName()}.json");
        keys.Write(path);
        timeSaveEpoch++;timeHistory.EndGroup();
        timeDirty=false;TimeControls();TimeMessage($"已保存   {Path.GetFileName(path)}");
        return true;
    }
    async void TimeLoadClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null)return;
        StopTimePlay();
        try
        {
            var current=clip;
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".json");
            if((await picker.PickSingleFileAsync())?.Path is not string path||closed||!inTime||clip!=current||timeBusy)return;
            var restored=await Task.Run(()=>TimeKeys.Read(path,current));
            if(closed||!inTime||clip!=current||timeBusy)return;
            if(!await ReplaceTimeEdits()||closed||!inTime||clip!=current||timeBusy)return;
            ApplyTimeRecipe(restored);
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }
    void ApplyTimeRecipe(TimeKeys restored)
    {
        EndBrush();EndLightReference();
        RememberTimeMask("载入关键帧文件");
        undoSky=null;lightDraft=null;
        ResetGradeSelection(newSource:false);
        keys=restored;timeDirty=originalTime=overlayTime=compareLight=false;
        timeSelection++;
        TimeControls();TimeMessage(restored.Grades?.Any(g=>g.Motion?.Review!=null)==true?
            "已载入跟踪记录。选择对应的局部蒙版，点「继续复核跟踪」":"已载入关键帧");
        SeekTime(frameIndex);
    }
    async void TimeExportClick(object sender,RoutedEventArgs e)
    {
        if(timeExporting){timeExportJob.Cancel();return;}
        if(timeBusy||clip==null)return;
        StopTimePlay();
        try
        {
            var current=clip;
            if(await TimeFolder() is not string root||closed||!inTime||clip!=current||timeBusy)return;
            await ExportTime(root);
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }
    async Task<string?> ExportTime(string root,Action<int,Frame,Frame>? inspect=null)
    {
        var current=clip!;
        EndBrush();
        var recipe=keys.Snapshot();
        var ct=Renew(ref timeExportJob);
        StopTimePlay();
        string folder=Path.Combine(root,"TimeCraft-Preview-"+NewTimeName());
        timeBusy=timeExporting=true;TimeControls();
        int saved=0;
        try
        {
            if(Directory.Exists(folder))throw new IOException("目标任务已存在");
            Directory.CreateDirectory(folder);
            recipe.Write(Path.Combine(folder,"keyframes.json"));
            for(int i=0;i<current.Count;i++)
            {
                ct.ThrowIfCancellationRequested();
                TimeMessage($"导出预览   {i+1} / {current.Count}   ·   30 fps");
                int n=i;
                await Task.Run(async ()=>{
                    using var hold=current.Source==null?null:await current.Source.Verified(n,ct);
                    var raw=await current.Read(n,1280,ct).ConfigureAwait(false);
                    var image=current.Output(raw,recipe,n,ct);
                    inspect?.Invoke(n,raw,image);
                    ct.ThrowIfCancellationRequested();
                    await Develop.SaveProxy(Path.Combine(folder,$"frame-{n+1:D6}.jpg"),image,ct.ThrowIfCancellationRequested);
                },ct);
                saved++;
            }
            ct.ThrowIfCancellationRequested();
            await Task.Run(()=>current.ValidateFiles(ct),ct);
            using(var report=new FileStream(Path.Combine(folder,"preview.json.part"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                System.Text.Json.JsonSerializer.Serialize(report,new{version=2,frames=saved,fps=30,sequence=current.Id,centers=current.Centers,
                    captureTimes=current.Source?.Raw==true?current.Source.Capture:null,
                    skyEv=recipe.Light?.Layers==null&&recipe.Light?.GlobalPins==null?null:Enumerable.Range(0,saved).Select(i=>recipe.Light.LayerEv(i,true)).ToArray(),
                    groundEv=recipe.Light?.Layers==null&&recipe.Light?.GlobalPins==null?null:Enumerable.Range(0,saved).Select(i=>recipe.Light.LayerEv(i,false)).ToArray(),
                    compensationEv=recipe.Light==null?null:Enumerable.Range(0,saved).Select(recipe.Light.Ev).ToArray()});
                report.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(Path.Combine(folder,"preview.json.part"),Path.Combine(folder,"preview.json"),false);
            if(!closed)TimeMessage($"已导出 {saved} 帧和关键帧   ·   {folder}");
            return folder;
        }
        catch(Exception ex)
        {
            if(!closed)TimeMessage($"{(ct.IsCancellationRequested?"已取消":ex.Message)}   ·   已写入 {saved} 帧，序列未完成");
            return null;
        }
        finally
        {
            timeBusy=timeExporting=false;
            if(!closed)TimeControls();
        }
    }
}
