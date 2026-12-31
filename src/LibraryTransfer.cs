using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static string[] CheckedTake(Asset[] chosen,bool raw,List<Asset[]> groups)
    {
        if(chosen.Length<3||chosen.Any(a=>raw?!Reader.IsRaw(a.FileName):!Reader.Supports(a.FileName)))
            throw new IOException(raw?"请选择至少 3 张连续编号的 NEF":"请选择至少 3 张连续编号的 NEF 或 TIFF");
        var match=ContiguousTake(chosen,groups);
        if(match.Count==0)throw new IOException("选区跨段、缺帧或格式不一致，请在左侧选择一段连续序列");
        return match.Select(a=>a.FileName).ToArray();
    }
    static ArraySegment<Asset> ContiguousTake(Asset[] chosen,List<Asset[]> groups)
    {
        var set=chosen.Select(a=>a.FileName).ToHashSet(Library.Paths);
        foreach(var take in groups)
        {
            int start=Array.FindIndex(take,a=>set.Contains(a.FileName));
            if(start<0)continue;
            if(start+chosen.Length<=take.Length&&take.Skip(start).Take(chosen.Length).All(a=>set.Contains(a.FileName)))
                return new(take,start,chosen.Length);
            break;
        }
        return default;
    }
    async void SendLibrary(object sender,RoutedEventArgs e)
    {
        try{await TransferLibrary((string)((Button)sender).Tag);}
        catch(Exception ex)
        {
            if(closed)return;
            if(inLibrary)LibraryMessage(ex.Message);
            else ProjectStatus(ex.Message,true);
        }
    }
    async Task TransferLibrary(string target)
    {
        if(!inLibrary||librarySending||libraryScan!=null||closePrompt||projectCommand||projectFault||closed||
            target!="proxy"&&(ProjectTransient||editBusy||timeBusy||proofBusy||photoSaving||repairStrokes.Count>0||
                StackLocked&&(target is "single" or "batch")))
            throw new InvalidOperationException("请先结束当前任务或完成素材导入");
        var chosen=PickedAssets();
        if(chosen.Length==0)throw new InvalidOperationException("请先选择素材");
        if(chosen.Any(a=>a.Type==AssetType.Video))
            throw new IOException("视频可入库和预览首帧，剪辑目前接收延时序列与配乐");
        bool audio=target=="edit"&&chosen is [{Type:AssetType.Audio}];
        if(audio&&(film.Total==0||film.Project.Music.Length>=8))throw new IOException("请先添加画面并保留可用音轨，最多 8 轨");
        bool photo=target=="photo",single=target=="single",stack=single||target=="batch";
        if(photo&&chosen.Any(a=>!Reader.Supports(a.FileName)))throw new IOException("照片处理仅支持 NEF、TIFF");
        if(single&&(chosen.Length%2==0||chosen.Length>31))
            throw new IOException("单张堆栈请选择 3 至 31 张连续奇数帧，中间一张为中心");
        var paths=photo||audio?chosen.Select(a=>a.FileName).ToArray():CheckedTake(chosen,stack,takes);
        StackInput[] Selection()
        {
            var files=chosen.ToDictionary(a=>a.FileName,Library.Paths);
            return paths.Select(p=>new StackInput(p,files[p].Size,files[p].Modified)).ToArray();
        }
        if(target=="proxy")
        {
            var inputs=Selection();
            var job=QueueProxy(inputs,color:inputs.Length>0&&Reader.IsRaw(inputs[0].Path)?sequenceColor:null);
            LibraryMessage($"任务 #{job.Number}  ·  已提交 {paths.Length:N0} 张，可继续选片");
            return;
        }
        Task? preparing=null;
        librarySending=true;LibrarySend.IsHitTestVisible=false;
        LibraryMessage("正在核对选区…");
        try
        {
            await Task.Run(()=>{
                foreach(var a in chosen)
                {
                    var actual=StackInput.Read(a.FileName);
                    if(actual.Size!=a.Size||actual.Modified!=a.Modified)throw new IOException($"素材已变化，请核对 {a.Name}");
                }
                if(stack)BatchPlan.Select(paths,default);
            });
            if(closed||jobsClosing||closePrompt||!inLibrary)return;
            if(audio)
            {
                SetWorkspace(Workbench.Edit);
                await AddSound(paths[0],chosen[0]);
                return;
            }
            if((photo&&source!=null||stack&&centerInput!=null)&&!verifying)
            {
                var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=photo?"替换当前照片？":"替换堆栈选片？",
                    Content="先保存当前工程版本，再将选片送入工作台。单张堆栈计算结果需另行导出。",
                    PrimaryButtonText="保存并继续",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
                if(await dialog.ShowAsync()!=ContentDialogResult.Primary){LibraryMessage("已取消交接");return;}
                await SaveProject("素材交接前保存",true);
            }
            if(!inLibrary||closed||jobsClosing||closePrompt)return;
            if(photo)
            {
                SetWorkspace(Workbench.Photo);
                await OpenLibraryPhoto62(paths[0],paths);
                return;
            }
            if(stack)
            {
                SetWorkspace(Workbench.Stack);
                ChangeStackMode(single?StackSingle:StackBatch,new RoutedEventArgs());
                if(single)
                {
                    int radius=paths.Length/2;
                    SkyRadius.Value=Math.Min(SkyN,radius);GroundRadius.Value=Math.Min(LandN,radius);
                    if(Radius==0)SkyRadius.Value=radius;
                    await SelectCenter(paths[radius],limit:paths);
                }
                else await SelectBatch(paths);
                return;
            }
            bool matches=clip!=null&&((clip.Source!=null&&clip.Files.Select(f=>f.Path).SequenceEqual(paths,Library.Paths))||
                (clip.Origin!=null&&TimeOriginals is {} root&&clip.Origin.Inputs.Select(f=>System.IO.Path.Combine(root,f.Path)).SequenceEqual(paths,Library.Paths)));
            bool completed=batchResult!=null&&batchInputs.Select(i=>i.Path).SequenceEqual(paths,Library.Paths);
            if(!matches&&!completed&&(target is "time" or "edit"))
            {
                bool time=target=="time";
                SetWorkspace(time?Workbench.Time:Workbench.Edit);
                preparing=PrepareSequence(paths,time,inputs:Selection());
                return;
            }
            if(target=="time")
            {
                SetWorkspace(Workbench.Time);
                if(matches)TimeMessage("已定位现有序列，保留当前调色");
                else await OpenBatchTime();
                return;
            }
            if(target!="edit")throw new InvalidOperationException("未知工作台");
            if(matches)
            {
                EditAddClick(TimeToEdit,new RoutedEventArgs());
                return;
            }
            SetWorkspace(Workbench.Edit);
            await RunEditJob("正在准备剪辑素材…",async(ct,progress)=>{
                var stacked=await Task.Run(()=>TimeClip.Open(batchResult!.Folder,ct),ct);
                var originals=await Task.Run(()=>VerifyBatchOriginals(stacked,batchInputs,ct),ct);
                var prepared=new EditSource(stacked,TimeKeys.Create(stacked.Id),originals);
                ct.ThrowIfCancellationRequested();
                if(closed||!inEdit)throw new OperationCanceledException();
                film.Append(prepared);prepared.Clip.Source?.ReleasePreviews();
                return $"已在片尾添加 {paths.Length:N0} 张原片对应的序列";
            });
        }
        finally
        {
            librarySending=false;LibrarySend.IsHitTestVisible=true;
            if(!closed&&LibraryNotice.Text=="正在核对选区…")LibraryMessage("");
            if(preparing!=null)await preparing;
        }
    }
}
