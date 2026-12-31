using Microsoft.UI.Xaml;
using System.Diagnostics;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static TimeKeys RoundTripRepair(TimeKeys data,TimeClip current)=>
        TimeKeys.Validate(JsonSerializer.Deserialize<TimeKeys>(JsonSerializer.SerializeToUtf8Bytes(data)),current);

    static void CheckRepairMath(Action<bool,string> check)
    {
        RepairStroke.Check(check);
        const int w=64,h=48;
        var origin=new StackOrigin([],[],Enumerable.Repeat(30,w).ToArray(),0,[],[]);
        var current=new TimeClip("","test",w,h,1,0,1,1,origin.Boundary,["a","b","c"],new StackInput[3],null,origin);
        var recipe=TimeKeys.Create(current.Id);
        recipe.Tracks[2][0]=new TimeGrade(1,.5f,.6f);
        TimeKeys Paint(TimeKeys source,int overlay,int mode,int x,int y)=>
            MaskRepair.Apply(current,source,1,overlay,w,h,[new(mode,3,10,[new(x+.5f,y+.5f)])],_=>{},default);
        var legacy=RoundTripRepair(Paint(recipe,2,2,32,8),current);
        check(legacy.Version==11&&ProofMask.Render(current,legacy,1,2,w,h,default)[8*w+32]==0,"legacy gradient correction");
        var moving=GradeTrack.Create(1,2,0,GradePoint.Neutral with{X=.1f,Ev=1},0)
            .Set(2,GradePoint.Neutral with{X=.9f,Ev=1});
        var fixedKeys=RoundTripRepair(Paint(Paint(legacy.WithGrades([moving]),5,1,32,8),5,1,32,40),current);
        var pixels=Enumerable.Repeat((byte)100,w*h*8).ToArray();
        var preview=new Frame(Enumerable.Repeat((byte)100,w*h*4).ToArray(),w,h,w,h,"",0);
        foreach(var sample in new[]{legacy,fixedKeys})
        for(int i=0;i<3;i++)
        {
            var graded=new MasterRender(current,sample,0,3).Grade(i,w,h,0,pixels);
            var proxy=current.Apply(preview,sample,i);
            check(proxy.Bgra.Length==w*h*4&&graded.Rgb16.Length==w*h*6,"master and proxy gradients "+i);
            if(sample==legacy)continue;
            var alpha=ProofMask.Render(current,sample,i,5,w,h,default);
            check(alpha[8*w+32]==255&&alpha[40*w+32]==0,"fixed correction clipped to moving parent "+i);
        }
        foreach(int kind in new[]{3,4,5})
        {
            // Opposite stored polarity at adjacent keys. An erase must stay
            // erased through interpolation even if the endpoints are inverted.
            var a=new TimeSelection(w,h,new()){Packed=TimeSelection.Compress(Enumerable.Repeat((byte)240,w*h).ToArray())};
            var b=new TimeSelection(w,h,new(),true){Packed=TimeSelection.Compress(Enumerable.Repeat((byte)45,w*h).ToArray())};
            var local=GradeTrack.Create(1,kind,0,GradePoint.Neutral,0) with{Masks=new(){{0,a},{2,b}}};
            var mixed=fixedKeys.WithGrades([moving,local]);
            var changed=RoundTripRepair(Paint(mixed,6,2,19,12),current);
            for(int i=0;i<3;i++)
            {
                var old=ProofMask.Render(current,mixed,i,6,w,h,default);
                var updated=ProofMask.Render(current,changed,i,6,w,h,default);
                var draft=RepairDraft.Begin(current,mixed,i,6,w,h,old,default);
                var dab=new RepairStroke(2,3,10,[new(19.5f,12.5f)]);
                var display=draft.Preview(w,h,[dab],default).Display;
                check(old[12*w+19]>200&&updated[12*w+19]==0&&updated[10*w+10]==old[10*w+10]&&
                    updated[40*w+19]==0&&Math.Abs(updated[10*w+10]-display[10*w+10])<=1&&display[12*w+19]==0,
                    $"inversion, parent clipping, corrected selection {kind} at {i}");
            }
            var original=ProofMask.Render(current,changed,1,5,w,h,default);
            var draftGeo=RepairDraft.Begin(current,changed,1,5,w,h,original,default);
            var erase=new RepairStroke(2,3,10,[new(32.5f,8.5f)]);
            var fill=erase with{Mode=1};
            var step=draftGeo.Preview(w,h,[erase],default).Current.Preview(w,h,[fill],default);
            check(step.Display.SequenceEqual(draftGeo.Preview(w,h,[erase,fill],default).Display)&&
                step.Display[8*w+32]==255,"gradient incremental stroke matches replay");
        }
        bool rejected=false;
        try{TimeKeys.Validate(fixedKeys with{Version=10},current);}catch(InvalidDataException){rejected=true;}
        check(rejected&&fixedKeys.WithoutEdge().Grades![0].Repair==null,"reject wrong version and remove detail coherently");
    }

    async Task CheckRepair29(string[] args,StreamWriter log,Action<bool,string> check)
    {
        bool day=args[0] is "--repair29-day" or "--guide30-day";
        bool guided=args[0].StartsWith("--guide30");
        if(guided&&day)CheckGuideMath(check);
        if(day)CheckRepairMath(check);
        string tag=day?"day":"night";
        var ct=CancellationToken.None;
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int mid=cut.Start+cut.Count/2;
        await ReturnToTime(cut.Source,mid);await timeStripTask;await timeSeekTask;
        var current=clip!;
        check(ProofOpen.IsEnabled&&keys.Edge!=null&&timeLoaded==mid,$"{current.Count} frames at {mid+1} "+TimeNotice.Text);
        ProofEnter(ProofOpen,e);await proofTask;
        if(!day)proofRoot=args[2];
        var timer=Stopwatch.StartNew();
        await RunProof();
        check(proofCurrent!=null&&proofSource!=null,$"original {timer.Elapsed.TotalSeconds:F2}s "+ProofStatus.Text);
        int w=proofCurrent!.Width,h=proofCurrent.Height;
        var retained=proofSource;
        ProofLayer.SelectedIndex=Array.IndexOf(proofLayers,day?3:1);await proofTask;
        ProofStyle.SelectedIndex=2;await proofTask;
        proofX=day?5580d/w:1980d/w;proofY=day?2080d/h:4640d/h;
        ProofScaleClick(ProofTwo,e);
        await BeginRepair();
        await Task.Delay(180);ProofPanel.UpdateLayout();PaintProof();
        check(repairing&&proofArea.Zoom==2&&proofAlpha!=null,"ready "+ProofStatus.Text);
        var p=RepairPosition(new(4,8),proofArea,1.5);
        check(p.X==proofArea.X+3&&p.Y==proofArea.Y+6,"DPI and crop origin");
        var before=proofAlpha!;
        string group=guided?"guide":"repair";
        if(guided)await CheckGuidedDraft(day,before,w,h,log,check);
        else await CheckOrdinaryDraft(day,before,w,log,check);
        var draft=proofAlpha!;
        if(day)
        {
            var previous=keys;
            RepairApplyClick(RepairApply,e);RepairApplyClick(RepairApply,e);await proofTask;
            check(ReferenceEquals(keys,previous)&&repairing&&!proofBusy&&repairStrokes.Count==(guided?1:2)&&
                proofAlpha==draft&&RepairApply.IsEnabled,"cancel keeps recipe and draft");
        }
        timer.Restart();
        await CommitRepair(false);
        check(!repairing&&timeDirty&&proofAlpha!.SequenceEqual(draft)&&proofSource==retained,
            $"committed mask exact, reused original {timer.Elapsed.TotalSeconds:F2}s "+ProofStatus.Text);
        await Snapshot($"{group}-{tag}-after.png");
        var sky=keys.Edge!.Sky.Decode(w*h,null);
        bool exact=true;
        for(int i=0;i<sky.Length;i++)if((day?255-sky[i]:sky[i])!=draft[i]){exact=false;break;}
        check(exact,"complementary native coverage");
        await CheckRepairEndpoints(current,mid,day,guided,w,h,sky,check);
    }

    async Task CheckOrdinaryDraft(bool day,byte[] before,int w,StreamWriter log,Action<bool,string> check)
    {
        string tag=day?"day":"night";
        RepairStroke clean=day?new(4,10,15,[new(5435.5f,1964.5f),new(5492.5f,1964.5f)]):
            new(3,44,15,[new(1830.5f,4540.5f),new(1960.5f,4565.5f),new(2130.5f,4565.5f)]);
        RepairStroke manual=day?new(1,12,20,[new(5434.5f,1967.5f),new(5492.5f,1961.5f)]):
            new(2,3,10,[new(2040.5f,4565.5f),new(2135.5f,4565.5f)]);
        RepairMode.SelectedIndex=clean.Mode-1;RepairRadius.Value=clean.Radius;RepairFeather.Value=clean.Feather;
        await Snapshot($"repair-{tag}-before.png");
        await ShowRepair(clean);var cleaned=proofAlpha!;
        await ShowRepair(null);
        check(repairStrokes.Count==0&&proofAlpha==before,"draft undo");
        await ShowRepair(pendingRedo[^1],redo:true);
        check(pendingRedo.Count==0&&proofAlpha!.SequenceEqual(cleaned),"draft redo exact");
        await ShowRepair(manual);
        await ShowRepair(null);check(proofAlpha!.SequenceEqual(cleaned),"undo replays previous stroke");
        await ShowRepair(manual);
        var draft=proofAlpha!;
        int changed=0,outside=0,filtered=0;
        for(int i=0;i<draft.Length;i++)
        {
            if(cleaned[i]!=before[i])filtered++;
            if(draft[i]==before[i])continue;
            changed++;
            int x=i%w,y=i/w;
            if(day?(x<5422||x>5504||y<1949||y>1980):(x<1786||x>2175||y<4496||y>4610))outside++;
        }
        int Residual(byte[] a)
        {
            int sum=0;
            for(int x=day?5436:2042;x<=(day?5490:2126);x++)
            for(int y=day?1959:4564;y<=(day?1969:4566);y++)
                sum+=day?255-a[y*w+x]:a[y*w+x];
            return sum;
        }
        log.WriteLine($"sky weight sum in test strip {Residual(before)} -> {Residual(cleaned)} -> {Residual(draft)}");
        check(Residual(draft)<Residual(before)&&changed>0&&outside==0,$"filtered {filtered}, total changed {changed}, outside {outside}");
        RepairMode.SelectedIndex=manual.Mode-1;RepairRadius.Value=manual.Radius;RepairFeather.Value=manual.Feather;
        await Snapshot($"repair-{tag}-draft.png");
    }

    async Task CheckRepairEndpoints(TimeClip current,int mid,bool day,bool guided,int w,int h,byte[] sky,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var e=new RoutedEventArgs();
        int t=Array.FindIndex(AllGrades,g=>g.Masks!=null&&g.Parent==1);
        var track=AllGrades[t];
        ProofLayer.SelectedIndex=Array.IndexOf(proofLayers,5+t);await proofTask;
        ProofScaleClick(ProofFour,e);await BeginRepair();
        int pos=Array.FindIndex(proofAlpha!,w*20,b=>b>128);
        check(repairing&&pos>=0,"local selection ready "+ProofStatus.Text);
        proofX=(double)(pos%w)/w;proofY=(double)(pos/w)/h;
        RepairMode.SelectedIndex=1;
        if(guided)
        {
            check(RepairGuide.Items.Count==5,"only applicable guides available on local mask");
            RepairGuide.SelectedIndex=(int)BrushGuide.Combined;
        }
        await ShowRepair(new(2,8,20,[new(pos%w+.5f,pos/w+.5f)]),ActiveGuide);
        check(proofAlpha![pos]==0&&repairStrokes.Count==1,"400% local erase");
        await CommitRepair(false);
        check(!repairing&&proofAlpha![pos]==0&&AllGrades[t].Masks!.Keys.SequenceEqual(track.Masks!.Keys)&&
            AllGrades[t].Masks!.Values.All(m=>m.Detail?.Retouched==true),"every local endpoint corrected "+ProofStatus.Text);
        await Task.Run(()=>VerifyPrecisionMaster(proofProxy!,proofCurrent!,day,check));
        if(day)await Task.Run(()=>new MasterRender(current,keys,mid,mid+1).Render(null,
            (_,image)=>check(proofCurrent!.Rgb16.SequenceEqual(image.Rgb16),"independent master RGB16 byte exact"),_=>{},ct));
        var saved=await Task.Run(()=>RoundTripRepair(keys,current));
        var editor=new EditProxy();
        var source=new EditSource(current,saved,proofRoot);
        foreach(int i in new[]{0,mid,current.Count-1})
        {
            var local=await Task.Run(()=>ProofMask.Render(current,saved,i,5+t,w,h,ct));
            if(guided)
            {
                var alpha=await Task.Run(()=>ProofMask.Render(current,saved,i,1,w,h,ct));
                check(alpha.SequenceEqual(sky),$"native sky unchanged across timeline {i+1}");
            }
            check(local[pos]==0&&current.Apply(await current.Read(i,1280,ct),keys,i).Bgra.SequenceEqual((await editor.Read(source,i,ct)).Bgra),
                $"saved correction and editor proxy exact {i+1}");
        }
        await CommitRepair(true);
        check(!repairing&&proofAlpha![pos]>128&&keys.Edge!.Sky.Digest==saved.Edge!.Sky.Digest&&CanReplayProof(true)&&CanReplayProof(false),
            "undo only local repair "+ProofStatus.Text);
        if(guided&&day)
        {
            await CommitRepair(true,true);
            check(proofAlpha![pos]==0&&!CanReplayProof(true),"redo committed original repair");
            await CommitRepair(true);
        }
        ProofExit(ProofClose,e);await timeSeekTask;
        check(timeDirty&&proofSource==null&&!timeBusy,"release original and preserve unsaved state");
        if(guided&&day)
        {
            check(earlierMasks.Count==1&&laterMasks.Count==1,"proof history available after exit");
            JumpToMask(0);
            check(keys.Edge!.Sky.Digest!=saved.Edge!.Sky.Digest,"rewind first sky correction outside proof");
            JumpToMask(2);await timeSeekTask;
            check(keys.Edge!.Sky.Digest==saved.Edge!.Sky.Digest&&
                ProofMask.Render(current,keys,mid,5+t,w,h,ct)[pos]==0,"redo both original corrections from list");
        }
    }
}
