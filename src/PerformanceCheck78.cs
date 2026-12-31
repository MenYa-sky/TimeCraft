using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TimeCraft;

// The three stages are separate processes. The second opens the saved edit;
// the third compares actual decoded MP4 frames with normal editor playback.
public sealed partial class MainWindow
{
    static readonly string[] Marks78=["DSC_7378.NEF","DSC_7426.NEF"];
    static int[] Events78(TimeClip clip)=>Marks78.Select(name=>Array.IndexOf(clip.Centers,name)).ToArray();
    sealed class MeterProgress78(Action<int> report):IProgress<int>
    {
        public void Report(int value)=>report(value);
    }

    async Task CheckInputs78(string[] args,StreamWriter log,Action<bool,string> check)
    {
        check(args.Length==3,"提供门涯代理批次和原片目录");
        check(Environment.GetEnvironmentVariable("TIMECRAFT_SERIAL_INPUTS")!="1","默认并发核验已启用");
        await Task.Run(()=>{
            var ct=CancellationToken.None;
            var clip=TimeClip.Open(args[1],ct);
            var origin=clip.Origin!;
            check(clip.Count==1170&&origin.Inputs.Length==1200,"整段代理与原片清单");
            var root=Path.GetFullPath(args[2]);
            var clock=Stopwatch.StartNew();
            int sequence=0;
            int caller=Environment.CurrentManagedThreadId;
            var serial=origin.Bind(clip,root,ct,path=>{
                if(caller!=Environment.CurrentManagedThreadId||Path.GetFileName(path)!=origin.Inputs[sequence++].Path)
                    throw new IOException("自定义核验回调执行顺序变化");
                return StackInput.Read(path);
            });
            double original=clock.Elapsed.TotalSeconds;
            clock.Restart();
            var fresh=origin.Bind(clip,root,ct);
            double bind=clock.Elapsed.TotalSeconds;
            clock.Restart();
            fresh.Validate(ct);
            double validation=clock.Elapsed.TotalSeconds;
            clock.Restart();
            clip.ValidateFiles(ct);
            double proxies=clock.Elapsed.TotalSeconds;
            check(sequence==1200&&serial.Inputs.SequenceEqual(fresh.Inputs),"逐张回调与批量查询的路径、字节数和 UTC 修改时间完全一致");
            log.WriteLine(FormattableString.Invariant($"原片串行 {original:F3} s，绑定 {bind:F3} s，复查 {validation:F3} s，代理复查 {proxies:F3} s"));
            void Reject(Action operation,string expected,string title)
            {
                try{operation();}
                catch(IOException e) when(e.Message.Contains(expected,StringComparison.Ordinal))
                {
                    check(true,title);
                    return;
                }
                throw new InvalidDataException("未按顺序报告 "+expected);
            }
            // Change the expected identities in memory only, never the media.
            var modified=fresh.Inputs.ToArray();
            var altered=fresh with{Inputs=modified};
            modified[3]=modified[3] with{Modified=modified[3].Modified+1};
            modified[47]=modified[47] with{Size=modified[47].Size+1};
            Reject(()=>altered.Validate(ct),fresh.Source(3),"多处身份变化先报告前一张");
            modified[3]=fresh.Inputs[3];
            Reject(()=>altered.Validate(ct),fresh.Source(47),"下一轮仍逐张检查选区之外的原片");
            var nonexistent=Path.Combine(App.Results,Guid.NewGuid().ToString("N"));
            var names=Enumerable.Range(1,96).Select(i=>Path.Combine(nonexistent,$"missing_{i:D4}.NEF")).ToArray();
            names[5]=names[4];
            Reject(()=>BatchPlan.Select(names,ct),"missing_0001","缺片先于后续重复编号报告");
            // Exercise a real change between passes using just a two-byte
            // verification fixture. No camera file or user folder is written.
            string fixture=Path.Combine(App.Results,$"input-{Guid.NewGuid():N}.bin");
            using(var f=new FileStream(fixture,FileMode.CreateNew,FileAccess.Write))f.WriteByte(0);
            var isolated=fresh with{Inputs=Enumerable.Repeat(StackInput.Read(fixture),fresh.Inputs.Length).ToArray()};
            isolated.Validate(ct);
            using(var f=new FileStream(fixture,FileMode.Append,FileAccess.Write))f.WriteByte(1);
            Reject(()=>isolated.Validate(ct),Path.GetFileName(fixture),"跨轮大小变化重新读取并拒绝");
            using var stop=new CancellationTokenSource();
            int active=0,started=0;
            void Visit(int i)
            {
                Interlocked.Increment(ref active);
                try
                {
                    if(Interlocked.Increment(ref started)==3)stop.Cancel();
                }
                finally{Interlocked.Decrement(ref active);}
            }
            bool cancelled=false;
            try{BatchPlan.CheckInputs(1200,false,stop.Token,Visit);}
            catch(OperationCanceledException e) when(e.CancellationToken==stop.Token){cancelled=true;}
            check(cancelled&&active==0&&started is >=3 and <1200,"取消后收齐已开始的查询");
            int before=started;
            cancelled=false;
            try{BatchPlan.CheckInputs(1200,false,stop.Token,Visit);}
            catch(OperationCanceledException e) when(e.CancellationToken==stop.Token){cancelled=true;}
            check(cancelled&&started==before,"预取消不发起新查询");
        });
    }

