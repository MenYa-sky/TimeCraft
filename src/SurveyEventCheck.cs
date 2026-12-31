using System.Diagnostics;
using System.Text.Json;

namespace TimeCraft;

internal static class SurveyEventCheck
{
    internal static async Task Run(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var timer=Stopwatch.StartNew();
        var files=await Task.Run(()=>SurveyCheck.Originals(args[1]));
        var prior=await Task.Run(()=>File.ReadLines(Path.Combine(App.LegacyWork,"validation-051","raw51.jsonl"))
            .Select(l=>JsonSerializer.Deserialize<SurveyRecord>(l)!).OrderBy(r=>r.Index).ToArray());
        check(prior.Length==1200&&files.SequenceEqual(prior.Select(r=>r.Input))&&
            prior.Select(r=>r.Index).SequenceEqual(Enumerable.Range(0,1200)),"门涯逐一核对 1200 张 NEF 与上版原始分区记录");
        var events=await SurveyEvents.Inspect(files,prior,(n,total)=>
        {
            if(n==1||n%50==0)log.WriteLine($"事件检测 {n}/{total}   {timer.Elapsed.TotalSeconds:F2}s");
        },ct);
        string folder=App.Results;
        File.WriteAllText(Path.Combine(folder,"events52.json"),JsonSerializer.Serialize(events));
        log.WriteLine($"多轨画面 {events.Count(e=>e.Additional!=null)}，总线段 {events.Sum(e=>e.Lines().Count())}");
        int lines=events.Count(s=>s.Risk.HasFlag(SurveyRisk.Line)),pulses=events.Count(s=>s.Risk.HasFlag(SurveyRisk.Pulse));
        log.WriteLine($"亮线 {lines}，短时增亮 {pulses}，缺测 {events.Count(s=>s.Risk.HasFlag(SurveyRisk.Unknown))}");
        log.WriteLine($"亮点过密保护 {events.Count(s=>s.Risk.HasFlag(SurveyRisk.Crowded))}");
        check(events.Length==files.Length&&events.All(s=>s.Risk!=SurveyRisk.Unknown)&&lines>0&&pulses>0,"全段内嵌图事件实测完成");
        check(events.All(e=>e.Trail==null?e.Trace==null:e.Trace?.Valid==true&&(e.Additional??[]).All(a=>a.Trace.Valid&&a.Line.Index==e.Index)),
            $"亮线剖面测量完整 {events.Count(e=>e.Trace!=null)} 条");
        if(args.Length>2)
        {
            using var old=JsonDocument.Parse(File.ReadAllBytes(args[2]));
            int[] legacy=old.RootElement.GetProperty("trails").Deserialize<MeteorTrail[]>()!.Select(t=>t.Index).ToArray();
            int[] missed=legacy.Except(events.Where(s=>s.Trail!=null).Select(s=>s.Index)).ToArray();
            log.WriteLine($"旧版清单 {legacy.Length}，交集 {legacy.Length-missed.Length}，差集 {string.Join(",",missed.Select(i=>i+6301))}");
        }
        var watch=Stopwatch.StartNew();
        using var save=new StreamWriter(Path.Combine(folder,"raw51.jsonl")){AutoFlush=true};
        var raw=await SurveyScan.Run(files,Enumerable.Range(0,files.Length).ToArray(),12,36,(n,r)=>
        {
            save.WriteLine(JsonSerializer.Serialize(r));
            if(n==1||n%50==0)log.WriteLine($"RAW 分区复算 {n}/{files.Length}  {watch.Elapsed.TotalSeconds:F2}s");
        },ct);
        check(raw.All(r=>r.Sample.Error==null&&r.Sample.Source=="NEF 14 位"&&r.Sample.Zones.SequenceEqual(prior[r.Index].Sample.Zones)),
            $"1200 张 RAW 重新取样，9600 区与既有读数相同，{watch.Elapsed.TotalSeconds:F2}s");
        check(true,$"门涯实测完成   {timer.Elapsed.TotalSeconds:F2}s");
    }
}
