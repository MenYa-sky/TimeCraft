using System.Diagnostics;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static string StudioTone(int hz)
    {
        string path=Path.Combine(App.Results,$"测试音轨 {hz} {Guid.NewGuid():N}.wav");
        using var w=new BinaryWriter(new FileStream(path,FileMode.CreateNew,FileAccess.Write));
        const int rate=48000,n=rate*5;
        w.Write("RIFF"u8);w.Write(n*2+36);w.Write("WAVEfmt "u8);
        w.Write(16);w.Write((short)1);w.Write((short)1);w.Write(rate);w.Write(rate*2);
        w.Write((short)2);w.Write((short)16);w.Write("data"u8);w.Write(n*2);
        for(int i=0;i<n;i++)w.Write((short)(8500*Math.Sin(2*Math.PI*hz*i/rate)));
        return path;
    }
    static void CheckPixels(Action<bool,string> check)
    {
        var caption=new Subtitle(0,2,"星空 · 测试 & 100%",96,0);
        foreach(bool ten in new[]{false,true})
        {
            var settings=new VideoSettings(ten,true);
            var a=new byte[settings.FrameBytes];var b=new byte[a.Length];
            void Fill(byte[] image,byte y)
            {
                if(ten)System.Runtime.InteropServices.MemoryMarshal.Cast<byte,ushort>(image.AsSpan()).Fill((ushort)(y*4));
                else Array.Fill(image,y);
            }
            int Y(int i)=>ten?BitConverter.ToUInt16(a,i*2)/4:a[i];
            Fill(a,200);Fill(b,40);
            EditPixels.Output(a,b,BlendKind.Dissolve,.5,null,settings);
            check(Y(0)==120&&Y(3839)==120,"dissolve "+settings.Label);
            Fill(a,200);
            EditPixels.Output(a,b,BlendKind.Wipe,.5,null,settings);
            check(Y(0)==200&&Y(3839)==40,"wipe "+settings.Label);
            EditPixels.Output(a,b,BlendKind.Black,.5,caption,settings);
            bool ink=false;
            for(int i=3840*1400;i<3840*2160;i+=3)if(Y(i)>200){ink=true;break;}
            check(Y(0)==16&&ink,"caption over black "+settings.Label);
        }
    }
    static async Task CheckStudioAudio(string movie,Action<bool,string> check)
    {
        var start=new ProcessStartInfo(VideoExport.Encoder){CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardError=true,RedirectStandardOutput=true};
        foreach(var arg in new[]{"-v","error","-nostdin","-i",movie,"-map","0:a:0","-ac","1","-ar","48000","-f","f32le","pipe:1"})
            start.ArgumentList.Add(arg);
        using var group=new RenderGroup();
        using var process=Process.Start(start)!;
        try{group.Attach(process);}catch{process.Kill(true);throw;}
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var registration=timeout.Token.Register(group.Dispose);
        var error=process.StandardError.ReadToEndAsync();
        using var buffer=new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer);
        await process.WaitForExitAsync();
        string details=await error;
        int n=(int)buffer.Length/4;
        check(process.ExitCode==0&&n>=7*1600&&n<7*1600+1024,"AAC length "+n+" samples "+details);
        var samples=new float[n];
        Buffer.BlockCopy(buffer.GetBuffer(),0,samples,0,4*n);
        double Power(int frame,int hz)
        {
            double x=0,y=0;
            for(int j=0;j<1600;j++)
            {
                double phase=2*Math.PI*hz*j/48000;
                x+=samples[frame*1600+j]*Math.Cos(phase);y+=samples[frame*1600+j]*Math.Sin(phase);
            }
            return Math.Sqrt(x*x+y*y)/800;
        }
        check(Power(6,600)>.08&&Power(6,600)>Power(0,600)*5&&
            Enumerable.Range(0,4).All(i=>Power(i+1,600)>Power(i,600)),"A1 gain ramp across both transitions");
        check(Enumerable.Range(2,4).All(i=>Power(i,1200)>.05)&&new[]{0,1,6}.All(i=>Power(i,1200)<.015),
            "A2 starts and stops on intended frames");
    }
    async Task CheckStudio(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Edit);
        await Task.Run(()=>CheckPixels(check));
        await OpenEditProject(args[0]);await editSeekTask;await editThumbTask;
        check(film.Total==6&&film.Project.Music.Length==0&&film.Project.Captions.Length==0&&
            film.Cuts.All(c=>c.Overlap==0),"V1 project "+EditNotice.Text);
        for(int i=0;i<3;i++){film.Seek(film.Offsets[i]);film.Trim(0,3);}
        film.SetOptions(new(!args.Contains("--h264"),true));
        film.Seek(3);RefreshEdit();
        BlendList.SelectedIndex=1;BlendFrames.Value=1;ApplyBlend(BlendApply,new RoutedEventArgs());
        SeekEdit(film.Offsets[2]);BlendList.SelectedIndex=3;BlendFrames.Value=1;ApplyBlend(BlendApply,new RoutedEventArgs());
        check(film.Offsets.SequenceEqual(new[]{0,2,4,7})&&film.Locate(2).Index==1,"overlap offsets");
        bool invalid=false;
        try{film.SetTransition(BlendKind.Black,2);}catch(InvalidOperationException){invalid=true;}
        check(invalid&&film.Total==7,"no triple overlap");
        film.History(true);check(film.Total==8,"undo transition");film.History(false);
        film.Move(1,0);check(film.Cuts[0].Overlap==0,"move removes leading overlap");film.History(true);
        film.Seek(0);RefreshEdit();await editSeekTask;
        var tone1=StudioTone(600);var tone2=StudioTone(1200);
        check(await AddSound(tone1)&&CurrentMusic?.Length==150,"import 600 Hz "+EditNotice.Text);
        film.Seek(2);
        check(await AddSound(tone2)&&CurrentMusic?.Start==2,"import 1200 Hz at frame 3 "+EditNotice.Text);
        var music=film.Project.Music;
        film.SetMusic([music[0] with{Keys=[new(0,0),new(5,1)]},music[1] with{Offset=5,Length=4,Gain=.65}]);
        check(Math.Abs(SoundMix.Level(film.Project.Music[0],2)-.4)<1e-6,"volume interpolation");
        var savedMusic=film.Project.Music;
        film.SetMusic([savedMusic[0] with{Size=2}]);
        bool changed=false;
        try{await Task.Run(()=>SoundMix.AddInputs(new ProcessStartInfo(VideoExport.Encoder),film.Project.Music,7));}
        catch(IOException){changed=true;}
        check(changed,"changed soundtrack rejected");film.History(true);
        var title=new Subtitle(1,4,"从黄昏到星空",112,0);
        ShowStudio(2);SelectTitle(-1);
        TitleIn.Value=2;TitleOut.Value=4;TitleSize.Value=112;TitleText.Text=title.Text;
        TitleAction(ApplyTitle,new RoutedEventArgs());
        invalid=false;
        try{film.SetCaptions([title,title]);}catch(InvalidDataException){invalid=true;}
        check(invalid&&film.Project.Captions.Length==1,"overlap title protection");
        film.Seek(2);trackIndex=0;titleIndex=0;studioPage=2;RefreshEdit();
        await editSeekTask;await editThumbTask;
        check(editFrame?.Width==1280&&editFrame.Height==720,"caption and dissolve rendered "+EditNotice.Text);
        var copy=editFrame!.Bgra;
        var before=Directory.GetFiles(App.Results,"*.tcedit");
        check(await SaveEdit(App.Results),"save V2 "+EditNotice.Text);
        string path=Directory.GetFiles(App.Results,"*.tcedit").Except(before).Single();
        film.Reset();RefreshEdit();await OpenEditProject(path);
        check(film.Total==7&&film.Project.Music.Length==2&&film.Project.Music[0].Keys.Length==2&&
            film.Project.Captions.Single()==title&&!film.Dirty,"roundtrip V2 "+EditNotice.Text);
        SeekEdit(2);await editSeekTask;await editThumbTask;
        EditPageClick(TitlePage,new RoutedEventArgs());
        SelectTitle(0);await Task.Delay(140);
        check(editFrame!.Bgra.SequenceEqual(copy),"identical reloaded composite");
        await Snapshot("studio.png");
        ShowStudio(1);await Task.Delay(180);await Snapshot("music.png");
        check(KeyGain.Value==40&&TitleText.Text==title.Text,"inspector reflects time and title");
        KeyGain.Value=80;
        MusicAction(new Microsoft.UI.Xaml.Controls.Button{Tag="key"},new RoutedEventArgs());
        check(film.Project.Music[0].Keys.Length==3&&SoundMix.Level(film.Project.Music[0],2)==.8,"write key at playhead");
        MusicAction(RemoveKey,new RoutedEventArgs());
        check(film.Project.Music[0].Keys.Length==2&&KeyGain.Value==40,"remove key restores interpolation");
        await editSeekTask;await editThumbTask;
        log.WriteLine(path);
        if(!args.Contains("--export"))return;
        var files=Directory.GetFiles(App.Results);
        var clock=Stopwatch.StartNew();
        var backend=args.Contains("--nvenc")?VideoBackend.Nvidia:VideoBackend.Software;
        var videoOptions=film.Project.Options;
        EditDevice.SelectedIndex=backend==VideoBackend.Nvidia?1:0;
        check(EditDevice.IsEnabled&&film.Project.Options==videoOptions&&videoOptions.Hevc==!args.Contains("--h264")&&
            (backend!=VideoBackend.Nvidia||EditDeviceHint.Text==VideoExport.NvidiaHint(videoOptions.Hevc)),
            "编码设备独立于剪辑格式 "+VideoExport.Description(film.Project.Options,backend));
        var movie=await ExportEdit(App.Results,backend);
        check(movie!=null&&Directory.GetFiles(App.Results).Except(files).SequenceEqual(new[]{movie}),
            "single 4K MP4 "+EditNotice.Text);
        log.WriteLine($"export {clock.ElapsedMilliseconds} ms");
        await CheckStudioAudio(movie!,check);
        await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
    }
}
