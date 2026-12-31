using System.Diagnostics;
using System.Text.Json;

namespace TimeCraft;

internal static class SurveyCheck
{
    internal static StackInput[] Originals(string folder)
    {
        var entries=new DirectoryInfo(folder).EnumerateFiles("*.NEF").ToDictionary(f=>f.Name,StringComparer.OrdinalIgnoreCase);
        return Enumerable.Range(6301,1200).Select(n=>
        {
            var f=entries[$"DSC_{n:D4}.NEF"];
            return new StackInput(f.FullName,f.Length,f.LastWriteTimeUtc.Ticks);
        }).ToArray();
    }

    internal static async Task Scan(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var clock=Stopwatch.StartNew();
        var files=await Task.Run(()=>Originals(args[1]));
        check(files.Length==1200&&files.All(f=>f.Size>0),$"门涯 6301…7500 共 {files.Length} 张，{files.Sum(f=>f.Size)} 字节");
        using var output=new StreamWriter(Path.Combine(App.Results,"raw51.jsonl")){AutoFlush=true};
        var samples=await SurveyScan.Run(files,Enumerable.Range(0,files.Length).ToArray(),12,36,(count,record)=>
        {
            output.WriteLine(JsonSerializer.Serialize(record));
            var s=record.Sample;
            if(count<=3||count%50==0)
                log.WriteLine($"{clock.Elapsed.TotalSeconds:F2}s  {count} / {files.Length}  {Path.GetFileName(record.Input.Path)}  {s.Source}  {s.Count} 星  {s.Error}");
            if(count==1)check(s.Source=="NEF 14 位"&&s.Zones.Length==8,"原始 14 位传感器数据，8 区");
        },CancellationToken.None);
        check(samples.Length==1200&&samples.Select(r=>r.Index).SequenceEqual(Enumerable.Range(0,1200)),"无重复或缺帧");
        check(samples.All(r=>r.Sample.Source=="NEF 14 位"&&r.Sample.Zones.Length==8&&r.Sample.Error==null),
            $"原始巡检完成  {samples.Sum(r=>r.Sample.Count)} 个星点样本  {clock.Elapsed.TotalSeconds:F2} 秒");
    }
}
