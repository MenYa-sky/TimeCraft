using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record DeskAction(string Key,string Name,string Category,string Icon,string Hint,Action Run,Func<bool>? Allowed=null)
    {
        internal bool Matches(string search)=>search.Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .All(s=>(Name+" "+Category+" "+Hint).Contains(s,StringComparison.OrdinalIgnoreCase));
    }
    readonly List<DeskAction> deskActions=[];
    readonly Dictionary<string,KeyboardAccelerator> deskShortcuts=[];
    bool commandOpen;
    (Button Tab,Workbench Area,string Label,string Glyph)[] Workbenches=>[
        (LibraryTab,Workbench.Library,"素材","\uE8A9"),(PhotoTab,Workbench.Photo,"照片处理","\uEB9F"),
        (StackTab,Workbench.Stack,"堆栈","\uE81E"),(TimeTab,Workbench.Time,"延时摄影","\uE916"),
        (EditTab,Workbench.Edit,"剪辑","\uE8C6")];

    void InitializeStudio()
    {
        var list=Workbenches;
        for(int i=0;i<list.Length;i++)
        {
            var (tab,target,label,glyph)=list[i];
            var command=new DeskAction("desk."+target,label,"工作台",glyph,"Alt+"+(i+1),
                ()=>SwitchTab(tab,new RoutedEventArgs()));
            AutomationProperties.SetName(tab,label);
            ToolTipService.SetToolTip(tab,label+"   ·   "+command.Hint);
            RegisterAction(command,(VirtualKey)((int)VirtualKey.Number1+i),VirtualKeyModifiers.Menu);
        }
        RegisterAction(new("actions","查找指令","工具","\uE721","Ctrl+K",()=>FindCommand(FindAction,new())));
        deskActions.Add(new("jobs","后台任务中心","工具","\uE9D5","",()=>ToggleJobs(JobsButton,new())));
        deskActions.Add(new("cache","缓存管理","工程","\uE7B8","",()=>OpenCache(ProjectButton,new())));
        deskActions.Add(new("history","编辑历史","工具","\uE81C","",()=>ShowEditHistory(ShowEdits,new()),()=>ShowEdits.IsEnabled&&!InProof));
        deskActions.Add(new("presets","调色预设库","照片处理 · 延时摄影","\uE790","",()=>LookShelfClick(this,new()),
            ()=>inTime?clip!=null&&!timeBusy:workspace==Workbench.Photo&&PhotoRecipeMenu.IsEnabled));
        deskActions.Add(new("library.import","导入文件夹","素材","\uE8B7","",()=>PickLibrary(LibraryFolder,new()),
            ()=>inLibrary&&libraryScan==null&&LibraryFolder.IsEnabled));
        deskActions.Add(new("photo.open","打开照片","照片处理","\uEB9F","Ctrl+O",()=>ChooseSource(this,new()),
            ()=>workspace==Workbench.Photo&&!photoSaving));
        deskActions.Add(new("photo.output","导出照片","照片处理","\uE898","",()=>PhotoExportClick(PhotoExport,new()),
            ()=>workspace==Workbench.Photo&&PhotoExport.IsEnabled&&!photoSaving));
        deskActions.Add(new("crop","裁剪与镜头校正","照片处理 · 延时摄影","\uE7A8","",
            ()=>OpenFraming(inTime?TimeFraming:PhotoFraming,new()),()=>inTime?TimeFraming.IsEnabled:workspace==Workbench.Photo&&PhotoFraming.IsEnabled));
        RefreshDeskTabs();
    }
    void RegisterAction(DeskAction item,VirtualKey key=VirtualKey.K,VirtualKeyModifiers modifiers=VirtualKeyModifiers.Control)
    {
        deskActions.Add(item);
        var binding=new KeyboardAccelerator{Key=key,Modifiers=modifiers};
        binding.Invoked+=(_,e)=>{
            if(TextEditing(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject))return;
            e.Handled=RunDeskAction(item);
        };
        Root.KeyboardAccelerators.Add(binding);
        deskShortcuts[item.Key]=binding;
    }
    bool RunDeskAction(DeskAction item)
    {
        if(closed||commandOpen||projectCommand||closePrompt||projectFault||librarySending||libraryFull||
            !WorkbenchHeader.IsHitTestVisible||item.Allowed?.Invoke()==false)return false;
        item.Run();
        return true;
    }
    void RefreshDeskTabs()
    {
        foreach(var (tab,area,label,_) in Workbenches)
        {
            bool current=workspace==area;
            tab.Foreground=current?Gold:WhiteText;
            tab.Background=current?(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ActiveTab"]:(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["IdleTab"];
            tab.BorderBrush=current?Gold:(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["IdleTab"];
            AutomationProperties.SetItemStatus(tab,current?"当前工作台":"");
        }
    }
    void ArrangeStudio(double w)
    {
        bool shortTitle=w<882;
        foreach(var (button,_,_,_) in Workbenches)
        {
            int pad=w<745?6:w<1140?9:w<1300?11:16;
            button.Padding=new Thickness(pad,7,pad,7);
            var face=(StackPanel)button.Content;
            face.Spacing=w<1220?6:9;
            face.Children[0].Visibility=shortTitle||w>=1050?Visibility.Visible:Visibility.Collapsed;
            face.Children[1].Visibility=shortTitle?Visibility.Collapsed:Visibility.Visible;
        }
        Caption.Children[0].Visibility=w<636?Visibility.Collapsed:Visibility.Visible;
        EditZoom.Width=w<656?62:102;
        EditToolsScroll.HorizontalScrollBarVisibility=w<1030?ScrollBarVisibility.Auto:ScrollBarVisibility.Hidden;
        BuildCaption.Visibility=w<1340?Visibility.Collapsed:Visibility.Visible;
        BrandCaption.Visibility=w<1030?Visibility.Collapsed:Visibility.Visible;
        JobsLabel.Visibility=w<1170?Visibility.Collapsed:Visibility.Visible;
        JobFace.MinWidth=w<1170?18:57;
        UndoTools.Visibility=w<660?Visibility.Collapsed:Visibility.Visible;
        HeaderJobs.Visibility=w<480?Visibility.Collapsed:Visibility.Visible;
        FindAction.Visibility=w<740?Visibility.Collapsed:Visibility.Visible;
        int offset=w<970?-13:w<1140?0:w<1290?14:54;
        WorkbenchHeader.Padding=new Thickness(w<940?6:16,0,Math.Max(144,AppWindow.TitleBar.RightInset/Math.Max(1,Root.XamlRoot?.RasterizationScale??1)+6),0);
        WorkbenchHeader.ColumnSpacing=w<1050?6:12;
        HeaderJobs.Margin=new Thickness(offset,0,0,0);
        WorkTabs.Margin=new Thickness(offset,0,-offset,0);
        ProjectBanner.MaxWidth=Math.Max(210,Math.Min(560,w*.48));
    }
    DeskAction[] MatchingActions(string query)=>deskActions.Where(item=>item.Key!="actions"&&item.Allowed?.Invoke()!=false&&item.Matches(query)).ToArray();
    async void FindCommand(object sender,RoutedEventArgs e)
    {
        if(commandOpen||closed)return;
        commandOpen=true;
        DeskAction? chosen=null;
        try
        {
            var search=new TextBox{PlaceholderText="搜索工作台或指令",MaxLength=100};
            AutomationProperties.SetName(search,"搜索指令");
            var results=new ListView{Height=Math.Clamp(Root.ActualHeight-310,124,385),SelectionMode=ListViewSelectionMode.Single};
            var note=new TextBlock{FontSize=12,Foreground=Muted,TextWrapping=TextWrapping.Wrap};
            var host=new StackPanel{Spacing=9,MinWidth=314};
            host.Children.Add(search);host.Children.Add(results);host.Children.Add(note);
            var panel=new ContentDialog{XamlRoot=Root.XamlRoot,Title="查找指令",Content=host,
                PrimaryButtonText="执行",CloseButtonText="关闭",DefaultButton=ContentDialogButton.Primary};
            DeskAction[] visible=[];
            void Fill()
            {
                visible=MatchingActions(search.Text);
                results.Items.Clear();
                foreach(var item in visible)
                {
                    var line=new Grid{ColumnSpacing=10,MinWidth=270,Height=36};
                    line.ColumnDefinitions.Add(new(){Width=new GridLength(22)});
                    line.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
                    line.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                    line.Children.Add(new FontIcon{Glyph=item.Icon,FontSize=16,Foreground=Gold});
                    var title=new TextBlock{Text=item.Name,VerticalAlignment=VerticalAlignment.Center};
                    var hint=new TextBlock{Text=item.Hint.Length==0?item.Category:item.Hint,VerticalAlignment=VerticalAlignment.Center,
                        FontSize=12,Foreground=Muted};
                    Grid.SetColumn(title,1);Grid.SetColumn(hint,2);
                    line.Children.Add(title);line.Children.Add(hint);
                    AutomationProperties.SetName(line,item.Name);
                    results.Items.Add(line);
                }
                results.SelectedIndex=visible.Length==0?-1:0;
                panel.IsPrimaryButtonEnabled=visible.Length>0;
                note.Text=visible.Length==0?"未找到当前可以使用的指令":"↑ ↓ 选择     Enter 执行     Esc 关闭";
            }
            search.TextChanged+=(_,_)=>Fill();
            search.KeyDown+=(_,key)=>{
                if(key.Key is not (VirtualKey.Down or VirtualKey.Up)||visible.Length==0)return;
                results.SelectedIndex=Math.Clamp(results.SelectedIndex+(key.Key==VirtualKey.Down?1:-1),0,visible.Length-1);
                results.ScrollIntoView(results.SelectedItem);key.Handled=true;
            };
            results.DoubleTapped+=(_,_)=>{if(results.SelectedIndex>=0){chosen=visible[results.SelectedIndex];panel.Hide();}};
            panel.Opened+=(_,_)=>search.Focus(FocusState.Programmatic);
            Fill();
            var result=await panel.ShowAsync();
            if(result==ContentDialogResult.Primary&&results.SelectedIndex>=0)chosen=visible[results.SelectedIndex];
        }
        catch(Exception ex){if(!closed)ProjectStatus(ex.Message,true);}
        finally{commandOpen=false;}
        if(chosen!=null&&!closed)RunDeskAction(chosen);
    }
    void CloseProjectNotice(object sender,RoutedEventArgs e)
    {
        noticeTimer.Stop();ProjectBanner.Visibility=Visibility.Collapsed;
    }
}
