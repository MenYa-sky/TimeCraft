using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckVideo(string[] args,string? originals,StreamWriter log,Action<bool,string> check)
    {
        var source=clip!;
        var settings=new VideoSettings(!args.Contains("--h264"),args.Contains("--fill"));
        var backend=args.Contains("--nvenc")?VideoBackend.Nvidia:VideoBackend.Software;
        int first=args.Contains("--trim")?1:0,end=source.Count-first;
        check(TimeVideo.IsEnabled&&first<end,"4K export enabled for selected frames");
        await Snapshot($"video-{(source.Source==null?"stack":source.Source.Raw?"nef":"tiff")}.png");
        if(args.Contains("--dialog"))
        {
            MasterClick(TimeVideo,new RoutedEventArgs());
            await Task.Delay(600);
            static ContentDialog? Find(DependencyObject node)
            {
                if(node is ContentDialog dialog)return dialog;
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
                    if(Find(VisualTreeHelper.GetChild(node,i)) is {} child)return child;
                return null;
            }
            var open=VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Select(p=>Find(p.Child)).FirstOrDefault(d=>d!=null);
            check(open?.Content is ScrollViewer{Content:StackPanel}&&open.IsPrimaryButtonEnabled,"4K dialog opens "+TimeNotice.Text);
            var panel=(StackPanel)((ScrollViewer)open!.Content).Content;
            var device=panel.Children.OfType<ComboBox>().Single(x=>x.Name=="MasterDevice");
            check(device.SelectedIndex==0,"software default for existing presets");
            device.SelectedIndex=backend==VideoBackend.Nvidia?1:0;
            if(backend==VideoBackend.Nvidia)
            {
                var codec=panel.Children.OfType<ComboBox>().Single(x=>x.Items.Count==2&&
                    x.Items[0]?.ToString()?.StartsWith("HEVC",StringComparison.Ordinal)==true);
                bool Active(bool hevc)=>panel.Children.OfType<TextBlock>().Any(t=>t.Text==VideoExport.NvidiaHint(hevc));
                check(Active(true),"HEVC NVENC quality hint");
                codec.SelectedIndex=1;
                check(Active(false),"H.264 NVENC quality hint");
                codec.SelectedIndex=settings.Hevc?0:1;
                device.SelectedIndex=0;
                check(!Active(true)&&!Active(false),"software mode restores the preset controls");
                device.SelectedIndex=1;
                check(Active(settings.Hevc),"active encoder follows the selected codec");
            }
            var boxes=panel.Children.OfType<StackPanel>().SelectMany(s=>s.Children.OfType<NumberBox>())
                .Where(b=>b.Header is "起始帧" or "结束帧").ToArray();
            check(boxes[0].Value==1&&boxes[1].Value==source.Count,"default full sequence");
            boxes[0].Value=1.5;
            check(!open.IsPrimaryButtonEnabled,"reject fractional frame");
            boxes[0].Value=1;
            await Snapshot("video-dialog.png",panel);
            open.Hide();
            await Task.Delay(350);
        }
        string root=App.Results;
        var render=new MasterRender(source,keys.Snapshot(),first,end);
        bool blocked=false;
        try{render.CheckOutput(source.Folder,originals);}catch(IOException){blocked=true;}
        check(blocked,"protect input directory");
        if(source.Source==null&&source.Scale==4)
        {
            bool missing=false;
            try{render.CheckOutput(root,null);}catch(IOException){missing=true;}
            check(missing,"cannot encode JPEG in place of raw stack");
        }
        var before=Directory.GetFiles(root).ToHashSet();
        if(args.Contains("--cancel"))
        {
            bool stopped=false;
            using var cancel=new CancellationTokenSource();
            try
            {
                // Cancel after a real frame has crossed the pipe, before publication.
                await Task.Run(()=>VideoExport.Export(render with{End=first+1},settings,root,originals,s=>{
                    if(s.StartsWith("正在封装"))cancel.Cancel();
                },cancel.Token,backend:backend));
            }
            catch(OperationCanceledException){stopped=true;}
            check(stopped&&before.SetEquals(Directory.GetFiles(root)),"cancel closes encoder and leaves no output");
        }
        var clock=Stopwatch.StartNew();
        var movie=await ExportMaster(root,originals,first,end,settings,backend);
        check(movie!=null&&File.Exists(movie)&&!timeBusy&&TimeVideo.IsEnabled,"direct export "+TimeNotice.Text);
        log.WriteLine($"frames {first+1}..{end}, {VideoExport.Description(settings,backend)}, fill={settings.Fill}, {clock.ElapsedMilliseconds} ms");
        check(Directory.GetFiles(root).Except(before).SequenceEqual(new[]{movie}),"one MP4, no TIFF sequence or partial");
        await InspectVideo(movie!,render.Count,settings,log,check);
        source.ValidateFiles(CancellationToken.None);
    }
    static async Task InspectVideo(string movie,int count,VideoSettings settings,StreamWriter log,Action<bool,string> check)
    {
        var start=new ProcessStartInfo(VideoExport.Encoder){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
        foreach(string arg in new[]{"-nostdin","-hide_banner","-xerror","-threads","4","-i",movie!,
            "-vf","showinfo=checksum=0","-an","-f","null","-"})start.ArgumentList.Add(arg);
        using var group=new RenderGroup();
        using var decoder=Process.Start(start)!;
        try{group.Attach(decoder);}catch{decoder.Kill(true);throw;}
        using var maxTime=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var kill=maxTime.Token.Register(group.Dispose);
        string output=await decoder.StandardError.ReadToEndAsync();
        await decoder.WaitForExitAsync();
        var lines=output.Split('\n');
        var stream=lines.FirstOrDefault(s=>s.Contains("Video: "))??"";
        log.WriteLine(stream.Trim());
        check(decoder.ExitCode==0&&stream.Contains(settings.Hevc?"hevc":"h264")&&stream.Contains(settings.PixelFormat)&&
            stream.Contains("tv, bt709,")&&stream.Contains("3840x2160")&&stream.Contains("30 fps"),"UHD SDR codec, depth, range and fps");
        var frames=lines.Where(s=>s.Contains("showinfo")&&s.Contains("pts_time:")).ToArray();
        check(frames.Length==count,"all frames decode");
        check(lines.Count(s=>s.Contains("color_range:tv color_space:bt709 color_primaries:bt709 color_trc:bt709"))==count,
            "BT.709 matrix, primaries and transfer on every frame");
        for(int i=0;i<frames.Length;i++)
        {
            var m=Regex.Match(frames[i],@"pts_time:\s*([0-9.]+)");
            if(!m.Success||!double.TryParse(m.Groups[1].Value,System.Globalization.CultureInfo.InvariantCulture,out var pts)||
               Math.Abs(pts-i/30.0)>.0001)throw new IOException("时间戳不连续 "+frames[i]);
        }
        check(true,"monotonic 1/30 timestamps from zero");
        log.WriteLine(movie);
    }
}
