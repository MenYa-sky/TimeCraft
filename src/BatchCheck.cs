using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckPerformance(BatchResult result,int count,Action<bool,string> check)
    {
        using var report=JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Folder,"performance.json")));
        var root=report.RootElement;
        var data=root.GetProperty("core");
        int warmed=data.GetProperty("Prefetched").GetInt32();
        int extra=data.GetProperty("CacheReloads").GetInt32();
        if(result.Mode is "pipeline" or "prefetch")
            check(warmed+extra==result.Decodes-1&&data.GetProperty("PrefetchedBytes").GetInt64()>0,"prefetch and memory-pressure reload accounting");
        check(root.GetProperty("frames").GetInt32()==count&&root.GetProperty("decodes").GetInt32()==result.Decodes&&
            data.GetProperty("Mode").GetString()==result.Mode&&data.GetProperty("Prefetched").GetInt32()<result.Decodes&&
            data.GetProperty("DemosaicMs").GetInt64()>0&&data.GetProperty("CoreMs").GetInt64()>=result.WaitMs&&
            root.GetProperty("firstFrameMs").GetInt64()<=root.GetProperty("wallMs").GetInt64(),"timing and first frame");
    }

    // End-to-end reference run. Accept explicit paths only. There is no
    // implicit expansion to all of the photos in the source directory.
    async Task CheckSequence(string[] files,StreamWriter log,Action<bool,string> check)
    {
        check(files.Length==150,"150 explicitly supplied NEFs");
        SetWorkspace(true);
        ChangeStackMode(StackBatch,new RoutedEventArgs());
        SkyRadius.Value=5;GroundRadius.Value=15;
        await SelectBatch(files);await inputTask;
        check(BatchCount==120&&StartStack.IsEnabled&&BatchScale==4,$"120 complete windows {stackError}");
        await Snapshot("sequence-mask.png");
        var timer=System.Diagnostics.Stopwatch.StartNew();
        await ProcessBatch(App.Results);
        log.WriteLine($"ElapsedMs {timer.ElapsedMilliseconds}");
        check(batchResult!=null&&afterStack!=null,$"sequence completed {stackError} {StackTipText.Text}");
        log.WriteLine(batchResult);
        CheckPerformance(batchResult!,120,check);
        var output=batchResult!.Folder;
        var lines=File.ReadAllLines(Path.Combine(output,"frames.jsonl"));
        check(lines.Length==120&&File.Exists(Path.Combine(output,"complete.json")),"manifest and commit marker");
        var plan=CurrentPlan();
        long previous=0;
        for(int i=0;i<lines.Length;i++)
        {
            using var row=JsonDocument.Parse(lines[i]);
            var data=row.RootElement;
            int c=i+15;
            long time=data.GetProperty("captureTime").GetInt64();
            bool SpanMatches(string name,int r)=>data.GetProperty(name)[0].GetString()==plan.Source(c-r)&&
                data.GetProperty(name)[1].GetString()==plan.Source(c+r);
            if(data.GetProperty("ordinal").GetInt32()!=i+1||data.GetProperty("pts").GetInt32()!=i||
                data.GetProperty("center").GetString()!=plan.Source(c)||data.GetProperty("inputIndex").GetInt32()!=c+1||
                !SpanMatches("sky",5)||!SpanMatches("ground",15)||time<=previous||
                !File.Exists(Path.Combine(output,plan.Name(i+1))))throw new InvalidDataException($"Frame {i+1}");
            previous=time;
        }
        check(true,"120 ordered centers, timestamps and separate ranges");
        foreach(int i in new[]{1,60,120})
        {
            BatchCursor.Value=i;await seekTask;
            check(batchLoaded==i&&afterStack?.PixelWidth==plan.W&&afterStack?.PixelHeight==plan.H,$"review frame {i}");
            if(i==60)await Snapshot("sequence.png");
        }
    }

    async Task CheckBatch(string path,bool export,StreamWriter log,Action<bool,string> check,string? tiffRoot=null)
    {
        SetWorkspace(true);
        ChangeStackMode(StackBatch,new RoutedEventArgs());
        var files=StackInput.Window(path,3).Select(f=>f.Path).ToArray();
        void Reject(string[] input,string name)
        {
            bool bad=false;
            try{BatchPlan.Select(input,CancellationToken.None);}catch(IOException){bad=true;}
            check(bad,name);
        }
        Reject([files[0],files[1],files[3]],"missing input refused");
        Reject([files[0],files[0],files[1]],"duplicate refused");
        SkyRadius.Value=1;GroundRadius.Value=2;
        await SelectBatch(files.Reverse().ToArray());
        await inputTask;
        check(beforeStack!=null&&BatchCount==3&&batchInputs[3].Path==path&&StartStack.IsEnabled,$"ordered 7 inputs -> 3 centers {stackError}");
        var ridge=(int[])skyLine.Clone();
        SkyRadius.Value=4;
        check(!StartStack.IsEnabled&&BatchCount==0,"short input blocked");
        GroundRadius.Value=0;SkyRadius.Value=2;
        check(BatchCount==3&&skyLine.SequenceEqual(ridge)&&StartStack.IsEnabled,"sky-only window retains mask");
        SkyRadius.Value=0;
        check(!StartStack.IsEnabled,"both off blocked");
        GroundRadius.Value=2;
        check(BatchCount==3&&StartStack.IsEnabled,"ground-only window");
        SkyRadius.Value=1;
        BatchCursor.Value=2;
        check(RangeLabel.Text.Contains(Path.GetFileNameWithoutExtension(path)),"inspect second moving window");
        await Snapshot("batch-mask.png");
        await ProcessBatch(Path.GetDirectoryName(path)!);
        check(batchResult==null&&stackError.Contains("原片目录"),"reject original directory");
        var task=ProcessBatch(App.Results);
        check(!StackSingle.IsEnabled&&!SkyRadius.IsEnabled&&StartStack.IsEnabled,"settings locked, cancel available");
        await Task.Delay(450);
        CancelStack();await task;
        check(batchResult==null&&!stackBusy&&stackEngine==null&&StartStack.IsEnabled,"cancel releases job");
        if(batchFolder!=null)check(!File.Exists(Path.Combine(batchFolder,"complete.json")),"cancelled output not published");
        // Cancel while the next exposure may already be in flight.
        await ProcessBatch(App.Results,n=>{if(n==1)CancelStack();});
        check(batchResult==null&&batchFolder!=null&&File.Exists(Path.Combine(batchFolder,"frame-000001.jpg"))&&
            !File.Exists(Path.Combine(batchFolder,"frame-000002.jpg"))&&
            File.Exists(Path.Combine(batchFolder,"incomplete.json"))&&!File.Exists(Path.Combine(batchFolder,"complete.json")),
            "cancel after first save keeps the frame and stops the pipeline");
        await ProcessBatch(App.Results);
        check(batchResult!=null&&afterStack!=null&&batchFolder!=null&&StackOutput.IsEnabled,$"generated proxy sequence {stackError} {StackTipText.Text}");
        log.WriteLine(batchResult);
        CheckPerformance(batchResult!,3,check);
        var folder=batchResult!.Folder;
        check(batchResult.Decodes==7&&File.Exists(Path.Combine(folder,"complete.json")),"each NEF developed once, completion marker");
        var lines=File.ReadAllLines(Path.Combine(folder,"frames.jsonl"));
        check(lines.Length==3&&Directory.GetFiles(folder,"frame-*.jpg").Length==3,"3 JPEGs and 3 manifest rows");
        for(int n=0;n<3;n++)
        {
            using var row=JsonDocument.Parse(lines[n]);
            var data=row.RootElement;
            string At(int i)=>Path.GetFileName(files[i]);
            check(data.GetProperty("ordinal").GetInt32()==n+1&&data.GetProperty("pts").GetInt32()==n&&
                data.GetProperty("center").GetString()==At(n+2)&&data.GetProperty("sky")[0].GetString()==At(n+1)&&
                data.GetProperty("sky")[1].GetString()==At(n+3)&&data.GetProperty("ground")[0].GetString()==At(n)&&
                data.GetProperty("ground")[1].GetString()==At(n+4),lines[n]);
        }
        BatchCursor.Value=1;BatchCursor.Value=2;await seekTask;
        check(stackMode==StackViewMode.After&&StackStats.Text.Contains(Path.GetFileName(path))&&
            afterStack!.PixelWidth==CurrentPlan().W&&skyLine.SequenceEqual(ridge),"read back middle JPEG and preserve mask");
        check(batchLoaded==2,"rapid seek keeps last requested frame");
        await Snapshot("batch.png");
        BatchCursor.Value=3;
        StackLayer(StackMask,new RoutedEventArgs());
        await seekTask;
        check(stackMode==StackViewMode.Mask&&batchLoaded==3,"pending read respects user view");
        StackLayer(StackOutput,new RoutedEventArgs());
        BatchFormat.SelectedIndex=1;
        check(!StackOutput.IsEnabled&&batchResult==null&&BatchCount==3,"format invalidates current preview");
        if(export)
        {
            // One full-resolution output, compared to the same single-frame
            // recipe on exactly the same center image and editable boundary.
            var shortList=files[1..^1];
            await SelectBatch(shortList);await inputTask;
            var plan=CurrentPlan();
            await ProcessBatch(tiffRoot==null?App.Results:Directory.CreateDirectory(tiffRoot).FullName);
            check(batchResult?.Decodes==5&&afterStack?.PixelWidth<=2200,"TIFF fit uses bounded preview");
            StackScaleClick(StackOne,new RoutedEventArgs());
            await seekTask;
            check(afterStack?.PixelWidth==plan.Width,$"RGB16 sequence {stackError} {StackTipText.Text}");
            var output=Path.Combine(batchResult!.Folder,plan.Name(1));
            log.WriteLine(output);
            using var single=new Develop(path);
            var result=await Task.Run(()=>single.StackAsync(plan.Recipe,false,_=>{},CancellationToken.None));
            using var file=File.OpenRead(output);
            file.Seek(-result.Rgb16!.Length,SeekOrigin.End);
            var bytes=new byte[result.Rgb16.Length];
            file.ReadExactly(bytes);
            check(bytes.AsSpan().SequenceEqual(result.Rgb16),"full TIFF pixels match single stack at same center");
        }
        ChangeStackMode(StackSingle,new RoutedEventArgs());
        check(!batchMode&&stackFiles.Length==0&&!ExportStack.IsEnabled&&!StackOutput.IsEnabled,"single workspace cleared safely");
    }
}
