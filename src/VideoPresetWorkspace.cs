using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    Func<VideoSettings> PresetControls(StackPanel panel,ComboBox codec,ComboBox framing,VideoSettings initial,ComboBox? device=null)
    {
        var list=new ComboBox{Header="4K 输出预设",HorizontalAlignment=HorizontalAlignment.Stretch,PlaceholderText="当前设置"};
        var crf=LayerNumber("恒定质量 · CRF",initial.Crf,12,28);
        var effort=new ComboBox{Header="编码速度",HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=new[]{"标准","精细","快速"},SelectedIndex=initial.Effort};
        var name=new TextBox{PlaceholderText="新预设名称",MaxLength=48};
        var save=new Button{Content="另存预设",HorizontalAlignment=HorizontalAlignment.Stretch};
        var note=new TextBlock{FontSize=12,TextWrapping=TextWrapping.Wrap,Foreground=Muted};
        VideoSettings Read()
        {
            if(codec.SelectedIndex<0||framing.SelectedIndex<0)throw new InvalidDataException("请选择编码格式与取景模式");
            return new VideoSettings(codec.SelectedIndex==0,framing.SelectedIndex==1,Units(crf),effort.SelectedIndex).Validate();
        }
        panel.Children.Add(list);
        panel.Children.Add(framing);panel.Children.Add(codec);
        if(device!=null)panel.Children.Add(device);
        LayerLine(panel,crf,effort);
        const string software="CRF 越小，细节保留越多，文件通常越大。精细模式会增加编码时间。";
        var hint=new TextBlock{Text=software,TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12};
        panel.Children.Add(hint);
        if(device!=null)
        {
            void UpdateDevice()
            {
                bool gpu=device.SelectedIndex==1;
                crf.IsEnabled=effort.IsEnabled=name.IsEnabled=save.IsEnabled=!gpu;
                hint.Text=gpu?VideoExport.NvidiaHint(codec.SelectedIndex==0):software;
            }
            device.SelectionChanged+=(_,_)=>UpdateDevice();
            codec.SelectionChanged+=(_,_)=>UpdateDevice();
            UpdateDevice();
        }
        LayerLine(panel,name,save);
        panel.Children.Add(note);
        VideoPreset[] items=[];
        bool setting=false;
        void LoadOptions()
        {
            try
            {
                items=VideoPreset.Read(out int bad);
                note.Text=bad>0?$"已跳过 {bad} 个无效预设":"";
            }
            catch(Exception ex){items=VideoPreset.BuiltIn;note.Text="使用内置预设  ·  "+ex.Message;}
            list.ItemsSource=items.Select(i=>i.Name).ToArray();
        }
        LoadOptions();
        list.SelectedIndex=Array.FindIndex(items,p=>p.Settings==initial);
        void Custom(){if(!setting)list.SelectedIndex=-1;}
        crf.ValueChanged+=(_,_)=>Custom();effort.SelectionChanged+=(_,_)=>Custom();
        codec.SelectionChanged+=(_,_)=>Custom();framing.SelectionChanged+=(_,_)=>Custom();
        list.SelectionChanged+=(_,_)=>
        {
            if(setting||(uint)list.SelectedIndex>=(uint)items.Length)return;
            var options=items[list.SelectedIndex].Settings;
            setting=true;
            try
            {
                codec.SelectedIndex=options.Hevc?0:1;framing.SelectedIndex=options.Fill?1:0;
                crf.Value=options.Crf;effort.SelectedIndex=options.Effort;
            }
            finally{setting=false;}
        };
        save.Click+=(_,_)=>
        {
            try
            {
                var saved=VideoPreset.Save(name.Text,Read());
                LoadOptions();list.SelectedIndex=Array.FindIndex(items,i=>i.Id==saved.Id);
                name.Text="";note.Text="已保存到本机，可在延时和剪辑中使用";
            }
            catch(Exception ex){note.Text=ex.Message;}
        };
        return Read;
    }
    ContentDialog FilmPresetDialog(VideoSettings initial,out Func<VideoSettings> read)
    {
        var panel=new StackPanel{Spacing=9};
        var codec=new ComboBox{Header="编码格式",HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=new[]{"HEVC · 10 位","H.264 · 8 位"},SelectedIndex=initial.Hevc?0:1};
        var framing=new ComboBox{Header="取景",HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=new[]{"保留完整画面 · 补黑","居中裁切 · 铺满 16∶9"},SelectedIndex=initial.Fill?1:0};
        var options=PresetControls(panel,codec,framing,initial);
        read=options;
        return VideoDialog(panel,"导出预设  ·  3840 × 2160  /  30 fps",()=>options());
    }
    async void EditPresetClick(object sender,RoutedEventArgs e)
    {
        if(!inEdit||editBusy||commandOpen||projectCommand||closePrompt)return;
        StopEditPlayback();commandOpen=true;
        var project=film.Project;
        try
        {
            var dialog=FilmPresetDialog(project.Options,out var read);
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed)return;
            if(!inEdit||editBusy||!ReferenceEquals(project,film.Project)){EditMessage("工程已改变，请重新选择导出设置");return;}
            ModifyFilm(()=>film.SetOptions(read()));
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
        finally{commandOpen=false;}
    }
}
