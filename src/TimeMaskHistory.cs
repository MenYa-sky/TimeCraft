using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Tracks, meter fits and masks are replaced on edit. History never owns
    // frame buffers, decoded planes, preview workers or export destinations.
    sealed record TimeState(TimeKeys Keys,int Layer,int Tab,Guid[] Selection,bool SelectionView,
        bool Ground,LightAnalysisOptions? Draft,SkyUndoState? UndoSky,string? Originals,Guid Session,
        bool Changed,bool Transferred,long SaveEpoch);

    readonly UndoHistory<TimeState> timeHistory=new();
    List<UndoHistory<TimeState>.Step> earlierMasks=>timeHistory.Before;
    List<UndoHistory<TimeState>.Step> laterMasks=>timeHistory.After;
    readonly MaskHistoryPicker timeMaskHistory=new();
    Guid proofSession;
    long timeSaveEpoch;
    bool maskHistoryTrimmed=>timeHistory.Trimmed;

    void InitializeTimeHistory()
    {
        TimeHistoryHost.Content=timeMaskHistory;
        timeMaskHistory.Jump+=JumpToMask;
    }

    void ClearMaskSteps()
    {
        timeHistory.Clear();
        proofSession=Guid.Empty;
        RefreshHistory();
    }

    TimeState CaptureTimeState()=>new(keys,activeLayer,gradeTab,[..gradeSelections],gradeSelectionView,
        meterGround,lightDraft,undoSky,timeBatchOriginals,proofSession,timeChanged,timeTransferred,timeSaveEpoch);

    // Charge shared compressed maps once. Never force a lazy selection or
    // decompress a full-resolution plane just to update the history menu.
    static long HistoryBytes(IEnumerable<TimeState> items)
    {
        var seen=new HashSet<object>(ReferenceEqualityComparer.Instance);
        long total=0;
        void Plane(EdgePlane? map)
        {
            if(map!=null&&seen.Add(map))total+=map.Packed.Length;
        }
        void Geometry(GradientRepair? fix){Plane(fix?.Floor);Plane(fix?.Keep);Plane(fix?.Basis?.Floor);Plane(fix?.Basis?.Keep);}
        void Map(SkyMask? mask,EdgeSet? edge)
        {
            if(mask!=null&&seen.Add(mask.Sky))total+=mask.Sky.Length;
            Plane(edge?.Sky);Geometry(edge?.Upper);Geometry(edge?.Lower);
        }
        void Values(float[] array){if(seen.Add(array))total+=4L*array.Length;}
        void Band(LightBand band)
        {
            if(!seen.Add(band))return;
            Values(band.Levels);Values(band.Correction);
            if(band.FullLayer!=null)Values(band.FullLayer);
            if(band.ExposureHints is {} hints&&seen.Add(hints))total+=hints.Length;
            if(seen.Add(band.Events))total+=band.Events.Length;
            if(seen.Add(band.Manual))total+=band.Manual.Length;
            foreach(var pass in band.Rendered??[])Values(pass);
        }
        foreach(var state in items)
        {
            var recipe=state.Keys;
            if(state.UndoSky is {} undo)Map(undo.Mask,undo.Edge);
            if(!seen.Add(recipe))continue;
            Map(recipe.Mask,recipe.Edge);
            if(recipe.Light is {} light&&seen.Add(light))
            {
                if(seen.Add(light.Samples))total+=48L*light.Samples.Length;
                Values(light.Correction);
                if(light.Layers is {} split){Band(split.Sky);Band(split.Ground);}
            }
            total+=recipe.Parameters?.Bytes(seen)??0;
            foreach(var basic in recipe.Tracks)if(seen.Add(basic))total+=24L*basic.Count;
            foreach(var track in recipe.Grades??[])
            {
                if(!seen.Add(track))continue;
                if(track.Motion is {} motion&&seen.Add(motion))total+=96L*motion.Frames.Count;
                total+=track.Parameters?.Bytes(seen)??0;
                if(seen.Add(track.Keys))total+=272L*track.Keys.Count;
                if(track.Tones!=null)
                    foreach(var channel in track.Tones.Values)if(seen.Add(channel))total+=8L*channel.Count;
                Geometry(track.Repair);
                if(track.Masks==null)continue;
                foreach(var selection in track.Masks.Values)
                {
                    if(!seen.Add(selection))continue;
                    total+=selection.StoredLength;Plane(selection.Detail);
                    if(selection.Basis is {} source&&seen.Add(source)){total+=source.StoredLength;Plane(source.Detail);}
                }
            }
        }
        return total;
    }

    void TrimTimeHistory()
    {
        while(timeHistory.Count>1&&HistoryBytes(earlierMasks.Concat(laterMasks).Select(s=>s.State))>256_000_000)
            timeHistory.TrimFarthest();
    }

    void RememberTimeMask(string title,string? group=null)
    {
        string? token=group==null?null:$"{activeLayer}/{gradeTab}/{SelectedGrade}/{frameIndex}/{group}";
        var revision=timeHistory.Revision;
        timeHistory.Record(title,CaptureTimeState,token,DraggingControl||gradePointer!=null);
        if(revision==timeHistory.Revision)return;
        if(token==null||!DraggingControl)TrimTimeHistory();
        RefreshHistory();
    }

    // Only grouped controls can reach this comparison. Never force a lazy
    // coverage plane, read a source frame, or re-run a fit to compare a drag.
    static bool SameGradeKeys(GradeTrack a,GradeTrack b)
    {
        if(ReferenceEquals(a,b))return true;
        if((a with{Keys=b.Keys,Tones=b.Tones,Parameters=b.Parameters})!=b||a.Keys.Count!=b.Keys.Count||!KeyChannels.Same(a.Parameters,b.Parameters)||
            (a.Tones?.Count??0)!=(b.Tones?.Count??0))return false;
        return a.Keys.Zip(b.Keys).All(p=>p.First.Key==p.Second.Key&&p.First.Value.SameValues(p.Second.Value))&&
            (a.Tones==null||a.Tones.All(k=>b.Tones!.TryGetValue(k.Key,out var points)&&points.SequenceEqual(k.Value)));
    }
    static bool SameLightControls(LightCurve? a,LightCurve? b)
    {
        if(ReferenceEquals(a,b))return true;
        if(a==null||b==null||(a with{Correction=b.Correction,Layers=b.Layers})!=b)return false;
        if(a.Layers is not {} x||b.Layers is not {} y)return a.Layers==b.Layers;
        static bool SameBand(LightBand l,LightBand r)=>
            (l with{Correction=r.Correction,Rendered=r.Rendered})==r;
        return (x with{Sky=y.Sky,Ground=y.Ground})==y&&SameBand(x.Sky,y.Sky)&&SameBand(x.Ground,y.Ground);
    }
    void FinishTimeGesture()
    {
        if(!timeHistory.Grouped)return;
        TimeState? restored=null;
        timeHistory.FinishDrag(state=>{
            var k=state.Keys;
            if((k with{Tracks=keys.Tracks,Grades=keys.Grades,Light=keys.Light,Parameters=keys.Parameters})!=keys||
                !KeyChannels.Same(k.Parameters,keys.Parameters)||
                !SameLightControls(k.Light,keys.Light)||
                !k.Tracks.Zip(keys.Tracks).All(p=>p.First==p.Second||p.First.SequenceEqual(p.Second))||
                (k.Grades?.Length??0)!=AllGrades.Length||
                !(k.Grades??[]).Zip(AllGrades).All(p=>SameGradeKeys(p.First,p.Second)))return false;
            restored=state;
            return true;
        });
        if(restored==null)
        {
            long revision=timeHistory.Revision;
            TrimTimeHistory();
            if(revision!=timeHistory.Revision)SyncTimeHistory();
            return;
        }
        keys=restored.Keys;timeChanged=restored.Changed;timeTransferred=restored.Transferred;
        TimeControls();SeekTime(frameIndex);SyncTimeHistory();
    }

    void SyncTimeHistory()
    {
        MaskUndoButton.IsEnabled=earlierMasks.Count>0;
        MaskRedoButton.IsEnabled=laterMasks.Count>0;
        timeMaskHistory.Sync(timeHistory.Labels(),timeHistory.Position);
    }

    void TimeMaskUndoClick(object sender,RoutedEventArgs e)=>JumpToMask(timeHistory.Position-1);
    void TimeMaskRedoClick(object sender,RoutedEventArgs e)=>JumpToMask(timeHistory.Position+1);
    TimeState? ProofStep(bool forward)=>(forward?laterMasks:earlierMasks).LastOrDefault()?.State;
    bool CanReplayProof(bool forward)=>proofSession!=Guid.Empty&&ProofStep(forward)?.Session==proofSession;

    void TransferStep(bool forward)
    {
        timeHistory.MoveTo(timeHistory.Position+(forward?1:-1),CaptureTimeState());
        TrimTimeHistory();
    }

    void JumpToMask(int index)
    {
        if(timeBusy||clip==null||!inTime||timeMaskNaming||index<0||index>timeHistory.Count||
            index==timeHistory.Position)return;
        StopTimePlay();EndLightReference();EndBrush();CancelGradeMaskGesture();CancelMotionDrag();
        var target=timeHistory.MoveTo(index,CaptureTimeState());
        TrimTimeHistory();
        bool sameRecipe=ReferenceEquals(keys,target.Keys);
        if(keys.Crop!=target.Keys.Crop)timeSourceView=false;
        keys=target.Keys;undoSky=target.UndoSky;timeBatchOriginals=target.Originals;
        activeLayer=target.Layer;gradeTab=target.Tab;
        target.Selection.CopyTo(gradeSelections,0);
        gradeSelectionView=target.SelectionView;meterGround=target.Ground;lightDraft=target.Draft;
        timeWarpGroup=null;TimeWarp.IsChecked=false;
        overlayTime=compareLight=originalTime=false;
        // An explicit save/transfer made after this step supersedes its clean flag.
        if(!sameRecipe)
        {
            timeChanged=target.SaveEpoch!=timeSaveEpoch||target.Changed;
            timeTransferred=target.SaveEpoch==timeSaveEpoch&&target.Transferred;
            timeSelection++;
        }
        TimeControls();SeekTime(frameIndex);SyncTimeHistory();
        TimeMessage($"已恢复到延时编辑第 {timeHistory.Position} 步");
    }
}