    async Task CheckProxy78(string[] args,StreamWriter log,Action<bool,string> check)
    {
        check(args.Length is 4 or 5 or 6,"提供门涯原片、巡检文件、输出目录，可附加已有批次和待复测配方");
        var ct=CancellationToken.None;
        var elapsed=Stopwatch.StartNew();
        var raw=Path.GetFullPath(args[1]);
        var all=await Task.Run(()=>SurveyCheck.Originals(raw));
        var review=await Task.Run(()=>ReadGuardArchive(args[2],all,"",ct));
        var protection=SurveyProtection.Map(review,all,new(true,false,true));
        var guide=await PrepareGuide(all[15],ct);
        var plan=new BatchPlan(all,new(5,15,45,guide.Result.Ridge!,false,protection.Lines),
            guide.Preview.PixelWidth,guide.Preview.PixelHeight,4);
        check(all.Length==1200&&protection.Match==all.Length&&plan.Count==1170&&plan.Width==8280&&plan.Height==5512&&
            Marks78.All(m=>plan.Recipe.Active.Any(t=>plan.Source(t.Index)==m)),
            $"核对 {all.Length} 张 NEF，{all.Sum(i=>i.Size)} 字节，保护 {protection.Lines.Length} 条候选亮线");
        var root=Directory.CreateDirectory(Path.GetFullPath(args[3])).FullName;
        StackTiff.CheckDirectory(all[0].Path,root);
        string suffix=Guid.NewGuid().ToString("N")[..8];
        var previous=args.Length>=5?BatchJournal.Read(Path.GetFullPath(args[4])):null;
        if(previous!=null)check(previous.Adaptive&&plan.Matches(previous.Plan),"已有批次与原片清单、画幅、蒙版和窗口相符");
        string folder=Path.Combine(root,"星空序列-"+suffix);
        if(previous!=null&&File.Exists(Path.Combine(previous.Folder,"complete.json")))folder=previous.Folder;
        else
        {
            log.WriteLine($"开始堆栈 {DateTimeOffset.Now:O}  {folder}");
            var result=await Task.Run(async ()=>{
                using var worker=new Develop(all[plan.Radius].Path,plan.Color);
                return await worker.BatchAsync(plan,folder,false,p=>{
                    if(p.SkyRadius>=0&&(p.Saved%20==0||p.Saved==1||p.Saved==plan.Count||p.SkyRadius<5))
                        log.WriteLine($"堆栈 {p.Saved}/{plan.Count}  {p.Backend}  天空半径 {p.SkyRadius}  {elapsed.Elapsed.TotalSeconds:F1} s");
                    return Task.CompletedTask;
                },ct,true,previous);
            });
            log.WriteLine($"解码 {result.Decodes} 张  复用 {result.Reused} 帧  {result.Mode}  {result.Backend}  总计 {elapsed.Elapsed.TotalSeconds:F2} s");
            check(result.Decodes>=all.Length-result.Reused||result.Reused==plan.Count,"完整读取未复用的窗口");
            if(previous==null)CheckPerformance(result,plan.Count,check);
        }
        var clip=await Task.Run(()=>TimeClip.Open(folder,ct));
        var bind=await Task.Run(()=>clip.Origin!.Bind(clip,raw,ct));
        var masks=clip.Origin!.GroundMasks!;
        var events=Events78(clip);
        check(plan.Matches(BatchJournal.Read(folder).Plan)&&plan.Count==clip.Count&&
            clip.Centers.SequenceEqual(Enumerable.Range(6316,1170).Select(i=>$"DSC_{i:D4}.NEF"))&&
            clip.W==2070&&clip.H==1378&&clip.Sky==11&&clip.Land==31&&
            masks.Length==clip.Count&&masks.All(m=>(m&32768)!=0)&&events.All(i=>i>=0&&clip.MeteorProtected(i)),
            $"1170 个完整中心，天空减窗 {clip.Origin.SkyRadii.Count(i=>i<5)} 帧，地景剔除邻片 {masks.Count(m=>m!=int.MaxValue)} 帧");
        await Task.Run(async ()=>{
            for(int i=0;i<clip.Count;i++)
            {
                using var f=Landscape.Lock(clip.Files[i]);
                await clip.Origin.Identify(i,f,true,ct);
            }
        });
        check(clip.Origin.Digests.All(h=>h?.Length==64),"每帧代理按日志重新计算摘要");
        var pins=SurveyProtection.Map(review,bind.Inputs[15..^15],new(true,false,true));
        var plain=TimeKeys.Create(clip.Id);
        if(args.Length==6)
        {
            using var cancel=new CancellationTokenSource();
            int last=0;
            bool stopped=false;
            var stop=new MeterProgress78(n=>{last=n;if(n==5)cancel.Cancel();});
            try{await Task.Run(()=>LayerLight.Analyze(clip,plain,stop,cancel.Token,new(null,null,2,2),pins));}
            catch(OperationCanceledException)when(cancel.IsCancellationRequested){stopped=true;}
            check(stopped&&last==5,"取消测光后等待在途读取结束，不上报后续帧");
        }
        int steps=0;
        var progress=new MeterProgress78(n=>{
            if(++steps!=n)throw new InvalidDataException("测光进度顺序错误");
            if(n%clip.Count==0)log.WriteLine($"测光与复测 {n/clip.Count}/3");
        });
        var meter=Stopwatch.StartNew();
        var light=await Task.Run(()=>LayerLight.Analyze(clip,plain,progress,ct,new(null,null,2,2),pins));
        var layers=light.Layers!;
        check(steps==clip.Count*3&&events.All(i=>layers.Sky.Manual[i]==1&&light.LayerEv(i,true)==0)&&pins.Match==clip.Count,
            $"天地独立测光各两轮，保护天空 {pins.Sky.Length} 帧和短时光照 {pins.Pulses.Length} 帧，{meter.Elapsed.TotalSeconds:F2} s");
        string recipe=Path.Combine(root,"星空配方-"+suffix+".json");
        // Keep the previous grade IDs; only the newly computed light curves change.
        var graded=args.Length==6?TimeKeys.Read(args[5],clip).WithLight(light):NightGrade57(plain.WithLight(light),clip.Count);
        graded.Write(recipe);
        if(args.Length==6)check(File.ReadAllBytes(recipe).SequenceEqual(File.ReadAllBytes(args[5])),
            "三次测光的采样、事件、去闪补偿与原调色配方逐字节相同");
        var keys=TimeKeys.Read(recipe,clip);
        check(keys.Grades?.Length==3&&keys.Light!.Layers!.Sky.Manual.SequenceEqual(layers.Sky.Manual)&&
            keys.Light.Layers.Ground.Manual.SequenceEqual(layers.Ground.Manual),"重读天空、银河局部和山坡三条调色轨及去闪保护");
        var source=new EditSource(clip,keys,raw);
        var edit=new EditProject([source],[new(source,0,clip.Count)],new(true,true,14,1));
        string shot=await Task.Run(()=>edit.Save(root,ct));
        log.WriteLine("堆栈 "+folder);
        log.WriteLine("配方 "+recipe);
        log.WriteLine("剪辑 "+shot);
        log.WriteLine($"导入至工程保存 {elapsed.Elapsed.TotalSeconds:F2} s");
    }

