using System.Diagnostics;
using System.Text.Json;
namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckMeteor(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var clock=Stopwatch.StartNew();
        var journal=BatchJournal.Read(args[1]);
        var plan=journal.Plan;
        var files=await Task.Run(()=>BatchPlan.Select(plan.Inputs.Select(f=>Path.Combine(args[2],f.Path)),ct));
        plan=plan with{Inputs=files};
        check(plan.Matches(journal.Plan),"bind unchanged input list "+files.Length);
        if(args[0]=="--meteor-scan")
        {
            var trails=await Task.Run(()=>MeteorScan.Run(files,plan.Recipe.Boundary,plan.Height,
                i=>{if(i%50==0)log.WriteLine($"{i} ms={clock.ElapsedMilliseconds}");},ct));
            MeteorTrail.Validate(trails,files.Length);
            var moving=MeteorTrail.Continuing(trails,plan.Width,plan.Height);
            log.WriteLine($"cross-frame {moving.Count(v=>v)} isolated {moving.Count(v=>!v)}");
            using(var stream=new FileStream(args[3],FileMode.CreateNew,FileAccess.Write))
                JsonSerializer.Serialize(stream,new{plan=journal.Digest,trails,continuing=trails.Where((_,i)=>moving[i]).Select(t=>t.Index)});
            foreach(var t in trails)log.WriteLine($"{files[t.Index].Path} {t.Command()}");
            check(trails.Length>0,"candidates "+trails.Length);
            return;
        }
        using var report=JsonDocument.Parse(File.ReadAllBytes(args[3]));
        check(report.RootElement.GetProperty("plan").GetString()==journal.Digest,"same mask and input identity");
        var lines=report.RootElement.GetProperty("trails").Deserialize<MeteorTrail[]>()!;
        plan=plan with{Recipe=plan.Recipe with{Trails=lines}};
        string folder=Path.Combine(args[4],"TimeCraft_"+NewTimeName());
        log.WriteLine(folder);
        using var worker=new Develop(files[plan.Radius].Path);
        var result=await Task.Run(()=>worker.BatchAsync(plan,folder,false,item=>{
            if(item.Saved>0&&item.Preview!=null||item.Saved%25==0&&item.Saved>0)
                log.WriteLine($"saved {item.Saved} ms={clock.ElapsedMilliseconds}");
            return Task.CompletedTask;
        },ct,true,null));
        log.WriteLine(result);
        var reopened=TimeClip.Open(folder,ct);
        check(reopened.Count==plan.Count&&reopened.Origin!.Trails!.SequenceEqual(lines)&&
            plan.Matches(BatchJournal.Read(folder).Plan),"stack plan and tracks round trip");
        check(lines.Where(t=>t.Index>=plan.Radius&&t.Index<files.Length-plan.Radius)
            .All(t=>reopened.MeteorProtected(t.Index-plan.Radius)),"mapped output centers");
        await Task.Run(()=>plan.Validate(ct));
        log.WriteLine($"complete ms={clock.ElapsedMilliseconds}");
    }
}
