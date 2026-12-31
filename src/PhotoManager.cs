using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly MaskShelf photoShelf=new();
    readonly MaskHistoryPicker photoHistoryPicker=new();

    sealed record PhotoState(Recipe Basic,int ManualTemperature,PhotoAdjustment[] Items,SkyMask? Mask,
        int Selected,int Part,bool Refine,Framing? Crop);
    readonly UndoHistory<PhotoState> photoHistory=new();
    List<UndoHistory<PhotoState>.Step> maskUndo=>photoHistory.Before;
    List<UndoHistory<PhotoState>.Step> maskRedo=>photoHistory.After;

    void InitializePhotoManager()
    {
        PhotoShelfHost.Content=photoShelf;
        photoShelf.Selected+=SelectPhotoMask;
        photoShelf.Toggled+=TogglePhotoMask;
        photoShelf.NewGroup+=CreatePhotoMaskGroup;
        photoShelf.MovedToGroup+=(index,group)=>MovePhotoMaskToGroup(index,group);
        photoShelf.GroupToggled+=TogglePhotoMaskGroup;
        PhotoHistoryHost.Content=photoHistoryPicker;
        photoHistoryPicker.Jump+=JumpPhotoHistory;
    }

    void RefreshPhotoShelf()
    {
        var numbers=new int[3];
        var rows=new MaskRow[photoGradeItems.Count-3];
        for(int i=3;i<photoGradeItems.Count;i++)
        {
            var item=photoGradeItems[i];
            string parent=item.Parent switch{1=>"天空",2=>"地景",_=>"全局"};
            int kind=item.Kind==3&&item.Parts is [{Kind:4 or 5} first,..]?first.Kind:item.Kind;
            rows[i-3]=new(i,PhotoLabel(item,++numbers[item.Parent]),parent+" · "+ShapeName(kind),item.Hidden,item.Group,item.GroupHidden);
        }
        photoShelf.Sync(rows,photoGradeSelected);
    }

    void RefreshPhotoMaskLists()
    {
        bool old=photoGradeSync;
        photoGradeSync=true;
        PhotoGradeList.ItemsSource=photoOptions.Select((i,n)=>PhotoLabel(photoGradeItems[i],n)).ToArray();
        PhotoGradeList.SelectedIndex=Array.IndexOf(photoOptions,photoGradeSelected);
        RefreshPhotoShelf();
        photoGradeSync=old;
    }

    bool CanManagePhotoMasks=>ready&&!closed&&!photoGradeSync&&!photoSaving&&!photoNaming&&photoGradeSource!=null;

    void SelectPhotoMask(int index)
    {
        if(!CanManagePhotoMasks||index<3||index>=photoGradeItems.Count)return;
        if(photoWarpGroup!=null){photoWarpGroup=null;Draw();}
        if(index==photoGradeSelected)return;
        int previous=PhotoGradeOverlayIndex;
        photoGradeSelected=index;
        RefreshPhotoGradeList();
        if(previous!=PhotoGradeOverlayIndex)QueuePhotoGradeOverlay();
    }

    void TogglePhotoMask(int index)
    {
        if(!CanManagePhotoMasks||index<3||index>=photoGradeItems.Count)return;
        CancelPhotoGesture();
        var item=photoGradeItems[index];
        int number=Enumerable.Range(3,index-2).Count(i=>photoGradeItems[i].Parent==item.Parent);
        RememberMask((item.Hidden?"显示 · ":"隐藏 · ")+PhotoLabel(item,number));
        photoGradeItems[index]=item with{Hidden=!item.Hidden};
        RefreshPhotoShelf();
        ChangePhotoGrade();
    }

    PhotoAdjustment? FindPhotoMaskRow(int index)=>
        CanManagePhotoMasks&&index>=3&&index<photoGradeItems.Count?photoGradeItems[index]:null;

    async void CreatePhotoMaskGroup(int index)
    {
        if(FindPhotoMaskRow(index) is not {} item)return;
        string? group=null;
        photoNaming=true;
        try{group=await MaskGroups.Prompt(Root.XamlRoot,photoGradeItems.Select(t=>t.Group));}
        catch(Exception ex){if(!closed)Warn(ex.Message);}
        finally{photoNaming=false;}
        if(group!=null&&ReferenceEquals(FindPhotoMaskRow(index),item))
            MovePhotoMaskToGroup(index,group,create:true);
    }

    void MovePhotoMaskToGroup(int index,string? group,bool create=false)
    {
        if(FindPhotoMaskRow(index) is not {} item||item.Group==group)return;
        var member=group==null?null:photoGradeItems.Find(t=>t.Group==group);
        if(group!=null&&(!MaskGroups.ValidName(group)||(create?member!=null:member==null)))return;
        CancelPhotoGesture();
        RememberMask(MaskGroups.MoveLabel(item.Group,group,create));
        photoGradeItems[index]=item with{Group=group,GroupHidden=member?.GroupHidden??false};
        RefreshPhotoShelf();
        ChangePhotoGrade();
    }

    void TogglePhotoMaskGroup(string group)
    {
        if(!CanManagePhotoMasks||photoGradeItems.Find(t=>t.Group==group) is not {} member)return;
        CancelPhotoGesture();
        bool hidden=!member.GroupHidden;
        RememberMask(MaskGroups.ToggleLabel(group,hidden));
        for(int i=3;i<photoGradeItems.Count;i++)
            if(photoGradeItems[i].Group==group)photoGradeItems[i]=photoGradeItems[i] with{GroupHidden=hidden};
        RefreshPhotoShelf();
        ChangePhotoGrade();
    }

    void ResetPhotoHistory()=>photoHistory.Clear();

    PhotoState PhotoSnapshot()=>new(CurrentRecipe,(int)Temperature.Value,photoGradeItems.ToArray(),
        photoMatte,photoGradeSelected,photoPart,photoRefine,photoCrop);

    bool SamePhoto(PhotoState state)=>state.Basic==CurrentRecipe&&state.ManualTemperature==(int)Temperature.Value&&
        state.Crop==photoCrop&&state.Refine==photoRefine&&ReferenceEquals(state.Mask??photoAuto,photoMatte)&&
        SamePhotoItems(state.Items);
    bool SamePhotoItems(PhotoAdjustment[] items)=>items.Length==photoGradeItems.Count&&
        items.Zip(photoGradeItems).All(pair=>{
            var (a,b)=pair;
            if(ReferenceEquals(a,b))return true;
            if((a with{Point=b.Point,Tones=b.Tones,Parts=b.Parts})!=b||!a.Point.SameValues(b.Point)||
                !(a.Tones??[]).SequenceEqual(b.Tones??[])||(a.Parts?.Length??0)!=(b.Parts?.Length??0))return false;
            return (a.Parts??[]).Zip(b.Parts??[]).All(parts=>{
                var (l,r)=parts;
                return ReferenceEquals(l,r)||(l with{Shape=r.Shape,Path=r.Path})==r&&
                    l.Shape.SameValues(r.Shape)&&l.Path.SequenceEqual(r.Path);
            });
        });

    void RememberBasic(object sender,double old)
    {
        if(original==null||closed)return;
        string title=ReferenceEquals(sender,Exposure)?"曝光":ReferenceEquals(sender,Contrast)?"对比度":ReferenceEquals(sender,Temperature)?"色温":"白平衡";
        photoHistory.Record("调整"+title,()=>{
            var state=PhotoSnapshot();
            var basic=state.Basic;
            if(ReferenceEquals(sender,Exposure))basic=basic with{Exposure=old};
            else if(ReferenceEquals(sender,Contrast))basic=basic with{Contrast=(int)old};
            else if(ReferenceEquals(sender,Temperature))basic=basic with{Kelvin=White.SelectedIndex==0?0:(int)old};
            else basic=basic with{Kelvin=old==0?0:state.ManualTemperature};
            return state with{Basic=basic,ManualTemperature=ReferenceEquals(sender,Temperature)?(int)old:state.ManualTemperature};
        },ReferenceEquals(sender,White)?null:title,DraggingControl||sliderPointer!=null);
        UpdateHistory();
    }
    void RememberMask(string label,string? group=null)
    {
        photoHistory.Record(label,PhotoSnapshot,group==null?null:$"{photoGradeSelected}/{photoPart}/{group}",DraggingControl);
        UpdateHistory();
    }
    string[] PhotoHistoryLabels()=>photoHistory.Labels();
    void UpdateHistory()
    {
        PhotoUndo.IsEnabled=maskUndo.Count>0;
        PhotoRedo.IsEnabled=maskRedo.Count>0;
        photoHistoryPicker.Sync(PhotoHistoryLabels(),maskUndo.Count);
        RefreshHistory();
    }

    void PhotoUndoClick(object sender,RoutedEventArgs e)=>MaskHistory(false);
    void PhotoRedoClick(object sender,RoutedEventArgs e)=>MaskHistory(true);
    void MaskHistory(bool redo)=>JumpPhotoHistory(maskUndo.Count+(redo?1:-1));

    void JumpPhotoHistory(int index)
    {
        if(original==null||closed||photoGradeSync||photoSaving||photoNaming||index<0||
            index==photoHistory.Position||index>photoHistory.Count)return;
        CancelPhotoGesture();
        var state=photoHistory.MoveTo(index,PhotoSnapshot());
        bool render=changed||CurrentRecipe!=state.Basic;
        if(render)
        {
            settle.Stop();refining=false;FinishLive();
            detail.Cancel();CancelPhotoGrade(false);
        }
        updating=true;
        try
        {
            SetPhotoColor(state.Basic.Color);
            Exposure.Value=state.Basic.Exposure;
            Contrast.Value=state.Basic.Contrast;
            Temperature.Value=state.ManualTemperature;
            White.SelectedIndex=state.Basic.Kelvin==0?0:1;
        }
        finally{updating=false;}
        photoGradeItems.Clear();
        photoGradeItems.AddRange(state.Items);
        if(photoCrop!=state.Crop)
        {
            photoCrop=state.Crop;photoSourceView=false;
            layer=Layer.Developed;zoom=offsetX=offsetY=0;
        }
        photoRefine=state.Refine;
        photoMatte=state.Mask??photoAuto;
        photoGradeSelected=state.Selected;
        RefreshBoundaryNote();
        RefreshPhotoGradeList();
        SetPhotoPart(state.Part);
        Labels();ShowPhotoGrade();
        if(render)
        {
            photoGradeVersion++;photoMaster=null;photoGradeDisplay=null;photoGradeMaskDisplay=null;
            Schedule(false);
        }
        else ChangePhotoGrade();
        UpdateHistory();
    }
}
