using Microsoft.UI.Xaml;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Two real app launches. Pass endpoints instead of expanding 1,200 NAS paths
    // on the Windows command line. The original directory is never an output.
    async Task CheckLongBatch(string[] args,StreamWriter log,Action<bool,string> check)
    {
        const int total=1170,cut=585;
        bool resume=args[0]!="--long-batch",finish=args[0]=="--long-resume";
        check(args.Length==(resume?3:4),"expected FIRST.NEF LAST.NEF OUTPUT or CHECKPOINT ORIGINALS");
        SetWorkspace(Workbench.Stack);
        ChangeStackMode(StackBatch,new RoutedEventArgs());
        SkyRadius.Value=5;GroundRadius.Value=15;BatchAdaptive.IsChecked=true;
        var timer=Stopwatch.StartNew();
        log.WriteLine($"start {DateTimeOffset.Now:O} pid={Environment.ProcessId}");
        void Progress(int n)
        {
            log.WriteLine($"frame {n} ms={timer.ElapsedMilliseconds} working={Environment.WorkingSet} managed={GC.GetTotalMemory(false)}");
            if(!finish&&n==cut)CancelStack();
        }
        var first=Path.GetFullPath(args[1]);
        void CheckStop()
        {
            log.WriteLine($"stop {timer.ElapsedMilliseconds} ms {retryFolder} {stackError}");
            check(batchResult==null&&retryFolder!=null&&stackJob.IsCancellationRequested&&BatchRetry.IsEnabled,
                "intentional cancellation and retry enabled");
            using var stop=JsonDocument.Parse(File.ReadAllText(Path.Combine(retryFolder!,"incomplete.json")));
            check(stop.RootElement.GetProperty("cancel").GetBoolean()&&stop.RootElement.GetProperty("saved").GetInt32()==cut&&
                Directory.GetFiles(retryFolder!,"frame-*.jpg").Length==cut&&!File.Exists(Path.Combine(retryFolder!,"complete.json")),
                "585 frames, no completion marker");
            log.WriteLine(retryFolder);
        }
        if(!resume)
        {
            string folder=Path.GetDirectoryName(first)!;
            int number=int.Parse(Path.GetFileNameWithoutExtension(first).AsSpan(4));
            var files=Enumerable.Range(number,1200).Select(i=>Path.Combine(folder,$"DSC_{i:D4}.NEF")).ToArray();
            check(first==files[0]&&Path.GetFullPath(args[2])==files[^1],"1200 consecutive DSC_NNNN.NEF");
            await SelectBatch(files);await inputTask;
            check(BatchCount==total&&BatchScale==4&&StartStack.IsEnabled,"1170 complete 11/31 windows "+stackError);
            await ProcessBatch(Path.GetFullPath(args[3]),Progress);
            CheckStop();
            return;
        }
        var prior=BatchJournal.Read(first);
        var raw=Path.GetFullPath(args[2]);
        int prefix=Directory.GetFiles(first,"frame-*.jpg").Length;
        check(prior.Plan.Count==total&&prior.Plan.Scale==4&&prior.Plan.Recipe.Sky==5&&prior.Plan.Recipe.Ground==15&&
            prior.Adaptive&&prefix>0&&prefix<(finish?total:cut),"long checkpoint with "+prefix+" frames");
        await ResumeBatch(first,raw,true,Progress);
        if(!finish){CheckStop();return;}
        log.WriteLine($"stop {timer.ElapsedMilliseconds} ms {batchResult?.Folder??retryFolder} {stackError}");
        check(batchResult!=null&&batchResult.Reused==prefix&&batchLoaded==total&&(CurrentPlan() with{Legacy=prior.Plan.Legacy,V9=prior.Plan.V9}).Matches(prior.Plan),
            "reuse all saved frames and restore original mask "+stackError);
        var result=batchResult!;
        log.WriteLine(result);
        CheckPerformance(result,total,check);
        await Task.Run(async ()=>{
            var reopened=TimeClip.Open(result.Folder,CancellationToken.None);
            if(reopened.Count!=total||!reopened.Origin!.SkyRadii.SequenceEqual(result.SkyRadii)||
                Directory.GetFiles(result.Folder,"frame-*.jpg").Length!=total||File.Exists(Path.Combine(first,"complete.json")))
                throw new InvalidDataException("unexpected sequence or modified checkpoint");
            for(int i=0;i<total;i++)
            {
                // Open validates centers, windows and timestamps. Reading also
                // checks each published digest and decodes the JPEG.
                await reopened.Read(i,320,CancellationToken.None);
                if(i>=prefix)continue;
                string name=prior.Plan.Name(i+1);
                using var a=File.OpenRead(Path.Combine(first,name));
                using var b=File.OpenRead(Path.Combine(result.Folder,name));
                if(!SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)))throw new InvalidDataException(name);
            }
        });
        check(true,"all 1170 frames verified and prefix byte-identical");
        BatchCursor.Value=prefix+1;await seekTask;
        await OpenBatchTime();await timeStripTask;await timeSeekTask;
        check(clip?.Folder==result.Folder&&TimeOriginals==raw&&frameIndex==prefix,"first new frame opens in timeline "+TimeNotice.Text);
        log.WriteLine(result.Folder);
    }

    static async Task CheckLongJoin(string[] args,StreamWriter log,Action<bool,string> check)
    {
        check(args.Length==3,"expected FINISHED ORIGINALS");
        var ct=CancellationToken.None;
        var folder=Path.GetFullPath(args[1]);
        var journal=BatchJournal.Read(folder);
        var plan=journal.Plan;
        var clip=TimeClip.Open(folder,ct);
        using var done=JsonDocument.Parse(File.ReadAllBytes(BatchJournal.Local(folder,"complete.json",32768)));
        int cut=done.RootElement.GetProperty("reused").GetInt32();
        check(journal.Version is 7 or 8 or 9 or 10 or 11&&journal.Adaptive&&plan.Scale==4&&plan.Count==1170&&cut>=2&&cut+2<=plan.Count,
            "adaptive proxy with a restart inside the sequence");
        var inputs=BatchPlan.Select(plan.Inputs.Select(f=>Path.Combine(args[2],f.Path)),ct);
        var bound=plan with{Inputs=inputs};
        check(bound.Matches(plan),"matching source names, sizes and timestamps");
        using var worker=new Develop(inputs[plan.Radius].Path);
        await worker.ReplayJoin(bound,clip,cut,log,check);
    }
}

