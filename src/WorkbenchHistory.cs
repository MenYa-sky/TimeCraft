using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // The active document owns its edits. A tab change must never silently
    // rewind a different photo, time sequence or film behind the current view.
    IEditHistory CurrentActions=>workspace switch
    {
        Workbench.Library=>libraryHistory,
        Workbench.Stack=>stackHistory,
        Workbench.Time when tracking!=null=>tracking.Review,
        Workbench.Time=>timeHistory,
        Workbench.Edit=>film.Actions,
        _=>photoHistory
    };
    bool InProof=>inTime&&ProofPanel.Visibility==Visibility.Visible;
    bool HistoryBlocked=>framingOpen||surveyOpen||!ready||closed||projectCommand||projectFault||closePrompt||librarySending||
        workspace switch
        {
            Workbench.Library=>libraryScan!=null||libraryUpdating,
            Workbench.Stack=>StackLocked||stackDrag||restoringStack,
            Workbench.Photo=>photoSaving||photoNaming||photoPointer!=null||sliderPointer!=null||updating||photoGradeSync,
            Workbench.Time when tracking is {} s=>s.Pointer!=null||s.Job!=null||s.Result==null||s.Showing<0,
            Workbench.Time when InProof=>proofBusy||proofSource==null||repairPointer!=null,
            Workbench.Time=>timeBusy||timeUpdating||timeMaskNaming||gradePointer!=null||strokeId!=null||lightReferencePointer!=null||motionDrag!=null,
            _=>editBusy||editUpdating
        };

    uint? historyPointer;
    bool DraggingControl=>historyPointer!=null;
    void InitializeHistory()
    {
        foreach(var (key,mods,forward) in new[]{
            (VirtualKey.Z,VirtualKeyModifiers.Control,false),
            (VirtualKey.Y,VirtualKeyModifiers.Control,true),
            (VirtualKey.Z,VirtualKeyModifiers.Control|VirtualKeyModifiers.Shift,true)})
        {
            var shortcut=new KeyboardAccelerator{Key=key,Modifiers=mods};
            shortcut.Invoked+=(_,e)=>{
                if(TextEditing(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject))return;
                e.Handled=ReplayEdit(forward);
            };
            Root.KeyboardAccelerators.Add(shortcut);
        }
        // Controls often handle pointer events before they reach the root.
        Root.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler((_,e)=>{
            if(!e.Pointer.IsInContact)return;
            for(var item=e.OriginalSource as DependencyObject;item!=null;item=VisualTreeHelper.GetParent(item))
            {
                if(item is Slider or Canvas||ReferenceEquals(item,StackStage))
                {
                    historyPointer=e.Pointer.PointerId;
                    break;
                }
            }
        }),true);
        void Finish(object sender,PointerRoutedEventArgs e)
        {
            if(historyPointer==e.Pointer.PointerId)FinishHistoryGesture();
        }
        Root.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler(Finish),true);
        Root.AddHandler(UIElement.PointerCanceledEvent,new PointerEventHandler(Finish),true);
        Root.AddHandler(UIElement.PointerCaptureLostEvent,new PointerEventHandler(Finish),true);
        Activated+=(_,e)=>{if(e.WindowActivationState==WindowActivationState.Deactivated)FinishHistoryGesture();};
        timer.Tick+=(_,_)=>{
            if(!DraggingControl)CurrentActions.ExpireGroup();
            RefreshHistory();
        };
        RefreshHistory();
    }
    static bool TextEditing(DependencyObject? focus)
    {
        for(var item=focus;item!=null;item=VisualTreeHelper.GetParent(item))
            if(item is TextBox or RichEditBox or PasswordBox or NumberBox or ContentDialog)return true;
        return false;
    }
    void FinishHistoryGesture()
    {
        if(historyPointer==null)return;
        historyPointer=null;
        if(workspace==Workbench.Photo)
        {
            photoHistory.FinishDrag(SamePhoto);
            UpdateHistory();
        }
        else if(stacking)stackHistory.FinishDrag(SameStack);
        else if(inTime&&tracking==null)FinishTimeGesture();
        else CurrentActions.EndGroup();
        RefreshHistory();
    }
    string? HistoryAction(bool forward)
    {
        if(HistoryBlocked)return null;
        if(InProof)
        {
            if(repairing)return (forward?pendingRedo.Count:repairStrokes.Count)>0?"原片修正笔画":null;
            if(!CanReplayProof(forward))return null;
        }
        return CurrentActions.Next(forward);
    }
    (string? Back,string? Forward,bool Menu)? lastHistoryButtons;
    void RefreshHistory()
    {
        if(!ready||closed)return;
        string? back=HistoryAction(false),forward=HistoryAction(true);
        bool menu=!InProof&&(back!=null||forward!=null);
        if(lastHistoryButtons==(back,forward,menu))return;
        lastHistoryButtons=(back,forward,menu);
        void Sync(Button button,string verb,string? title,string shortcut)
        {
            button.IsEnabled=title!=null;
            string text=title==null?verb:verb+" · "+title;
            AutomationProperties.SetName(button,text);
            ToolTipService.SetToolTip(button,$"{text}    {shortcut}");
        }
        Sync(UndoEdit,"撤销",back,"Ctrl+Z");
        Sync(RedoEdit,"重做",forward,"Ctrl+Y / Ctrl+Shift+Z");
        ShowEdits.IsEnabled=menu;
    }
    void HistoryButton(object sender,RoutedEventArgs e)
    {
        FinishHistoryGesture();
        ReplayEdit(ReferenceEquals(sender,RedoEdit));
    }
    bool ReplayEdit(bool forward)
    {
        if(DraggingControl||HistoryAction(forward)==null)return false;
        if(InProof)
        {
            if(repairing)proofTask=forward?ShowRepair(pendingRedo[^1],redo:true):ShowRepair(null);
            else proofTask=CommitRepair(true,forward);
            RefreshHistory();
            return true;
        }
        return JumpHistory(CurrentActions.Position+(forward?1:-1));
    }
    bool JumpHistory(int index)
    {
        var history=CurrentActions;
        if(HistoryBlocked||InProof||index<0||index>history.Count||index==history.Position)return false;
        long revision=history.Revision;
        switch(workspace)
        {
            case Workbench.Library: ReplayLibrary(index);break;
            case Workbench.Photo: JumpPhotoHistory(index);break;
            case Workbench.Stack: ReplayStack(index);break;
            case Workbench.Time when tracking is {} s: ReplayReview(s,index);break;
            case Workbench.Time: JumpToMask(index);break;
            case Workbench.Edit: ModifyFilm(()=>film.GoTo(index));break;
        }
        RefreshHistory();
        return history.Revision!=revision;
    }
    void ShowEditHistory(object sender,RoutedEventArgs e)
    {
        if(HistoryBlocked||InProof)return;
        var history=CurrentActions;
        long revision=history.Revision;
        var menu=new MenuFlyout();
        var labels=history.Labels();
        for(int i=labels.Length-1;i>=0;i--)
        {
            int step=i;
            var item=new MenuFlyoutItem{Text=$"{step:00}   {labels[i]}"};
            if(i==history.Position)item.Icon=new FontIcon{Glyph="\uE73E"};
            else item.Click+=(_,_)=>{
                if(ReferenceEquals(history,CurrentActions)&&history.Revision==revision)JumpHistory(step);
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(ShowEdits);
    }
}
