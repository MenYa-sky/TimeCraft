using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    PhotoGuide? photoNeutral,photoGuide;
    bool photoRefine,photoPicking,photoNaming,photoRangeSync;
    bool RefinesPhotoBoundary=>photoRefine&&photoMatte?.Corrected==false;
    static bool NeedsGuide(PhotoAdjustment item)=>item.Inverted||item.Parts?.Any(p=>p.Kind>=4)==true;
    bool NeedsGradeGuide=>RefinesPhotoBoundary||photoGradeItems.Any(t=>!t.IsHidden&&NeedsGuide(t));
    bool NeedsOverlayGuide=>PhotoGradeOverlayIndex>=0&&(RefinesPhotoBoundary||NeedsGuide(PhotoItem));
    bool NeedsPhotoGuide=>NeedsGradeGuide||NeedsOverlayGuide;

    PhotoReference? CurrentPhotoRef=>PhotoReferenceFor(NeedsGradeGuide);
    PhotoReference? PhotoOverlayRef=>PhotoReferenceFor(NeedsOverlayGuide);
    PhotoReference? PhotoReferenceFor(bool needsGuide)=>needsGuide
        ?new(photoGuide??throw new InvalidDataException("缺少选区参考图"),RefinesPhotoBoundary):null;

    static string PhotoLabel(PhotoAdjustment item,int number)=>item.Name??(item.Kind switch{
        1=>$"线性蒙版 {number}",2=>$"径向蒙版 {number}",
        3 when item.Parts is [{Kind:4 or 5} first,..]=>$"{ShapeName(first.Kind)} {number}",
        3=>$"画笔蒙版 {number}",
        _=>item.Parent switch{1=>"整层天空",2=>"整层地景",_=>"全局调色"}});
    string CurrentMaskName=>PhotoLabel(PhotoItem,Array.IndexOf(photoOptions,photoGradeSelected));

    void RefinePhotoClick(object sender,RoutedEventArgs e)
    {
        if(photoMatte?.Corrected!=false||photoSaving)return;
        bool refine=PhotoRefineEdge.IsChecked==true;
        if(photoRefine==refine)return;
        RememberMask(refine?"细化天地分界":"关闭天地分界细化");
        photoRefine=refine;
        RefreshBoundaryNote();ChangePhotoGrade();
    }

    void InvertPhotoClick(object sender,RoutedEventArgs e)
    {
        if(!PhotoLocal||photoSaving)return;
        RememberMask((PhotoItem.Inverted?"取消反选 · ":"反选 · ")+CurrentMaskName);
        photoGradeItems[photoGradeSelected]=PhotoItem with{Inverted=!PhotoItem.Inverted};
        SyncPhotoRange();ChangePhotoGrade();
    }

    bool CanFitParts(PhotoPart[] extra)
    {
        var all=photoGradeItems.SelectMany(t=>t.Parts??[]).Concat(extra).ToArray();
        if(all.Length<=PhotoRecipe.MaxOps&&all.Sum(t=>t.Path.Length/2)<=PhotoRecipe.MaxPoints)return true;
        Warn("已达到 512 个蒙版组件或 65536 个画笔采样点，请移除部分笔迹");return false;
    }

    void DuplicatePhotoClick(object sender,RoutedEventArgs e)
    {
        if(photoWarpGroup is {} group){CopyPhotoGroup(group);return;}
        if(!PhotoLocal||photoSaving||!PhotoAddMask.IsEnabled||!CanFitParts(PhotoComponents))return;
        string prefix=CurrentMaskName;
        if(prefix.Length>32)prefix=prefix[..(char.IsHighSurrogate(prefix[31])?31:32)];
        int n=1;
        string name;
        do{name=prefix+" 副本 "+n++;}while(photoGradeItems.Any(t=>t.Name==name));
        RememberMask("复制 · "+prefix);
        int part=photoPart;
        photoGradeItems.Add(PhotoItem.Copy() with{Name=name});
        photoGradeSelected=photoGradeItems.Count-1;
        RefreshPhotoGradeList();SetPhotoPart(part);ChangePhotoGrade();
    }

    async void RenamePhotoClick(object sender,RoutedEventArgs e)
    {
        if(!PhotoLocal||photoSaving||photoNaming)return;
        var target=PhotoItem;
        var input=new TextBox{Text=CurrentMaskName,MaxLength=40,PlaceholderText="输入名称，最多 40 个字符"};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="重命名蒙版",Content=input,
            PrimaryButtonText="确定",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary};
        input.TextChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=!string.IsNullOrWhiteSpace(input.Text);
        input.Loaded+=(_,_)=>{input.Focus(FocusState.Programmatic);input.SelectAll();};
        photoNaming=true;
        try
        {
            if(await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed&&ReferenceEquals(PhotoItem,target))
                RenamePhotoMask(input.Text);
        }
        catch(Exception ex){if(!closed)Warn(ex.Message);}
        finally{photoNaming=false;}
    }

    void RenamePhotoMask(string name)
    {
        name=name.Trim();
        if(!PhotoLocal||photoSaving||name.Length is 0 or >40||name.Any(char.IsControl)||name==CurrentMaskName)return;
        RememberMask("重命名 · "+name);
        int part=photoPart;
        photoGradeItems[photoGradeSelected]=PhotoItem with{Name=name};
        RefreshPhotoGradeList();SetPhotoPart(part);
    }

    void NewPhotoRange(object sender,RoutedEventArgs e)
    {
        if(sender is MenuFlyoutItem{Tag:string tag})AddPhotoRange(1,tag=="4"?4:5,true);
    }
    void AddPhotoRange(int operation,int kind,bool create)
    {
        if(photoGuide==null||photoSaving||create&&!PhotoAddMask.IsEnabled)return;
        var color=photoGuide.Pick(.5,PhotoParent switch{1=>.3,2=>.75,_=>.5});
        var selection=kind==4?new PhotoSelection(Low:.5f):new PhotoSelection(Color:color,Tolerance:.08f);
        var part=new PhotoPart(operation,kind,PhotoNeutral,0,[],selection);
        if(create)
        {
            if(!CanFitParts([part]))return;
            RememberMask("创建"+ShapeName(kind));
            photoGradeItems.Add(new(PhotoParent,3,PhotoNeutral,Parts:[part]));
            photoGradeSelected=photoGradeItems.Count-1;
            RefreshPhotoGradeList();SetPhotoPart(0);ChangePhotoGrade();
        }
        else if(!AppendPhotoPart(part))return;
        ShowPhotoGrade();PhotoGradeOverlay.IsChecked=true;
        if(kind==5)PickPhotoClick(this,new RoutedEventArgs());
    }

    void EdgePenClick(object sender,RoutedEventArgs e)=>SyncPhotoRange();
    void SyncPhotoRange()
    {
        photoRangeSync=true;
        try
        {
            Highlight(PhotoInvert,PhotoItem.Inverted);
            PhotoInvert.Content=PhotoItem.Inverted?"已反选":"反选";
            PhotoDuplicate.IsEnabled=photoGradeItems.Count<PhotoMaxMasks+3;
            PhotoEdgeTools.Visibility=PhotoLocal?Visibility.Visible:Visibility.Collapsed;
            PhotoEdgeSettings.Visibility=PhotoEdgePen.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
            var part=PhotoComponent;
            var s=part?.Selection;
            bool visible=s!=null&&photoTool==0;
            PhotoRangePanel.Visibility=visible?Visibility.Visible:Visibility.Collapsed;
            if(s==null||!visible)return;
            bool light=part!.Kind==4;
            PhotoRangeLowRow.Visibility=PhotoRangeHighRow.Visibility=light?Visibility.Visible:Visibility.Collapsed;
            PhotoToleranceRow.Visibility=light?Visibility.Collapsed:Visibility.Visible;
            PhotoRangeSoftRow.Visibility=part.Kind==6?Visibility.Collapsed:Visibility.Visible;
            PhotoSample.Visibility=part.Kind==6?Visibility.Collapsed:Visibility.Visible;
            Highlight(PhotoSample,photoPicking);
            PhotoSample.Content=photoPicking?"取消取样":"画布取样";
            PhotoRangeLow.Value=s.Low*100;PhotoRangeHigh.Value=s.High*100;
            PhotoRangeSoft.Value=s.Soft*100;PhotoTolerance.Value=s.Tolerance*100;
            PhotoRangeLowText.Text=$"{s.Low*100:0.0}";
            PhotoRangeHighText.Text=$"{s.High*100:0.0}";
            PhotoRangeSoftText.Text=$"{s.Soft*100:0.0}";
            PhotoToleranceText.Text=$"{s.Tolerance*100:0.0}";
            static byte B(float value)=>(byte)Math.Round(value*255);
            var c=light?new PhotoColor(s.Low,s.Low,s.Low):s.Color;
            PhotoSwatch.Background=Brush(B(c.R),B(c.G),B(c.B));
            PhotoSampleText.Text=photoPicking?"点选照片 · Esc 取消":light?"亮度范围":(part.Kind==6?"起笔色  ":"")+$"#{B(c.R):X2}{B(c.G):X2}{B(c.B):X2}";
        }
        finally{photoRangeSync=false;}
    }

    void PickPhotoClick(object sender,RoutedEventArgs e)
    {
        if(PhotoComponent?.Selection==null)return;
        UsePhotoSource();
        PhotoWarp.IsChecked=false;ShowPhotoGrade();photoPicking=!photoPicking;SyncPhotoRange();Draw();
    }
    void PickPhotoColor(Point point)
    {
        if(!photoPicking||photoGuide==null||PhotoComponent?.Selection is not {} selection||!IsPhotoArea(point))return;
        double x=(point.X-photoRect.Left)/photoRect.Width,y=(point.Y-photoRect.Top)/photoRect.Height;
        if(PhotoComponent?.Mapping is {} map)
        {
            (x,y)=map.Source(x,y,photoGuide.W,photoGuide.H);
            if(x is <0 or >1||y is <0 or >1){Warn("此处已超出变换前的取样画面");return;}
        }
        var c=photoGuide.Pick(x,y);
        photoPicking=false;
        UpdatePhotoSelection(PhotoKind==4?selection with{Low=Math.Max(0,c.Light-.03f),High=Math.Min(1,c.Light+.03f)}
            :selection with{Color=c},null);
        PhotoGradeOverlay.IsChecked=true;
    }
    void PhotoRangeChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!ready||photoRangeSync||photoSaving||PhotoComponent?.Selection is not {} s)return;
        float v=(float)(e.NewValue/100);
        var slider=(Slider)sender;
        var next=slider==PhotoRangeLow?s with{Low=v,High=Math.Max(v,s.High)}:
            slider==PhotoRangeHigh?s with{High=v,Low=Math.Min(v,s.Low)}:
            slider==PhotoTolerance?s with{Tolerance=v}:s with{Soft=v};
        photoPicking=false;
        UpdatePhotoSelection(next,slider.Name);
    }
    void UpdatePhotoSelection(PhotoSelection selection,string? group)
    {
        if(PhotoComponent is not {} part||!selection.Valid)return;
        if(part.Selection==selection){SyncPhotoRange();return;}
        RememberMask("调整"+ShapeName(part.Kind)+" · "+CurrentMaskName,group);
        var parts=PhotoComponents.ToArray();
        parts[photoPart]=part with{Selection=selection};
        photoGradeItems[photoGradeSelected]=PhotoItem with{Parts=parts};
        SyncPhotoRange();ChangePhotoGrade();
    }
}
