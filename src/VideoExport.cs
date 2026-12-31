using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TimeCraft;

// Per-export device choice, independent of the saved project and CRF preset.
internal enum VideoBackend { Software, Nvidia }

internal sealed partial record VideoSettings(bool Hevc,bool Fill,int Crf=16,int Effort=0)
{
    public string Codec=>Hevc?"libx265":"libx264";
    public int Depth=>Hevc?10:8;
    public string PixelFormat=>Hevc?"yuv420p10le":"yuv420p";
    public int FrameBytes=>3840*2160*3/2*(Hevc?2:1);
    public string Label=>Hevc?"HEVC 10 位":"H.264 8 位";
}

internal sealed class VideoExport
{
    // Do not search the selected photo directory or the current working directory.
    internal static string Encoder
    {
        get
        {
            string path=Path.Combine(AppContext.BaseDirectory,"tools","ffmpeg.exe");
            if(!File.Exists(path))throw new IOException("未找到视频编码器，请将支持 libx264 和 libx265 的 ffmpeg.exe 放入 app\\tools。");
            return path;
        }
    }
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_video_v12([In]byte[] rgb,nuint bytes,nuint width,nuint height,int fill,int depth,
        [Out]byte[] yuv,nuint length);

    internal static void ConvertFrame(MasterImage src,VideoSettings options,byte[] yuv)
    {
        if(tc_video_v12(src.Rgb16,(nuint)src.Rgb16.Length,(nuint)src.Width,(nuint)src.Height,
            options.Fill?1:0,options.Depth,yuv,(nuint)yuv.Length)!=1)
            throw new IOException("4K 缩放或色彩转换失败，原片尺寸或像素格式异常");
    }

