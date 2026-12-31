namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record StackEditState(int Sky,int Ground,int Feather,int Format,bool Cpu,bool Adaptive,
        int[] Boundary,string BoundaryLabel,MeteorTrail[] Lines,bool[] Selected,int Index,StackInput[] Inputs,RawStyle? Color);
    readonly UndoHistory<StackEditState> stackHistory=new();
    bool restoringStack;

    // A job owns its plan and output. Only the editable recipe is reversible.
    StackEditState StackSnapshot()=>new(SkyN,LandN,(int)Feather.Value,BatchFormat.SelectedIndex,
        StackCpu.IsChecked==true,BatchAdaptive.IsChecked==true,[..skyLine],MaskType.Text,
        [..candidates],[..selectedTrails],trailIndex,stackFiles,stackColor);

    bool SameStack(StackEditState s)=>s.Color==stackColor&&s.Sky==SkyN&&s.Ground==LandN&&s.Feather==(int)Feather.Value&&
        s.Format==BatchFormat.SelectedIndex&&s.Cpu==(StackCpu.IsChecked==true)&&s.Adaptive==(BatchAdaptive.IsChecked==true)&&
        s.Boundary.SequenceEqual(skyLine)&&s.Lines.SequenceEqual(candidates)&&s.Selected.SequenceEqual(selectedTrails);

    void RememberStack(string title,Func<StackEditState,StackEditState>? previous=null,string? slider=null)
    {
        if(!ready||restoringStack||closed)return;
        stackHistory.Record(title,()=>previous==null?StackSnapshot():previous(StackSnapshot()),slider,DraggingControl);
        RefreshHistory();
    }

    void ReplayStack(int index)
    {
        var current=StackSnapshot();
        var state=stackHistory.MoveTo(index,current);
        bool radius=current.Sky!=state.Sky||current.Ground!=state.Ground;
        bool ridge=!state.Boundary.SequenceEqual(skyLine);
        bool invalidate=state.Color!=stackColor||radius||ridge||state.Feather!=current.Feather||state.Format!=current.Format||
            !state.Lines.Where((_,i)=>state.Selected[i]).SequenceEqual(ChosenTrails());
        restoringStack=true;
        try
        {
            if(invalidate)InvalidateResult();
            else DetachPendingBatch();
            if(state.Cpu!=current.Cpu){stackEngine?.Dispose();stackEngine=null;}
            SetStackColor(state.Color);
            SkyRadius.Value=state.Sky;GroundRadius.Value=state.Ground;Feather.Value=state.Feather;
            BatchFormat.SelectedIndex=state.Format;
            StackCpu.IsChecked=state.Cpu;BatchAdaptive.IsChecked=state.Adaptive;
            skyLine=state.Boundary;MaskType.Text=state.BoundaryLabel;
            if(ridge){stackMode=StackViewMode.Mask;StackPen.IsChecked=false;}
            ClearTrails();
            if(radius&&!batchMode&&centerInput!=null)
                inputTask=RefreshInputs(state.Inputs.Length==2*Radius+1?state.Inputs:null);
            if(state.Lines.Length>0&&beforeStack!=null&&state.Lines.All(t=>t.Index>=0&&t.Index<TrailInputs.Length))
            {
                candidates=state.Lines;selectedTrails=state.Selected;trailIndex=state.Index;
                continuing=MeteorTrail.Continuing(candidates,beforeStack.PixelWidth,beforeStack.PixelHeight);
                ReviewTrail();
            }
        }
        finally{restoringStack=false;}
        RefreshTracks();StackControls();DrawStack();
    }
}
