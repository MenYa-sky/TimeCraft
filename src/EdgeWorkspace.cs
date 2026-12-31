using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool edgeBusy;

    void EdgeControls(bool enabled)
    {
        EdgePanel.Visibility=clip==null?Visibility.Collapsed:Visibility.Visible;
        EdgeBuild.IsEnabled=edgeBusy||enabled&&!editBusy;
        EdgeBuild.Content=edgeBusy?"取消细化":keys.Edge==null?"原片细化边缘":"重新细化";
        EdgeRestore.IsEnabled=enabled&&keys.Edge!=null;
        EdgeStatus.Visibility=clip==null?Visibility.Collapsed:Visibility.Visible;
        if(keys.Edge is not {} set)
        {
            EdgeStatus.Text="用当前原片细化天地和局部蒙版。请选择清晰、无遮挡的一帧。";
            return;
        }
        int missing=AllGrades.Sum(t=>t.Masks?.Values.Count(m=>m.Detail==null)??0);
        EdgeStatus.Text=$"参考帧 {set.Reference+1}   ·   {set.Width} × {set.Height}\n"+
            (HasEdgeRepairs?"已手动修正，重新细化会重建天地与精细选区\n":"")+
            (missing==0?"原片边缘已锁定整段":$"{missing} 个选区键已更新，待重新细化");
    }

    bool HasEdgeRepairs=>keys.Edge?.Sky.Retouched==true||keys.Version==11||
        AllGrades.Any(t=>t.Masks?.Values.Any(m=>m.Detail?.Retouched==true)==true);

    async Task<bool> ConfirmEdgeChange(string action,string scope)
    {
        var original=keys;
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=action+"？",
            Content=scope+"如需保留原片修正，请先保存当前配方。",
            PrimaryButtonText=action,CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        return await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed&&inTime&&!timeBusy&&
            !editBusy&&ReferenceEquals(keys,original);
    }

    async void BuildEdgeClick(object sender,RoutedEventArgs e)
    {
        if(edgeBusy){timeExportJob.Cancel();return;}
        if(clip is not {} current||timeBusy||!inTime||editBusy)return;
        StopTimePlay();
        try
        {
            if(HasEdgeRepairs&&!await ConfirmEdgeChange("重新细化","将重建天地和精细选区，覆盖这些蒙版的手动修正。"))return;
            string? root=null;
            if(current.Source==null&&current.Scale==4)
            {
                root=TimeOriginals;
                if(root==null)
                {
                    TimeMessage("请选择此堆栈任务的原始 NEF 文件夹");
                    root=await TimeFolder();
                    if(root==null||closed||clip!=current||!inTime||timeBusy)return;
                }
            }
            await BuildTimeEdge(root);
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }

    async Task BuildTimeEdge(string? root)
    {
        EndLightReference();EndBrush();CancelGradeMaskGesture();StopTimePlay();timeRead.Cancel();
        var current=clip!;
        int reference=frameIndex;
        var source=keys;
        var ct=Renew(ref timeExportJob);
        edgeBusy=timeBusy=timeExporting=true;
        TimeControls();TimeMessage($"读取第 {reference+1} 帧中性原片…");
        IProgress<string> progress=new Progress<string>(s=>{
            if(!closed&&edgeBusy&&timeExportJob.Token==ct&&!ct.IsCancellationRequested)TimeMessage(s);
        });
        try
        {
            var next=await Task.Run(()=>EdgeSet.Build(current,source,reference,root,progress.Report,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(closed||!inTime||clip!=current||!ReferenceEquals(source,keys))return;
            RememberTimeMask("细化原片边缘");
            keys=next;undoSky=null;
            if(root!=null)timeBatchOriginals=root;
            timeDirty=true;originalTime=compareLight=false;
            TimeMessage("已锁定原片边缘   ·   显示蒙版可检查选区");
        }
        catch(Exception)when(ct.IsCancellationRequested)
        {
            if(!closed)TimeMessage("已取消细化，保留原有蒙版");
        }
        finally
        {
            edgeBusy=timeBusy=timeExporting=false;
            if(!closed){TimeControls();if(inTime)SeekTime(frameIndex);}
        }
    }

    async void RestoreEdgeClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||clip==null||keys.Edge==null)return;
        if(HasEdgeRepairs&&!await ConfirmEdgeChange("还原基础蒙版","将移除原片细化和所有原片修正，包括渐变修正。"))return;
        CancelGradeMaskGesture();
        RememberTimeMask("还原基础蒙版");
        keys=keys.WithoutEdge();undoSky=null;
        TimeEdited();TimeMessage("已还原基础蒙版，保留选区和调色关键帧");
    }
}
