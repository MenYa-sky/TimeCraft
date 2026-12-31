using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task<SurveyProtection?> ConfirmProtection(SurveyReview review,StackInput[] files,bool stack,bool replace=false)
    {
        var auto=new CheckBox{Content="包含自动流星候选和微弱轨迹",IsChecked=true};
        var assistant=new CheckBox{Content="同时参考助手看图记录",IsChecked=false,
            Visibility=review.Samples.Any(v=>v.Origin==BlindOrigin.Assistant)?Visibility.Visible:Visibility.Collapsed};
        var flash=new CheckBox{Content="短时光照同时保护天空和地景",IsChecked=true,Visibility=stack?Visibility.Collapsed:Visibility.Visible};
        var summary=new TextBlock{TextWrapping=TextWrapping.Wrap};
        var info=new TextBlock{TextWrapping=TextWrapping.Wrap,Text=stack?
            (replace?"先保存当前项目，再用受检区间设置批量堆栈。单张成片请提前导出。":"保留已有勾选和宽度，匹配当前单张或批量选片。")+
            "新轨迹只保留中心曝光的对应位置，并从相邻天空堆栈排除。未定位的流星请在盲审中手绘。修改后需重新堆栈。":
            "流星帧只锁定天空补偿。保留原有全局曲线或分层设置。未测光的序列会先分析天地。可逐帧解除或一次撤销。"};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=stack?"把流星保护送入堆栈":"保护延时去闪中的瞬时事件",
            Content=new StackPanel{Spacing=8,Children={summary,auto,assistant,flash,info}},
            PrimaryButtonText=stack?"合入堆栈":"应用去闪保护",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        SurveyProtection? map=null;
        void Update(object? sender=null,RoutedEventArgs? e=null)
        {
            map=SurveyProtection.Map(review,files,new(auto.IsChecked==true,assistant.IsChecked==true,!stack&&flash.IsChecked==true));
            summary.Text=$"匹配 {map.Match} / {files.Length} 张目标原片\n"+
                $"天空 {map.Sky.Length} 帧    已定位 {map.Lines.Length} 条    手绘 {map.Manual} 条\n"+
                (stack?$"无可靠位置 {map.Unlocated} 帧，本次不合入":$"短时光照 {map.Pulses.Length} 帧    无轨迹的流星也保留");
            dialog.IsPrimaryButtonEnabled=stack?map.Lines.Length>0:map.Sky.Length+map.Pulses.Length>0;
        }
        auto.Click+=Update;assistant.Click+=Update;flash.Click+=Update;Update();
        return await dialog.ShowAsync()==ContentDialogResult.Primary?map:null;
    }

    void MergeStackGuard(StackInput[] inputs,SurveyProtection map)
    {
        if(!stacking||closed||StackLocked||beforeStack==null||SkyN==0||!inputs.SequenceEqual(TrailInputs))
            throw new InvalidOperationException("堆栈选片已更改，请重新匹配巡检");
        var (all,selected)=map.Merge(candidates,selectedTrails,inputs.Length);
        var selectedBefore=ChosenTrails();
        if(!all.SequenceEqual(candidates)||!selected.SetEquals(selectedBefore))
        {
            RememberStack("合入巡检中的流星保护");
            if(!selected.SetEquals(selectedBefore))InvalidateResult();
            ShowTrails(all,false,selected);
            StackControls();DrawStack();
        }
        StackState.Text=$"已保护 {selected.Count} 条   ·   未定位 {map.Unlocated} 帧";
    }

    async Task ApplyTimeGuard(TimeClip current,TimeKeys original,SurveyProtection map)
    {
        if(!inTime||closed||timeBusy||timeProxy!=null||clip!=current||!ReferenceEquals(original,keys))
            throw new InvalidOperationException("当前延时或配方已变化，未写入保护");
        if(map.Sky.Length+map.Pulses.Length==0)return;
        EndLightReference();StopTimePlay();timeRead.Cancel();
        var ct=Renew(ref timeImport);
        timeBusy=true;TimeControls();
        try
        {
            var pair=original.Light?.Layers;
            LightCurve light;
            if(original.Light is {} global&&pair?.Split!=true)light=map.ApplyGlobal(global);
            else if(pair is {Stale:false,Sky.Rendered:null,Ground.Rendered:null})
                light=original.Light! with{Layers=map.Apply(pair)};
            else
            {
                var options=pair?.Options??new LightAnalysisOptions();
                var progress=LightStart(current.Count*options.FramePasses,ct,current.Count);
                var copy=original.Snapshot();
                light=await Task.Run(()=>LayerLight.Analyze(current,copy,progress,ct,options,map),ct);
            }
            ct.ThrowIfCancellationRequested();
            if(!inTime||closed||current!=clip||!ReferenceEquals(keys,original))return;
            if(!light.Matches(current.Count))throw new InvalidDataException("事件保护与序列不匹配");
            if(light!=original.Light)
            {
                RememberTimeMask("从巡检合入去闪保护");
                keys=original.WithLight(light);timeDirty=true;originalTime=overlayTime=compareLight=false;
            }
            meterGround=false;
            TimeMessage($"巡检保护已合入   ·   天空 {map.Sky.Length} 帧    短时光照 {map.Pulses.Length} 帧");
        }
        finally
        {
            timeBusy=false;
            if(!closed)
            {
                LightProgress.Visibility=Visibility.Collapsed;TimeControls();
                if(inTime)SeekTime(frameIndex);
            }
        }
    }

    internal static SurveyReview ReadGuardArchive(string path,StackInput[] files,string identity,CancellationToken ct)
    {
        string root=Path.GetDirectoryName(files[0].Path)!;
        var group=SurveyDirectory(root,ct).FirstOrDefault(t=>t.Files.Contains(files[0]));
        return SurveyArchive.Open(path,files,identity,_=>SurveyRisk.None,ct,group?.Files??files).Review;
    }
    async void ImportProtection(object sender,RoutedEventArgs e)
    {
        bool stack=ReferenceEquals(sender,TrailImport);
        if(closed||surveyOpen||projectCommand||stack&&(!stacking||!TrailImport.IsEnabled)||!stack&&(!inTime||!LightGuard.IsEnabled))return;
        var current=clip;var original=keys;
        var selected=TrailInputs;var boundary=skyLine;
        StopTimePlay();
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".tcsurvey");
            if((await picker.PickSingleFileAsync())?.Path is not string path||closed)return;
            var files=stack?selected:current!.Files;
            if(!stack&&current!.Origin is {} origin)
            {
                bool fromRaw=current.Scale!=1||TimeOriginals!=null;
                if(current.Scale==1)
                {
                    var ask=new ContentDialog{XamlRoot=Root.XamlRoot,Title="核对巡检来源",
                        Content="选择巡检时检查的素材。对应原片会按堆栈窗口匹配到中心帧。",
                        PrimaryButtonText="堆栈前 NEF",SecondaryButtonText="堆栈 TIFF",CloseButtonText="取消"};
                    var route=await ask.ShowAsync();
                    if(route==ContentDialogResult.None||closed)return;
                    fromRaw=route==ContentDialogResult.Primary;
                }
                if(fromRaw)
                {
                    var root=TimeOriginals??await TimeFolder();
                    if(root==null)return;
                    var plan=await Task.Run(()=>origin.Bind(current,root,default));
                    files=plan.Inputs[plan.Radius..(plan.Radius+current.Count)];
                }
            }
            var review=await Task.Run(()=>ReadGuardArchive(path,files,stack?"":current!.Id,default));
            if(closed||surveyOpen||projectCommand||stack!=stacking||!stack&&!inTime)return;
            var map=await ConfirmProtection(review,files,stack);
            if(map==null||closed)return;
            await Task.Run(()=>SurveyArchive.CheckFiles(files,default));
            if(closed||projectCommand||surveyOpen)return;
            if(stack)
            {
                if(!ReferenceEquals(boundary,skyLine)||selected!=TrailInputs)throw new IOException("堆栈选片已更改");
                MergeStackGuard(files,map);
            }
            else await ApplyTimeGuard(current!,original,map);
        }
        catch(Exception ex)
        {
            if(closed)return;
            string message=ex is OperationCanceledException?"已取消，保留原有保护":ex.Message;
            if(stack)StackMessage(message);else TimeMessage(message);
        }
    }

    async Task<StackGuide> PrepareGuide(StackInput input,CancellationToken ct)
    {
        bool cpu=StackCpu.IsChecked==true;
        await using var worker=new Develop(input.Path);
        var result=await Task.Run(()=>worker.StackAsync(null,cpu,_=>{},ct),ct);
        ct.ThrowIfCancellationRequested();
        if(result.Ridge?.Length!=result.Frame.Width)throw new IOException("新参考图缺少天地分界");
        return new(input,result,result.Frame.ToImage(),result.Small?.ToImage());
    }

    async void ReviewProtectClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewProtect.IsEnabled||surveyData is not {} data||surveyReview is not {} review||!surveyOpen)return;
        bool toStack=true,holding=false;
        try
        {
            var current=clip;var original=keys;
            if(SurveyLinked)
            {
                var ask=new ContentDialog{XamlRoot=Root.XamlRoot,Title="应用巡检保护",Content="选择要更新的工作台。已有成片和原始文件保持原样。",
                    PrimaryButtonText="当前去闪",SecondaryButtonText="堆栈选片",CloseButtonText="取消"};
                var route=await ask.ShowAsync();
                if(route==ContentDialogResult.None)return;
                toStack=route==ContentDialogResult.Secondary;
            }
            if(surveyReview!=review||surveyData!=data||closed||!surveyOpen||SurveyBusy)return;
            var range=data.Files[review.Points[0].Index..(review.Points[^1].Index+1)];
            var selected=TrailInputs;var previous=centerInput;
            bool useExisting=toStack&&beforeStack!=null&&SkyN>0&&selected.Length>0&&
                range.Intersect(selected).Any();
            var files=toStack?(useExisting?selected:range):data.Files;
            if(toStack&&(!files.All(f=>Reader.IsRaw(f.Path))||files.Length<3))
                throw new IOException("堆栈需要至少 3 张连续 NEF。可先在堆栈中选片后合入巡检。");
            if(toStack&&useExisting&&StackLocked)throw new IOException("请等堆栈任务结束再合入保护");
            var map=await ConfirmProtection(review,files,toStack,toStack&&!useExisting);
            if(map==null||closed||!surveyOpen||SurveyBusy||surveyReview!=review||surveyData!=data)return;
            holding=reviewWorking=true;UpdateSurveyButtons();
            var ct=Renew(ref surveyPicker);
            await Task.Run(()=>SurveyArchive.CheckFiles(files,ct),ct);
            int span=(files.Length-1)/2;
            int sky=Math.Min(span,Math.Max(1,SkyN)),land=Math.Min(span,LandN);
            StackGuide? guide=null;
            if(toStack&&!useExisting)
            {
                var parsed=await Task.Run(()=>BatchPlan.Select(files.Select(x=>x.Path),ct),ct);
                if(!parsed.SequenceEqual(files))throw new IOException("原片顺序或时间已变化");
                SurveyStatus.Text="正在显影新参考图，确认可用后交接…";
                guide=await PrepareGuide(files[Math.Max(sky,land)],ct);
                if(previous!=null)await SaveProject("巡检交接前保存",true);
                await Task.Run(()=>SurveyArchive.CheckFiles(files,ct),ct);
            }
            if(ct.IsCancellationRequested||closed||projectCommand||!surveyOpen||surveyReview!=review||surveyData!=data)return;
            holding=reviewWorking=false;UpdateSurveyButtons();
            if(!toStack)
            {
                if(!SurveyLinked||current==null)return;
                HideSurvey();
                await ApplyTimeGuard(current,original,map);
                return;
            }
            if(previous!=centerInput||selected!=TrailInputs||StackLocked)throw new IOException("堆栈选片或任务已变化，请重试");
            HideSurvey();SetWorkspace(Workbench.Stack);
            if(!useExisting)
            {
                ChangeStackMode(StackBatch,new());
                GroundRadius.Value=land;SkyRadius.Value=sky;
                await UseBatchSelection(files,guide);
            }
            MergeStackGuard(files,map);
        }
        catch(Exception ex)
        {
            if(closed)return;
            if(surveyOpen)SurveyStatus.Text=ex.Message;else if(stacking)StackMessage(ex.Message);else TimeMessage(ex.Message);
        }
        finally
        {
            if(holding){reviewWorking=false;if(!closed)UpdateSurveyButtons();}
        }
    }
}
