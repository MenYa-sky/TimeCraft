using Microsoft.UI.Xaml;
using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Two independent runs exercise failure, retry, cancellation and a cold start.
    async Task CheckRecovery(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Stack);
        ChangeStackMode(StackBatch,new RoutedEventArgs());
        void Progress(int n)=>log.WriteLine("frame "+n);
        if(args.Length==35&&args.All(Reader.IsRaw))
        {
            SkyRadius.Value=5;GroundRadius.Value=7;BatchAdaptive.IsChecked=false;
            await SelectBatch(args);await inputTask;
            check(beforeStack!=null&&BatchCount==21,"35 selected NEF "+stackError);
            await Snapshot("recovery-ridge.png");
            await ProcessBatch(App.Results,Progress);
            log.WriteLine(stackError);
            check(batchResult==null&&retryFolder!=null&&BatchRetry.IsEnabled&&stackError.Contains("相邻"),
                "strict failure identifies both originals");
            var partial=retryFolder!;
            log.WriteLine(partial);
            int count=Directory.GetFiles(partial,"frame-*.jpg").Length;
            check(count>0&&!File.Exists(Path.Combine(partial,"complete.json")),"no false completion");
            BatchAdaptive.IsChecked=true;
            await ResumeBatch(partial,Path.GetDirectoryName(batchInputs[0].Path)!,false,n=>{
                Progress(n);
                if(n==count+1)CancelStack();
            });
            check(retryFolder!=null&&retryFolder!=partial&&Directory.GetFiles(retryFolder,"frame-*.jpg").Length==count+1&&
                File.Exists(Path.Combine(retryFolder,"incomplete.json")),"retry advances one frame and cancels safely "+stackError);
            log.WriteLine(retryFolder);
            return;
        }
        check(args.Length is 3 or 4&&args[0]=="--restore","expected --restore TASK ORIGINALS [--export]");
        var prior=BatchJournal.Read(args[1]);
        var raw=Path.GetFullPath(args[2]);
        var plan=prior.Bind(raw,CancellationToken.None);
        int prefix=Directory.GetFiles(args[1],"frame-*.jpg").Length;
        check(plan.Scale==4&&plan.Count>=3&&prefix>0,"reopen interrupted proxy task");
        bool bad=false;
        try{prior.Bind(App.Results,CancellationToken.None);}catch(IOException){bad=true;}
        check(bad,"reject wrong original directory");
        await ResumeBatch(args[1],raw,true,Progress,App.Results);
        log.WriteLine(batchResult?.Folder);
        check(batchResult!=null&&batchLoaded==plan.Count&&batchResult.Reused==prefix&&
            (CurrentPlan() with{Legacy=prior.Plan.Legacy,V9=prior.Plan.V9}).Matches(prior.Plan),"reuse published prefix and original mask "+stackError);
        var result=batchResult!;
        var reopened=TimeClip.Open(result.Folder,CancellationToken.None);
        check(reopened.Origin!.SkyRadii.SequenceEqual(result.SkyRadii)&&reopened.Count==plan.Count,
            "validate all actual sky and ground spans");
        string Hash(string folder,int n)
        {
            using var file=File.OpenRead(Path.Combine(folder,plan.Name(n)));
            return Convert.ToHexString(SHA256.HashData(file));
        }
        check(Enumerable.Range(1,prefix).All(n=>Hash(args[1],n)==Hash(result.Folder,n)),
            "reused JPEGs unchanged");
        check(!File.Exists(Path.Combine(args[1],"complete.json"))&&result.Folder!=args[1],"original task preserved");
        log.WriteLine("actual sky counts "+string.Join(' ',result.SkyRadii.Select(r=>2*r+1)));
        check(reducedFrames.Length>0&&BatchReduced.Visibility==Visibility.Visible,"reduced window review available");
        NextReduced(BatchReduced,new RoutedEventArgs());await seekTask;
        int index=reducedFrames[0]-1;
        check(batchLoaded==index+1&&SkyTrackLabel.Text.Contains("↓"),"jump to reduced frame");
        await Snapshot("recovery-stack.png");
        await OpenBatchTime();await timeStripTask;await timeSeekTask;
        check(clip?.Folder==result.Folder&&TimeOriginals==raw&&frameIndex==index&&TimeDetails.Text.Contains("计划"),
            "verified binding and reduced window reach time "+TimeNotice.Text);
        var changed=(StackInput[])batchInputs.Clone();
        changed[^1]=changed[^1] with{Size=changed[^1].Size+1};
        bool rejected=false;
        try{VerifyBatchOriginals(clip!,changed,CancellationToken.None);}catch(IOException){rejected=true;}
        check(rejected,"reject different selected metadata");
        await Snapshot("recovery-time.png");
        if(args.Contains("--export"))
        {
            var settings=new VideoSettings(true,true);
            var movie=await ExportMaster(App.Results,TimeOriginals,index,index+1,settings);
            check(movie!=null,"recompute one reduced frame from originals "+TimeNotice.Text);
            await InspectVideo(movie!,1,settings,log,check);
        }
        EditAddClick(TimeToEdit,new RoutedEventArgs());await editSeekTask;await editThumbTask;
        check(inEdit&&film.Selected?.Source.Originals==raw,"edit inherits verified NEF directory "+EditNotice.Text);
        CheckTailVolumeKey(check);
    }
}
