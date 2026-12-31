using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // An acceptance run uses the normal stack journal, saved light curves and edit
    // project. Keep each milestone independently reopenable after a long RAW pass.
    const int FirstStar77=7316,NightFrames77=135,DayFrames77=237,Overlap77=12;
    const int Total77=NightFrames77+DayFrames77-Overlap77;
    static readonly int[] Events77=[7378-FirstStar77,7426-FirstStar77];

    async Task CheckNight77(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var wall=Stopwatch.StartNew();
        string raw=Path.GetFullPath(args[1]),survey=args[2];
        var all=await Task.Run(()=>SurveyCheck.Originals(raw));
        var review=await Task.Run(()=>ReadGuardArchive(survey,all,"",ct));
        const int start=FirstStar77-5-6301;
        var photos=all[start..(start+NightFrames77+10)];
        var protect=SurveyProtection.Map(review,photos,new(true,false,true));
        var guide=await PrepareGuide(photos[5],ct);
        var plan=new BatchPlan(photos,new(5,3,45,guide.Result.Ridge!,false,protect.Lines),
            guide.Preview.PixelWidth,guide.Preview.PixelHeight,4);
        check(all.Length==1200&&protect.Match==photos.Length&&
            Events77.All(i=>plan.Recipe.Active.Any(t=>t.Index==i+5))&&plan.Count==NightFrames77,
            $"核对 1200 张巡检身份，选取 {photos.Length} 张，保护 {protect.Lines.Length} 条候选，不使用助手标签作真值");
        var root=Directory.CreateDirectory(Path.GetFullPath(args[3])).FullName;
        string folder=Path.Combine(root,"星空序列");
        string prefix=Path.Combine(root,"中断点");
        // A deliberately interrupted first pass proves that the resumed image
        // sequence is usable downstream, including the first frame after the join.
        const int cut=12;
        Task<BatchResult> Run(string path,BatchJournal? prior,CancellationTokenSource? cancel)=>
            Task.Run(async ()=>{
                using var worker=new Develop(photos[plan.Radius].Path,plan.Color);
                return await worker.BatchAsync(plan,path,false,p=>{
                    if(p.SkyRadius>=0&&(p.Saved%5==0||p.Saved is 1 or cut||p.Saved==cut+1))
                        log.WriteLine($"堆栈 {p.Saved}/{plan.Count} {p.Backend} 天空半径 {p.SkyRadius} 用时 {wall.Elapsed.TotalSeconds:F1} s");
                    if(p.Saved==cut)cancel?.Cancel();
                    return Task.CompletedTask;
                },cancel?.Token??ct,true,prior);
            });
        if(Directory.Exists(prefix)&&(!File.Exists(Path.Combine(prefix,"incomplete.json"))||
            Directory.GetFiles(prefix,"frame-*.jpg").Length!=cut))
            prefix=Path.Combine(root,"中断点-"+Guid.NewGuid().ToString("N"));
        if(!Directory.Exists(prefix))
        {
            using var cancel=new CancellationTokenSource();
            try{await Run(prefix,null,cancel);}
            catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        }
        var journal=BatchJournal.Read(prefix);
        check(plan.Matches(journal.Plan)&&journal.Adaptive&&File.Exists(Path.Combine(prefix,"incomplete.json"))&&
            !File.Exists(Path.Combine(prefix,"complete.json"))&&Directory.GetFiles(prefix,"frame-*.jpg").Length==cut,
            $"{cut} 帧后主动中断，检查点已落盘且无完成标记");
        if(Directory.Exists(folder)&&!File.Exists(Path.Combine(folder,"complete.json")))
        {
            // Preserve an aborted attempt. Reuse the validated 12-frame
            // fixture rather than treating a partial directory as complete.
            folder=Path.Combine(root,"星空序列-"+Guid.NewGuid().ToString("N"));
            log.WriteLine("保留未完成任务，恢复到 "+folder);
        }
        if(!Directory.Exists(folder))
        {
            var result=await Run(folder,journal,null);
            check(result.Reused==cut&&result.SkyRadii.Length==plan.Count,
                $"恢复 {result.Reused} 帧，{result.Backend}，解码 {result.Decodes} 张，异常 {result.WeakFrames} 帧");
        }
        var current=await Task.Run(()=>TimeClip.Open(folder,ct));
        var original=await Task.Run(()=>current.Origin!.Bind(current,raw,ct));
        int n=current.Count;
        var centers=original.Inputs[original.Radius..(original.Radius+n)];
        var masks=current.Origin!.GroundMasks??throw new InvalidDataException("地景帧记录缺失");
        check(plan.Matches(BatchJournal.Read(folder).Plan)&&!original.Legacy&&current.Scale==4&&
            current.Sky==11&&current.Land==7&&n==NightFrames77&&masks.All(m=>(m&8)!=0)&&
            current.Centers.SequenceEqual(Enumerable.Range(FirstStar77,n).Select(i=>$"DSC_{i:D4}.NEF"))&&
            Enumerable.Range(1,cut).All(i=>File.ReadAllBytes(Path.Combine(prefix,plan.Name(i)))
                .SequenceEqual(File.ReadAllBytes(Path.Combine(folder,plan.Name(i))))),
            $"逐帧中心和断点字节一致，天空 11 张中 {current.Origin.SkyRadii.Count(i=>i<5)} 帧减窗，地景 7 张中 {masks.Count(m=>m!=127)} 帧剔除邻片");
        var pins=SurveyProtection.Map(review,centers,new(true,false,true));
        var plain=TimeKeys.Create(current.Id);
        var light=await Task.Run(()=>LayerLight.Analyze(current,plain,new Progress<int>(),ct,new(null,null,2,2),pins),ct);
        var layers=light.Layers!;
        check(Events77.All(i=>layers.Sky.Manual[i]==1&&light.LayerEv(i,true)==0&&current.MeteorProtected(i)),
            $"两轮天空和地景测光，重点亮线单独锁定，天空保护 {pins.Sky.Length} 帧，光照保护 {pins.Pulses.Length} 帧");
        var adjusted=NightGrade57(plain.WithLight(light),n);
        string recipe=Path.Combine(root,"星空配方-"+Guid.NewGuid().ToString("N")[..8]+".json");
        adjusted.Write(recipe);
        var saved=TimeKeys.Read(recipe,current);
        check(saved.Light!.Layers!.Sky.Manual.SequenceEqual(layers.Sky.Manual)&&
            saved.Light.Layers.Ground.Manual.SequenceEqual(layers.Ground.Manual)&&saved.Grades!.Length==3,
            "重开后保留天地保护与天空、银河局部和山坡三组调色");
        var source=new EditSource(current,saved,raw);
        var movie=new EditProject([source],[new(source,0,n)],new(true,true));
        string shot=await Task.Run(()=>movie.Save(root,ct));
        log.WriteLine("星空剪辑 "+shot);
        SetWorkspace(Workbench.Time);await OpenTime(folder);await timeStripTask;await timeSeekTask;
        if(clip?.Id!=current.Id)throw new IOException(TimeNotice.Text);
        keys=saved;timeBatchOriginals=raw;TimeControls();SeekTime(Events77[0]);await timeSeekTask;
        check(timeLoaded==Events77[0],"延时工作台恢复星空序列并定位第一条重点亮线");
        await Snapshot("night77.png");
        foreach(int i in Events77)
        {
            var preview=current.Apply(await current.Read(i,1280,ct),saved,i);
            var trace=original.Recipe.Active.First(t=>t.Index==i+original.Radius);
            var delta=GuardContrast(preview,trace);
            check(delta>1,$"{current.Centers[i]} 亮线相对两侧亮度差 {delta:F2} / 255");
        }
        log.WriteLine($"完成 {wall.Elapsed.TotalSeconds:F2} s");
    }
}
