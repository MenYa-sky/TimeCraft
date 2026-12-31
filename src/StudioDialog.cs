using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Key=Windows.System.VirtualKey;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async void OpenStudioOptions(object sender,RoutedEventArgs e)
    {
        if(commandOpen||closed||libraryFull||closePrompt||projectCommand)return;
        commandOpen=true;
        try{await StudioDialog().ShowAsync();}
        catch(Exception ex){if(!closed)ProjectStatus("无法打开工作区设置。"+ex.Message,true);}
        finally{commandOpen=false;}
    }

    ContentDialog StudioDialog()
    {
        var draft=studio with{Commands=new(studio.Commands),Layouts=new(studio.Layouts)};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="工作区与快捷键",
            PrimaryButtonText="保存",SecondaryButtonText="重新载入",CloseButtonText="取消",DefaultButton=ContentDialogButton.None};
        var root=new StackPanel{Spacing=12,MinWidth=330,MaxWidth=470};
        var tabs=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
        var tabLayout=new Button{Content="面板布局"};var tabKeys=new Button{Content="快捷键"};
        var layouts=new StackPanel{Spacing=12};
        var bindings=new StackPanel{Spacing=10};
        TextBlock Note(string message)=>new(){Text=message,FontSize=12,Foreground=Muted,TextWrapping=TextWrapping.Wrap};
        var feedback=Note(studioWarning??"");
        feedback.Foreground=Gold;
        tabs.Children.Add(tabLayout);tabs.Children.Add(tabKeys);
        root.Children.Add(tabs);root.Children.Add(layouts);root.Children.Add(bindings);root.Children.Add(feedback);
        dialog.Content=new ScrollViewer{Content=root,MaxHeight=Math.Clamp(Root.ActualHeight-210,166,602),
            HorizontalScrollMode=ScrollMode.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(1,0,12,2)};
        void Tab(bool keys)
        {
            layouts.Visibility=keys?Visibility.Collapsed:Visibility.Visible;
            bindings.Visibility=keys?Visibility.Visible:Visibility.Collapsed;
            Highlight(tabLayout,!keys);Highlight(tabKeys,keys);
            feedback.Text=studioWarning??"";
        }
        tabLayout.Click+=(_,_)=>Tab(false);tabKeys.Click+=(_,_)=>Tab(true);
        var areas=Workbenches;
        var area=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch};
        foreach(var desk in areas)area.Items.Add(desk.Label);
        AutomationProperties.SetName(area,"工作台");
        var rect=new Grid{ColumnSpacing=10};
        NumberBox Field(string name,int max)
        {
            var field=new NumberBox{Header=name,Minimum=0,Maximum=max,SmallChange=8,
                SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
            rect.ColumnDefinitions.Add(new());
            Grid.SetColumn(field,rect.Children.Count);rect.Children.Add(field);return field;
        }
        var left=Field("左栏宽度",420);var right=Field("右栏宽度",520);var bottom=Field("时间线高度",600);
        var dimensions=Note("");
        var remember=new Button{Content="记住当前尺寸"};
        var automatic=new Button{Content="自动"};
        var sizing=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
        sizing.Children.Add(remember);sizing.Children.Add(automatic);
        void Dimensions()=>dimensions.Text=draft.Width==0?"启动尺寸随显示器自动适应":$"启动窗口   {draft.Width} × {draft.Height} 逻辑像素";
        remember.Click+=(_,_)=>{
            double factor=Root.XamlRoot.RasterizationScale;
            draft=draft with{Width=Math.Clamp((int)Math.Round(AppWindow.Size.Width/factor),500,16384),
                Height=Math.Clamp((int)Math.Round(AppWindow.Size.Height/factor),300,16384)};
            Dimensions();
        };
        automatic.Click+=(_,_)=>{draft=draft with{Width=0,Height=0};Dimensions();};
        var limits=Note("");
        Dimensions();
        var reset=new Button{Content="恢复此工作台的自适应布局"};
        layouts.Children.Add(area);layouts.Children.Add(rect);
        layouts.Children.Add(limits);
        layouts.Children.Add(reset);layouts.Children.Add(dimensions);layouts.Children.Add(sizing);
        layouts.Children.Add(Note($"当前显示缩放 {Root.XamlRoot.RasterizationScale:P0}。拖动面板分界可直接保存宽高，双击分界恢复自适应。"));
        bool filling=false;
        Workbench Selected()=>areas[area.SelectedIndex].Area;
        void LoadArea()
        {
            var desk=Selected();
            var p=draft.Layouts.GetValueOrDefault(desk.ToString());
            filling=true;
            left.Value=p.Left;right.Value=p.Right;bottom.Value=p.Bottom;
            bottom.IsEnabled=desk is Workbench.Edit or Workbench.Time;
            string timeline=bottom.IsEnabled?$"，时间线 {(desk==Workbench.Edit?168:205)}–600":"";
            limits.Text=$"0 表示自动。左栏 {LeftMin(desk)}–420，右栏 {RightMin(desk)}–520{timeline}。窄窗口可从工程菜单切换两侧。";
            filling=false;
        }
        void UpdatePaneInput(NumberBox sender,NumberBoxValueChangedEventArgs args)
        {
            if(filling)return;
            static int Dip(NumberBox input,int min)=>!double.IsFinite(input.Value)||input.Value<=0?0:Math.Max(min,(int)Math.Round(input.Value));
            var current=new DeskLayout(Dip(left,LeftMin(Selected())),Dip(right,RightMin(Selected())),bottom.IsEnabled?Dip(bottom,Selected()==Workbench.Time?205:168):0);
            draft.Layouts[Selected().ToString()]=current;
            LoadArea();
        }
        left.ValueChanged+=UpdatePaneInput;right.ValueChanged+=UpdatePaneInput;bottom.ValueChanged+=UpdatePaneInput;
        area.SelectionChanged+=(_,_)=>{if(area.SelectedIndex>=0)LoadArea();};
        area.SelectedIndex=Array.FindIndex(areas,x=>x.Area==workspace);
        reset.Click+=(_,_)=>{draft.Layouts.Remove(Selected().ToString());LoadArea();};

        var search=new TextBox{PlaceholderText="搜索指令、工作台或按键",MaxLength=60};
        var list=new ListView{Height=Math.Clamp(Root.ActualHeight-546,110,223),SelectionMode=ListViewSelectionMode.Single};
        var capture=new TextBox{PlaceholderText="点击后按下新组合键",IsReadOnly=true,MinWidth=160};
        AutomationProperties.SetName(search,"搜索快捷键");AutomationProperties.SetName(capture,"录入所选指令的组合键");
        var row=new Grid{ColumnSpacing=6};
        row.ColumnDefinitions.Add(new());row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var clear=new Button{Content="清除"};var restore=new Button{Content="恢复"};
        Grid.SetColumn(clear,1);Grid.SetColumn(restore,2);
        row.Children.Add(capture);row.Children.Add(clear);row.Children.Add(restore);
        var all=new Button{Content="恢复全部默认快捷键"};
        bindings.Children.Add(search);bindings.Children.Add(list);bindings.Children.Add(row);bindings.Children.Add(all);
        bindings.Children.Add(Note("选择指令，再点击按键框。支持字母、数字、空格和功能键，可搭配 Ctrl、Shift 或 Alt。系统、文件与画布内置快捷键保留。"));
        KeyChoice? Choice()=>(list.SelectedItem as ListViewItem)?.Tag as KeyChoice;
        void Focused()
        {
            var selected=Choice();
            capture.Text=selected?.Resolve(draft).Label??"";
            capture.IsEnabled=clear.IsEnabled=restore.IsEnabled=selected!=null;
        }
        void Fill()
        {
            var previous=Choice();
            list.Items.Clear();
            foreach(var item in keyChoices.OrderBy(x=>x.Group))
            {
                var label=item.Resolve(draft).Label;
                var title=item.Group+"  ·  "+item.Label;
                if(!(title+" "+label).Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase))continue;
                var pair=new Grid{ColumnSpacing=8};
                pair.ColumnDefinitions.Add(new());pair.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                var action=new TextBlock{Text=title,FontSize=13,TextTrimming=TextTrimming.CharacterEllipsis};
                var hint=new TextBlock{Text=label.Length==0?"—":label,FontSize=13,Foreground=draft.Commands.ContainsKey(item.Id)?Gold:Muted};
                Grid.SetColumn(hint,1);
                pair.Children.Add(action);pair.Children.Add(hint);
                var cell=new ListViewItem{Tag=item,Content=pair,HorizontalContentAlignment=HorizontalAlignment.Stretch};
                AutomationProperties.SetName(cell,title+"  "+label);
                list.Items.Add(cell);
                if(item==previous)list.SelectedItem=cell;
            }
            if(list.SelectedIndex<0&&list.Items.Count>0)list.SelectedIndex=0;
            if(list.SelectedItem!=null)list.ScrollIntoView(list.SelectedItem);
            Focused();
        }
        void Assign(DeskKey key)
        {
            if(Choice() is not {} current)return;
            var proposed=draft with{Commands=new(draft.Commands)};
            if(current.Default==key)proposed.Commands.Remove(current.Id);
            else proposed.Commands[current.Id]=key;
            try{ValidateShortcuts(proposed);}
            catch(Exception ex){feedback.Text=ex.Message;return;}
            draft=proposed;feedback.Text="";Fill();
        }
        list.SelectionChanged+=(_,_)=>Focused();search.TextChanged+=(_,_)=>Fill();
        list.DoubleTapped+=(_,_)=>capture.Focus(FocusState.Programmatic);
        capture.PreviewKeyDown+=(_,args)=>{
            if(args.Key is Key.Tab or Key.Escape)return;
            args.Handled=true;
            if(args.Key is Key.Control or Key.Shift or Key.Menu or Key.LeftWindows or Key.RightWindows||args.KeyStatus.WasKeyDown)return;
            if(KeyHeld(Key.LeftWindows)||KeyHeld(Key.RightWindows)){feedback.Text="保留 Windows 组合键";return;}
            Assign(Pressed(args.Key));
        };
        clear.Click+=(_,_)=>Assign(default);
        restore.Click+=(_,_)=>{if(Choice() is {} item)Assign(item.Default);};
        all.Click+=(_,_)=>{draft.Commands.Clear();feedback.Text="";Fill();};
        dialog.SecondaryButtonClick+=(_,args)=>{
            args.Cancel=true;
            if(dialog.SecondaryButtonText=="重新载入")
            {
                feedback.Text="再次点击将放弃当前草稿，载入磁盘上最新保存的布局和快捷键。";
                dialog.SecondaryButtonText="放弃草稿并载入";
                return;
            }
            dialog.SecondaryButtonText="重新载入";
            try
            {
                var current=studioStore.Read(ValidateShortcuts);
                studio=current;UseShortcuts(current);LayoutStudio();
                draft=current with{Commands=new(current.Commands),Layouts=new(current.Layouts)};
                studioWarning=null;feedback.Text="已载入最新设置";
                Dimensions();LoadArea();Fill();
            }
            catch(Exception ex){feedback.Text=ex.Message;}
        };
        dialog.PrimaryButtonClick+=(_,args)=>{
            try{SaveStudio(draft,true);}
            catch(Exception ex){feedback.Text=ex.Message;args.Cancel=true;}
        };
        Fill();Tab(false);
        return dialog;
    }
}
