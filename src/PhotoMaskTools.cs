using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    SkyMask? photoAuto;
    string photoIdentity="";
    int photoPart=-1,photoTool;
    bool photoToolSync;
    PhotoAdjustment PhotoItem=>photoGradeItems[photoGradeSelected];
    PhotoPart[] PhotoComponents=>PhotoItem.Parts??[];
    PhotoPart? PhotoComponent=>photoPart>=0&&photoPart<PhotoComponents.Length?PhotoComponents[photoPart]:null;
    int PhotoKind=>PhotoComponent?.Kind??PhotoItem.Kind;
    GradePoint PhotoPoint=>PhotoComponent?.Shape??PhotoItem.Point;
    bool PhotoEditing=>ready&&!photoSaving&&photoGradeSource!=null&&PhotoGradePanel.IsExpanded&&PhotoSourceSpace&&photoRenderedCrop==null&&
        layer is Layer.Developed or Layer.Split;
    bool PhotoLocal=>photoGradeSelected>=3;

    void InitPhotoTools()
    {
        void Key(VirtualKey key,VirtualKeyModifiers mods,Action action)
        {
            var shortcut=new KeyboardAccelerator{Key=key,Modifiers=mods};
            shortcut.Invoked+=(_,e)=>{
                if(photoNaming||workspace!=Workbench.Photo||!PhotoGradePanel.IsExpanded||photoSaving||photoGradeSource==null)return;
                action();e.Handled=true;
            };
            PhotoWorkspace.KeyboardAccelerators.Add(shortcut);
        }
        Key(VirtualKey.O,VirtualKeyModifiers.None,()=>{
            if(PhotoGradeOverlay.IsEnabled)PhotoGradeOverlay.IsChecked=PhotoGradeOverlay.IsChecked!=true;
        });
        Key(VirtualKey.Escape,VirtualKeyModifiers.None,()=>{
            if(PhotoWarp.IsChecked==true){ExitWarp(true);return;}
            if(photoPointer!=null)CancelPhotoGesture();
            else {SetPhotoTool(0);PhotoGradeOverlay.IsChecked=false;}
        });
        Key(VirtualKey.H,VirtualKeyModifiers.None,()=>{
            if(photoTool==0&&photoPointer==null)TogglePins(true);
        });
        Key(VirtualKey.B,VirtualKeyModifiers.None,()=>{
            if(!PhotoLocal)AddPhotoBrush(this,new RoutedEventArgs());
            else SetPhotoTool(1);
        });
        Key(VirtualKey.E,VirtualKeyModifiers.None,()=>{if(PhotoLocal)SetPhotoTool(2);});
        RefreshPhotoTip();
    }

    void PhotoExpanded(Expander sender,ExpanderExpandingEventArgs args)
    {
        if(ready)DispatcherQueue.TryEnqueue(()=>{if(!closed)Draw();});
    }

    void PhotoCollapsed(Expander sender,ExpanderCollapsedEventArgs args)
    {
        if(!ready)return;
        CancelPhotoGesture();SetPhotoTool(0);
        PhotoGradeOverlay.IsChecked=false;Draw();
    }

    void RefreshBoundaryNote()
    {
        PhotoRefineEdge.IsEnabled=photoMatte?.Corrected!=true;
        PhotoRefineEdge.IsChecked=photoRefine&&PhotoRefineEdge.IsEnabled;
        PhotoSkyNote.Text=photoMatte==null?"":photoMatte.Corrected?"手修优先 · 恢复自动分割后可细化":
            photoMatte.Uncertain?"天地轮廓较弱，请检查蒙版":"已自动分割天空和地景";
        RestorePhotoSky.Visibility=photoMatte?.Corrected==true?Visibility.Visible:Visibility.Collapsed;
    }

    void ResetPhotoTools(bool clear)
    {
        CancelPhotoGesture();
        PhotoWarp.IsChecked=false;
        if(clear)ResetPhotoHistory();
        photoPart=-1;photoTool=0;
        photoRefine=false;
        if(clear){photoNeutral=photoGuide=null;photoAuto=null;photoIdentity="";}
        photoMatte=photoAuto;
        RefreshBoundaryNote();
    }

    void SelectPhotoTools()
    {
        CancelPhotoGesture();
        photoTool=0;photoPart=-1;photoHistory.EndGroup();hidePhotoPins=PhotoDots.IsChecked!=true;
        PhotoLocalTools.Visibility=PhotoLocal?Visibility.Visible:Visibility.Collapsed;
        PhotoBoundaryTools.Visibility=photoGradeSelected is 1 or 2?Visibility.Visible:Visibility.Collapsed;
        SetPhotoPart(PhotoItem.Kind==3&&PhotoComponents is [{Kind:4 or 5},..]?0:-1);
        UpdateHistory();
    }

    static string ShapeName(int kind)=>kind switch{1=>"线性渐变",2=>"径向渐变",4=>"亮度范围",5=>"颜色范围",6=>"边缘画笔",_=>"画笔"};
    static string CombineName(int op)=>op switch{1=>"添加",2=>"相减",_=>"相交"};

    void SetPhotoPart(int part)
    {
        photoToolSync=true;photoHistory.EndGroup();
        var parts=PhotoComponents;
        photoPart=part>=0&&part<parts.Length?part:-1;
        PhotoParts.ItemsSource=parts.Select((t,i)=>$"{i+1} · {CombineName(t.Op)} {ShapeName(t.Kind)}")
            .Prepend(PhotoItem.Kind==3?"主体 · 空白画布":"主体 · "+ShapeName(PhotoItem.Kind)).ToArray();
        PhotoParts.SelectedIndex=photoPart+1;
        RemovePhotoPart.IsEnabled=photoPart>=0;
        photoToolSync=false;
        SyncPhotoInspector();
        SetPhotoTool(0);
    }

    void PhotoPartSelection(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||photoToolSync||photoGradeSync||PhotoParts.SelectedIndex<0)return;
        SetPhotoPart(PhotoParts.SelectedIndex-1);
    }

    // A component has independent geometry. All components share the
    // adjustment of their owning local mask, including curves and HSL.
    static GradePoint Geometry(GradePoint color,GradePoint shape)=>color with{
        X=shape.X,Y=shape.Y,RadiusX=shape.RadiusX,RadiusY=shape.RadiusY,Angle=shape.Angle,
        Feather=shape.Feather,Opacity=shape.Opacity};
    void SyncPhotoInspector()=>photoGradeInspector.Sync(Geometry(PhotoItem.Point,PhotoPoint),Math.Min(PhotoKind,3));
    void ReplacePhotoPoint(GradePoint point)
    {
        var item=PhotoItem;
        if(PhotoComponent is {} part)
        {
            var parts=PhotoComponents.ToArray();
            parts[photoPart]=part with{Shape=Geometry(part.Shape,point)};
            item=item with{Parts=parts,Point=Geometry(point,item.Point)};
        }
        else item=item with{Point=point};
        photoGradeItems[photoGradeSelected]=item;
    }

    void RemovePhotoPartClick(object sender,RoutedEventArgs e)
    {
        if(PhotoComponent is not {} part)return;
        RememberMask("移除"+ShapeName(part.Kind)+" · "+CurrentMaskName);
        var parts=PhotoComponents.Where((_,i)=>i!=photoPart).ToArray();
        photoGradeItems[photoGradeSelected]=PhotoItem with{Parts=parts};
        RefreshPhotoMaskLists();
        SetPhotoPart(photoPart-1);
        ChangePhotoGrade();
    }

    void PhotoComposeClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuFlyoutItem{Tag:string tag}&&tag.Length==2)ComposePhoto(tag[0]-'0',tag[1]-'0');
    }
    void ComposePhoto(int op,int kind)
    {
        if(!PhotoLocal)return;
        if(kind>=4){AddPhotoRange(op,kind,false);return;}
        if(kind==3){SetPhotoTool(op);return;}
        var shape=PhotoNeutral with{Y=PhotoParent switch{1=>.35f,2=>.72f,_=>.5f},
            X=.54f,Angle=kind==1?35:0,RadiusX=.16f,RadiusY=.22f};
        if(AppendPhotoPart(new(op,kind,shape,0,[])))
        {
            ShowPhotoGrade();
            PhotoGradeOverlay.IsChecked=true;
        }
    }
    bool AppendPhotoPart(PhotoPart part)
    {
        if(!PhotoLocal||!part.Valid)return false;
        if(!CanFitParts([part]))return false;
        RememberMask(CombineName(part.Op)+ShapeName(part.Kind)+" · "+CurrentMaskName);
        var parts=PhotoComponents;
        photoGradeItems[photoGradeSelected]=PhotoItem with{Parts=[..parts,part]};
        RefreshPhotoMaskLists();
        int tool=photoTool;
        SetPhotoPart(parts.Length);
        if(part.Kind is 3 or 6)SetPhotoTool(tool,false);
        ChangePhotoGrade();
        return true;
    }

    void AddPhotoBrush(object sender,RoutedEventArgs e)
    {
        if(photoGradeItems.Count>=PhotoRecipe.MaxMasks+3||photoGradeSource==null)return;
        AddPhotoMask(3);
        SetPhotoTool(1);
    }
    void ChoosePhotoTool(object sender,RoutedEventArgs e)
    {
        UsePhotoSource();
        SetPhotoTool(ReferenceEquals(sender,PhotoPaint)?1:ReferenceEquals(sender,PhotoErase)?2:0);
    }
    void PhotoBoundaryClick(object sender,RoutedEventArgs e)
    {
        int tool=ReferenceEquals(sender,PaintPhotoSky)?1:ReferenceEquals(sender,PaintPhotoLand)?2:3;
        SetPhotoTool(tool==photoTool?0:tool);
    }
    void RestorePhotoBoundary(object sender,RoutedEventArgs e)
    {
        if(photoAuto==null||photoMatte==photoAuto)return;
        RememberMask("恢复自动天地分界");photoMatte=photoAuto;
        RefreshBoundaryNote();SetPhotoTool(0);ChangePhotoGrade();
    }
    void SetPhotoTool(int tool,bool showOverlay=true)
    {
        if(tool!=0)UsePhotoSource();
        CancelPhotoGesture();photoTool=tool;hidePhotoPins=PhotoDots.IsChecked!=true;photoPicking=false;
        if(tool!=0)PhotoWarp.IsChecked=false;
        SyncPhotoRange();
        bool paint=tool!=0;
        Highlight(PhotoPaint,tool==1);Highlight(PhotoErase,tool==2);Highlight(PhotoMove,tool==0);
        Highlight(PaintPhotoSky,tool==1);Highlight(PaintPhotoLand,tool==2);Highlight(TracePhotoEdge,tool==3);
        PhotoBrushTools.Visibility=paint&&(PhotoLocal||tool!=3)?Visibility.Visible:Visibility.Collapsed;
        PhotoSoftRow.Visibility=PhotoFlowRow.Visibility=
            PhotoLocal?Visibility.Visible:Visibility.Collapsed;
        PhotoMaskHint.Text=paint
            ?PhotoLocal?tool==3?"相交画笔 · 仅保留笔迹内的选区":(tool==1?"画笔 · 添加":"画笔 · 擦除")+"   Alt 反向 · 滚轮改大小"
            :tool==3?"沿天际线描画 · 上方为天空，下方为地景":tool==1?"涂抹归入天空 · Alt 归入地景":"涂抹归入地景 · Alt 归入天空"
            :PhotoLocal&&PhotoKind is 1 or 2?"拖动控制点 · Shift 约束 · H 隐藏或显示":"";
        PhotoMaskHint.Visibility=PhotoMaskHint.Text.Length==0?Visibility.Collapsed:Visibility.Visible;
        if(paint&&showOverlay)
        {
            ShowPhotoGrade();
            PhotoGradeOverlay.IsChecked=true;
        }
        if(ready)Draw();
    }

    void UpdatePhotoTip(object sender,Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if(ready)RefreshPhotoTip();
    }
    void RefreshPhotoTip()
    {
        PhotoEdgeValue.Text=$"{PhotoEdgeTolerance.Value:0}%";
        PhotoTipText.Text=$"{PhotoTip.Value:0} px";
        PhotoSoftText.Text=$"{PhotoSoft.Value:0}%";
        PhotoFlowText.Text=$"{PhotoFlow.Value:0}%";
    }
}