internal sealed partial class Develop
{
    // Recompute both sides as one continuous run with the original reference.
    // Discard the rolling cache across launches and re-evaluate adaptive radii.
    internal async Task ReplayJoin(BatchPlan plan,TimeClip clip,int cut,StreamWriter log,Action<bool,string> check)
    {
        var ct=lifetime.Token;
        Start(stacking:true,legacy:plan.Legacy,v9:plan.V9);
        var header=await MasterReply(ct);
        check(header.Length==11&&header[1]=="REF"&&int.Parse(header[2])==plan.Width&&int.Parse(header[3])==plan.Height,
            "original reference dimensions");
        var recipe=plan.Recipe;
        int next=cut-2,end=cut+2;
        var output=Directory.CreateDirectory(Path.Combine(App.Results,"join-"+Guid.NewGuid().ToString("N")));
        log.WriteLine(output.FullName);
        await child!.StandardInput.WriteLineAsync($"BATCH16 {plan.Inputs.Length} 4 {recipe.Sky} {recipe.Ground} {recipe.Feather} 0{recipe.Protocol} {string.Join(' ',recipe.Boundary)}");
        await child.StandardInput.WriteLineAsync($"WINDOWS {next} {end} 1");
        while(true)
        {
            var a=await MasterReply(ct);
            if(a[1]=="LOAD")continue;
            if(a[1]=="PERF"&&next==end){log.WriteLine(string.Join(' ',a));continue;}
            if(a[1]=="DONE"&&next==end&&int.Parse(a[2])==4)return;
            var origin=clip.Origin!;
            check(a.Length==14&&a[1]=="READY"&&next<end&&int.Parse(a[2])==next+1&&
                int.Parse(a[3])==next+plan.Radius+1&&int.Parse(a[4])==plan.W&&int.Parse(a[5])==plan.H&&
                long.Parse(a[6])==origin.Times[next]&&int.Parse(a[11])==origin.SkyRadii[next],
                $"continuous replay at frame {next+1} {string.Join(' ',a)}");
            var data=new byte[checked(plan.W*plan.H*4)];
            if(pixels!.ReadArray(0,data,0,data.Length)!=data.Length)throw new IOException("共享画面不完整");
            string dst=Path.Combine(output.FullName,plan.Name(next+1));
            await SaveProxy(dst,new(data,plan.W,plan.H,plan.W,plan.H,"复核",0),ct.ThrowIfCancellationRequested);
            using var image=File.OpenRead(dst);
            using var published=File.OpenRead(clip.Files[next].Path);
            var digest=Convert.ToHexString(SHA256.HashData(image));
            check(digest==origin.Digests[next]&&digest==Convert.ToHexString(SHA256.HashData(published)),
                $"continuous and resumed JPEG bytes match at frame {next+1}");
            await child.StandardInput.WriteLineAsync($"ACK {++next}");
        }
    }
}