    // On the acceptance GPU, unconstrained CQ 4..12 produced identical
    // Main 10 streams and erased more low-contrast peaks than fixed QP.
    const string HevcQp="14",H264Cq="12";
    static string NvidiaQuality(bool hevc)=>hevc?"QP "+HevcQp:"CQ "+H264Cq;
    internal static string NvidiaHint(bool hevc)=>
        $"NVENC 使用 {NvidiaQuality(hevc)} 高画质档，文件可能较大。沿用格式和取景，保留软件 CRF 与速度设置。设备选择不写入工程。";
    internal static string Description(VideoSettings settings,VideoBackend backend)=>backend switch{
        VideoBackend.Software=>settings.Summary,
        VideoBackend.Nvidia=>$"{settings.Label}  ·  NVIDIA NVENC  ·  {NvidiaQuality(settings.Hevc)}",
        _=>throw new InvalidDataException("无效编码设备")
    };
    static void VideoArguments(ProcessStartInfo start,VideoSettings options,VideoBackend backend)
    {
        void Add(params string[] args){foreach(var s in args)start.ArgumentList.Add(s);}
        Add("-vf","setsar=1,setparams=range=limited:color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-fps_mode","passthrough","-color_range","tv","-color_primaries","bt709","-color_trc","bt709",
            "-colorspace","bt709","-chroma_sample_location","center","-g","60");
        if(backend==VideoBackend.Nvidia)
        {
            // The CPU compositor supplies the same planar 4:2:0 samples.
            // Repack planes only. NVENC omits chroma_loc_info in its VUI
            // even with -chroma_sample_location, so also set it in the SPS.
            string type=options.Hevc?"hevc":"h264";
            Add("-pix_fmt",options.Hevc?"p010le":"nv12","-c:v",type+"_nvenc",
                "-profile:v",options.Hevc?"main10":"high","-preset","p6","-tune","hq",
                "-rc",options.Hevc?"constqp":"vbr",options.Hevc?"-qp":"-cq",options.Hevc?HevcQp:H264Cq,
                "-b:v","0","-rc-lookahead","8",
                "-bsf:v",type+"_metadata=chroma_sample_loc_type=1","-tag:v",options.Hevc?"hvc1":"avc1");
            return;
        }
        if(backend!=VideoBackend.Software)throw new InvalidDataException("无效编码设备");
        Add("-pix_fmt",options.PixelFormat,"-c:v",options.Codec,"-threads","4","-preset",options.EncoderPreset,
            "-crf",options.Crf.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if(options.Hevc)Add("-tag:v","hvc1","-x265-params","pools=4:frame-threads=2:rc-lookahead=8:log-level=error:chromaloc=1");
        else Add("-profile:v","high","-x264-params","rc-lookahead=8:chromaloc=1");
    }
    static async Task CheckEncoder(VideoSettings options,VideoBackend backend,CancellationToken ct)
    {
        // A different local build can lack one of the codecs or 10-bit input.
        var start=new ProcessStartInfo(Encoder){
            WorkingDirectory=AppContext.BaseDirectory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        start.Environment.Remove("FFREPORT");
        start.ArgumentList.Add("-hide_banner");
        if(backend==VideoBackend.Nvidia)
        {
            // A compiled-in encoder can still be unavailable on this PC.
            // Exercise the driver and the same pixel formats before reading RAWs.
            foreach(string s in new[]{"-nostdin","-v","error","-f","lavfi","-i",
                "color=s=3840x2160:r=30,format="+options.PixelFormat,"-frames:v","3"})
                start.ArgumentList.Add(s);
            VideoArguments(start,options,backend);
            foreach(string s in new[]{"-f","null","-"})start.ArgumentList.Add(s);
        }
        else
        {
            start.ArgumentList.Add("-h");
            start.ArgumentList.Add("encoder="+options.Codec);
        }
        using var group=new RenderGroup();
        using var probe=Process.Start(start)??throw new IOException("无法检查视频编码器");
        try{group.Attach(probe);}catch{probe.Kill(true);throw;}
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var stop=timeout.Token.Register(group.Dispose);
        var info=probe.StandardOutput.ReadToEndAsync();
        var errors=probe.StandardError.ReadToEndAsync();
        await probe.WaitForExitAsync();
        string details=await info+"\n"+await errors;
        ct.ThrowIfCancellationRequested();
        if(timeout.IsCancellationRequested)throw new TimeoutException("检查视频编码器超时");
        if(backend==VideoBackend.Nvidia)
        {
            if(probe.ExitCode!=0)throw new IOException($"NVIDIA 无法编码 {options.Label}，请改选软件编码或检查驱动。"+
                details.Trim()[..Math.Min(260,details.Trim().Length)]);
            return;
        }
        if(probe.ExitCode!=0||!details.Contains("Encoder "+options.Codec+" ")||
            !details.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Contains(options.PixelFormat))
            throw new IOException($"本机 FFmpeg 不支持 {options.Label}，请换用其他编码或检查 app\\tools 下的版本");
    }

    internal static void AacOutput(ProcessStartInfo start)
    {
        foreach(string part in new[]{"-map","[mix]","-c:a","aac","-ar","48000","-ac","2","-channel_layout:a","stereo","-b:a","256k","-map_metadata","-1"})
            start.ArgumentList.Add(part);
    }

    internal static ProcessStartInfo Command(VideoSettings options,string temp,MusicTrack[] music,int total,CancellationToken ct,VideoBackend backend)
    {
        var start=new ProcessStartInfo(Encoder){
            WorkingDirectory=AppContext.BaseDirectory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardErrorEncoding=Encoding.UTF8
        };
        start.Environment.Remove("FFREPORT");
        void Add(params string[] args){foreach(var s in args)start.ArgumentList.Add(s);}
        // Raw frames already carry the BT.709 transfer, limited-range matrix
        // and centered 4:2:0 samples. No further scaling or color transform.
        Add("-hide_banner","-nostdin","-n","-nostats","-loglevel","error","-xerror","-progress","pipe:1",
            "-f","rawvideo","-pixel_format",options.PixelFormat,"-video_size","3840x2160","-framerate","30",
            "-i","pipe:0");
        bool sound=SoundMix.AddInputs(start,music.Where(t=>!t.Muted&&t.Start<total).ToArray(),total,ct);
        Add("-map","0:v:0");
        if(sound)AacOutput(start);
        else Add("-an");
        VideoArguments(start,options,backend);
        Add("-movflags","+faststart+write_colr","-f","mp4",temp);
        return start;
    }

    static async Task<int> FrameCount(StreamReader progress)
    {
        int count=-1;
        while(await progress.ReadLineAsync() is string line)
        {
            if(line.StartsWith("frame=",StringComparison.Ordinal)&&int.TryParse(line.AsSpan(6),out int n))count=n;
            if(line=="progress=end")return count;
        }
        return -1;
    }
    static async Task<string> Errors(StreamReader errors)
    {
        var tail=new StringBuilder();
        while(await errors.ReadLineAsync() is string line)
        {
            tail.AppendLine(line);
            if(tail.Length>600)tail.Remove(0,tail.Length-600);
        }
        return tail.ToString().Trim();
    }

    public static async Task<string> Export(MasterRender render,VideoSettings options,string root,string? originals,
        Action<string> report,CancellationToken ct,Action<int>? encoded=null,Action<int,MasterImage>? inspect=null,VideoBackend backend=VideoBackend.Software)
    {
        ct.ThrowIfCancellationRequested();
        render.CheckOutput(root,originals);
        return await Encode([(render,originals)],render.Count,options,root,report,ct,timeline:false,backend,encoded:encoded,inspect:inspect);
    }

    internal static async Task<string> ExportTimeline(EditProject project,string root,Action<string> report,
        CancellationToken ct,Action<int>? encoded=null,Action<int,MasterImage>? inspect=null,VideoBackend backend=VideoBackend.Software,
        Action<int,ReadOnlyMemory<byte>>? inspectPlanes=null,bool cpuStack=false)
    {
        ct.ThrowIfCancellationRequested();
        var ordered=project.MainRenders();
        if(cpuStack)for(int i=0;i<ordered.Length;i++)ordered[i].Render=ordered[i].Render with{CpuStack=true};
        if(ordered.Length==0)throw new IOException("剪辑时间线为空");
        int total=EditTimeline.BuildOffsets(project.Cuts)[^1];
        var all=ordered.Concat(project.Overlays.Where(v=>v.Contributes(total))
            .Select(v=>(new MasterRender(v.Shot.Source.Clip,v.Shot.Source.Keys,v.Shot.Start,v.Shot.End),v.Shot.Source.Originals))).ToArray();
        for(int cut=0;cut<all.Length;cut++)
        {
            ct.ThrowIfCancellationRequested();
            var (render,originals)=all[cut];
            var clip=render.Clip;
            string label=$"片段 {cut+1} / {all.Length}";
            report($"正在检查{label}");
            try
            {
                if(render.Start<0||render.End>clip.Count||render.End<=render.Start||
                    render.Keys.Sequence!=clip.Id||render.Keys.ContentId!=clip.Source?.ContentId||
                    (clip.Source!=null?render.Keys.Mask==null:clip.Origin==null))
                    throw new IOException("回算范围或配方不匹配");
                render.CheckOutput(root,originals);
                clip.ValidateFiles(ct);
                if(clip.Source==null&&clip.Scale==4)
                    clip.Origin!.Bind(clip,originals!,ct);
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new IOException($"{label}：{ex.Message}",ex);
            }
        }
        return await Encode(ordered,total,project.Options,root,report,ct,timeline:true,backend,project,encoded,inspect,inspectPlanes);
    }

    static async Task<string> Encode(IReadOnlyList<(MasterRender Render,string? Originals)> cuts,int total,
        VideoSettings options,string root,Action<string> report,CancellationToken ct,bool timeline,VideoBackend backend,EditProject? project=null,Action<int>? encoded=null,Action<int,MasterImage>? inspect=null,
        Action<int,ReadOnlyMemory<byte>>? inspectPlanes=null)
    {
        options.Validate();
        report("正在检查编码器  ·  "+Description(options,backend));
        await CheckEncoder(options,backend,ct);
        ct.ThrowIfCancellationRequested();
        var first=cuts[0].Render;
        string range=timeline?$"剪辑-{total:D6}":$"{first.Start+1:D6}-{first.End:D6}";
        string name=$"TimeCraft-4K-{DateTime.Now:yyyyMMdd_HHmmss_fff}-{range}";
        string path=Path.Combine(root,name+"-"+Guid.NewGuid().ToString("N")[..8]+".mp4");
        string temp=path+"."+Guid.NewGuid().ToString("N")+".part";
        if(File.Exists(path)||File.Exists(temp))throw new IOException("输出位置有同名文件，请重新导出");
        using var encoder=new Process{StartInfo=Command(options,temp,project?.Music??[],total,ct,backend)};
        using var group=new RenderGroup();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        if(!encoder.Start())throw new IOException("无法启动视频编码器");
        try
        {
            try{group.Attach(encoder);}
            catch{encoder.Kill(true);throw;}
            using var interrupt=limit.Token.Register(group.Dispose);
            var errors=Errors(encoder.StandardError);
            var count=FrameCount(encoder.StandardOutput);
            var input=encoder.StandardInput.BaseStream;
            int written=0;
            using var rendering=CancellationTokenSource.CreateLinkedTokenSource(ct);
            void EarlyExit(object? sender,EventArgs e)
            {
                try{rendering.Cancel();}catch(ObjectDisposedException){}
            }
            encoder.Exited+=EarlyExit;
            encoder.EnableRaisingEvents=true;
            var frame=GC.AllocateUninitializedArray<byte>(options.FrameBytes);
            try
            {
                // Hold only outgoing overlap frames. Recycle buffers at the
                // next cut and apply captions once, after blending both images.
                var tail=new Queue<byte[]>();
                var reuse=new Stack<byte[]>();
                var edits=project?.Cuts;
                var layers=project?.Overlays.Length>0?new LayerRenderer(project,total,report,rendering.Token,first.CpuStack):null;
                var titles=project?.Captions??[];
                int captionIndex=0;
                for(int cut=0;cut<cuts.Count;cut++)
                {
                    var (render,originals)=cuts[cut];
                    string prefix=timeline?$"片段 {cut+1} / {cuts.Count}   ·   ":"";
                    void ReportCut(string message)=>report(prefix+message);
                    if(timeline)ReportCut("开始原片回算");
                    var incoming=edits?[cut];
                    int outgoing=edits!=null&&cut+1<edits.Length?edits[cut+1].Overlap:0;
                    int w=0,h=0;
                    int length=incoming?.Count??render.Count;
                    await render.RenderShot(incoming,originals,(local,i,image)=>{
                        if(local==0){w=image.Width;h=image.Height;}
                        if(image.Width!=w||image.Height!=h)throw new IOException("视频原片画幅不一致");
                        ct.ThrowIfCancellationRequested();
                        inspect?.Invoke(i,image);
                        if(local>=length-outgoing)
                        {
                            ReportCut($"准备转场   {tail.Count+1} / {outgoing}");
                            var buffer=reuse.TryPop(out var spare)?spare:GC.AllocateUninitializedArray<byte>(options.FrameBytes);
                            ConvertFrame(image,options,buffer);
                            if(incoming?.Fade!=null)VideoMixer.FadeOutput(buffer,incoming.OpacityAt(local),options,rendering.Token);
                            tail.Enqueue(buffer);
                            return;
                        }
                        ReportCut($"4K 转换与编码   {written+1} / {total}   ·   {options.Label}");
                        ConvertFrame(image,options,frame);
                        if(incoming?.Fade!=null)VideoMixer.FadeOutput(frame,incoming.OpacityAt(local),options,rendering.Token);
                        byte[]? previous=incoming!=null&&local<incoming.Overlap?tail.Dequeue():null;
                        while(captionIndex<titles.Length&&titles[captionIndex].End<=written)captionIndex++;
                        var caption=captionIndex<titles.Length&&titles[captionIndex].Start<=written?titles[captionIndex]:null;
                        if(previous!=null)
                        {
                            EditPixels.Output(frame,previous,incoming!.Blend,EditComposition.Progress(incoming,local),null,options,rendering.Token);
                            reuse.Push(previous);
                        }
                        layers?.Composite(frame,written);
                        var card=project?.CardAt(written,total);
                        if(card is {} cue)VideoMixer.FadeOutput(frame,cue.Light(written),options,rendering.Token);
                        EditPixels.OutputTitles(frame,card?.Title,caption,options,written,rendering.Token);
                        // A verification observer must consume the view now.
                        // Its backing array is reused for subsequent frames.
                        inspectPlanes?.Invoke(written,frame);
                        ct.ThrowIfCancellationRequested();
                        limit.CancelAfter(TimeSpan.FromMinutes(2));
                        input.Write(frame);
                        limit.CancelAfter(Timeout.InfiniteTimeSpan);
                        encoded?.Invoke(written+1);
                        written++;
                    },ReportCut,rendering.Token);
                }
                encoder.Exited-=EarlyExit;
                report($"正在封装 4K MP4   ·   {written} 帧");
                limit.CancelAfter(TimeSpan.FromMinutes(3));
                encoder.StandardInput.Close();
                await encoder.WaitForExitAsync(limit.Token);
                int produced=await count;
                if(encoder.ExitCode!=0||produced!=total||written!=total||new FileInfo(temp).Length<32)
                    throw new IOException($"视频编码未完成，输出 {Math.Max(0,produced)} / {total} 帧");
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                limit.Token.ThrowIfCancellationRequested();
                File.Move(temp,path,false);
                return path;
            }
            catch(Exception ex)
            {
                group.Dispose();
                await encoder.WaitForExitAsync();
                var detail=await errors;
                ct.ThrowIfCancellationRequested();
                if(limit.IsCancellationRequested)throw new TimeoutException("等待视频编码器超时",ex);
                if(rendering.IsCancellationRequested&&detail.Length==0&&ex is OperationCanceledException)
                    throw new IOException("视频编码器在回算时提前退出",ex);
                if(detail.Length!=0)throw new IOException("视频编码失败，检查磁盘空间与编码器。"+detail,ex);
                throw;
            }
        }
        finally
        {
            group.Dispose();
            if(!encoder.HasExited)await encoder.WaitForExitAsync();
            // Only an unpublished, unique file produced by this invocation.
            if(File.Exists(temp))File.Delete(temp);
        }
    }
}
