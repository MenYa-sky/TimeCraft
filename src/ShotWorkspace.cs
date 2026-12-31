using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async void ShowShotMotion(object sender,RoutedEventArgs args)
    {
        if(!inEdit||film.Selected is not {} cut||editBusy||commandOpen||projectCommand||closePrompt)return;
        StopEditPlayback();commandOpen=true;
        var project=film.Project;
        int index=film.Index;
        try
        {
            var reference=await editProxy.Read(cut.Source,film.Position.Frame,CancellationToken.None);
            if(closed||!inEdit||film.Project!=project||film.Index!=index)return;
            var panel=ShotDialog(cut,reference,out var get);
            var answer=await panel.ShowAsync();
            if(closed||answer!=ContentDialogResult.Primary)return;
            if(!inEdit||editBusy||film.Project!=project||film.Index!=index)
            {EditMessage("剪辑已改变，请重新选择片段");return;}
            ModifyFilm(()=>film.Retime(get()));
        }
        catch(Exception ex){if(!closed)EditMessage("运镜未应用  ·  "+ex.Message);}
        finally{commandOpen=false;}
    }

    ContentDialog ShotDialog(EditCut cut,Frame reference,out Func<ShotMotion> read)
    {
        var initial=cut.Editable.Camera;
        var panel=new StackPanel{Spacing=9};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="变速与运镜",PrimaryButtonText="应用",CloseButtonText="取消",
            Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=Math.Clamp(Root.ActualHeight-216,180,620)}};
        NumberBox Number(string label,double value,double min,double max,double step)=>new(){
            Header=label,Value=value,Minimum=min,Maximum=max,SmallChange=step,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact
        };
        Grid Line(params FrameworkElement[] elements)
        {
            var grid=new Grid{ColumnSpacing=8};
            foreach(var item in elements)
            {
                Grid.SetColumn(item,grid.ColumnDefinitions.Count);grid.ColumnDefinitions.Add(new());
                item.VerticalAlignment=VerticalAlignment.Bottom;grid.Children.Add(item);
            }
            panel.Children.Add(grid);return grid;
        }
        var speed=Number("速度 %",initial.Speed,25,800,5);
        var reverse=new CheckBox{Content="倒放",IsChecked=initial.Reverse};
        var smooth=new CheckBox{Content="缓入缓出",IsChecked=initial.Smooth};
        Line(speed,reverse,smooth);
        var stats=new TextBlock{Foreground=Gold,TextWrapping=TextWrapping.Wrap,FontSize=13};
        panel.Children.Add(stats);
        int width=(int)Math.Min(382,Math.Max(244,Root.ActualWidth-134));
        double scale=Math.Min(width/(double)reference.Width,220d/reference.Height);
        double w=scale*reference.Width,h=scale*reference.Height;
        var surface=new Canvas{HorizontalAlignment=HorizontalAlignment.Center,Width=w,Height=h,Background=Brush(13,15,17)};
        surface.Children.Add(new Image{Source=reference.ToImage(),Stretch=Stretch.Fill,Width=w,Height=h});
        var a=new Border{BorderBrush=Gold,BorderThickness=new Thickness(2)};
        var b=new Border{BorderBrush=Brush(90,215,206),BorderThickness=new Thickness(2)};
        surface.Children.Add(a);surface.Children.Add(b);
        panel.Children.Add(surface);
        panel.Children.Add(new TextBlock{Text="金色为起点，青色为终点。选择端点后可点击画面定位中心。",Foreground=Muted,FontSize=12,TextWrapping=TextWrapping.Wrap,MaxWidth=408});
        var z0=Number("起点倍率",initial.Zoom0,1,8,.1);
        var x0=Number("中心 X %",initial.X0*100,0,100,1);
        var y0=Number("中心 Y %",initial.Y0*100,0,100,1);
        var z1=Number("终点倍率",initial.Zoom1,1,8,.1);
        var x1=Number("中心 X %",initial.X1*100,0,100,1);
        var y1=Number("中心 Y %",initial.Y1*100,0,100,1);
        var start=new Button{Content="定位起点",HorizontalAlignment=HorizontalAlignment.Stretch};
        var end=new Button{Content="定位终点",HorizontalAlignment=HorizontalAlignment.Stretch};
        var reset=new Button{Content="恢复默认",HorizontalAlignment=HorizontalAlignment.Stretch};
        Line(start,end,reset);Line(z0,x0,y0);Line(z1,x1,y1);
        var boxes=new[]{speed,z0,x0,y0,z1,x1,y1};
        static double Ratio(NumberBox box,double original)=>box.Value==original*100?original:box.Value/100;
        ShotMotion Draft()=>new((int)speed.Value,reverse.IsChecked==true,z0.Value,z1.Value,
            Ratio(x0,initial.X0),Ratio(y0,initial.Y0),Ratio(x1,initial.X1),Ratio(y1,initial.Y1),smooth.IsChecked==true);
        void Draw(Border border,double zoom,double x,double y)
        {
            border.Width=w/zoom;border.Height=h/zoom;
            Canvas.SetLeft(border,Math.Clamp(w*x-border.Width/2,0,Math.Max(0,w-border.Width)));
            Canvas.SetTop(border,Math.Clamp(h*y-border.Height/2,0,Math.Max(0,h-border.Height)));
        }
        bool targetEnd=true;
        void Target(bool last)
        {
            targetEnd=last;Highlight(start,!last);Highlight(end,last);
            Canvas.SetZIndex(a,last?0:1);Canvas.SetZIndex(b,last?1:0);
        }
        void Update()
        {
            var draft=Draft();
            bool valid=draft.Valid&&speed.Value==draft.Speed;
            dialog.IsPrimaryButtonEnabled=valid;
            if(!valid){stats.Text="速度须为 25–800 的整数，倍率为 1–8。";return;}
            var result=cut.Retime(draft);
            stats.Text=$"源帧 {result.Interval}    ·    {result.Count} 帧    ·    {result.Count/30d:F2} 秒";
            Draw(a,draft.Zoom0,draft.X0,draft.Y0);Draw(b,draft.Zoom1,draft.X1,draft.Y1);
        }
        start.Click+=(_,_)=>Target(false);end.Click+=(_,_)=>Target(true);
        surface.Tapped+=(_,e)=>{
            var p=e.GetPosition(surface);
            (targetEnd?x1:x0).Value=Math.Clamp(Math.Round(p.X/w*100,2),0,100);
            (targetEnd?y1:y0).Value=Math.Clamp(Math.Round(p.Y/h*100,2),0,100);
        };
        foreach(var box in boxes)box.ValueChanged+=(_,_)=>Update();
        reverse.Checked+=(_,_)=>Update();reverse.Unchecked+=(_,_)=>Update();
        reset.Click+=(_,_)=>{
            speed.Value=100;smooth.IsChecked=true;reverse.IsChecked=false;
            z0.Value=z1.Value=1;x0.Value=y0.Value=x1.Value=y1.Value=50;Update();
        };
        panel.Children.Add(new TextBlock{Text="慢放重复原帧，快放抽帧。字幕、配乐和其他视频轨保留原时间。",Foreground=Muted,FontSize=12,TextWrapping=TextWrapping.Wrap,MaxWidth=408});
        Target(true);Update();read=Draft;
        return dialog;
    }
}
