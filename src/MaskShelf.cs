using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace TimeCraft;

internal sealed record MaskRow(int Key,string Name,string Subtitle,bool Hidden,string? Group=null,bool GroupHidden=false)
{
    internal bool GroupHeader=>Key<0;
}

// Each workbench owns the render order and selection identity. The shelf
// presents members together, while all actions still address original keys.
internal sealed partial class MaskShelf : UserControl
{
    internal event Action<int>? Selected,Toggled,Hovered,NewGroup;
    internal event Action<int,string?>? MovedToGroup;
    internal event Action<string>? GroupToggled,TransformGroup,DuplicateGroup;
    readonly StackPanel list=new(){Spacing=2};
    readonly ScrollViewer view=new(){MaxHeight=162,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalContentAlignment=HorizontalAlignment.Stretch};
    MaskRow[] rows=[],displayRows=[];
    int active=-1,hovered=-1;
    string? activeGroup;
    internal void MarkGroup(string? group)
    {
        if(group==activeGroup)return;
        activeGroup=group;
        Sync(rows,active,true);
    }
    static Brush Ink(string name)=>(Brush)Application.Current.Resources[name];
    internal MaskShelf()
    {
        view.Content=list;
        Content=view;
        HorizontalContentAlignment=HorizontalAlignment.Stretch;
        Visibility=Visibility.Collapsed;
        Unloaded+=(_,_)=>SetHover(-1);
    }

    internal void Sync(MaskRow[] next,int selected,bool groupChanged=false)
    {
        if(!groupChanged&&active==selected&&rows.SequenceEqual(next))return;
        var display=new List<MaskRow>(next.Length);
        var groupsByName=next.ToLookup(row=>row.Group,StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in next)
        {
            if(row.Group is not {} name)display.Add(row);
            else if(seen.Add(name))
            {
                display.Add(new(-1,name,"",row.GroupHidden,name,row.GroupHidden));
                display.AddRange(groupsByName[name]);
            }
        }
        bool reordered=!displayRows.Select(r=>(r.Key,r.Group)).SequenceEqual(display.Select(r=>(r.Key,r.Group)));
        bool reveal=groupChanged||active!=selected||reordered;
        if(reordered)SetHover(-1);
        active=selected;
        rows=next;
        displayRows=display.ToArray();
        Visibility=rows.Length==0?Visibility.Collapsed:Visibility.Visible;
        while(list.Children.Count>displayRows.Length)list.Children.RemoveAt(list.Children.Count-1);
        string[] groups=displayRows.Where(r=>r.GroupHeader).Select(r=>r.Name).ToArray();
        for(int i=0;i<displayRows.Length;i++)
        {
            if(i>=list.Children.Count)list.Children.Add(NewRow());
            var row=displayRows[i];
            var line=(Grid)list.Children[i];
            bool groupHeader=row.GroupHeader,current=groupHeader?row.Name==activeGroup:row.Key==selected;
            line.Tag=row;
            line.Background=Ink(current||groupHeader?"Edge":"Top");
            var button=(Button)line.Children[0];
            var labels=(StackPanel)button.Content;
            var title=(TextBlock)labels.Children[0];
            var subtitle=(TextBlock)labels.Children[1];
            title.Text=row.Name;
            title.FontWeight=groupHeader?Microsoft.UI.Text.FontWeights.SemiBold:Microsoft.UI.Text.FontWeights.Normal;
            title.Foreground=current?Ink("Accent"):row.Hidden||row.GroupHidden?Ink("Muted"):new SolidColorBrush(Microsoft.UI.Colors.White);
            subtitle.Visibility=groupHeader?Visibility.Collapsed:Visibility.Visible;
            subtitle.Text=(row.GroupHidden?"整组已隐藏  ·  ":row.Hidden?"已隐藏  ·  ":"")+row.Subtitle;
            button.Padding=new Thickness(row.Group!=null&&!groupHeader?18:8,3,5,3);
            AutomationProperties.SetName(button,groupHeader?"蒙版组 "+row.Name:(current?"当前蒙版 ":"")+row.Name+" "+subtitle.Text);
            ToolTipService.SetToolTip(button,groupHeader?row.Name+"  ·  整组变换":row.Name+"  ·  "+subtitle.Text);
            var eye=(Button)line.Children[1];
            eye.Foreground=Ink(row.Hidden?"Muted":"Accent");
            ((Grid)eye.Content).Children[1].Visibility=row.Hidden?Visibility.Visible:Visibility.Collapsed;
            string action=(row.Hidden?"启用":"隐藏")+"「"+row.Name+"」的"+(groupHeader?"整组调色":"调色");
            if(!groupHeader&&row.GroupHidden)action+="（整组当前隐藏）";
            ToolTipService.SetToolTip(eye,action);
            AutomationProperties.SetName(eye,action);
            var more=(Button)line.Children[2];
            var menu=groupHeader?GroupActions(row.Name):GroupMenu(row,groups);
            more.Flyout=menu;
            line.ContextFlyout=menu;
            AutomationProperties.SetName(more,row.Name+"的分组操作");
        }
        if(reveal)
        {
            list.LayoutUpdated-=RevealCurrent;
            if(displayRows.Any(r=>!r.GroupHeader&&r.Key==selected))list.LayoutUpdated+=RevealCurrent;
        }
    }

    MenuFlyout GroupActions(string group)
    {
        var menu=new MenuFlyout();
        var transform=new MenuFlyoutItem{Text="整组变换"};
        transform.Click+=(_,_)=>TransformGroup?.Invoke(group);
        menu.Items.Add(transform);
        var duplicate=new MenuFlyoutItem{Text="复制组"};
        duplicate.Click+=(_,_)=>DuplicateGroup?.Invoke(group);
        menu.Items.Add(duplicate);
        return menu;
    }

