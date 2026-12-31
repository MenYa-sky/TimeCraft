using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckDesk70(string[] args,StreamWriter log,Action<bool,string> check)
    {
        bool Reject(Action action)
        {
            try{action();return false;}catch(Exception ex){log.WriteLine(ex.Message);return true;}
        }
        var defaults=StudioOptions.Default;
        ValidateShortcuts(defaults);
        check(keyChoices.Count>=40&&deskShortcuts["tools.focus"].Key==VirtualKey.F9&&pickBindings[new(VirtualKey.C)]==VirtualKey.C,
            $"{keyChoices.Count} 个可配置指令，素材与堆栈分区共享 C");
        foreach(double scale in new[]{1d,1.25,1.5,1.75,2,2.5})
        {
            var bounds=new RectInt32(-3840,-220,3840,2160);
            var r=InitialFrame(bounds,scale,defaults);
            check(r.Width==Math.Min(3609,(int)Math.Round(1620*scale))&&r.Height==Math.Min(2030,(int)Math.Round(1050*scale))
                &&r.X>=bounds.X&&r.Y>=bounds.Y&&r.X+r.Width<=0&&r.Y+r.Height<=1940,$"多屏负坐标与缩放 {scale:P0}，窗口 {r.Width} × {r.Height}");
        }
        var store=new StudioStore(Path.Combine(App.Results,"desk70-"+Guid.NewGuid().ToString("N")[..8]));
        var second=new StudioStore(Path.GetDirectoryName(store.FileName)!);
        store.Read();second.Read();
        var custom=new StudioOptions(1,new(){["Time"]=new(230,336,352),["Edit"]=new(244,318,299),
            ["Photo"]=new(301,375),["Stack"]=new(260,302),["Library"]=new(222,266)},new(){
                ["actions"]=new(VirtualKey.F6),["desk.Edit"]=new(VirtualKey.M,VirtualKeyModifiers.Control),
                ["edit.fit"]=new(VirtualKey.Number2),["library.flag"]=new(VirtualKey.A),["edit.snap"]=new(VirtualKey.J),["photo.clip"]=default},1234,754);
        ValidateShortcuts(custom);
        store.Save(custom);
        check(Reject(()=>second.Save(defaults)),"另一窗口不会覆盖新设置");
        var read=second.Read();
        check(read.Commands.Count==custom.Commands.Count&&read.Commands.All(x=>custom.Commands[x.Key]==x.Value)&&
            read.Layouts.All(x=>custom.Layouts[x.Key]==x.Value)&&read.Width==1234&&read.Height==754,"五工作台、窗口及改键写入和读取");
        bool Conflict(string id,DeskKey key)=>Reject(()=>ValidateShortcuts(custom with{Commands=new(custom.Commands){[id]=key}}));
        check(Conflict("jobs",new(VirtualKey.A))&&Conflict("time.play",new(VirtualKey.K))&&Conflict("actions",new(VirtualKey.O,VirtualKeyModifiers.Control))&&
            Conflict("actions",new(VirtualKey.F4,VirtualKeyModifiers.Menu))&&Conflict("photo.clip",new(VirtualKey.H)),"全局与局部冲突、文件操作、关闭窗口、画布按键保留");
        check(Reject(()=>store.Save(custom with{Layouts=new(){["Time"]=new(12,310,800)}}))&&
            Reject(()=>store.Save(custom with{Version=88})),"拒绝越界尺寸及不兼容设置");
        check(second.Read(ValidateShortcuts).Width==1234,"冲突后可重新载入现有窗口尺寸");
        var editsOnly=read with{Commands=new(read.Commands){["actions"]=new(VirtualKey.F8)}};
        second.Save(editsOnly);
        var refreshed=store.Read(ValidateShortcuts);
        check(refreshed.Width==1234&&refreshed.Height==754&&refreshed.Commands["actions"].Code==VirtualKey.F8,"只改快捷键保留窗口尺寸");
        await File.WriteAllTextAsync(store.FileName,"{");
        check(Reject(()=>second.Read())&&Reject(()=>second.Save(custom))&&await File.ReadAllTextAsync(store.FileName)=="{","损坏配置不被自动覆盖");
        var saved=studio;
        try
        {
            studio=read;UseShortcuts(read);LayoutStudio();Root.UpdateLayout();
            check(!deskShortcuts.ContainsKey("photo.clip")&&deskShortcuts["actions"].Key==VirtualKey.F6&&ActionMenu.KeyboardAcceleratorTextOverride=="F6"&&
                pickBindings[new(VirtualKey.A)]==VirtualKey.P&&!pickBindings.ContainsKey(new(VirtualKey.P))&&
                FlagHints.Text.StartsWith("A ")&&DeskKey.Normal(VirtualKey.NumberPad5)==VirtualKey.Number5,"改键与禁用同步更新菜单、选片提示、数字键盘");
            check(numericBindings.Any(a=>a.Key==VirtualKey.NumberPad2&&Root.KeyboardAccelerators.Contains(a)),"非素材指令的顶行数字与小键盘绑定一致");
            SetWorkspace(Workbench.Photo);Root.UpdateLayout();
            check(!RunShortcut(new(VirtualKey.J))&&LeftColumn.Width.Value==301&&RightColumn.Width.Value==375&&
                StackLeft.Width.Value==260&&StackRight.Width.Value==302,"照片与堆栈宽度互不影响，剪辑按键不穿透");
            Root.Focus(FocusState.Programmatic);
            check(RunShortcut(new(VirtualKey.M,VirtualKeyModifiers.Control))&&inEdit&&EditBottom.Height.Value==299&&
                TimeBottom.Height.Value==352,"改键切换至剪辑，时间线高度独立");
            bool snap=editSnap;
            check(RunShortcut(new(VirtualKey.J))&&editSnap!=snap,"复用已禁用的照片快捷键");
            ToggleQuiet();Root.UpdateLayout();
            check(quietDesk&&EditLeft.Width.Value==0&&LibraryRight.Width.Value==0,"专注模式收起侧栏");
            ToggleQuiet();Root.UpdateLayout();
            check(!quietDesk&&EditLeft.Width.Value==244&&TimeRight.Width.Value==336&&LibraryRight.Width.Value==266,"全局恢复各自的布局");
            foreach(int width in new[]{1440,1180,950,810,680})
            {
                AppWindow.MoveAndResize(new RectInt32(-25000,-24000,width,width>1000?886:640));
                await Task.Delay(220);Root.UpdateLayout();
                bool fits=Workbenches.All(x=>{var (l,r)=PaneSizes(x.Area,Root.ActualWidth);return Root.ActualWidth-l-r>=Math.Min(300,Root.ActualWidth);});
                check(fits&&EditBottom.Height.Value<=Math.Max(168,Root.ActualHeight-230)&&TimeBottom.Height.Value<=Math.Max(260,Root.ActualHeight-230),
                    $"宽度 {Root.ActualWidth:0} · 画布和时间线互不挤占");
                if(width==810)await Snapshot("desk70-compact.png");
            }
            AppWindow.MoveAndResize(new RectInt32(-25000,-24000,540,640));await Task.Delay(220);Root.UpdateLayout();
            bool inspector=EditRight.Width.Value>=220&&EditLeft.Width.Value==0;
            ShowOtherPane(this,new());Root.UpdateLayout();
            check(inspector&&EditLeft.Width.Value>=160&&EditRight.Width.Value==0&&CompactPaneCommand.Visibility==Visibility.Visible,"极窄窗口可在素材与输出面板间切换");
            ShowOtherPane(this,new());Root.UpdateLayout();
            check(Caption.Children[0].Visibility==Visibility.Collapsed&&EditToolsScroll.HorizontalScrollBarVisibility==ScrollBarVisibility.Auto&&
                EditToolsScroll.ScrollableWidth>0&&EditRight.Width.Value>0,"极窄窗口保留时间线工具栏和输出入口");
            EditToolsScroll.ChangeView(EditToolsScroll.ScrollableWidth,null,null,true);
            await Task.Delay(130);Root.UpdateLayout();
            check(EditToolsScroll.HorizontalOffset>0,"可横向滚动到移除片段");
            await Snapshot("desk70-small.png");
            EditToolsScroll.ChangeView(0,null,null,true);
            AppWindow.MoveAndResize(new RectInt32(-25000,-24000,1500,970));
            await Task.Delay(270);Root.UpdateLayout();
            check(TimeRight.Width.Value==336&&EditRight.Width.Value==318&&paneGrips.Count==12,"放大恢复偏好，五工作台共十二条调整边");
            commandOpen=true;
            var panel=StudioDialog();
            var open=panel.ShowAsync();await Task.Delay(360);
            bool opened=panel.ActualHeight>100&&panel.ActualWidth>200;
            var content=(StackPanel)((ScrollViewer)panel.Content).Content;
            await Snapshot("desk70-layout.png",content);
            var tabs=(StackPanel)content.Children[0];
            var switcher=(Button)tabs.Children[1];
            var peer=new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(switcher);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer).Invoke();
            await Task.Delay(180);
            await Snapshot("desk70-keys.png",content);
            bool keys=content.Children[2].Visibility==Visibility.Visible&&content.Children[1].Visibility==Visibility.Collapsed;
            panel.Hide();await open;commandOpen=false;
            check(opened&&keys&&ReferenceEquals(studio,read),"设置面板可在布局与键位间切换，取消未写回");
        }
        finally
        {
            commandOpen=false;quietDesk=false;preferLeft=false;
            studio=saved;UseShortcuts(saved);LayoutStudio();
        }
        check(deskShortcuts["actions"].Key==VirtualKey.K&&pickBindings[new(VirtualKey.P)]==VirtualKey.P,"默认键位恢复");
    }
}
