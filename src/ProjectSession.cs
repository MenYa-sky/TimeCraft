using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    ProjectVault? vault;
    ProjectMedia[] knownMedia=[];
    long photoGeneration,knownGeneration;
    ProjectScene? blankScene;
    readonly DispatcherTimer autosaveTimer=new(){Interval=TimeSpan.FromSeconds(30)};
    readonly DispatcherTimer noticeTimer=new(){Interval=TimeSpan.FromSeconds(6)};
    bool projectCommand,projectFault,autoSaveFailed;
    Task? savingProject;
    string ProjectHome=>Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","成片","TimeCraft-工程"));
    string ProjectIndex=>Path.Combine(verifying?App.Results:App.Work,"projects");
    bool HasProject=>libraryEntries.Length!=0||vault!=null||source!=null||centerInput!=null||batchInputs.Length>0||clip!=null||
        film.Sources.Length>0||film.Project.Music.Length>0||film.Project.Captions.Length>0||editDirty;
    bool ProjectTransient=>StillTransient||sliderPointer!=null||gradePointer!=null||timeUpdating||editUpdating;
    bool ProjectBlocked=>libraryScan!=null||librarySending||ProjectTransient||StackLocked||editBusy||timeBusy||proofBusy||photoSaving||repairStrokes.Count>0;
    void ProjectStatus(string message,bool error=false,bool persistent=false)
    {
        noticeTimer.Stop();
        ProjectNotice.Text=message;
        ProjectNotice.Foreground=error?(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["IssueText"]:WhiteText;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(ProjectNotice,error?
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive:Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        ProjectBanner.Visibility=message.Length>0?Visibility.Visible:Visibility.Collapsed;
        ProjectButton.Content=error?"工程 !":vault==null?"工程 ▾":"工程 •";
        ToolTipService.SetToolTip(ProjectButton,(vault?.Folder??"首次自动保存至 "+ProjectHome)+"\n"+message);
        if(!persistent)noticeTimer.Start();
    }
    void TrackVault(ProjectVault current,bool open)
    {
        // Recent entries are hints only. A project is self-contained without this index.
        try
        {
            string index=ProjectIndex;
            using var guard=new CacheFiles(index,true);
            string id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(current.Folder.ToUpperInvariant())));
            string path=Path.Combine(index,id+".recent");
            using(var file=new FileStream(path+".part",FileMode.Create,FileAccess.Write,FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes((open?"1":"0")+current.Folder));
                file.Flush(true);
            }
            File.Move(path+".part",path,true);
        }
        catch(Exception e){App.Diagnostic(e);}
    }
    sealed record RecentProject(string Folder,bool Pending);
    RecentProject[] RecentProjects()=>ReadRecent(ProjectIndex,verifying?null:Path.Combine(App.LegacyWork,"projects"));

    // Only read the old index. Once a project is opened or closed here,
    // the new status wins over any stale recovery hint in the old release.
    static RecentProject[] ReadRecent(string index,string? legacy)
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result=new List<RecentProject>();
        foreach(var directory in new[]{index,legacy})
        {
            if(directory==null||!Directory.Exists(directory))continue;
            try
            {
                using var guard=new CacheFiles(directory,false);
                foreach(var path in Directory.EnumerateFiles(directory,"*.recent").OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    try
                    {
                        string line=Encoding.UTF8.GetString(CacheFiles.ReadSmall(path));
                        if(line.Length>1&&Path.IsPathFullyQualified(line[1..])&&seen.Add(line[1..]))
                            result.Add(new(line[1..],line[0]=='1'));
                    }
                    catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException){}
                }
            }
            catch(Exception e)when(directory==legacy&&e is IOException or UnauthorizedAccessException){}
        }
        return [..result];
    }
    internal void InitializeProjects()
    {
        blankScene=CaptureScene();
        noticeTimer.Tick+=(_,_)=>{noticeTimer.Stop();ProjectBanner.Visibility=Visibility.Collapsed;};
        autosaveTimer.Tick+=async(_,_)=>await AutoSaveProject();
        Closed+=(_,_)=>{autosaveTimer.Stop();noticeTimer.Stop();vault?.Dispose();};
    }
    internal async Task StartProjects(string? input)
    {
        autosaveTimer.Start();
        ProjectStatus("");
        if(input!=null)
        {
            if(Directory.Exists(input))await RunProjectCommand("open",input);
            else if(Path.GetFileName(input).Equals("timecraft.project",StringComparison.OrdinalIgnoreCase))
                await RunProjectCommand("open",Path.GetDirectoryName(Path.GetFullPath(input)));
            else await OpenAsync(input);
            return;
        }
        try
        {
            if(RecentProjects().Any(p=>p.Pending))
                await RunProjectCommand("recover");
        }
        catch(Exception e){ProjectStatus(e.Message,true);}
    }
    async Task AutoSaveProject()
    {
        if(projectFault||closed||projectCommand||savingProject!=null||closePrompt||ProjectTransient||!HasProject)return;
        try{await SaveProject("自动保存",false);}
        catch(Exception ex){autoSaveFailed=true;ProjectStatus("自动保存失败，请检查存储空间和素材连接\n"+ex.Message,true,true);}
    }
    async Task SaveProject(string label,bool force,string? parent=null,ProjectSeal? verified=null)
    {
        if(projectFault)throw new InvalidOperationException("工作台恢复未完成，已停止写入。请重新启动并选择历史版本");
        if(savingProject!=null)await savingProject;
        if(ProjectTransient)throw new InvalidOperationException("请等待加载完成并结束当前拖动后再保存");
        var task=WriteProject(CaptureScene(),label,force,parent,verified??projectSeal);
        savingProject=task;
        try{await task;}
        finally{if(ReferenceEquals(savingProject,task))savingProject=null;}
    }
    async Task WriteProject(ProjectScene scene,string label,bool force,string? parent,ProjectSeal? integrity)
    {
        var previous=vault;
        var oldMedia=knownMedia;
        bool create=previous==null||parent!=null;
        string home=parent??ProjectHome;
        if(create||force)ProjectStatus("正在保存工程并登记素材…",persistent:true);
        var saved=await Task.Run(()=>{
            var data=scene.Pack(oldMedia,knownGeneration,integrity);
            var bytes=JsonSerializer.SerializeToUtf8Bytes(data,ProjectJson);
            var target=create?ProjectVault.Create(Directory.CreateDirectory(home).FullName):previous!;
            try
            {
                var revision=target.Save(bytes,label,force);
                if(create)
                {
                    target.BeginSession();
                    TrackVault(target,true);
                }
                return (target,revision,data.Media,data.Integrity);
            }
            catch{if(create)target.Dispose();throw;}
        });
        vault=saved.target;projectSeal=saved.Integrity;knownMedia=saved.Media;knownGeneration=scene.PhotoGeneration;
        if(create&&previous!=null)FinishVault(previous);
        if(create){lastAudit="";policyError="";policy=SafetyPolicy.Default;}
        bool wasWarning=safetyWarning!="";
        await ProtectProject(saved.target);
        var message=$"{label}  ·  {saved.revision.Created.LocalDateTime:HH:mm:ss}  ·  {knownMedia.Length} 个素材引用";
        if(safetyWarning!=""){ProjectStatus(safetyWarning,true,true);return;}
        if(create||force)ProjectStatus(message+"\n"+vault.Folder);
        else
        {
            if(autoSaveFailed||wasWarning)ProjectStatus("工程保存和磁盘检查已恢复正常");
            ToolTipService.SetToolTip(ProjectButton,vault.Folder+"\n"+message+"\n"+backupState);
        }
        autoSaveFailed=false;
    }
    void FinishVault(ProjectVault current)
    {
        try{current.Complete();TrackVault(current,false);}
        catch(Exception ex){App.Diagnostic(ex);}
        finally{current.Dispose();}
    }
    async Task<bool> CloseProject()
    {
        if(projectCommand)return false;
        if(auditCancel!=null){auditCancel.Cancel();if(activeAudit!=null)await activeAudit;}
        if(savingProject!=null)
        {
            try{await savingProject;}catch{ /* retry a fresh snapshot below */ }
        }
        if(!HasProject&&!ProjectTransient)return true;
        try
        {
            if(!projectFault)await SaveProject("退出保存",false);
            if(vault!=null&&!projectFault){FinishVault(vault);vault=null;}
            return true;
        }
        catch(Exception ex)
        {
            ProjectStatus(ex.Message,true,true);
            if(verifying)throw;
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="未保存本次修改",
                Content=ex.Message+"\n可以返回检查，或退出并保留上一次完整版本供恢复。",
                PrimaryButtonText="不保存并退出",CloseButtonText="返回",DefaultButton=ContentDialogButton.Close};
            return await dialog.ShowAsync()==ContentDialogResult.Primary;
        }
    }
}