    MenuFlyout GroupMenu(MaskRow row,string[] groups)
    {
        var menu=new MenuFlyout();
        var create=new MenuFlyoutItem{Text="新建组…"};
        create.Click+=(_,_)=>NewGroup?.Invoke(row.Key);
        menu.Items.Add(create);
        var join=new MenuFlyoutSubItem{Text="加入已有组"};
        foreach(string group in groups.Where(name=>name!=row.Group))
        {
            var target=new MenuFlyoutItem{Text=group};
            target.Click+=(_,_)=>MovedToGroup?.Invoke(row.Key,group);
            join.Items.Add(target);
        }
        if(join.Items.Count>0)menu.Items.Add(join);
        if(row.Group!=null)
        {
            var remove=new MenuFlyoutItem{Text="移出组"};
            remove.Click+=(_,_)=>MovedToGroup?.Invoke(row.Key,null);
            menu.Items.Add(remove);
        }
        return menu;
    }

    void SetHover(int key)
    {
        if(key==hovered)return;
        hovered=key;
        Hovered?.Invoke(key);
    }

    // The selected row can be new and unmeasured. Scroll only the list,
    // leaving the surrounding inspector at the user's current position.
    void RevealCurrent(object? sender,object e)
    {
        list.LayoutUpdated-=RevealCurrent;
        int index=Array.FindIndex(displayRows,r=>activeGroup!=null?r.GroupHeader&&r.Name==activeGroup:!r.GroupHeader&&r.Key==active);
        if(index<0||view.ViewportHeight<=0)return;
        var line=(Grid)list.Children[index];
        double top=line.ActualOffset.Y,bottom=top+line.ActualHeight;
        double offset=view.VerticalOffset;
        if(top<offset)view.ChangeView(null,top,null,true);
        else if(bottom>offset+view.ViewportHeight)view.ChangeView(null,bottom-view.ViewportHeight,null,true);
    }

    Grid NewRow()
    {
        var line=new Grid{CornerRadius=new CornerRadius(4)};
        line.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        line.ColumnDefinitions.Add(new(){Width=new GridLength(36)});
        line.ColumnDefinitions.Add(new(){Width=new GridLength(34)});
        Button Tool()=>new(){Style=(Style)Application.Current.Resources["Tool"],HorizontalAlignment=HorizontalAlignment.Stretch,
            VerticalAlignment=VerticalAlignment.Stretch,Padding=new Thickness(8,3,5,3)};
        var text=new StackPanel();
        text.Children.Add(new TextBlock{FontSize=13,TextTrimming=TextTrimming.CharacterEllipsis});
        text.Children.Add(new TextBlock{FontSize=11,Foreground=Ink("Muted"),TextTrimming=TextTrimming.CharacterEllipsis});
        var button=Tool();button.Content=text;
        button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        button.Click+=(_,_)=>{
            if(line.Tag is not MaskRow row)return;
            if(row.GroupHeader)TransformGroup?.Invoke(row.Name);
            else Selected?.Invoke(row.Key);
        };
        line.Children.Add(button);
        var icon=new Grid{Width=19,Height=19};
        icon.Children.Add(new FontIcon{Glyph="\uE890",FontSize=16});
        icon.Children.Add(new Line{X1=2,Y1=2,X2=17,Y2=17,Stroke=Ink("Muted"),StrokeThickness=1.6});
        var toggle=Tool();toggle.Content=icon;toggle.Padding=new Thickness(2);
        toggle.Click+=(_,_)=>{
            if(line.Tag is not MaskRow row)return;
            if(row.GroupHeader)GroupToggled?.Invoke(row.Name);
            else Toggled?.Invoke(row.Key);
        };
        Grid.SetColumn(toggle,1);line.Children.Add(toggle);
        var more=Tool();
        more.Content=new FontIcon{Glyph="\uE712",FontSize=14};
        more.Padding=new Thickness(2);
        ToolTipService.SetToolTip(more,"分组操作");
        Grid.SetColumn(more,2);line.Children.Add(more);
        line.PointerEntered+=(_,_)=>{if(line.Tag is MaskRow row)SetHover(row.Key);};
        line.PointerExited+=(_,_)=>{if(line.Tag is MaskRow row&&row.Key==hovered)SetHover(-1);};
        return line;
    }
}

internal sealed partial class MaskHistoryPicker : UserControl
{
    internal event Action<int>? Jump;
    readonly ComboBox picker=new(){HorizontalAlignment=HorizontalAlignment.Stretch,FontSize=12,
        MaxDropDownHeight=340,MinWidth=0};
    string[] titles=[];
    bool syncing;
    internal MaskHistoryPicker()
    {
        HorizontalContentAlignment=HorizontalAlignment.Stretch;
        AutomationProperties.SetName(picker,"工作台编辑历史，选择步骤恢复");
        picker.SelectionChanged+=(_,_)=>{
            if(!syncing&&picker.SelectedIndex>=0)Jump?.Invoke(picker.SelectedIndex);
        };
        Content=picker;
    }
    internal void Sync(string[] labels,int current)
    {
        syncing=true;
        try
        {
            if(!titles.SequenceEqual(labels))
            {
                titles=labels;
                picker.ItemsSource=labels.Select((t,i)=>$"{i:00}   {t}").ToArray();
            }
            picker.SelectedIndex=current;
            picker.IsEnabled=labels.Length>1;
            if(current>=0&&current<labels.Length)
                ToolTipService.SetToolTip(picker,$"历史记录   {current}/{labels.Length-1}  ·  {labels[current]}");
        }
        finally{syncing=false;}
    }
}