    static async Task<EditProject> Open78(string file,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var project=await Task.Run(()=>EditProject.Load(file,_=>{},ct));
        check(project.Sources.Length==1&&project.Cuts.Length==1&&project.Cuts[0].Start==0&&
            project.Cuts[0].End==project.Sources[0].Clip.Count&&project.Cuts[0].Motion==null&&
            project.Options is {Hevc:true,Fill:true}&&project.Sources[0].Clip is {Scale:4,Origin:not null},
            "新进程重开同一份 4K 10 位剪辑，完整片段和原片回算信息齐全");
        var saved=File.ReadAllBytes(file);
        var packed=project.Pack(ct);
        var clip=project.Sources[0].Clip;
        if(clip.Count==135&&!saved.AsSpan().SequenceEqual(packed))
        {
            // The early V77 acceptance edit predates the optional stack file times.
            var old=JsonNode.Parse(saved)!;
            var entry=old["Sources"]![0]!.AsObject();
            check(!entry.ContainsKey("StackTimes")&&clip.Origin!.Digests.All(h=>h?.Length==64),
                "旧版 135 帧工程缺省修改时间，逐帧摘要齐全");
            entry["StackTimes"]=JsonSerializer.SerializeToNode(clip.Files.Select(f=>f.Modified).ToArray());
            check(JsonNode.DeepEquals(old,JsonNode.Parse(packed)),"旧工程仅补全素材修改时间，保留全部原片关联、调色和剪辑内容");
        }
        else check(saved.AsSpan().SequenceEqual(packed),"新工程重开后重新打包逐字节相同");
        return project;
    }

