using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record ProjectSeal(DateTimeOffset Checked,Dictionary<string,string> Digests)
    {
        public ProjectSeal Remap(ProjectLinks links)=>
            new(Checked,Digests.ToDictionary(p=>links.Map(p.Key),p=>p.Value,StringComparer.OrdinalIgnoreCase));

        static bool IsStackFile(string path)=>Path.GetFileName(path) is "frames.jsonl"||
            Path.GetFileName(path).StartsWith("frame-",StringComparison.OrdinalIgnoreCase);

        // Moving back to an older edit should not forget a newer verification
        // of the very same original. Historical digests always take priority.
        public ProjectSeal? ForHistory(ProjectData old,ProjectMedia[] current)
        {
            var inherited=old.Integrity==null?new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase):
                new(old.Integrity.Digests,StringComparer.OrdinalIgnoreCase);
            var existing=current.ToDictionary(x=>x.FileName,StringComparer.OrdinalIgnoreCase);
            var same=old.Media.Where(m=>existing.TryGetValue(m.FileName,out var now)&&
                now.Size==m.Size&&now.Digest==m.Digest).Select(m=>m.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var (file,digest) in Digests)
            {
                if(same.Contains(file)||IsStackFile(file)&&!existing.ContainsKey(file)&&
                    same.Contains(Path.Combine(Path.GetDirectoryName(file)!,"complete.json"))&&
                    same.Contains(Path.Combine(Path.GetDirectoryName(file)!,"plan.json")))
                    inherited.TryAdd(file,digest);
            }
            return inherited.Count==0?null:new(old.Integrity?.Checked??Checked,inherited);
        }

        public ProjectSeal? Retain(ProjectMedia[] files,ProjectMedia[] previous)
        {
            // A removed source must not keep leaking into future snapshots. A
            // frames table owns the completed outputs in the same directory.
            var old=previous.ToDictionary(x=>x.FileName,StringComparer.OrdinalIgnoreCase);
            var paths=files.Where(x=>!old.TryGetValue(x.FileName,out var before)||
                x.Size==before.Size&&x.Digest==before.Digest).Select(x=>x.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool Keep(string path)=>paths.Contains(path)||
                IsStackFile(path)&&
                paths.Contains(Path.Combine(Path.GetDirectoryName(path)!,"complete.json"));
            var retained=Digests.Where(p=>Keep(p.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            return retained.Count>0?new(Checked,retained):null;
        }
    }
    ProjectSeal? projectSeal;
    CancellationTokenSource? auditCancel;
    Task? activeAudit;
    WorkItem? auditItem;
    sealed record AuditSnapshot(ProjectVault Owner,ProjectMedia[] Media,ProjectScene Scene,ProjectSeal? Prior);
    AuditSnapshot AuditSelection()=>new(vault!,knownMedia,CaptureScene(),projectSeal);
    string lastAudit="";
    sealed record IntegrityInput(ProjectMedia[] Files,StackInput[] Frames,Dictionary<string,string> Expected)
    {
        public static IntegrityInput Collect(ProjectScene scene,ProjectMedia[] media,ProjectSeal? seal,CancellationToken ct)
        {
            var comparer=StringComparer.OrdinalIgnoreCase;
            var expected=seal==null?new Dictionary<string,string>(comparer):new(seal.Digests,comparer);
            var stacks=new Dictionary<string,TimeClip>(comparer);
            void Remember(TimeClip clip)
            {
                if(clip.Source!=null)return;
                if(stacks.TryGetValue(clip.Folder,out var other)&&clip.Id!=other.Id)
                    throw new InvalidDataException("不同工作台引用了同一目录中不同的堆栈结果");
                stacks[clip.Folder]=clip;
            }
            foreach(var s in scene.Film.Sources)Remember(s.Clip);
            if(scene.Time!=null)Remember(scene.Time.Clip);
            if(scene.Still.Stack is {Done:true,JobFolder:{} root}&&!stacks.ContainsKey(root))Remember(TimeClip.Open(root,ct));
            foreach(var stack in stacks.Values)
            {
                var digests=stack.Origin!.Digests;
                for(int i=0;i<stack.Count;i++)
                {
                    if(digests[i] is not {} sha)continue;
                    string path=stack.Files[i].Path;
                    if(expected.TryGetValue(path,out var old)&&old!=sha)
                        throw new InvalidDataException($"历史摘要与堆栈清单不一致\n{path}");
                    expected[path]=sha;
                }
            }
            var tables=stacks.Keys.Select(root=>Path.Combine(root,"frames.jsonl"))
                .Except(media.Select(m=>m.FileName),comparer).Select(StackInput.Read);
            return new(media,stacks.Values.SelectMany(c=>c.Files).Concat(tables).ToArray(),expected);
        }
        public AuditResult Run(CancellationToken ct,IProgress<int>? progress=null)=>
            ProjectAudit.Run(Files,Frames,Expected,ct,progress);
    }

    static void CheckRelink(ProjectScene scene,ProjectMedia[] files,ProjectSeal prior,ProjectSeal updated,ProjectLinks links,CancellationToken ct=default)
    {
        var input=IntegrityInput.Collect(scene,files,updated,ct);
        var moved=prior.Digests.Keys.Where(path=>!string.Equals(path,links.Map(path),StringComparison.OrdinalIgnoreCase)).Select(links.Map)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result=ProjectAudit.Run(input.Files.Where(x=>moved.Contains(x.FileName)).ToArray(),
            input.Frames.Where(x=>moved.Contains(x.Path)).ToArray(),input.Expected,ct);
        if(result.Errors.Length>0)throw new InvalidDataException("重链素材完整校验失败\n"+result.Errors[0]);
        if(result.Digests.Count!=moved.Count)throw new InvalidDataException("重新链接后的校验清单不完整");
    }

    async Task StartIntegrityCheck()
    {
        if(auditCancel!=null){auditCancel.Cancel();return;}
        if(!HasProject)throw new InvalidOperationException("请先导入需要校验的素材");
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="完整校验素材",
            Content="逐字节读取当前原片、配乐、任务清单和已完成堆栈帧。首次为缺少全文记录的文件建立 SHA-256 基线，以后与历史值比较。过程中可以继续调色和自动保存，请勿更换素材。\n\n再次点击菜单可停止。"+(lastAudit==""?"":"\n\n"+lastAudit),
            PrimaryButtonText="开始后台校验",CloseButtonText="返回"};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        await SaveProject("校验前保存",false);
        if(knownMedia.Length==0)throw new InvalidOperationException("当前工程没有引用素材");
        QueueAudit();
    }
    WorkItem QueueAudit()
    {
        var snapshot=AuditSelection();
        if(auditItem!=null||auditCancel!=null)throw new InvalidOperationException("已有校验任务");
        return jobs.Submit("完整素材校验",Path.GetFileName(snapshot.Owner.Folder)+"  ·  SHA-256",snapshot.Media.Length,
            item=>activeAudit=RunIntegrityCheck(snapshot,item),item=>{
                auditItem=item;
                AuditMenu.Text="取消排队校验";
                item.Release=()=>{auditItem=null;AuditMenu.Text="完整校验素材…";};
            },()=>{
                if(snapshot.Owner!=vault||ProjectBlocked||!knownMedia.SequenceEqual(snapshot.Media))
                    throw new InvalidOperationException("当前工程或素材已变化，请在工程菜单重新发起校验");
                QueueAudit();
            });
    }
    async Task RunIntegrityCheck(AuditSnapshot? selection=null,WorkItem? item=null)
    {
        var (owner,media,scene,prior)=selection??AuditSelection();
        if(owner!=vault||!knownMedia.SequenceEqual(media))
            throw new InvalidOperationException("排队期间工程或素材已变化，原有基线未改动");
        using var cancel=auditCancel=new();
        using var registration=item?.Token.Register(cancel.Cancel);
        var ct=cancel.Token;
        try
        {
            AuditMenu.Text="停止完整校验";
            ProjectStatus("正在后台校验素材，可在工程菜单停止");
            var input=await Task.Run(()=>IntegrityInput.Collect(scene,media,prior,ct),ct);
            if(item!=null)item.Total=media.Length+input.Frames.Length;
            var progress=new Progress<int>(n=>{
                item?.Report("逐文件读取并核对摘要",n);
                if(auditCancel==cancel)AuditMenu.Text=$"停止校验  ·  {n} / {media.Length+input.Frames.Length}";
            });
            var result=await Task.Run(()=>input.Run(ct,progress),ct);
            if(result.Errors.Length!=0)
            {
                string report=Path.Combine(owner.Folder,$"素材校验-{Guid.NewGuid():N}.txt");
                await File.WriteAllLinesAsync(report,result.Errors,ct);
                throw new InvalidDataException($"{result.Errors.Length} 个文件异常，保留原基线\n{result.Errors[0]}\n完整记录  {report}");
            }
            ct.ThrowIfCancellationRequested();
            // Finishing a long scan while a slider is held must not throw the
            // result away. Let editing settle and serialize with active saves.
            item?.Report("正在核对工程并等待保存…");
            AuditMenu.Text="停止校验  ·  等待写入";
            while(owner==vault&&(projectCommand||ProjectTransient||savingProject!=null))
                await Task.Delay(150,ct);
            ct.ThrowIfCancellationRequested();
            if(owner!=vault||!knownMedia.SequenceEqual(media))
                throw new InvalidOperationException("工作台或素材状态已变化，校验结果未写入");
            var current=CaptureScene();
            ProjectMedia.CheckCoverage(current.Files(),media);
            if(current.PhotoGeneration!=scene.PhotoGeneration||
                current.Still.Stack?.JobFolder!=scene.Still.Stack?.JobFolder||
                current.Still.Stack?.Done!=scene.Still.Stack?.Done||
                !current.Film.Sources.Select(s=>s.Clip.Id).SequenceEqual(scene.Film.Sources.Select(s=>s.Clip.Id))||
                current.Time?.Clip.Id!=scene.Time?.Clip.Id)
                throw new InvalidOperationException("校验期间重新导入了素材，原有基线未改动");
            var verified=new ProjectSeal(DateTimeOffset.UtcNow,result.Digests);
            AuditMenu.Text="正在保存完整校验记录…";
            AuditMenu.IsEnabled=false;
            await SaveProject("完整素材校验",true,verified:verified);
            lastAudit=$"已读 {result.Digests.Count} 个文件，{Size(result.Bytes)}，新增 {result.Established} 份全文记录，未发现不符";
            if(item!=null){item.Detail=lastAudit;item.Output=owner.Folder;}
            if(safetyWarning=="")ProjectStatus(lastAudit);
            else ProjectStatus(lastAudit+"\n"+safetyWarning,true,true);
        }
        catch(OperationCanceledException){ProjectStatus(lastAudit="已停止校验，原记录不变");if(item!=null)throw;}
        catch(Exception ex){ProjectStatus(lastAudit="完整校验未完成\n"+ex.Message,true,true);if(item!=null)throw;}
        finally{auditCancel=null;AuditMenu.IsEnabled=true;AuditMenu.Text="完整校验素材…";}
    }
}
