using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool lightUpdating;
    async void PickLandscape(object sender,RoutedEventArgs e)
    {
        if(timeBusy||!inTime)return;
        StopTimePlay();
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreach(string ext in new[]{".nef",".tif",".tiff"})picker.FileTypeFilter.Add(ext);
            var files=await picker.PickMultipleFilesAsync();
            if(files.Count>0&&!closed&&inTime)await OpenTime("",0,files.Select(f=>f.Path).ToArray());
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }
    async Task OpenTimeFolder(string folder)
    {
        if(timeBusy||!inTime||closed)return;
        if(new[]{"complete.json","incomplete.json","plan.json","frames.jsonl"}.Any(n=>File.Exists(Path.Combine(folder,n))))
        {
            await OpenTime(folder);
            return;
        }
        var files=await Task.Run(()=>Directory.EnumerateFiles(folder).Where(Reader.Supports).ToArray());
        if(closed||timeBusy||!inTime)return;
        var groups=Landscape.Groups(files);
        if(groups.Count==0){TimeMessage("未找到至少 3 张连续编号的 NEF 或 TIFF，也未找到已完成的堆栈任务。");return;}
        int group=0;
        if(groups.Count>1||groups[0].Length!=files.Length)
        {
            var options=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch};
            foreach(var g in groups)
                options.Items.Add($"{Path.GetFileName(g[0])} — {Path.GetFileName(g[^1])}   ·   {g.Length} 张");
            options.SelectedIndex=0;
            var content=new StackPanel{Spacing=12};
            content.Children.Add(new TextBlock{Text=$"发现 {files.Length} 张素材，存在断号、分组或非序列照片。只导入下方选中的连续段。",TextWrapping=TextWrapping.Wrap});
            content.Children.Add(options);
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="选择连续拍摄的一段",Content=content,
                PrimaryButtonText="导入并分析",CloseButtonText="取消"};
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed||timeBusy||!inTime)return;
            group=options.SelectedIndex;
        }
        await OpenTime(folder,0,groups[group]);
    }
    void CancelLight(object sender,RoutedEventArgs e)
    {
        if(!timeBusy&&timeProxy!=null)jobs.Cancel(timeProxy);
        else timeImport.Cancel();
    }
    IProgress<int> LightStart(int count,CancellationToken ct,int framesPerPass=0)
    {
        LightBar.Maximum=count;LightBar.Value=0;
        LightProgressText.Text=$"准备读取 {(framesPerPass>0?framesPerPass:count)} 帧…";
        LightProgress.Visibility=Visibility.Visible;
        return new Progress<int>(i=>{
            if(!closed&&!ct.IsCancellationRequested&&LightProgress.Visibility==Visibility.Visible)
            {
                LightBar.Value=i;
                if(framesPerPass>0)
                {
                    int pass=(i-1)/framesPerPass;
                    string step=pass==0?"原始测光与事件检测":$"第 {pass} 轮渲染与重测";
                    LightProgressText.Text=$"{step}    {(i-1)%framesPerPass+1} / {framesPerPass}";
                }
                else LightProgressText.Text=$"核对代理与亮度    {i} / {count}";
            }
        });
    }
    async void AnalyzeLight(object sender,RoutedEventArgs e)=>await AnalyzeTime();
    async Task AnalyzeTime()
    {
        var current=clip;
        if(!inTime||timeBusy||current==null||current.Count<3)return;
        var options=LightOptions;
        EndLightReference();
        StopTimePlay();timeRead.Cancel();
        var ct=Renew(ref timeImport);
        timeBusy=true;TimeControls();TimeMessage();
        var progress=LightStart(checked(current.Count*options.FramePasses),ct,current.Count);
        try
        {
            var recipe=keys.Snapshot();
            var result=await Task.Run(()=>LayerLight.Analyze(current,recipe,progress,ct,options),ct);
            ct.ThrowIfCancellationRequested();
            if(closed||current!=clip||!inTime)return;
            RememberTimeMask("分析亮度与分层去闪");
            keys=keys.WithLight(result);lightDraft=null;meterGround=activeLayer>=3;
            timeDirty=true;originalTime=overlayTime=false;
        }
        catch(Exception ex){if(!closed)TimeMessage(ct.IsCancellationRequested?"已取消分析，保留原有编辑":ex.Message);}
        finally
        {
            timeBusy=false;
            if(!closed)
            {
                LightProgress.Visibility=Visibility.Collapsed;
                TimeControls();
                if(inTime)SeekTime(frameIndex);
            }
        }
    }

    void LightLayout()
    {
        bool measured=keys.Light!=null;
        bool shortWindow=Root.ActualHeight<810;
        TimeBottom.Height=new GridLength(BottomSize(Workbench.Time,Root.ActualHeight,
            !measured?(shortWindow?215:268):(shortWindow?284:332),measured));
        LightRow.Height=new GridLength(!measured?0:(shortWindow?64:78));
    }
    bool meterGround;
    LightBand? SelectedBand=>keys.Light?.Layers is {Split:true} p?(meterGround?p.Ground:p.Sky):null;
    void LightControls()
    {
        var curve=keys.Light;
        bool ordinary=clip?.Source!=null,enabled=clip!=null&&!timeBusy;
        lightUpdating=true;
        try
        {
            LightEnable.IsEnabled=enabled&&curve!=null;
            LightEnable.IsOn=curve?.Enabled==true;
            var pair=curve?.Layers;
            var band=SelectedBand;
            bool stale=pair?.Stale==true;
            LightAnalyze.Visibility=clip==null?Visibility.Collapsed:Visibility.Visible;
            LightAnalyze.Content=stale?"蒙版已改 · 重新分析天地":pair==null?"分析天空与地景":"重新分析天地";
            LightReferenceControls(enabled,pair);
            LightGuard.Visibility=LightAnalyze.Visibility;
            LightGuard.IsEnabled=enabled&&clip!.Count>=3&&timeProxy==null;
            LightAnalyze.IsEnabled=enabled&&clip!.Count>=3;
            LightSplit.Visibility=pair==null?Visibility.Collapsed:Visibility.Visible;
            LightSplit.IsChecked=band!=null;LightSplit.IsEnabled=enabled;
            LayerMeter.Visibility=band!=null?Visibility.Visible:Visibility.Collapsed;
            GlobalMeter.Visibility=band==null?Visibility.Visible:Visibility.Collapsed;
            LightLegendTitle.Text=band==null?"亮度曲线  ·  EV":meterGround?"地景  ·  EV":"天空  ·  EV";
            LightLegendAfter.Text=band==null?"━ 目标":curve?.Enabled==true&&band.Rendered!=null?"━ 重测":"━ 应用";
            if(band!=null)
            {
                Highlight(MeterSky,!meterGround);Highlight(MeterGround,meterGround);
                MeterSky.IsEnabled=MeterGround.IsEnabled=enabled;
                BandEnabled.IsChecked=band.Enabled;EventGuard.IsChecked=band.Protect;
                BandEnabled.Content=meterGround?"启用地景去闪":"启用天空去闪";
                BandEnabled.IsEnabled=EventGuard.IsEnabled=PinEvent.IsEnabled=enabled&&band.Available&&!stale;
                NextEvent.IsEnabled=enabled&&!stale&&(band.Events.Any(x=>x!=0)||band.Manual.Any(x=>x!=0));
            }
            LightLegend.Visibility=curve!=null?Visibility.Visible:Visibility.Collapsed;
            LightSettings.Visibility=curve!=null&&(!ordinary||activeLayer==0||pair!=null)?Visibility.Visible:Visibility.Collapsed;
            LightRegion.IsEnabled=LightRadius.IsEnabled=LightStrength.IsEnabled=enabled&&curve!=null&&(band==null||band.Available&&!stale);
            if(curve!=null)
            {
                LightRegion.SelectedIndex=curve.Region;
                LightRadius.Value=band?.Radius??curve.Radius;LightStrength.Value=band?.Strength??curve.Strength;
                LightAmount.Text=$"{LightStrength.Value}%";LightRange.Text=$"前后各 {LightRadius.Value} 帧";
            }
            TimeTake.Text=ordinary?"按文件编号排列  ·  一张一帧":clip==null?"支持 NEF、TIFF 与已完成的堆栈":"按堆栈中心帧排列";
            TimeVideoTitle.Text=ordinary?"V1    风光序列":"V1    堆栈原画";
            SkyControls(enabled);
            LightLayout();
            DrawLight();
        }
        finally{lightUpdating=false;}
    }
    void LightFrame()
    {
        ReleaseGuard.Visibility=keys.Light?.GlobalPins?[frameIndex]>0?Visibility.Visible:Visibility.Collapsed;
        ReleaseGuard.IsEnabled=!timeBusy;
        if(keys.Light is not {} curve)return;
        if(SelectedBand is {} band)
        {
            int i=frameIndex;
            PinEvent.Content=band.Manual[i]!=0?"取消手动保护":"保护本帧";
            bool stale=curve.Layers!.Stale;
            LightValue.Text=stale||!band.Available?"—":$"{band.Levels[i]:F3} → {(curve.Enabled?band.Visual(i):band.Levels[i]):F3}";
            string kind=band.Manual[i]!=0?"手动标记":(band.Events[i]&LightBand.Line)!=0?"短暂亮线候选":band.Events[i]!=0?"短时亮光":"";
            bool exposure=band.ExposureMarkers.Length>i&&band.ExposureMarkers[i];
            bool jump=band.Steps.Length>i&&band.Steps[i];
            EventInfo.Text=stale?"蒙版已更改，分层去闪已暂停":!band.Available?"有效区域不足，本层不补偿":
                kind==""?exposure?(band.ExposureHints![i]>1?$"相机调档 {Twilight.Stops(band.ExposureHints[i]):+0.00;-0.00;0.00} EV  ·  {(jump?"阶跃过渡":"无明显阶跃")}":"疑似曝光阶跃  ·  请复查"):
                "蓝色区间标记事件，点击曲线定位":kind+(band.Locked(i)?"  ·  本层保护中":"  ·  自动保护已关");
            LightApplied.Text=!curve.Enabled?"已关去闪":$"天空 {curve.LayerEv(i,true):+0.000;-0.000;0.000}   地景 {curve.LayerEv(i,false):+0.000;-0.000;0.000} EV";
            return;
        }
        LightValue.Text=$"{curve.Original(frameIndex):F3}  →  {curve.Target(frameIndex):F3}";
        if(curve.GlobalPins?[frameIndex]>0&&curve.Enabled)
        {
            LightApplied.Text=$"巡检保护  ·  天空 {curve.LayerEv(frameIndex,true):+0.000;-0.000;0.000}   地景 {curve.LayerEv(frameIndex,false):+0.000;-0.000;0.000} EV";
            return;
        }
        LightApplied.Text=curve.Enabled?$"本帧补偿   {curve.Ev(frameIndex):+0.000;-0.000;0.000} EV":"已关去闪   ·   保留目标曲线";
    }
    void ReleaseGlobalGuard(object sender,RoutedEventArgs e)
    {
        if(timeBusy||keys.Light is not {GlobalPins:{} old} curve||old[frameIndex]==0)return;
        var pins=old.ToArray();pins[frameIndex]=0;
        RememberTimeMask($"解除巡检保护 · 第 {frameIndex+1} 帧");
        keys=keys.WithLight(curve with{GlobalPins=pins.Any(v=>v!=0)?pins:null});
        TimeEdited();
    }
    void SelectMeter(object sender,RoutedEventArgs e)
    {
        if(timeBusy||SelectedBand==null)return;
        meterGround=ReferenceEquals(sender,MeterGround);
        LightControls();LightFrame();
    }
    void SplitClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||keys.Light is not {Layers:{} p} curve)return;
        if(p.Split==(LightSplit.IsChecked==true))return;
        RememberTimeMask(p.Split?"切换到全局去闪":"切换到天地分层去闪");
        var next=p with{Split=LightSplit.IsChecked==true};
        keys=keys.WithLight(curve with{Layers=curve.TransferPins(next),GlobalPins=null});
        TimeEdited();
    }
    void SaveBand(LightBand next)
    {
        var curve=keys.Light!;
        var pair=curve.Layers!;
        // Changing either side can affect the residual measured by the other
        // side near a feathered boundary. Fall back to the initial fits.
        var other=meterGround?pair.Sky:pair.Ground;
        if(other.Rendered!=null)other=other.Fit();
        keys=keys.WithLight(curve with{Layers=meterGround?pair with{Sky=other,Ground=next}:pair with{Sky=next,Ground=other}});
        TimeEdited();
    }
    void BandClick(object sender,RoutedEventArgs e)=>EditLight();
    void PinClick(object sender,RoutedEventArgs e)
    {
        if(!timeBusy&&SelectedBand is {} band)
        {
            var next=band.Pin(frameIndex);
            RememberTimeMask($"标记{(meterGround?"地景":"天空")}光照事件 · 第 {frameIndex+1} 帧");
            SaveBand(next);
        }
    }
    void JumpEvent(object sender,RoutedEventArgs e)
    {
        if(timeBusy||SelectedBand is not {} b)return;
        int Tag(int i)=>b.Events[i]|(b.Manual[i]<<2);
        for(int d=1;d<=b.Events.Length;d++)
        {
            int i=(frameIndex+d)%b.Events.Length;
            if(Tag(i)!=0&&(i==0||Tag(i)!=Tag(i-1))){StopTimePlay();SeekTime(i);return;}
        }
    }
    void LightToggle(object sender,RoutedEventArgs e)=>EditLight();
    void LightChanged(object sender,RangeBaseValueChangedEventArgs e)=>EditLight(ReferenceEquals(sender,LightRadius)?"去闪半径":"去闪强度");
    void LightZone(object sender,SelectionChangedEventArgs e)=>EditLight();
    void EditLight(string? field=null)
    {
        if(!ready||lightUpdating||timeBusy||keys.Light is not {} curve||LightRegion.SelectedIndex<0)return;
        if(SelectedBand is {} band)
        {
            var next=band with{Enabled=BandEnabled.IsChecked==true,Protect=EventGuard.IsChecked==true,
                Radius=(int)LightRadius.Value,Strength=(int)LightStrength.Value};
            if(next==band&&curve.Enabled==LightEnable.IsOn)return;
            string layer=meterGround?"地景":"天空";
            RememberTimeMask(layer+" · "+(field??"去闪设置"),field==null?null:layer+field);
            keys=keys.WithLight(curve with{Enabled=LightEnable.IsOn});
            if(next==band)TimeEdited();
            else SaveBand(next.Fit());
            return;
        }
        if(curve.Region==LightRegion.SelectedIndex&&curve.Radius==(int)LightRadius.Value&&
            curve.Strength==(int)LightStrength.Value&&curve.Enabled==LightEnable.IsOn)return;
        var fit=curve.Update(LightRegion.SelectedIndex,(int)LightRadius.Value,(int)LightStrength.Value,LightEnable.IsOn);
        RememberTimeMask("全局 · "+(field??"去闪设置"),field);
        keys=keys.WithLight(fit);
        TimeEdited();
    }
    void LightResize(object sender,SizeChangedEventArgs e){if(ready)DrawLight();}
    void LightTap(object sender,TappedRoutedEventArgs e)
    {
        if(clip==null||timeBusy)return;
        var x=(e.GetPosition(LightPlot).X-10)/Math.Max(1,LightPlot.ActualWidth-20);
        SeekTime((int)Math.Round(x*(clip.Count-1)));
    }
    void DrawLight()
    {
        LightPlot.Children.Clear();
        if(keys.Light is not {} curve||LightPlot.ActualHeight<16||LightPlot.ActualWidth<30)return;
        var band=SelectedBand;
        if(band!=null&&(!band.Available||curve.Layers!.Stale))return;
        float Original(int i)=>band?.Levels[i]??curve.Original(i);
        float Target(int i)=>band==null?curve.Target(i):curve.Enabled?band.Visual(i):band.Levels[i];
        double width=LightPlot.ActualWidth-20,height=LightPlot.ActualHeight-12;
        double min=double.MaxValue,max=double.MinValue;
        for(int i=0;i<curve.Count;i++)
        {
            min=Math.Min(min,Math.Min(Original(i),Target(i)));
            max=Math.Max(max,Math.Max(Original(i),Target(i)));
        }
        if(max-min<.02){double mid=(min+max)/2;min=mid-.01;max=mid+.01;}
        double Y(double ev)=>6+(max-ev)*height/(max-min);
        for(int i=0;i<5;i++)
        {
            var grid=new Border{Background=Brush(46,51,57),Height=1,Width=LightPlot.ActualWidth};
            Canvas.SetTop(grid,6+height*i/4);LightPlot.Children.Add(grid);
        }
        void Plot(Func<int,float> value,SolidColorBrush color,double thickness)
        {
            var line=new Microsoft.UI.Xaml.Shapes.Polyline{Points=new PointCollection(),Stroke=color,StrokeThickness=thickness};
            for(int i=0;i<curve.Count;i++)
                line.Points.Add(new Point(10+width*i/(curve.Count-1),Y(value(i))));
            LightPlot.Children.Add(line);
        }
        if(band!=null||curve.GlobalPins!=null)
        {
            bool Locked(int i)=>band?.Locked(i)??curve.GlobalPins![i]!=0;
            bool Detected(int i)=>band?.Events[i]>0;
            for(int i=0;i<curve.Count;i++)
            {
                if(!Locked(i)&&!Detected(i))continue;
                int start=i;
                bool locked=Locked(i);
                while(i+1<curve.Count&&locked==Locked(i+1)&&(locked||Detected(i+1)))i++;
                double left=10+width*Math.Max(0,start-.5)/(curve.Count-1);
                double right=10+width*Math.Min(curve.Count-1,i+.5)/(curve.Count-1);
                var mark=new Border{Background=Brush(78,167,220),Opacity=locked?.38:.12,Width=Math.Max(1,right-left),Height=height+10};
                Canvas.SetLeft(mark,left);LightPlot.Children.Add(mark);
            }
        }
        if(band is {DayNight:true})
        {
            double last=-10;
            var steps=band.ExposureMarkers;
            for(int i=1;i<steps.Length;i++)
            {
                if(!steps[i])continue;
                double x=10+width*i/(curve.Count-1);
                if(x-last<3)continue;
                bool jump=band.Steps.Length>i&&band.Steps[i];
                var tick=new Border{Background=jump?Brush(81,224,194):Brush(163,172,187),Height=jump?8:5,Width=jump?2:1};
                Canvas.SetLeft(tick,x-1);Canvas.SetTop(tick,0);LightPlot.Children.Add(tick);last=x;
            }
        }
        Plot(Original,Brush(165,162,232),1.4);
        Plot(Target,Gold,2);
        ToolTipService.SetToolTip(LightPlot,$"纵轴 {min:F3} 至 {max:F3} EV   ·   点击定位画面");
    }
}
