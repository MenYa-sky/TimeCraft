using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckStudio64(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var panels=new UIElement[]{LibraryWorkspace,PhotoWorkspace,StackWorkspace,TimeWorkspace,EditWorkspace};
        var names=new HashSet<string>();
        foreach(var (tab,area,name,_) in Workbenches)
        {
            var item=deskActions.Single(c=>c.Key=="desk."+area);
            bool allowed=RunDeskAction(item);
            Root.UpdateLayout();
            check(allowed&&workspace==area&&panels.Count(p=>p.Visibility==Visibility.Visible)==1&&
                Workbenches.Count(w=>AutomationProperties.GetItemStatus(w.Tab)=="当前工作台")==1&&
                AutomationProperties.GetItemStatus(tab)=="当前工作台"&&AutomationProperties.GetName(tab)==name&&
                tab.BorderThickness.Bottom==2&&names.Add(item.Hint),name+" · 唯一活动工作台、快捷键及键盘可读名称");
        }
        check(!MatchingActions("照片").Any(x=>x.Key=="photo.output")&&
            MatchingActions("任务 后台").Single().Key=="jobs"&&MatchingActions("alt+5").Single().Key=="desk.Edit"&&
            MatchingActions("不存在的命令").Length==0,"模糊查找与不可用指令过滤");
        check(deskShortcuts.Count>=6&&deskShortcuts.Values.All(k=>Root.KeyboardAccelerators.Contains(k))&&
            deskShortcuts["actions"].Key==VirtualKey.K&&TextEditing(new TextBox()),"快捷键已注册，文本输入框不触发导航");
        commandOpen=true;
        bool blocked=!RunDeskAction(deskActions.First());
        commandOpen=false;
        check(blocked&&inEdit,"模态状态不穿透");
        SetWorkspace(Workbench.Library);
        await ImportLibrary(Enumerable.Range(9812,12).Select(n=>Path.Combine(args[1],$"DSC_{n}.NEF")).ToArray());
        await viewerTask;SelectAssetRange(1,3);
        check(MatchingActions("导入 文件").Any(a=>a.Key=="library.import"),"素材工作台提供导入指令");
        ProjectStatus("检查提示",true);
        check(ProjectBanner.Visibility==Visibility.Visible&&ProjectNotice.Text=="检查提示","工程提示保留完整文字");
        CloseProjectNotice(this,new());
        double Left(UIElement el)=>el.TransformToVisual(WorkbenchHeader).TransformPoint(default).X;
        double Right(FrameworkElement el)=>Left(el)+el.ActualWidth;
        foreach(int width in new[]{1540,1280,1080,960,810})
        {
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-25000,-24000,width,width>1200?990:785));
            await Task.Delay(340);Root.UpdateLayout();
            var (first,_,_,_)=Workbenches[0];
            double left=Left(first),last=Right(EditTab),cmd=Left(FindAction.Visibility==Visibility.Visible?FindAction:UndoEdit);
            double jobs=Right(JobsButton),inset=WorkbenchHeader.ActualWidth-jobs;
            log.WriteLine($"窗口 {Root.ActualWidth:F0} · 工程右 {Right(ProjectButton):F0} · 导航 {left:F0}–{last:F0} · 查找 {cmd:F0} · 任务右 {jobs:F0} · 保留 {inset:F0}");
            check(left>=Right(ProjectButton)-.5&&last<=cmd+.5&&Right(UndoEdit)<=Left(RedoEdit)+.5&&Right(RedoEdit)<=Left(ShowEdits)+.5&&
                Right(ShowEdits)<=Left(JobsButton)+.5&&inset>=139&&Workbenches.All(d=>d.Tab.ActualWidth>=24),
                $"宽 {width} · 系统按钮、工程、导航和历史不互盖");
            if(width is 1540 or 960)await Snapshot("studio64-"+width+".png");
        }
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-25000,-24000,1540,990));
        await Task.Delay(220);
        SetWorkspace(Workbench.Time);
        await OpenTime(args[2]);await timeStripTask;await timeSeekTask;
        check(clip!=null&&TimeWorkspace.Visibility==Visibility.Visible&&MatchingActions("预设库").Any(c=>c.Key=="presets"),"延时原有工作流程可用");
        await Snapshot("studio64-time.png");
    }
}
