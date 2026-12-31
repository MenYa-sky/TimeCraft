using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    void FreezeProject(bool freeze)
    {
        Root.AllowDrop=!freeze;
        ProjectShield.Visibility=freeze?Visibility.Visible:Visibility.Collapsed;
        foreach(var shortcut in Root.KeyboardAccelerators)shortcut.IsEnabled=!freeze;
        if(freeze)ProjectShield.Focus(FocusState.Programmatic);
    }
    async Task<int> ProjectChoice(string title,string text,string[] labels,string accept)
    {
        if(labels.Length==0)throw new InvalidOperationException("没有可用的条目");
        var list=new ListView{MaxHeight=310,SelectionMode=ListViewSelectionMode.Single};
        foreach(var label in labels)
            list.Items.Add(new TextBlock{Text=label,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6)});
        list.SelectedIndex=0;
        var panel=new StackPanel{Spacing=12,MaxWidth=460};
        panel.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(list);
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=title,Content=panel,
            PrimaryButtonText=accept,CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        return await dialog.ShowAsync()==ContentDialogResult.Primary?list.SelectedIndex:-1;
    }
    async void ProjectClick(object sender,RoutedEventArgs e)=>await RunProjectCommand((string)((MenuFlyoutItem)sender).Tag);
    async Task RunProjectCommand(string action,string? path=null)
    {
        if(projectCommand||closePrompt||closed||projectFault)return;
        projectCommand=true;FreezeProject(true);
        try
        {
            if(action=="audit"&&auditItem!=null){jobs.Cancel(auditItem);return;}
            if(action=="audit"&&auditCancel!=null){auditCancel.Cancel();return;}
            if(savingProject!=null)await savingProject;
            StopTimePlay();StopEditPlayback();
            if(action=="save"){await SaveProject("手动保存",true);return;}
            if(auditCancel!=null||auditItem!=null)throw new InvalidOperationException("请等待素材完整校验完成，或先在工程菜单停止校验");
            if(action=="safety"){await ConfigureSafety();return;}
            if(action=="copy")
            {
                if(await TimeFolder() is {} parent)await SaveProject("另存工程",true,parent);
                return;
            }
            if(action=="audit"&&!ProjectTransient&&!librarySending&&libraryScan==null){await StartIntegrityCheck();return;}
            if(ProjectBlocked)throw new InvalidOperationException("请先完成或取消正在进行的任务、跟踪和蒙版修正");
            if(action=="archive"){await ManageHistory();return;}
            if(action=="restore"){await RestoreBackup();return;}
            if(action is "recent" or "recover")
            {
                bool recover=action=="recover";
                var options=RecentProjects().Where(p=>!recover||p.Pending).ToArray();
                int i=await ProjectChoice(recover?"发现未正常关闭的工程":"最近工程与恢复",
                    "打开前会验证版本和素材。其他窗口正在使用的工程无法重复打开。",
                    options.Select(p=>(p.Pending?"待恢复或正在使用\n":"")+p.Folder).ToArray(),"打开");
                if(i<0)return;
                path=options[i].Folder;
            }
            if(action is "history" or "link")
            {
                if(!HasProject)throw new InvalidOperationException("请先打开工程或导入素材");
            }
            else if((path??=await TimeFolder())==null)return;
            if(ProjectBlocked)throw new InvalidOperationException("工作台仍有任务，请稍后重试");
            if(HasProject)
            {
                try{await SaveProject("切换前保存",false);}
                catch(Exception ex)when(vault!=null&&action is "link" or "history" or "openHistory" or "open" or "recent")
                {
                    var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="当前修改尚未保存",
                        Content=ex.Message+"\n继续将以磁盘上的版本为准。切换成功后，未保存的修改将丢失。",
                        PrimaryButtonText="放弃未保存修改并继续",CloseButtonText="返回",DefaultButton=ContentDialogButton.Close};
                    if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
                }
            }
            if(action=="new")
            {
                await CreateBlankProject(path!);
                return;
            }
            if(action=="link"||action=="history")path=vault!.Folder;
            await OpenManagedProject(path!,action=="openHistory"?"history":action);
        }
        catch(Exception ex){if(!closed)ProjectStatus("工程操作失败\n"+ex.Message,true,true);}
        finally{FreezeProject(false);projectCommand=false;RefreshHistory();}
    }

    Action SessionCheckpoint()
    {
        Action[] undo=[libraryHistory.Checkpoint(),photoHistory.Checkpoint(),stackHistory.Checkpoint(),
            timeHistory.Checkpoint(),film.HistoryCheckpoint()];
        var time=CaptureTimeState();
        var bound=editBound;
        double manualTemperature=Temperature.Value;
        return ()=>{
            foreach(var restore in undo)restore();
            editBound=bound;
            keys=time.Keys;undoSky=time.UndoSky;timeBatchOriginals=time.Originals;
            lightDraft=time.Draft;meterGround=time.Ground;gradeSelectionView=time.SelectionView;
            timeChanged=time.Changed;timeTransferred=time.Transferred;timeSaveEpoch=time.SaveEpoch;
            updating=true;
            try{Temperature.Value=manualTemperature;}
            finally{updating=false;}
            UpdateHistory();TimeControls();SyncTimeHistory();
            if(inEdit)RefreshEdit();
            RefreshHistory();
        };
    }

    async Task CreateBlankProject(string parent)
    {
        if(!await MayReplaceReview())return;
        var before=CaptureScene();var restoreHistory=SessionCheckpoint();
        try
        {
            await ApplyScene(blankScene!);
            await SaveProject("新建工程",true,parent);
        }
        catch{await RollBackScene(before,restoreHistory);throw;}
    }
    async Task RollBackScene(ProjectScene previous,Action restoreHistory)
    {
        try
        {
            var prepared=await Task.Run(()=>PrepareStill(previous.Still,p=>p));
            await ApplyScene(previous with{Still=prepared});
            restoreHistory();
        }
        catch(Exception error)
        {
            projectFault=true;
            throw new IOException("无法还原工作台，已暂停写入。请重启后恢复上次保存的工程。\n"+error.Message,error);
        }
    }

    CancellationTokenSource? projectRead;
    void CancelProjectRead(object sender,RoutedEventArgs args)
    {
        ProjectReadCancel.IsEnabled=false;
        projectRead?.Cancel();
    }
    async Task<T> ReadProjectStep<T>(Func<CancellationToken,Task<T>> read)
    {
        using var cancel=new CancellationTokenSource();
        projectRead=cancel;
        ProjectReadClose.Visibility=Visibility.Collapsed;
        ProjectReadCancel.Visibility=Visibility.Visible;
        ProjectReadCancel.IsEnabled=true;
        try
        {
            var result=await Task.Run(()=>read(cancel.Token),cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch(Exception ex) when(cancel.IsCancellationRequested&&ex is IOException or UnauthorizedAccessException)
        {
            // An offline file can fail while the user is cancelling. Never
            // present a relink dialog for an abandoned open request.
            throw new OperationCanceledException("已取消工程读取",ex,cancel.Token);
        }
        finally
        {
            projectRead=null;
            ProjectReadCancel.Visibility=Visibility.Collapsed;
            ProjectReadClose.Visibility=Visibility.Visible;
        }
    }

    async Task OpenManagedProject(string folder,string action,ProjectRevision? selected=null,ProjectLinks? mappings=null)
    {
        var previous=vault;
        bool same=string.Equals(previous?.Folder,Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),StringComparison.OrdinalIgnoreCase);
        var target=same?previous!:await Task.Run(()=>ProjectVault.Open(folder));
        bool accepted=false,cancelled=false;
        try
        {
            if(ProjectBackup.IsBackup(target))throw new InvalidOperationException("这是异盘备份。请用「从异盘备份恢复」创建可编辑副本");
            if(action=="history"&&selected==null)
            {
                var versions=await Task.Run(target.History);
                int i=await ProjectChoice("恢复历史版本","恢复会创建一个新版本，保留所有历史。",
                    versions.Select(v=>$"{v.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}    {v.Label}").ToArray(),"恢复为新版本");
                if(i<0)return;
                selected=versions[i];
            }
            var (version,data)=await Task.Run(()=>{
                var pair=selected==null?target.Latest():(Version:selected,Data:target.Read(selected));
                var loaded=DecodeProject(pair.Data);
                if(selected!=null)
                {
                    // A later unsupported payload must not prevent selecting
                    // a valid older version explicitly.
                    ProjectData? latest=null;
                    try{latest=DecodeProject(target.Latest().Data);}
                    catch(Exception ex)when(ex is InvalidDataException or System.Text.Json.JsonException){}
                    if(latest?.Integrity is {} existing)
                        loaded=loaded with{Integrity=existing.ForHistory(loaded,latest.Media)};
                }
                return (pair.Version,loaded);
            });
            var links=mappings??new ProjectLinks();
            bool relink=mappings!=null;
            if(action=="link"&&!relink)
            {
                var roots=data.Media.Select(f=>Path.GetDirectoryName(f.FileName)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                int i=await ProjectChoice("素材重新链接","选择原目录，再指定新位置。请保留文件名和堆栈任务结构。",roots,"选择新位置");
                if(i<0||await TimeFolder() is not {} next)return;
                links.Add(roots[i],next);relink=true;
            }
            ProjectScene scene;
            ProjectMedia[] media;
            while(true)
            {
                ProjectStatus("正在核对工程、原片与剪辑引用…",persistent:true);
                try{(scene,media)=await ReadProjectStep(ct=>PrepareProject(data,links,ct));break;}
                catch(OperationCanceledException){cancelled=true;return;}
                catch(ProjectMediaError error)when(!verifying)
                {
                    var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="素材离线或与存档不符",
                        Content=error.Message+"\n请为该目录选择新位置，文件名需保持不变。",
                        PrimaryButtonText="重新链接",CloseButtonText="取消"};
                    if(await dialog.ShowAsync()!=ContentDialogResult.Primary||await TimeFolder() is not {} next)
                    {ProjectStatus("已取消打开，保留当前工作台");return;}
                    links.Add(error.Folder,next);relink=true;
                }
            }
            var seal=data.Integrity?.Remap(links);
            if(relink&&seal!=null)
            {
                ProjectStatus("正在完整校验重新链接的素材…",persistent:true);
                try{await ReadProjectStep(ct=>{CheckRelink(scene,media,data.Integrity!,seal,links,ct);return Task.FromResult(true);});}
                catch(OperationCanceledException){cancelled=true;return;}
            }
            if(!await MayReplaceReview())return;
            var before=CaptureScene();var restoreHistory=SessionCheckpoint();
            bool recover=!same&&target.Interrupted;
            if(!same)await Task.Run(target.BeginSession);
            try
            {
                await ApplyScene(scene);
                if(selected!=null||relink||target.SkippedCorrupt)
                {
                    var applied=CaptureScene();
                    string label=relink?"素材重新链接":$"恢复版本 {version.Created.LocalDateTime:MM-dd HH:mm:ss}";
                    await Task.Run(()=>{
                        var updated=applied.Pack(media,applied.PhotoGeneration,seal);
                        target.Save(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(updated,ProjectJson),label,true);
                        media=updated.Media;
                    });
                }
            }
            catch{await RollBackScene(before,restoreHistory);throw;}
            vault=target;projectSeal=seal;lastAudit="";knownMedia=media;knownGeneration=photoGeneration;accepted=true;
            TrackVault(target,true);
            if(!same&&previous!=null)FinishVault(previous);
            autoSaveFailed=false;
            policy=LoadPolicy(target);
            await ProtectProject(target);
            if(safetyWarning!=""){ProjectStatus(safetyWarning,true,true);return;}
            string note=target.SkippedCorrupt?"已跳过损坏版本并恢复":relink?"素材已重新链接":recover?"已恢复异常退出前的存档":"已载入工程";
            ProjectStatus($"{note}  ·  {version.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}\n{target.Folder}");
        }
        finally
        {
            if(!same&&!accepted)target.Dispose();
            if(cancelled)ProjectStatus("已取消打开，保留当前工作台");
            else if(!accepted)ProjectBanner.Visibility=Visibility.Collapsed;
        }
    }
}
