using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async void MasterClick(object sender,RoutedEventArgs e)
    {
        if(clip is not {} current||timeBusy||!inTime)return;
        bool video=ReferenceEquals(sender,TimeVideo);
        EndBrush();StopTimePlay();
        try
        {
            if(video)_=VideoExport.Encoder;
            NumberBox Box(string title)=>new(){Minimum=1,Maximum=current.Count,Value=frameIndex+1,
                Header=title,Width=142,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
            var first=Box("起始帧");var last=Box("结束帧");
            if(video){first.Value=1;last.Value=current.Count;}
            var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};
            row.Children.Add(first);row.Children.Add(last);
            var text=new TextBlock{TextWrapping=TextWrapping.Wrap};
            var all=new Button{Content=$"选择整段   ·   {current.Count} 帧"};
            var panel=new StackPanel{Spacing=14};
            Func<VideoSettings>? preset=null;
            var codec=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch};
            var framing=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch};
            var device=new ComboBox{Name="MasterDevice",Header="本次编码器",HorizontalAlignment=HorizontalAlignment.Stretch,
                ItemsSource=new[]{"软件编码  ·  使用预设","NVIDIA NVENC  ·  高画质"},SelectedIndex=0};
            if(video)
            {
                codec.Items.Add("HEVC  ·  10 位    /    高画质");
                codec.Items.Add("H.264  ·  8 位    /    高兼容性");
                codec.SelectedIndex=0;
                framing.Items.Add("保留完整画面  ·  空白处填黑");
                framing.Items.Add("居中裁切  ·  铺满 16∶9");
                framing.SelectedIndex=0;
                var preview=new Image{Width=304,Height=171,Stretch=Microsoft.UI.Xaml.Media.Stretch.Uniform};
                if(timeBase!=null&&timeLoaded==frameIndex)
                    preview.Source=current.Output(timeBase,keys,frameIndex).ToImage();
                framing.SelectionChanged+=(_,_)=>preview.Stretch=framing.SelectedIndex==1?
                    Microsoft.UI.Xaml.Media.Stretch.UniformToFill:Microsoft.UI.Xaml.Media.Stretch.Uniform;
                panel.Spacing=9;
                if(preview.Source!=null)panel.Children.Add(new Border{Child=preview,HorizontalAlignment=HorizontalAlignment.Center,
                    Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black)});
                preset=PresetControls(panel,codec,framing,new(true,false),device);
            }
            panel.Children.Add(row);panel.Children.Add(all);panel.Children.Add(text);
            bool link=current.Scale==4&&current.Source==null;
            string? originals=link?TimeOriginals:null;
            var cpuStack=new CheckBox{Content="仅用 CPU 回算星空堆栈",IsChecked=StackCpu.IsChecked==true};
            if(link)panel.Children.Add(cpuStack);
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=video?"导出 4K 视频  ·  MP4":"原尺寸回算  ·  16 位 TIFF",Content=video?
                new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,MaxHeight=Math.Clamp(Root.ActualHeight-220,160,700)}:panel,
                PrimaryButtonText=link&&originals==null?"选择原片目录":"选择输出目录",
                SecondaryButtonText=originals==null?"":"更换原片目录",CloseButtonText="取消"};
            void Update()
            {
                var start=first.Value;var end=last.Value;
                dialog.IsSecondaryButtonEnabled=dialog.IsPrimaryButtonEnabled=
                    start>=1&&end<=current.Count&&start<=end&&start==Math.Truncate(start)&&end==Math.Truncate(end);
                var count=(int)(end-start+1);
                var (w,h)=keys.Crop?.Size(current.Width,current.Height)??(current.Width,current.Height);
                string space=video?$"3840 × 2160   ·   30 fps   ·   {count/30.0:F2} 秒":
                    current.Source?.Raw==true?(keys.Crop==null?"按原始 NEF 尺寸显影":"原始 NEF 显影后按取景范围输出"):
                    $"{w} × {h}   ·   约 {6.0*w*h*count/1e9:F2} GB";
                text.Text=dialog.IsPrimaryButtonEnabled?$"{count} 帧   ·   {space}\n"+
                    (originals!=null?$"原始 NEF：{originals}\n":link?"请先选择原任务的 NEF 文件夹，再选择输出位置。":"请在素材文件夹之外选择输出位置。")+
                    (video?"原尺寸回算后直接编码，应用当前调色、蒙版和去闪。":"按原帧号输出，应用当前调色、蒙版和去闪。"):"请输入有效的起止帧号。";
            }
            all.Click+=(_,_)=>{first.Value=1;last.Value=current.Count;};
            first.ValueChanged+=(_,_)=>Update();last.ValueChanged+=(_,_)=>Update();Update();
            VideoSettings? options=null;
            if(preset!=null)
            {
                void ValidateSettings(ContentDialog sender,ContentDialogButtonClickEventArgs e)
                {
                    try{options=preset();}
                    catch(Exception ex){e.Cancel=true;text.Text="请核对编码参数  ·  "+ex.Message;}
                }
                dialog.PrimaryButtonClick+=ValidateSettings;dialog.SecondaryButtonClick+=ValidateSettings;
            }
            var result=await dialog.ShowAsync();
            if(result==ContentDialogResult.None||closed||clip!=current||timeBusy||!inTime)return;
            if(video&&options==null)return;
            var backend=device.SelectedIndex==1?VideoBackend.Nvidia:VideoBackend.Software;
            if(link&&(originals==null||result==ContentDialogResult.Secondary))
            {
                originals=await TimeFolder();
                if(originals==null||closed||clip!=current||timeBusy||!inTime)return;
                TimeMessage(video?"请选择 4K 视频的输出位置":"请选择原尺寸 TIFF 的输出位置");
            }
            if(await TimeFolder() is not string root||closed||clip!=current||timeBusy||!inTime)return;
            await ExportMaster(root,originals,(int)first.Value-1,(int)last.Value,options,backend,link&&cpuStack.IsChecked==true);
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
    }

    async Task<string?> ExportMaster(string root,string? originals,int first,int end,VideoSettings? video=null,
        VideoBackend backend=VideoBackend.Software,bool cpuStack=false)
    {
        EndBrush();StopTimePlay();
        var render=new MasterRender(clip!,keys.Snapshot(),first,end){CpuStack=cpuStack};
        string label=video==null?"原尺寸 TIFF":"延时 4K 视频";
        string subject=$"{render.Clip.Centers[first]} ～ {render.Clip.Centers[end-1]}  ·  {render.Count} 帧  ·  "+
            (video==null?"RGB16":VideoExport.Description(video,backend))+(cpuStack?"  ·  CPU 堆栈":"");
        var item=QueueExport(label,subject,render.Count,async(report,count,created,ct)=>
            video==null?await render.Export(root,originals,report,ct,count,created):
            await VideoExport.Export(render,video,root,originals,report,ct,count,backend:backend));
        string notice=$"已提交任务 #{item.Number}  ·  {label}，可继续编辑";
        TimeMessage(notice);
        await item.Completion;
        if(!closed&&TimeNotice.Text==notice)TimeMessage($"任务 #{item.Number}  ·  {item.Detail}");
        return item.State==JobState.Done?item.Output:null;
    }

    WorkItem QueueExport(string label,string subject,int count,
        Func<Action<string>,Action<int>,Action<string>,CancellationToken,Task<string>> export)
    {
        return jobs.Submit(label,subject,count,async item=>{
            IProgress<string> phase=new Progress<string>(s=>item.Report(s));
            IProgress<int> progress=new Progress<int>(n=>item.Report(item.Detail,n));
            string? folder=null;
            try
            {
                item.Output=await Task.Run(()=>export(phase.Report,progress.Report,p=>folder=p,item.Token),item.Token);
                item.Detail=$"已输出 {count:N0} 帧";
            }
            catch{item.Output=folder;throw;}
        });
    }
}
