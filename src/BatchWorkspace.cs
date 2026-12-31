using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool batchMode,movingCursor;
    StackInput[] batchInputs=[];
    BatchResult? batchResult;
    string? batchFolder;
    CancellationTokenSource batchRead=new();
    Task seekTask=Task.CompletedTask;
    int BatchCount=>Math.Max(0,batchInputs.Length-2*Radius);
    int BatchScale=>BatchFormat.SelectedIndex==1?1:4;
    bool ViewingProxy=>batchMode&&BatchScale==4&&(stackMode is StackViewMode.After or StackViewMode.Compare)&&afterStack!=null;
    int StackDisplayWidth=>(ViewingProxy?afterStack:beforeStack)?.PixelWidth??1;
    int StackDisplayHeight=>(ViewingProxy?afterStack:beforeStack)?.PixelHeight??1;
    int batchLoaded;
    string? retryFolder;
    int[]? batchRadii;
    int[] reducedFrames=[];

    void NextReduced(object sender,RoutedEventArgs args)
    {
        if(StackLocked||batchResult==null||reducedFrames.Length==0)return;
        int next=reducedFrames.FirstOrDefault(n=>n>BatchCursor.Value,reducedFrames[0]);
        if((int)BatchCursor.Value==next)BatchSeek(BatchCursor,null!);
        else BatchCursor.Value=next;
    }
    async void RetryBatchClick(object sender,RoutedEventArgs args)
    {
        if(StackLocked||retryFolder==null||batchInputs.Length==0)return;
        await ResumeBatch(retryFolder,Path.GetDirectoryName(batchInputs[0].Path)!,false);
    }
    async void RestoreBatchClick(object sender,RoutedEventArgs args)
    {
        if(StackLocked)return;
        string? folder=null,originals=null;
        stackSaving=true;StackControls();
        try
        {
            StackMessage("选择未完成的任务目录，再选择对应原片目录。将复用已完成帧，在同级新目录续算。");
            folder=await TimeFolder();
            if(closed||folder==null){if(!closed)StackMessage();return;}
            if(!File.Exists(Path.Combine(folder,"plan.json"))||File.Exists(Path.Combine(folder,"complete.json")))
                throw new IOException("请选择包含 plan.json 的未完成任务目录");
            StackMessage("请选择此任务的 NEF 原片目录");
            originals=await TimeFolder();
        }
        catch(Exception ex){if(!closed)StackMessage(ex.Message);return;}
        finally{stackSaving=false;if(!closed)StackControls();}
        if(!closed&&originals!=null)await ResumeBatch(folder,originals,true);
        else if(!closed)StackMessage();
    }
    async Task ResumeBatch(string folder,string originals,bool restore,Action<int>? onSaved=null,string? outputRoot=null)
    {
        if(!batchMode||closed||StackLocked)return;
        try
        {
            var ct=Renew(ref stackJob);
            stackBusy=true;StackControls();StackMessage();
            StackState.Text="正在核对断点和原片…";
            BatchJournal journal;
            BatchPlan plan;
            try
            {
                (journal,plan)=await Task.Run(()=>{
                    var job=BatchJournal.Read(folder);
                    return (job,job.Bind(originals,ct));
                },ct);
                ct.ThrowIfCancellationRequested();
            }
            finally{stackBusy=false;if(!closed)StackControls();}
            if(closed)return;
            if(restore)
            {
                SetStackColor(plan.Color);
                SkyRadius.Value=plan.Recipe.Sky;GroundRadius.Value=plan.Recipe.Ground;
                Feather.Value=plan.Recipe.Feather;BatchFormat.SelectedIndex=plan.Scale==1?1:0;
                await SelectBatch(plan.Inputs.Select(f=>f.Path).ToArray());
                if(closed||beforeStack==null||!batchInputs.SequenceEqual(plan.Inputs)||!string.IsNullOrEmpty(stackError))return;
                skyLine=(int[])plan.Recipe.Boundary.Clone();
                ShowTrails(plan.Recipe.Active,true);
                MaskType.Text="断点分界";DrawStack();
            }
            if(beforeStack==null||!(CurrentPlan() with{Legacy=journal.Plan.Legacy,V9=journal.Plan.V9}).Matches(journal.Plan))
                throw new IOException("分界线或参数已改变，请打开原断点或重新生成");
            await ProcessBatch(outputRoot??Directory.GetParent(folder)!.FullName,onSaved,journal);
        }
        catch(Exception ex)
        {
            if(closed)return;
            stackError=ex is OperationCanceledException?"已取消续算":ex.Message;
            StackState.Text="续算未开始";StackMessage(stackError);
        }
    }

    void BatchDetail()
    {
        if(batchMode&&(stackMode is StackViewMode.After or StackViewMode.Compare)&&batchResult!=null&&BatchScale==1&&stackZoom>0&&
            afterStack!=null&&afterStack.PixelWidth!=beforeStack?.PixelWidth&&seekTask.IsCompleted)
            seekTask=ReadBatchFrame((int)BatchCursor.Value,stackViewRevision);
    }

    void ChangeStackMode(object sender,RoutedEventArgs e)
    {
        bool next=ReferenceEquals(sender,StackBatch);
        if(StackLocked||next==batchMode)return;
        CloseStack();stackHistory.Clear();
        batchMode=next;stackLimit=null;
        StackPen.IsChecked=false;
        stackMode=StackViewMode.Mask;
        batchInputs=[];batchFolder=null;stackFiles=[];inputChecks.Clear();
        StackFiles.Children.Clear();
        StackA.Source=null;beforeStack=smallBefore=null;centerInput=null;
        autoLine=skyLine=[];InvalidateResult();
        CenterLabel.Text=next?"分界参考":"中心帧";CenterInfo.Text="固定机位  ·  NEF";
        StackCount.Text=next?"请选择连续编号的原片":"按连续编号取帧";
        StackState.Text=next?"等待导入序列":"等待中心帧";
        MaskType.Text="自动估计";
        StackMessage();StackControls();RefreshTracks();DrawStack();
    }

    void BatchControls()
    {
        StackSingle.IsEnabled=StackBatch.IsEnabled=BatchFormat.IsEnabled=!StackLocked;
        Highlight(StackSingle,!batchMode);Highlight(StackBatch,batchMode);
        CenterButton.Content=NarrowCenter.Content=StackChoose.Content=batchMode?"选择 NEF 序列":"选择中心帧";
        StackWelcomeText.Text=batchMode?"一次选择或拖入同一目录的连续 NEF":"拖入中心 NEF，自动选取同目录前后帧";
        StackListTitle.Text=batchMode?"序列概览":"亮场照片";
        StackOriginal.Content=batchMode?"分界参考":"中心单帧";
        StackOutput.Content=batchMode?"输出画面":"堆栈成片";
        TrackHeading.Text=batchMode?"滑动窗口":"堆栈范围";
        BatchOptions.Visibility=BatchCursor.Visibility=batchMode?Visibility.Visible:Visibility.Collapsed;
        ExportStack.Visibility=batchMode?Visibility.Collapsed:Visibility.Visible;
        StackCompare.Visibility=!batchMode||batchResult!=null?Visibility.Visible:Visibility.Collapsed;
        BatchFolder.Visibility=batchMode&&batchFolder!=null?Visibility.Visible:Visibility.Collapsed;
        BatchFolder.IsEnabled=BatchRestore.IsEnabled=!StackLocked;
        BatchAdaptive.IsEnabled=!StackLocked&&SkyN>0;
        BatchRetry.IsEnabled=BatchReduced.IsEnabled=!StackLocked;
        BatchRetry.Visibility=batchMode&&retryFolder!=null?Visibility.Visible:Visibility.Collapsed;
        BatchReduced.Visibility=batchMode&&reducedFrames.Length>0?Visibility.Visible:Visibility.Collapsed;
        BatchReduced.Content=$"检查缩减帧  ·  共 {reducedFrames.Length} 帧";
        BatchToTime.Visibility=batchMode&&batchResult!=null?Visibility.Visible:Visibility.Collapsed;
        BatchToTime.IsEnabled=!StackLocked&&!timeBusy;
        if(!batchMode){ToolTipService.SetToolTip(StackState,null);return;}
        StackCompare.IsEnabled=afterStack!=null&&batchResult!=null&&CurrentBatchOutput&&!StackLocked;
        StartStack.Content=stackItem?.State==JobState.Waiting?"取消排队":stackBusy||stackItem!=null?"取消计算":"生成堆栈序列";
        StartStack.IsEnabled=!stackSaving&&(stackBusy||(beforeStack!=null&&Radius>0&&BatchCount>0));
        BatchCursor.IsEnabled=!StackLocked&&BatchCount>1;
        string mode=batchResult?.Mode switch{"pipeline"=>"异步预读和显影","prefetch"=>"异步预读","decode"=>"异步显影",_=>"串行显影"};
        ToolTipService.SetToolTip(StackState,batchResult==null?null:
            $"{mode}  ·  显影 {batchResult.Decodes} 次\n等待邻帧 {batchResult.WaitMs/1000.0:F1} 秒  ·  详见 performance.json");
        ToolTipService.SetToolTip(BatchCursor,batchResult==null?"拖动检查各帧取片范围":"拖动查看已生成的画面");
        movingCursor=true;
        BatchCursor.Maximum=Math.Max(1,BatchCount);
        if(BatchCount==0)BatchCursor.Value=1;
        movingCursor=false;
        BatchTracks();
        BatchLength.Text=Radius==0?"未启用":$"{BatchCount} 帧  ·  {BatchCount/30.0:0.00} 秒";
        string format="30 fps  ·  每次前移 1 张";
        if(beforeStack!=null)
        {
            var plan=CurrentPlan();
            format+=$"\n{plan.W} × {plan.H}";
            if(plan.Scale==1)format+=$"  ·  约 {(long)plan.W*plan.H*6*BatchCount/1e9:0.00} GB";
        }
        BatchSummary.Text=Radius==0?"请至少为一侧选取邻帧":BatchCount==0?$"至少需要 {Radius*2+1} 张连续原片":
            $"{format}\n首尾各留 {Radius} 张，整段共用分界线";
    }

    async Task SelectBatch(string[] files)
    {
        if(StackLocked||closed||!batchMode||files.Length==0)return;
        var token=Renew(ref stackJob);
        stackBusy=true;StackControls();StackMessage();
        StackState.Text="正在核对原片编号…";
        StackInput[] selected;
        try
        {
            selected=await Task.Run(()=>BatchPlan.Select(files,token),token);
            token.ThrowIfCancellationRequested();
        }
        catch(Exception e)
        {
            if(!closed)
            {
                StackState.Text=token.IsCancellationRequested?"已取消选择":"序列不可用";
                if(!token.IsCancellationRequested)StackMessage(stackError=e.Message);
            }
            return;
        }
        finally{stackBusy=false;if(!closed)StackControls();}
        await UseBatchSelection(selected);
    }

    async Task UseBatchSelection(StackInput[] selected,StackGuide? prepared=null)
    {
        if(stackItem?.State==JobState.Waiting)stackItem=null;
        batchInputs=selected;batchFolder=null;
        // This image supplies the editable fixed mask. Each output uses
        // its own central exposure as the star registration target.
        await SelectCenter(selected[Math.Min(Radius,(selected.Length-1)/2)].Path,prepared:prepared);
        if(!closed&&beforeStack!=null)
        {
            CenterLabel.Text="分界  ·  "+Path.GetFileName(centerInput!.Path);
            stackEngine?.Dispose();stackEngine=null;
            BatchTracks();
        }
    }

    async Task ShowBatchInputs()
    {
        var token=Renew(ref stackThumbs);
        var list=batchInputs;
        StackCount.Text=$"{list.Length} 张原片   ·   按编号排列";
        var samples=new[]{0,list.Length/4,list.Length/2,3*list.Length/4,list.Length-1}.Distinct();
        var rows=new List<(Image,string)>();
        foreach(int i in samples)
        {
            var image=new Image{Width=64,Height=44,Stretch=Stretch.UniformToFill};
            var label=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Spacing=3};
            label.Children.Add(new TextBlock{Text=Path.GetFileNameWithoutExtension(list[i].Path),FontSize=12,
                Foreground=WhiteText,MaxWidth=98,TextTrimming=TextTrimming.CharacterEllipsis});
            label.Children.Add(new TextBlock{Text=i==0?"首张":i==list.Length-1?"末张":$"第 {i+1} 张",FontSize=11,Foreground=Gold});
            var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10,Padding=new Thickness(8,6,0,6)};
            row.Children.Add(image);row.Children.Add(label);
            StackFiles.Children.Add(row);
            rows.Add((image,list[i].Path));
        }
        RefreshTracks();
        foreach(var (image,file) in rows)
        {
            try
            {
                var frame=await Task.Run(()=>Reader.Preview(file,160,token),token);
                if(token.IsCancellationRequested)return;
                image.Source=frame.ToImage();
            }
            catch(Exception){if(token.IsCancellationRequested)return;ToolTipService.SetToolTip(image,"缩略图不可用");}
        }
    }

    void BatchTracks()
    {
        int n=BatchCount,o=Math.Clamp((int)BatchCursor.Value,1,Math.Max(1,n));
        int c=o-1+Radius;
        string Label(int i)=>Path.GetFileNameWithoutExtension(batchInputs[i].Path);
        RangeLabel.Text=n==0?$"完整窗口需要 {Radius*2+1} 张  ·  当前 {batchInputs.Length} 张":
            $"第 {o} / {n} 帧    ·    中心 {Label(c)}    ·    {Label(Radius)} — {Label(batchInputs.Length-1-Radius)}";
        void Track(int radius,TextBlock title,Border bar,TextBlock text,string name)
        {
            title.Text=$"{name}     {2*radius+1} 张";
            bar.Visibility=n==0?Visibility.Collapsed:Visibility.Visible;
            if(n==0){text.Text="";return;}
            double width=Math.Max(0,Root.ActualWidth-153);
            double length=width*(2*radius+1)/(2*Radius+1);
            var margin=(width-length)/2;
            bar.Margin=new Thickness(margin,0,margin,0);
            text.Text=radius==0?"中心":length<165?$"{2*radius+1} 张":$"{Label(c-radius)}   —   {Label(c+radius)}";
            ToolTipService.SetToolTip(bar,$"{Label(c-radius)} — {Label(c+radius)}");
        }
        int actual=batchRadii!=null&&o<=batchRadii.Length&&batchRadii[o-1]>=0?batchRadii[o-1]:SkyN;
        Track(actual,SkyTrackLabel,SkyTrack,SkySpan,actual<SkyN?"天空 ↓":"天空");
        Track(LandN,GroundTrackLabel,GroundTrack,GroundSpan,"地景");
        if(actual<SkyN)SkyTrackLabel.Text=$"天空 ↓ {2*SkyN+1} → {2*actual+1} 张";
        if(batchResult?.GroundMasks is {} masks&&o<=masks.Length)
        {
            int kept=batchResult.ActualGround(o-1,LandN);
            if(kept<2*LandN+1)
            {
                GroundTrackLabel.Text=$"地景  {2*LandN+1} → {kept} 张";
                var selected=Enumerable.Range(0,2*LandN+1).Where(i=>(masks[o-1]&(1<<i))!=0)
                    .Select(i=>Label(c-LandN+i));
                ToolTipService.SetToolTip(GroundTrack,"光照保护 · 实际使用 "+string.Join("、",selected));
                GroundSpan.Text=kept==1?$"仅中心  {Label(c)}":$"光照保护  ·  实际使用 {kept} 张";
            }
        }
    }

    BatchPlan CurrentPlan()=>new(batchInputs,new(SkyN,LandN,(int)Feather.Value,skyLine,false,ChosenTrails()),
        beforeStack!.PixelWidth,beforeStack.PixelHeight,BatchScale,Color:stackColor);

    void AdaptiveChanged(object sender,RoutedEventArgs e)
    {
        if(StackLocked||restoringStack)return;
        RememberStack("切换自适应天空窗口",s=>s with{Adaptive=!s.Adaptive});
        DetachPendingBatch();
    }
    void DetachPendingBatch()
    {
        if(!batchMode||stackItem?.State!=JobState.Waiting)return;
        stackItem=null;
        StackState.Text="原任务仍按提交参数排队";
        StackControls();
    }

    void BatchFormatChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||StackLocked||!batchMode||restoringStack||BatchFormat.SelectedIndex<0)return;
        RememberStack("更改批量堆栈分辨率",s=>s with{Format=1-s.Format});
        InvalidateResult();StackControls();DrawStack();RefreshTracks();
    }
    async Task ChooseBatchOutput()
    {
        if(StackLocked||!StartStack.IsEnabled)return;
        stackSaving=true;StackControls();
        string? root;
        try
        {
            var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            root=(await picker.PickSingleFolderAsync())?.Path;
        }
        catch(Exception e){if(!closed)StackMessage(e.Message);return;}
        finally{stackSaving=false;if(!closed)StackControls();}
        if(!closed&&root!=null)await ProcessBatch(root);
    }

    async Task ProcessBatch(string root,Action<int>? onSaved=null,BatchJournal? resume=null)
    {
        if(StackLocked||stackItem!=null||!batchMode||beforeStack==null||Radius==0||BatchCount==0)return;
        var plan=CurrentPlan();
        plan=plan with{Legacy=resume?.Plan.Legacy??false,V9=resume?.Plan.V9??false,Recipe=plan.Recipe with{Boundary=(int[])skyLine.Clone()}};
        bool cpu=StackCpu.IsChecked==true,adaptive=BatchAdaptive.IsChecked==true;
        var item=SubmitBatch(root,plan,cpu,adaptive,resume?.Folder,onSaved);
        StackControls();
        await item.Completion;
    }

    WorkItem SubmitBatch(string root,BatchPlan plan,bool cpu,bool adaptive,string? checkpoint,Action<int>? onSaved=null)
    {
        string subject=$"{plan.Source(0)} ～ {plan.Source(plan.Inputs.Length-1)}  ·  {plan.Count:N0} 帧  ·  {(plan.Scale==1?"原尺寸":"1/4")}";
        if(plan.Legacy||plan.V9)subject+="  ·  旧版堆栈";
        var attempt=jobs.Submit(checkpoint==null?"批量堆栈":"断点续算",subject,plan.Count,
            item=>RunBatch(item,root,plan,cpu,adaptive,checkpoint,onSaved),item=>{
                if(!stackBusy&&!stackSaving&&stackItem==null&&MatchesBatchEditor(plan,cpu,adaptive))
                {
                    BindStack(item);
                    StackPen.IsChecked=false;
                    StackState.Text=$"任务 #{item.Number}  ·  等待堆栈";
                    StackControls();
                }
            },()=>SubmitBatch(root,plan,cpu,adaptive,checkpoint));
        return attempt;
    }

    bool MatchesBatchEditor(BatchPlan plan,bool cpu,bool adaptive)=>batchMode&&plan.Inputs==batchInputs&&beforeStack!=null&&
            plan.Color==stackColor&&plan.Recipe.Sky==SkyN&&plan.Recipe.Ground==LandN&&plan.Recipe.Feather==(int)Feather.Value&&
            plan.Recipe.Boundary.SequenceEqual(skyLine)&&plan.Scale==BatchScale&&cpu==(StackCpu.IsChecked==true)&&
            adaptive==(BatchAdaptive.IsChecked==true)&&plan.Recipe.Active.SequenceEqual(ChosenTrails());

    async Task RunBatch(WorkItem item,string root,BatchPlan plan,bool cpu,bool adaptive,string? checkpoint,Action<int>? onSaved)
    {
        var folder=Path.Combine(root,$"TimeCraft_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
        var token=item.Token;
        if(stackItem==item&&(stackBusy||stackSaving||stackDrag||projectCommand||!MatchesBatchEditor(plan,cpu,adaptive)))
        {
            stackItem=null;
            StackControls();
        }
        bool attached=stackItem==item;
        await using var worker=new Develop(plan.Inputs[plan.Radius].Path,plan.Color);
        int saved=0;
        var queue=DispatcherQueue;
        var initialView=stackViewRevision;
        void Update(BatchProgress progress)
        {
            if(closed||token.IsCancellationRequested)return;
            item.Output=folder;
            saved=progress.Saved;
            var message=progress.Backend==""?$"读取 {plan.Source(progress.Source)}  ·  已存 {saved}/{plan.Count}":
                $"已写入 {saved} / {plan.Count} 帧  ·  {JobTime(item)}";
            item.Report(message,saved);
            if(progress.Backend!="")onSaved?.Invoke(saved);
            if(!attached)return;
            activeBatchFolder=folder;
            StackState.Text=message;
            if(progress.Backend=="")return;
            batchRadii![saved-1]=progress.SkyRadius;
            StackStats.Text=$"{progress.Backend}  ·  {plan.Source(progress.Source)}"+
                (progress.SkyRadius<SkyN?$"  ·  天空缩减至 {progress.SkyRadius*2+1} 张":"");
            StackBar.Value=100.0*saved/plan.Count;
            movingCursor=true;BatchCursor.Value=saved;movingCursor=false;
            RefreshTracks();
            if(progress.Preview!=null)
            {
                afterStack=progress.Preview.ToImage();
                if(initialView==stackViewRevision)stackMode=StackViewMode.After;
                StackControls();DrawStack();
            }
        }
        Task Post(BatchProgress progress)
        {
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if(!queue.TryEnqueue(()=>
            {
                try{Update(progress);done.TrySetResult();}
                catch(Exception ex){done.TrySetException(ex);}
            }))done.TrySetCanceled();
            return done.Task;
        }
        try
        {
            if(attached)
            {
                stackBusy=true;stackError="";StackPen.IsChecked=false;
                stackEngine?.Dispose();stackEngine=null;
                batchFolder=null;InvalidateResult();StackMessage();StackControls();DrawStack();
                batchRadii=Enumerable.Repeat(-1,plan.Count).ToArray();
                StackState.Text=checkpoint==null?"检查原片和输出空间…":"核验并复用已保存帧…";
                batchLoaded=0;
                movingCursor=true;BatchCursor.Value=1;movingCursor=false;BatchTracks();
            }
            var result=await Task.Run(()=>{
                BatchJournal? resume=null;
                if(checkpoint!=null)
                {
                    resume=BatchJournal.Read(checkpoint);
                    if(!plan.Matches(resume.Plan))throw new IOException("断点记录与排队配方不符");
                    resume.Bind(Path.GetDirectoryName(plan.Inputs[0].Path)!,token);
                }
                return worker.BatchAsync(plan,folder,cpu,Post,token,adaptive,resume);
            },token);
            item.Output=folder;
            var reduced=Enumerable.Range(1,plan.Count).Where(n=>result.SkyRadii[n-1]<plan.Recipe.Sky||
                result.ActualGround(n-1,plan.Recipe.Ground)<2*plan.Recipe.Ground+1).ToArray();
            int reducedSky=result.SkyRadii.Count(s=>s<plan.Recipe.Sky);
            int reducedGround=reduced.Count(n=>result.ActualGround(n-1,plan.Recipe.Ground)<2*plan.Recipe.Ground+1);
            var notes=new List<string>();
            if(result.Reused>0)notes.Add($"已复用 {result.Reused} 帧");
            if(reducedGround>0)notes.Add($"{reducedGround} 帧隔离了地景光照变化，可检查缩减帧");
            if(reducedSky>0)notes.Add($"{reducedSky} 帧已缩小天空窗口，最少 {2*result.SkyRadii.Min()+1} 张，请检查");
            if(result.WeakFrames>0)notes.Add($"{result.WeakFrames} 帧含低纹理地景，请检查机位");
            item.Detail=$"{result.Backend}  ·  "+(notes.Count>0?string.Join("  ·  ",notes):"已生成堆栈序列");
            if(!attached||closed)return;
            batchResult=result;batchRadii=result.SkyRadii;reducedFrames=reduced;
            movingCursor=true;BatchCursor.Value=plan.Count;movingCursor=false;
            StackBar.Value=100;
            StackState.Text=$"完成 {plan.Count} 帧  ·  {JobTime(item)}  ·  {result.Backend}";
            StackMessage(string.Join("  ·  ",notes));
            await ReadBatchFrame(plan.Count,initialView);
        }
        catch(Exception e)
        {
            saved=worker.SavedBatchFrames;
            string? retry=await Task.Run(()=>File.Exists(Path.Combine(folder,"plan.json"))&&!File.Exists(Path.Combine(folder,"complete.json"))
                &&(checkpoint==null||saved>0)?folder:checkpoint);
            item.Retry=()=>SubmitBatch(root,plan,cpu,adaptive,retry);
            item.Output=retry;
            item.Count=saved;
            if(attached&&!closed)
            {
                StackState.Text=token.IsCancellationRequested?"已取消  ·  序列未完成":"序列未完成";
                stackError=token.IsCancellationRequested?"":e.Message;
                retryFolder=retry;
                if(retryFolder!=null)BatchRetry.Content=$"重试并续算  ·  已写入 {saved} 帧";
                StackMessage(stackError+(retryFolder!=null?"   重试将核对已保存帧，在新目录继续":""));
                afterStack=null;stackMode=StackViewMode.Mask;
            }
            throw;
        }
        finally
        {
            if(attached)
            {
                activeBatchFolder=null;
                stackBusy=false;batchFolder=item.Output;
                if(!closed){StackControls();RefreshTracks();DrawStack();}
            }
        }
    }

    void BatchSeek(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!ready||movingCursor||!batchMode||StackLocked)return;
        RefreshTracks();
        if(batchResult==null)return;
        StackPen.IsChecked=false;
        StackStats.Text=$"读取第 {(int)BatchCursor.Value} 帧…";
        StackCompare.IsEnabled=false;DrawStack();
        seekTask=ReadBatchFrame((int)BatchCursor.Value,stackViewRevision);
    }

    int stackViewRevision;
    async Task ReadBatchFrame(int ordinal,int viewRevision)
    {
        if(batchResult==null)return;
        var token=Renew(ref batchRead);
        var plan=CurrentPlan();
        bool detail=stackZoom>0;
        string file=Path.Combine(batchResult.Folder,plan.Name(ordinal));
        try
        {
            await Task.Delay(90,token);
            var frame=await Task.Run(async()=>{
                if(plan.Scale==1)return Reader.Preview(file,detail?0:Math.Min(2200,Math.Max(plan.W,plan.H)),token);
                using var input=File.OpenRead(file);
                using var stream=input.AsRandomAccessStream();
                var decoder=await BitmapDecoder.CreateAsync(stream);
                if(decoder.PixelWidth!=plan.W||decoder.PixelHeight!=plan.H)throw new IOException("输出尺寸异常");
                var data=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
                return new Frame(data.DetachPixelData(),plan.W,plan.H,plan.W,plan.H,"批量预览",0);
            },token);
            token.ThrowIfCancellationRequested();
            if(closed)return;
            if(plan.Scale==1&&!detail&&stackZoom>0)
            {
                await ReadBatchFrame(ordinal,viewRevision);
                return;
            }
            batchLoaded=ordinal;afterStack=frame.ToImage();
            if(viewRevision==stackViewRevision){if(stackMode!=StackViewMode.Compare)stackMode=StackViewMode.After;StackPen.IsChecked=false;}
            int actual=batchResult.SkyRadii[ordinal-1],land=batchResult.ActualGround(ordinal-1,LandN);
            StackStats.Text=$"第 {ordinal} 帧  ·  {plan.Source(ordinal-1+plan.Radius)}"+
                (actual<SkyN?$"  ·  天空 {2*SkyN+1} → {2*actual+1} 张":"")+
                (land<2*LandN+1?$"  ·  地景 {2*LandN+1} → {land} 张":"");
            StackControls();DrawStack();
        }
        catch(Exception e)
        {
            if(closed||token.IsCancellationRequested)return;
            afterStack=null;stackMode=StackViewMode.Mask;
            StackMessage($"无法预览第 {ordinal} 帧  ·  {e.Message}");StackControls();DrawStack();
        }
    }
    async void RevealBatch(object sender,RoutedEventArgs args)
    {
        if(batchFolder==null||StackLocked)return;
        try
        {
            var folder=await Windows.Storage.StorageFolder.GetFolderFromPathAsync(batchFolder);
            if(!await Windows.System.Launcher.LaunchFolderAsync(folder))StackMessage(batchFolder);
        }
        catch(Exception e){if(!closed)StackMessage(e.Message);}
    }
}