    async Task CheckRender78(string[] args,StreamWriter log,Action<bool,string> check)
    {
        bool software=args.Contains("--software");
        bool compare=args.Contains("--compare-encoders");
        var backend=software?VideoBackend.Software:VideoBackend.Nvidia;
        bool cpuStack=args.Contains("--cpu-stack");
        args=args.Where(s=>s is not ("--software" or "--cpu-stack" or "--compare-encoders")).ToArray();
        check(args.Length is 3 or 5,"提供完整剪辑、输出目录和可选的起始帧号与长度");
        var ct=CancellationToken.None;
        var project=await Open78(args[1],check);
        var source=project.Sources[0];
        var clip=source.Clip;
        int first=args.Length==5?int.Parse(args[3])-1:0;
        int count=args.Length==5?int.Parse(args[4]):clip.Count;
        if(first<0||count<=0||first>clip.Count-count)throw new InvalidDataException("试算范围越界");
        if(compare&&count!=8)throw new InvalidDataException("编码对照仅保留 8 帧，避免整段占用内存");
        byte[][]? reference=compare?new byte[count][]:null;
        if(args.Length==3)check(clip.Count==1170&&clip.Sky==11&&clip.Land==31,"整段 1200 张原始素材回算");
        var cut=new EditCut(source,first,first+count);
        var selected=new EditProject([source],[cut],project.Options);
        var events=Events78(clip);
        var root=Directory.CreateDirectory(Path.GetFullPath(args[2])).FullName;
        new MasterRender(clip,source.Keys,first,first+count).CheckOutput(root,source.Originals);
        var suffix=Guid.NewGuid().ToString("N")[..8];
        var cache=new EditProxy();
        var results=new List<StarMatch57>();
        string csv=Path.Combine(root,"原片回算-"+suffix+".csv");
        using var table=new StreamWriter(new FileStream(csv,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(true)){AutoFlush=true};
        table.WriteLine("输出序号,原片,秒,原片宽,原片高,RGB平均绝对差,天空,地景,边界带,P95,亮度差EV,代理亮线,原片亮线,短测RGB16摘要");
        string probes=Path.Combine(root,"编码前取样-"+suffix+".bin");
        using var samples=new BinaryWriter(new FileStream(probes,FileMode.CreateNew,FileAccess.Write,FileShare.Read));
        const int step=251;
        samples.Write("TC78"u8);samples.Write(count);samples.Write(step);
        // Preserve native 10-bit luma samples, including local neighborhoods.
        // This is a verification sidecar only. The editor never writes probes.
        const int tile=192;
        (int X,int Y)[] regions=[(32,32),(1824,704),(3616,32),(144,1512),(16,1952)];
        using var spots=new BinaryWriter(new FileStream(Path.ChangeExtension(probes,".tcspot"),FileMode.CreateNew,FileAccess.Write,FileShare.Read));
        spots.Write("QC78"u8);spots.Write(count);spots.Write(tile);spots.Write(regions.Length);
        foreach(var p in regions){spots.Write(p.X);spots.Write(p.Y);}
        using var planarHash=count<=24?IncrementalHash.CreateHash(HashAlgorithmName.SHA256):null;
        int encoded=0,received=0;
        double checkedSeconds=0;
        bool Sample(int n)=>count<=24||n%60==0||n==count-1||events.Any(e=>e>=0&&Math.Abs(e-first-n)<=2);
        log.WriteLine($"{VideoExport.Description(selected.Options,backend)}  {first+1}..{first+count}  {DateTimeOffset.Now:O}");
        log.WriteLine(csv);
        log.WriteLine(probes);
        var clock=Stopwatch.StartNew();
        void Inspect(int i,MasterImage image)
        {
            var stamp=Stopwatch.GetTimestamp();
            int n=received++;
            if(n>=count||i!=first+n||image.Width!=8280||image.Height!=5512||image.Rgb16.LongLength!=6L*8280*5512)
                throw new InvalidDataException("回算顺序或原片画幅异常 "+i);
            string metrics=",,,,,,,";
            if(Sample(n))
            {
                var preview=cache.Read(source,i,ct).GetAwaiter().GetResult();
                var original=Rebin(image,preview);
                var score=Measure57(preview,original,clip.PreviewRidge(preview.Width,preview.Height));
                results.Add(score);
                string contrast=",";
                if(events.Contains(i))
                {
                    var line=EventLine77(source,i);
                    double a=GuardContrast(preview,line),b=GuardContrast(original,line);
                    contrast=FormattableString.Invariant($"{a:F5},{b:F5}");
                    check(a>1&&b>1,$"{clip.Centers[i]} 代理与回算亮线对比 {a:F3}、{b:F3} / 255");
                }
                metrics=FormattableString.Invariant($"{score.Whole:F5},{score.Sky:F5},{score.Ground:F5},{score.Edge:F5},{score.P95},{score.Ev:F6},{contrast}");
            }
            string digest=count<=24?Convert.ToHexString(SHA256.HashData(image.Rgb16)):"";
            table.WriteLine(FormattableString.Invariant($"{n+1},{clip.Centers[i]},{clock.Elapsed.TotalSeconds:F3},{image.Width},{image.Height},{metrics},{digest}"));
            checkedSeconds+=Stopwatch.GetElapsedTime(stamp).TotalSeconds;
        }
        void Planes(int n,ReadOnlyMemory<byte> data)
        {
            if(!Sample(n))return;
            var stamp=Stopwatch.GetTimestamp();
            var frame=MemoryMarshal.Cast<byte,ushort>(data.Span);
            if(frame.Length!=3840*2160*3/2)throw new InvalidDataException("4K 10 位平面尺寸异常");
            if(reference!=null)reference[n]=data.ToArray();
            planarHash?.AppendData(data.Span);
            samples.Write(n);
            for(int k=0;k<frame.Length;k+=step)samples.Write(frame[k]);
            spots.Write(n);
            foreach(var p in regions)
                for(int y=0;y<tile;y++)spots.Write(data.Span.Slice(2*((p.Y+y)*3840+p.X),2*tile));
            checkedSeconds+=Stopwatch.GetElapsedTime(stamp).TotalSeconds;
        }
        void Status(string s)
        {
            if(s.Contains("正在检查")||s.Contains("开始原片")||s.Contains("正在封装"))log.WriteLine(s);
        }
        void Written(int n)
        {
            if(n!=++encoded)throw new InvalidDataException("送编帧序异常");
            if(n%20==0||n==1||n==count)
                log.WriteLine($"送编 {n}/{count}  {clock.Elapsed.TotalSeconds:F2} s  应用工作集 {Environment.WorkingSet}");
        }
        var before=Directory.GetFiles(root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var movie=await Task.Run(()=>VideoExport.ExportTimeline(selected,root,Status,ct,Written,Inspect,backend,Planes,cpuStack));
        clock.Stop();
        samples.Flush();
        spots.Flush();
        if(planarHash!=null)log.WriteLine("完整送编平面 SHA256 "+Convert.ToHexString(planarHash.GetHashAndReset()));
        log.WriteLine(movie);
        check(encoded==count&&received==count&&Directory.GetFiles(root).Except(before).SequenceEqual([movie]),
            $"原尺寸回算后直接编码 {encoded} 帧，用时 {clock.Elapsed.TotalSeconds:F3} s，其中对照取样累计 {checkedSeconds:F3} s，未输出中间视频或 TIFF");
        check(results.Count==Enumerable.Range(0,count).Count(Sample)&&results.Max(s=>s.Whole)<7&&results.Max(s=>s.Edge)<8,
            $"原片对照 {results.Count} 帧，平均 {results.Average(s=>s.Whole):F5} / 255，最高 {results.Max(s=>s.Whole):F5}，边界带最高 {results.Max(s=>s.Edge):F5}");
        if(reference!=null)await CompareEncoders78(Path.Combine(root,"编码对照-"+suffix),project.Options,reference,log,check);
    }

    // Replay exactly the same uncompressed, graded 10-bit planes. No file
    // between the renderer and each encoder and no changes to user presets.
    static async Task CompareEncoders78(string folder,VideoSettings options,byte[][] input,
        StreamWriter log,Action<bool,string> check)
    {
        Directory.CreateDirectory(folder);
        foreach(string id in new[]{"qp8","qp10","qp12","qp14","qp16","qp18","qp20","qp22","cq12","vbr200","x265"})
        {
            string movie=Path.Combine(folder,id+".mp4");
            var backend=id=="x265"?VideoBackend.Software:VideoBackend.Nvidia;
            var cmd=VideoExport.Command(options,movie,[],input.Length,CancellationToken.None,backend);
            if(backend==VideoBackend.Nvidia)
            {
                var args=cmd.ArgumentList;
                int index=args.IndexOf("-rc");
                if(index<0||args[index+2] is not ("-cq" or "-qp"))throw new InvalidDataException("NVENC 质量参数缺失");
                bool fixedQp=id.StartsWith("qp",StringComparison.Ordinal);
                args[index+1]=fixedQp?"constqp":"vbr";
                args[index+2]=fixedQp?"-qp":"-cq";
                args[index+3]=fixedQp?id[2..]:"12";
                if(id=="vbr200")
                    foreach(string arg in new[]{"400M","-bufsize","200M","-maxrate"})args.Insert(index+4,arg);
            }
            using var group=new RenderGroup();
            var clock=Stopwatch.StartNew();
            using var process=Process.Start(cmd)??throw new IOException("无法启动编码对照");
            try{group.Attach(process);}catch{process.Kill(true);throw;}
            using var timer=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var stop=timer.Token.Register(group.Dispose);
            var errors=process.StandardError.ReadToEndAsync();
            var progress=process.StandardOutput.ReadToEndAsync();
            foreach(var frame in input)await process.StandardInput.BaseStream.WriteAsync(frame,timer.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timer.Token);
            clock.Stop();
            if(process.ExitCode!=0||!(await progress).Contains("progress=end"))
                throw new IOException(id+" 编码异常 "+await errors);
            await errors;
            log.WriteLine($"编码对照 {id}  {clock.Elapsed.TotalSeconds:F3} s  {new FileInfo(movie).Length} B");
            await InspectVideo(movie,input.Length,options,log,check);
        }
    }

    async Task CheckAssess78(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var project=await Open78(args[1],check);
        var source=project.Sources[0];
        var events=Events78(source.Clip);
        check(events.All(i=>i>=2&&i+2<source.Clip.Count),"两处重点亮线及相邻帧齐全");
        var movie=Path.GetFullPath(args[2]);
        await InspectVideo(movie,source.Clip.Count,project.Options,log,check);
        var csv=Path.Combine(Path.GetDirectoryName(movie)!,Path.GetFileNameWithoutExtension(movie)+"-逐帧复核.csv");
        using var table=new StreamWriter(new FileStream(csv,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(true)){AutoFlush=true};
        table.WriteLine("输出序号,原片,时间码,代理与解码RGB平均绝对差,误差变化,相对候选帧,代理亮线,成片亮线");
        var errors=new List<double>();
        var lines=new Dictionary<(int,int),(double Preview,double Video)>();
        void Examine(int n,Frame reference,byte[] pixels,double mae)
        {
            string contrast=",,";
            foreach(int id in events.Where(i=>Math.Abs(i-n)<=2))
            {
                var t=EventLine77(source,id);
                double ratio=(double)source.Clip.Height/source.Clip.Width*reference.Width/reference.Height;
                float Map(float y)=>(float)(.5+(y-.5)*ratio);
                var line=t with{Y1=Map(t.Y1),Y2=Map(t.Y2)};
                if(line.Y1<0||line.Y2<0||line.Y1>1||line.Y2>1)throw new IOException("亮线在构图外");
                double a=GuardContrast(reference,line),b=GuardContrast(reference with{Bgra=pixels},line);
                lines.Add((id,n),(a,b));
                contrast=FormattableString.Invariant($"{n-id},{a:F4},{b:F4}");
            }
            double change=n==0?0:mae-errors[^1];
            errors.Add(mae);
            table.WriteLine(FormattableString.Invariant($"{n+1},{source.Clip.Centers[n]},{TimeClip.Code(n)},{mae:F5},{change:F5},{contrast}"));
        }
        await CompareFilm(movie,project,log,check,ct,Examine);
        check(errors.Count==source.Clip.Count,"逐帧对照复核表已写入 "+csv);
        foreach(int i in events)
        {
            var v=lines[(i,i)];
            double peak=lines.Where(p=>p.Key.Item1==i&&p.Key.Item2!=i).Max(p=>p.Value.Video);
            check(v.Preview>1&&v.Video>Math.Max(1,peak),
                $"{source.Clip.Centers[i]} 亮线原时刻可量测，代理 {v.Preview:F2}，成片 {v.Video:F2}，相邻四帧最高 {peak:F2} / 255");
        }
    }
}
