using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    const long GiB=1024L*1024*1024;
    sealed record SafetyPolicy(string? Parent,int WarnGiB,int Keep,string? Volume=null)
    {
        public static SafetyPolicy Default=>new(null,10,20);
    }
    SafetyPolicy policy=SafetyPolicy.Default;
    string safetyWarning="",backupState="",policyError="";

    // Destination approval belongs to this computer and this exact project.
    // Opening a project received from elsewhere cannot redirect writes.
    string PolicyFile(ProjectVault project)
    {
        var name=project.Identity.ToString("N")+"-"+Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(project.Folder.ToUpperInvariant())));
        return Path.Combine(verifying?App.Results:ProjectHome,"本机安全设置",name+".json");
    }
    SafetyPolicy LoadPolicy(ProjectVault project)
    {
        policyError="";
        try
        {
            var file=new FileInfo(PolicyFile(project));
            if(!file.Exists)return SafetyPolicy.Default;
            if(file.Length>65536||file.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
            var p=JsonSerializer.Deserialize<SafetyPolicy>(File.ReadAllBytes(file.FullName),ProjectJson);
            if(p is not {WarnGiB:>=1 and <=4096,Keep:>=1 and <=10000}||
                p.Parent!=null&&(!Path.IsPathFullyQualified(p.Parent)||string.IsNullOrWhiteSpace(p.Volume)))throw new InvalidDataException();
            return p;
        }
        catch(Exception error)
        {
            App.Diagnostic(error);
            policyError="本机安全设置读取失败，请重新指定备份位置";
            return SafetyPolicy.Default;
        }
    }
    async Task UpdatePolicy(ProjectVault project,SafetyPolicy next)
    {
        string file=PolicyFile(project);
        await Task.Run(()=>{
            if(next.Parent!=null)
            {
                ProjectBackup.Validate(project.Folder,next.Parent);
                next=next with{Volume=ProjectBackup.LocalVolume(next.Parent)};
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string part=file+"."+Guid.NewGuid().ToString("N")+".pending";
            using(var output=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(output,next,ProjectJson);
                output.Flush(true);
            }
            File.Move(part,file,true);
        });
        policy=next;policyError="";
        await ProtectProject(project);
    }
    static void CheckBackupVolume(SafetyPolicy settings)
    {
        if(!string.Equals(settings.Volume,ProjectBackup.LocalVolume(settings.Parent!),StringComparison.OrdinalIgnoreCase))
            throw new IOException("备份盘盘符对应的卷已改变，请接回原盘或在设置中重新选择");
    }
    async Task ProtectProject(ProjectVault project)
    {
        var settings=policy;
        var warnings=new List<string>();
        if(policyError!="")warnings.Add(policyError);
        backupState="未启用异盘备份";
        await Task.Run(()=>{
            void Space(string location,string path)
            {
                try
                {
                    var space=ProjectSpace.Inspect(path,settings.WarnGiB*GiB);
                    if(space.Low)warnings.Add($"{location}可用 {Size(space.Free)}，低于 {settings.WarnGiB} GiB");
                }
                catch(Exception ex){warnings.Add($"{location}容量检查失败  {ex.Message}");}
            }
            Space("工程盘",project.Folder);
            if(settings.Parent is not {} parent)return;
            try
            {
                CheckBackupVolume(settings);
                int added=ProjectBackup.Sync(project,parent,default);
                backupState=$"异盘已同步  ·  {DateTime.Now:HH:mm:ss}  ·  新增 {added} 版\n"+ProjectBackup.Destination(project,parent);
            }
            catch(Exception ex)
            {
                backupState="异盘同步未完成，下次保存时重试\n"+ex.Message;
                warnings.Add(backupState);
            }
            Space("备份盘",parent);
        });
        safetyWarning=warnings.Count==0?"":"主工程已保留\n"+string.Join("\n",warnings);
    }

    async Task ConfigureSafety()
    {
        if(!HasProject)throw new InvalidOperationException("请先打开工程或导入素材");
        if(vault==null)await SaveProject("设置前保存",false);
        var project=vault!;
        string? parent=policy.Parent;
        int warn=policy.WarnGiB,keep=policy.Keep;
        while(true)
        {
            var disk=await Task.Run(()=>ProjectSpace.Inspect(project.Folder,warn*GiB));
            var history=await Task.Run(()=>ProjectSpace.Plan(project,keep));
            var panel=new StackPanel{Spacing=10,MaxWidth=460};
            void Note(string text)=>panel.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true});
            Note($"工程盘可用 {Size(disk.Free)} / {Size(disk.Total)}   ·   {history.Count} 版占用 {Size(history.Bytes)}");
            Note(safetyWarning!=""?safetyWarning:backupState);
            if(projectSeal is {} seal)Note($"上次全文记录  {seal.Checked.LocalDateTime:yyyy-MM-dd HH:mm:ss}  ·  {seal.Digests.Count} 个文件");
            if(lastAudit!="")Note(lastAudit);
            var enabled=new CheckBox{Content="保存后自动备份到另一块物理磁盘",IsChecked=parent!=null};
            panel.Children.Add(enabled);
            Note(parent??"用「选择备份盘」指定本地目录。备份含工程历史和校验清单，原片及其他外部素材需自行备份。");
            var warning=new NumberBox{Header="两盘可用空间预警阈值（GiB）",Value=warn,Minimum=1,Maximum=4096,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline};
            var retention=new NumberBox{Header="手动归档时保留最近的自动版本数",Value=keep,Minimum=1,Maximum=10000,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline};
            panel.Children.Add(warning);panel.Children.Add(retention);
            Note("关闭备份不会移除已有副本。归档需要另行查看清单并确认。");
            var dialog=new ContentDialog{Title="备份与磁盘空间",Content=new ScrollViewer{Content=panel,MaxHeight=480},
                XamlRoot=Root.XamlRoot,PrimaryButtonText="应用设置",SecondaryButtonText="选择备份盘",CloseButtonText="取消"};
            var answer=await dialog.ShowAsync();
            if(answer==ContentDialogResult.None)return;
            if(!double.IsInteger(warning.Value)||!double.IsInteger(retention.Value))
                throw new InvalidOperationException("预警阈值和保留数量应为正整数");
            warn=(int)warning.Value;keep=(int)retention.Value;
            if(answer==ContentDialogResult.Secondary)
            {
                if(await TimeFolder() is {} choice)parent=choice;
                continue;
            }
            if(enabled.IsChecked!=true)parent=null;
            else if(parent==null)
            {
                parent=await TimeFolder();
                if(parent==null)continue;
            }
            ProjectStatus("正在保存设置并检查异盘备份…",persistent:true);
            await UpdatePolicy(project,new(parent,warn,keep));
            if(safetyWarning=="")ProjectStatus(backupState);
            else ProjectStatus(safetyWarning,true,true);
            return;
        }
    }

    async Task ManageHistory()
    {
        if(vault==null)throw new InvalidOperationException("请先保存或打开工程");
        var project=vault;
        var plan=await Task.Run(()=>ProjectSpace.Plan(project,policy.Keep));
        string summary=$"共 {plan.Count} 版，占用 {Size(plan.Bytes)}。保留最近 {policy.Keep} 份自动版本及所有非自动版本。";
        if(plan.Candidates.Length==0){ProjectStatus(summary+"\n没有可归档的旧自动版本");return;}
        if(policy.Parent is not {} parent)
        {
            ProjectStatus(summary+$"\n可归档 {plan.Candidates.Length} 版，约 {Size(plan.Reclaimable)}。请先启用异盘备份。");
            return;
        }
        var panel=new StackPanel{Spacing=10,MaxWidth=460};
        panel.Children.Add(new TextBlock{Text=summary+$"\n将以下 {plan.Candidates.Length} 个旧自动版本移至备份盘的归档目录，主盘可释放约 {Size(plan.Reclaimable)}。异盘工程仍保留这些版本，可从备份恢复。不会移动素材。\n"+parent,
            TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(new ListView{MaxHeight=230,SelectionMode=ListViewSelectionMode.None,
            ItemsSource=plan.Candidates.Select(v=>$"{v.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}  ·  {v.Id}.tcrev").ToArray()});
        var dialog=new ContentDialog{Title="确认迁移旧自动版本",Content=panel,XamlRoot=Root.XamlRoot,
            PrimaryButtonText="核对备份并迁移",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        ProjectStatus("正在逐版验证备份与原文件…",persistent:true);
        int count=await Task.Run(()=>{
            CheckBackupVolume(policy);
            ProjectBackup.Sync(project,parent,default);
            return ProjectSpace.Archive(project,parent,plan,default);
        });
        await ProtectProject(project);
        ProjectStatus($"已归档 {count} 版，主盘历史仍保留 {project.History().Length} 版\n"+safetyWarning,safetyWarning!="");
    }

    static string RestoreCopy(string folder,ProjectRevision version,string parent)
    {
        using var backup=ProjectVault.Open(folder);
        if(!ProjectBackup.IsBackup(backup))throw new InvalidDataException("请选择异盘备份工程目录");
        var data=backup.Read(version);
        DecodeProject(data);
        using var copy=ProjectVault.Create(parent);
        var saved=copy.Save(data,$"从异盘恢复 {version.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}",true);
        if(saved.Sha256!=version.Sha256||!copy.Read(saved).AsSpan().SequenceEqual(data))
            throw new InvalidDataException("新工程回读校验未通过");
        return copy.Folder;
    }
    async Task RestoreBackup()
    {
        if(await TimeFolder() is not {} folder)return;
        var versions=await Task.Run(()=>{
            using var backup=ProjectVault.Open(folder);
            if(!ProjectBackup.IsBackup(backup))throw new InvalidDataException("请选择包含 timecraft.backup-source 的备份工程目录");
            return backup.History();
        });
        int i=await ProjectChoice("从异盘备份恢复","选择一个要恢复的版本，然后选择新工程的父目录。原工程和备份保持不变。",
            versions.Select(v=>$"{v.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}   {v.Label}").ToArray(),"选择恢复位置");
        if(i<0||await TimeFolder() is not {} parent)return;
        if(HasProject)await SaveProject("切换前保存",false);
        string copy=await Task.Run(()=>RestoreCopy(folder,versions[i],parent));
        try{await OpenManagedProject(copy,"open");}
        finally{if(vault?.Folder!=copy)ProjectStatus("已恢复至 "+copy);}
    }
}
