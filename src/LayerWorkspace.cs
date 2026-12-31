using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    Guid layerId;
    bool listingLayers;
    double videoTop=>24+film.Project.ExtraLanes*32;
    double LayerTop(int track)=>videoTop-32*(track-1);
    VideoLayer? ActiveLayer=>film.Project.Overlays.FirstOrDefault(o=>o.Id==layerId);

    void FillLayerList()
    {
        var layers=film.Project.Overlays;
        int index=Array.FindIndex(layers,o=>o.Id==layerId);
        if(index<0&&layers.Length>0)index=0;
        layerId=index<0?Guid.Empty:layers[index].Id;
        listingLayers=true;
        try
        {
            LayerList.ItemsSource=layers.Select(o=>$"V{o.Track}   {TimeClip.Code(o.Start)}   "+
                (o.Hidden?"隐藏  ":o.Start>=film.Total?"片尾外  ":"")+SourceTitle(o.Shot.Source)).ToArray();
            LayerList.SelectedIndex=index;
        }
        finally{listingLayers=false;}
        AddLayerButton.IsEnabled=film.Total>0;
        EditLayerButton.IsEnabled=LayerList.IsEnabled=index>=0;
    }
    void LayerSelection(object sender,SelectionChangedEventArgs e)
    {
        if(listingLayers||!inEdit||editBusy||(uint)LayerList.SelectedIndex>=(uint)film.Project.Overlays.Length)return;
        var current=film.Project.Overlays[LayerList.SelectedIndex];layerId=current.Id;
        if(film.Total>0)SeekEdit(Math.Min(film.Total-1,current.Start));
        DrawEditLane();
    }
    void InsertLayer(EditSource source,EditCut? shot=null)
    {
        ModifyFilm(()=>layerId=film.AddLayer(source,film.Cursor,selected:shot).Id);
    }
    void ChooseLayerClick(object sender,RoutedEventArgs e)
    {
        if(!inEdit||editBusy||film.Selected is not {} cut)return;
        var menu=new MenuFlyout();
        var copy=new MenuFlyoutItem{Text="复制主轨所选片段  ·  保留运镜与变速"};
        copy.Click+=(_,_)=>InsertLayer(cut.Source,cut);menu.Items.Add(copy);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach(var source in film.Sources)
        {
            var item=new MenuFlyoutItem{Text=SourceTitle(source)+$"  ·  {source.Clip.Count} 帧"};
            item.Click+=(_,_)=>InsertLayer(source);
            menu.Items.Add(item);
        }
        menu.ShowAt(AddLayerButton);
    }
    static NumberBox LayerNumber(string title,double value,double min,double max)=>
        new(){Header=title,Minimum=min,Maximum=max,Value=value,SmallChange=1,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
    static void LayerLine(StackPanel panel,params FrameworkElement[] controls)
    {
        var line=new Grid{ColumnSpacing=10};
        foreach(var field in controls)
        {
            Grid.SetColumn(field,line.ColumnDefinitions.Count);
            line.ColumnDefinitions.Add(new());
            field.VerticalAlignment=VerticalAlignment.Bottom;
            line.Children.Add(field);
        }
        panel.Children.Add(line);
    }
    ContentDialog VideoDialog(StackPanel panel,string title,Action validate)
    {
        var error=new TextBlock{Foreground=Gold,FontSize=13,TextWrapping=TextWrapping.Wrap};
        panel.Children.Add(error);
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=title,PrimaryButtonText="应用",CloseButtonText="取消",
            Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                MaxHeight=Math.Clamp(Root.ActualHeight-225,165,615)}};
        dialog.PrimaryButtonClick+=(_,e)=>{
            try{validate();}
            catch(Exception ex){e.Cancel=true;error.Text=ex.Message;}
        };
        return dialog;
    }
    static (NumberBox Enter,NumberBox Leave) FadeFields(StackPanel panel,EditCut shot)
    {
        var a=LayerNumber("淡入 · 帧",shot.Fade?.In??0,0,1800);
        var b=LayerNumber("淡出 · 帧",shot.Fade?.Out??0,0,1800);
        LayerLine(panel,a,b);
        panel.Children.Add(new TextBlock{Text=$"片段共 {shot.Count} 帧。淡入与淡出合计应少于片长，设为 0 可关闭。"+
            (shot.Fade is {} f&&f.Span!=shot.Count?"  保持原数值会沿用拆分前的渐变范围。":""),
            TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12});
        return(a,b);
    }
    static EditCut ReadFade(EditCut source,EditCut shot,NumberBox enter,NumberBox leave)
    {
        int a=Units(enter),b=Units(leave);
        return a==(source.Fade?.In??0)&&b==(source.Fade?.Out??0)?shot:shot.SetFade(a,b);
    }
    async void EditFadeClick(object sender,RoutedEventArgs e)
    {
        if(!inEdit||editBusy||film.Selected is not {} shot||commandOpen||projectCommand||closePrompt)return;
        StopEditPlayback();commandOpen=true;
        var project=film.Project;
        int index=film.Index;
        try
        {
            var panel=new StackPanel{Spacing=10};
            var (enter,leave)=FadeFields(panel,shot);
            var dialog=VideoDialog(panel,"主视频  ·  淡入与淡出",()=>ReadFade(shot,shot,enter,leave));
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed)return;
            if(!inEdit||editBusy||!ReferenceEquals(film.Project,project)||film.Index!=index)
            {EditMessage("主轨已改变，请重新选择片段");return;}
            if(ReadFade(shot,shot,enter,leave)!=shot)ModifyFilm(()=>film.SetFade(Units(enter),Units(leave)));
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
        finally{commandOpen=false;}
    }
    ContentDialog LayerDialog(VideoLayer item,out Func<VideoLayer> read)
    {
        var shot=item.Shot;
        var panel=new StackPanel{Spacing=8};
        var lane=new ComboBox{Header="视频轨道",HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=new[]{"V2","V3","V4"},SelectedIndex=item.Track-2};
        var start=LayerNumber("成片起始帧",item.Start+1,1,Math.Max(item.Start+1,film.Total));
        LayerLine(panel,lane,start);
        var first=LayerNumber("片段入点 · 帧",1,1-shot.LeftRoom,shot.Count);
        var last=LayerNumber("片段出点 · 帧",shot.Count,1,shot.Count+shot.RightRoom);
        LayerLine(panel,first,last);
        panel.Children.Add(new TextBlock{Text=$"源帧 {shot.Interval}  ·  {shot.Playback}。入出点相对当前片段，负数或零可向前延展。超出主轨的部分保留，导出时不显示。",
            TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12});
        var x=LayerNumber("中心 X %",item.Place.X*100,0,100);
        var y=LayerNumber("中心 Y %",item.Place.Y*100,0,100);
        var scale=LayerNumber("缩放 %",item.Place.Scale*100,5,400);
        var opacity=LayerNumber("不透明度 %",item.Place.Opacity*100,0,100);
        LayerLine(panel,x,y);LayerLine(panel,scale,opacity);
        var hidden=new CheckBox{Content="隐藏此片段",IsChecked=item.Hidden};
        panel.Children.Add(hidden);
        var (enter,leave)=FadeFields(panel,shot);
        double Percent(NumberBox box,double initial)
        {
            if(!double.IsFinite(box.Value))throw new InvalidDataException("请输入有效的百分比");
            return box.Value==initial*100?initial:box.Value/100;
        }
        VideoLayer Read()
        {
            var selected=shot.Window(Units(first)-1,Units(last));
            return item with{Track=lane.SelectedIndex+2,Start=Units(start)-1,Hidden=hidden.IsChecked==true,
                Shot=ReadFade(shot,selected,enter,leave),Place=new(Percent(x,item.Place.X),Percent(y,item.Place.Y),Percent(scale,item.Place.Scale),Percent(opacity,item.Place.Opacity))};
        }
        read=Read;
        var dialog=VideoDialog(panel,"画中画  ·  位置与时间",()=>{
            var next=Read();
            _=film.Project with{Overlays=film.Project.Overlays.Select(o=>o.Id==item.Id?next:o).ToArray()};
        });
        dialog.SecondaryButtonText="移除片段";
        return dialog;
    }
    async void ChangeLayerClick(object sender,RoutedEventArgs e)
    {
        if(!inEdit||editBusy||ActiveLayer is not {} item||commandOpen||projectCommand||closePrompt)return;
        StopEditPlayback();commandOpen=true;
        var project=film.Project;
        try
        {
            var dialog=LayerDialog(item,out var read);
            var answer=await dialog.ShowAsync();
            if(closed||answer==ContentDialogResult.None)return;
            if(!inEdit||editBusy||!ReferenceEquals(project,film.Project)){EditMessage("时间线已改变，请重新选择叠加画面");return;}
            var revised=answer==ContentDialogResult.Primary?read():null;
            ModifyFilm(()=>{
                film.EditLayer(item,revised);
                if(revised!=null&&film.Total>0&&!revised.Active(film.Cursor))film.Seek(revised.Start);
            });
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
        finally{commandOpen=false;}
    }
}
