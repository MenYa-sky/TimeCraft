using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task<bool> RunEditJob(string notice,Func<CancellationToken,Action<string>,Task<string>> job)
    {
        if(editBusy)return false;
        StopEditPlayback();editThumbs.Cancel();
        var ct=Renew(ref editJob);
        editBusy=true;EditControls();EditMessage(notice);
        if(inTime)TimeControls();
        IProgress<string> progress=new Progress<string>(s=>{
            if(!closed&&editBusy&&editJob.Token==ct&&!ct.IsCancellationRequested)EditMessage(s);
        });
        string message="";
        try
        {
            var pending=job(ct,progress.Report);
            editPending=pending;
            message=await pending;
            return true;
        }
        catch(Exception ex)
        {
            message=ct.IsCancellationRequested?"剪辑任务已取消":ex.Message;
            return false;
        }
        finally
        {
            editBusy=false;editPending=Task.CompletedTask;
            if(!closed)
            {
                if(inEdit){RefreshEdit();EditMessage(message);}
                if(inTime)TimeControls();
            }
        }
    }
    async Task<bool> SaveEdit(string? folder=null)
    {
        if(editBusy)return false;
        StopEditPlayback();
        try
        {
            var project=film.Project;
            folder??=await TimeFolder();
            if(closed||folder==null||editBusy||!ReferenceEquals(project,film.Project))return false;
            return await RunEditJob("正在保存剪辑工程…",async(ct,_)=>{
                string file=await Task.Run(()=>project.Save(folder,ct),ct);
                film.MarkSaved();
                if(timeTransferred&&BoundSource!=null){timeSaveEpoch++;timeHistory.EndGroup();timeDirty=false;}
                return "已保存   ·   "+file;
            });
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);return false;}
    }
    async void EditSaveClick(object sender,RoutedEventArgs e)=>await SaveEdit();
    async Task<bool> ReplaceEdit()
    {
        if(!editDirty)return true;
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="当前剪辑尚未保存",
            Content="打开或新建工程会替换当前素材库和时间线。",PrimaryButtonText="保存后继续",
            SecondaryButtonText="放弃并继续",CloseButtonText="返回",DefaultButton=ContentDialogButton.Primary};
        var result=await dialog.ShowAsync();
        return result==ContentDialogResult.Secondary||result==ContentDialogResult.Primary&&await SaveEdit();
    }
    async void EditNewClick(object sender,RoutedEventArgs e)
    {
        if(editBusy)return;
        try
        {
            StopEditPlayback();
            if(!await ReplaceEdit()||closed||!inEdit||editBusy)return;
            film.Reset();editBound=null;editProxy=new();editFrame=null;RefreshEdit();
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
    }
    async void EditOpenClick(object sender,RoutedEventArgs e)
    {
        if(editBusy)return;
        StopEditPlayback();
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".tcedit");
            if(await picker.PickSingleFileAsync() is {} file&&!closed&&inEdit)await OpenEditProject(file.Path);
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
    }
    async Task OpenEditProject(string path)
    {
        if(editBusy||!inEdit)return;
        StopEditPlayback();
        if(!await ReplaceEdit()||closed||!inEdit||editBusy)return;
        await RunEditJob("正在检查工程与原始素材…",async(ct,report)=>{
            var restored=await Task.Run(()=>EditProject.Load(path,report,ct),ct);
            ct.ThrowIfCancellationRequested();
            film.Reset(restored);editBound=null;editProxy=new();editFrame=null;
            return $"已恢复 {film.Sources.Length} 段素材   ·   {film.Cuts.Length} 个片段";
        });
    }
    async Task<bool> LinkEdit(EditSource source,string? root=null)
    {
        if(editBusy||!NeedsRaw(source))return false;
        StopEditPlayback();
        if(root==null)
        {
            EditMessage("请选择 "+SourceTitle(source)+" 的原始 NEF 文件夹");
            root=await TimeFolder();
        }
        if(closed||!inEdit||editBusy||!film.Contains(source)||root==null)return false;
        return await RunEditJob("正在核对堆栈原片…",async(ct,_)=>{
            await Task.Run(()=>source.Clip.Origin!.Bind(source.Clip,root,ct),ct);
            ct.ThrowIfCancellationRequested();
            var linked=source with{Originals=root};
            film.Replace(source,linked);
            if(ReferenceEquals(editBound,source))editBound=linked;
            return "已核对原始 NEF   ·   "+root;
        });
    }
    async void EditLinkClick(object sender,RoutedEventArgs e)
    {
        try{if(film.Selected is {} cut)await LinkEdit(cut.Source);}
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
    }
    async void EditExportClick(object sender,RoutedEventArgs e)
    {
        if(editBusy){editJob.Cancel();EditMessage("正在取消…");return;}
        if(timeBusy||film.Total==0)return;
        StopEditPlayback();
        try
        {
            foreach(var source in film.Sources)
                if(NeedsRaw(source)&&source.Originals==null&&(film.Cuts.Any(c=>ReferenceEquals(c.Source,source))||film.Project.Overlays.Any(o=>o.Contributes(film.Total)&&ReferenceEquals(o.Shot.Source,source))))
                    if(!await LinkEdit(source))return;
            var project=film.Project;
            var backend=EditDevice.SelectedIndex==1?VideoBackend.Nvidia:VideoBackend.Software;
            bool cpuStack=EditCpuStack.IsEnabled&&EditCpuStack.IsChecked==true;
            EditMessage("请选择成片输出文件夹");
            if(await TimeFolder() is not string folder||closed||!inEdit||editBusy||timeBusy||!ReferenceEquals(project,film.Project))return;
            await ExportEdit(folder,backend,cpuStack);
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
    }
    async Task<string?> ExportEdit(string folder,VideoBackend backend=VideoBackend.Software,bool cpuStack=false)
    {
        var project=film.Project;
        int total=film.Total;
        var label=$"{project.Cuts.Length} 段  ·  {total:N0} 帧  ·  {VideoExport.Description(project.Options,backend)}  ·  {project.Overlays.Length} 个叠加片段  ·  {project.Music.Length} 条配乐";
        if(cpuStack)label+="  ·  CPU 堆栈";
        var item=QueueExport("剪辑 4K 视频",label,total,(report,count,_,ct)=>
            VideoExport.ExportTimeline(project,folder,report,ct,count,backend:backend,cpuStack:cpuStack));
        string notice=$"已提交任务 #{item.Number}  ·  剪辑 4K 视频，可继续编辑";
        EditMessage(notice);
        await item.Completion;
        if(!closed&&EditNotice.Text==notice)EditMessage($"任务 #{item.Number}  ·  {item.Detail}");
        return item.State==JobState.Done?item.Output:null;
    }
}
