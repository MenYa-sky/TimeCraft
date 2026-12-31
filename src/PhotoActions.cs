using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    PhotoRecipe? copiedPhoto;
    bool photoSaving;

    void RefreshPhotoActions()
    {
        if(!ready||closed)return;
        bool available=developed!=null&&!photoSaving;
        PhotoGradePanel.IsEnabled=available;
        LayerJump.IsEnabled=LocalJump.IsEnabled=ColorJump.IsEnabled=available;
        ClipToggle.IsEnabled=ZoomMaster!=null&&!photoSaving;
        One.IsEnabled=ZoomMaster!=null&&!photoSaving&&(!busy||layer is Layer.Original or Layer.Reference);
        PhotoColorButton.IsEnabled=original!=null&&!photoSaving&&!busy;
        PhotoRecipeMenu.IsEnabled=available&&!busy;
        PhotoExport.IsEnabled=available&&!busy||photoSaving&&outputStop?.IsCancellationRequested==false;
        PhotoExport.Content=photoSaving?outputStop?.IsCancellationRequested==true?"正在取消…":"取消照片导出":"导出照片…";
        PhotoFraming.IsEnabled=available&&!busy&&!changed&&!photoGradeDirty;
        PhotoCoordinates.IsEnabled=available&&!busy&&!photoGradePending;
        PhotoCoordinates.Visibility=photoCrop==null?Visibility.Collapsed:Visibility.Visible;
        PhotoCoordinates.Content=PhotoSourceSpace?"查看成片":"原图定位";
        Highlight(PhotoFraming,photoCrop!=null);
        PhotoSelective.IsEnabled=PhotoPaste.IsEnabled=copiedPhoto!=null;
        SettingsPanel.IsEnabled=original!=null&&!photoSaving;
        ResetButton.IsEnabled=original!=null&&!photoSaving&&(CurrentRecipe!=default||HasPhotoEdits);
    }

    PhotoRecipe CapturePhoto()=>new PhotoRecipe(LookTransfer.Version(CurrentRecipe,photoGradeItems.ToArray(),photoCrop),
        CurrentRecipe,photoGradeItems.ToArray(),
        photoMatte is {Corrected:true} corrected?PhotoBoundary.Save(corrected,photoIdentity):null,photoRefine)
        {Crop=photoCrop}.Validate().Copy();

    async Task ApplyPhoto(PhotoRecipe recipe,bool remember=true)
    {
        if(busy||closed||photoSaving||photoGradeSource==null)return;
        var snapshot=recipe.Validate().Copy();
        using var profile=snapshot.Basic.Color?.Hold();
        ValidateInput58(snapshot.Basic.Color,source!);
        var token=load.Token;
        bool render=changed||CurrentRecipe!=snapshot.Basic;
        var target=photoMatte;
        var restored=snapshot.Boundary?.Restore(photoAuto!,photoIdentity)??target;
        bool sameBoundary=ReferenceEquals(restored,target)||restored!=null&&target!=null&&
            restored.Corrected==target.Corrected&&restored.Soft==target.Soft&&restored.Sky.AsSpan().SequenceEqual(target.Sky);
        var crop=snapshot.Crop;
        double aspect=(double)photoGradeSource.Width/photoGradeSource.Height;
        if(crop!=null&&Math.Abs(aspect/crop.Aspect-1)>.01)
        {
            // Pasting onto a different shape keeps the same normalized selection.
            crop=crop with{Aspect=aspect,LockedRatio=0};
        }
        if(remember&&crop==photoCrop&&sameBoundary&&CurrentRecipe==snapshot.Basic&&snapshot.Refine==photoRefine&&SamePhotoItems(snapshot.Items))
        {
            Status("当前照片已使用此配方");
            return;
        }
        if(remember)RememberMask("应用调色配方");
        detail.Cancel();FinishLive();refining=false;
        ResetPhotoGrade(false);
        photoCrop=crop;
        if(crop!=null){layer=Layer.Developed;zoom=offsetX=offsetY=0;}
        photoRefine=snapshot.Refine;
        photoMatte=restored;
        RefreshBoundaryNote();
        updating=true;
        try
        {
            SetPhotoColor(snapshot.Basic.Color);
            Exposure.Value=snapshot.Basic.Exposure;
            White.SelectedIndex=snapshot.Basic.Kelvin==0?0:1;
            Temperature.Value=snapshot.Basic.Kelvin==0?5200:snapshot.Basic.Kelvin;
            Contrast.Value=snapshot.Basic.Contrast;
        }
        finally{updating=false;}
        photoGradeItems.Clear();
        photoGradeItems.AddRange(snapshot.Items);
        RefreshPhotoGradeList();Labels();ShowPhotoGrade();
        if(render)await RenderAsync();
        else ChangePhotoGrade();
        token.ThrowIfCancellationRequested();
        await photoGradeTask;
        token.ThrowIfCancellationRequested();
        if(!changed&&!photoGradeDirty)Status("已应用配方 · 使用当前照片的天地蒙版");
    }

    void CopyPhotoRecipe(object sender,RoutedEventArgs e)
    {
        copiedPhoto=CapturePhoto();copiedParts=LookParts.All;
        RefreshPhotoActions();
        Status("已复制配方 · 可切换照片粘贴");
    }

    async void PastePhotoRecipe(object sender,RoutedEventArgs e)
    {
        try
        {
            if(copiedPhoto!=null)await ApplyPhoto(copiedParts==LookParts.All?copiedPhoto:
                LookTransfer.Merge(CapturePhoto(),copiedPhoto,copiedParts));
        }
        catch(OperationCanceledException){}
        catch(Exception ex){Warn(ex.Message);}
    }

    string PhotoOutput(string folder,string extension)=>
        Path.Combine(folder,Path.GetFileNameWithoutExtension(source)+"_TimeCraft_"+NewTimeName()+extension);

    async void SavePhotoRecipe(object sender,RoutedEventArgs e)
    {
        var token=load.Token;
        try
        {
            if(await TimeFolder() is not string folder||token.IsCancellationRequested)return;
            StackTiff.CheckDirectory(source!,folder);
            var path=PhotoOutput(folder,".tcphoto");
            var recipe=CapturePhoto();
            await Task.Run(()=>recipe.Save(path),token);
            if(!token.IsCancellationRequested){Status("调色配方已保存");ToolTipService.SetToolTip(State,path);}
        }
        catch(Exception ex){if(!token.IsCancellationRequested)Warn(ex.Message);}
    }

    async void LoadPhotoRecipe(object sender,RoutedEventArgs e)
    {
        var token=load.Token;
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".tcphoto");
            if((await picker.PickSingleFileAsync())?.Path is not string path||token.IsCancellationRequested)return;
            var recipe=await Task.Run(()=>PhotoRecipe.Read(path),token);
            if(!token.IsCancellationRequested)await ApplyPhoto(recipe);
        }
        catch(Exception ex){if(!token.IsCancellationRequested)Warn(ex.Message);}
    }

    async Task EnsurePhotoPrecision(int revision,CancellationToken token)
    {
        if(!developedNative||changed||Edge!=0)
        {
            FinishLive();refining=false;
            updating=true;Resolution.SelectedIndex=1;updating=false;
            await RenderAsync(revision);
            token.ThrowIfCancellationRequested();
        }
        if(busy||changed||photoFullBase==null||!developedNative)
            throw new IOException("原尺寸显影未完成，请重新显影");
        if(photoGradeDirty&&!photoGradePending)QueuePhotoGrade();
        await photoGradeTask;
        token.ThrowIfCancellationRequested();
        if(changed||busy||photoGradeDirty||photoGradePending||photoFullBase==null||
            HasPhotoGrade&&(photoMaster==null||photoGradeRenderedVersion!=photoGradeVersion))
            throw new IOException("原尺寸调色尚未完成，请重试");
    }

    async Task ExportPhoto(string target,PhotoDelivery? delivery=null)
    {
        if(photoSaving||busy||developed==null)throw new InvalidOperationException("请等待当前操作完成");
        var input=photoOpened??throw new IOException("请先打开照片");
        if(input.Path!=source)throw new IOException("照片来源已变化，请重新打开");
        StackTiff.CheckDirectory(input.Path,Path.GetDirectoryName(target)!);
        delivery??=new(new(PhotoOutputFormat.Tiff16),0);
        using var operation=CancellationTokenSource.CreateLinkedTokenSource(load.Token);
        outputStop=operation;
        var token=operation.Token;
        CancelPhotoGesture();
        photoSaving=true;
        try
        {
            RefreshPhotoActions();
            await using var guard=new FileStream(input.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(StackInput.Read(input.Path)!=input)throw new IOException("原片已变化，未导出。请先重新打开照片。");
            Status("正在准备原尺寸成片…",true);
            await EnsurePhotoPrecision(viewRevision,token);
            var frame=photoGradeSource!;
            var rgba=photoFullBase!;
            var items=photoGradeItems.ToArray();
            var mask=photoMatte!;
            var basic=CurrentRecipe;
            var readyMaster=delivery.Space==0?photoMaster:null;
            var finishCrop=readyMaster!=null&&photoRenderedCrop==photoCrop?null:photoCrop;
            var project=delivery.Space!=0&&finishCrop!=null&&(finishCrop.Optics!=null||
                finishCrop.Angle!=0||finishCrop.Distortion!=0||finishCrop.Vignette!=0)?finishCrop:null;
            var reference=CurrentPhotoRef;
            Status(delivery.Space==0?"正在写入 "+delivery.Label+"…":"正在显影并输出 "+delivery.Label+"…",true);
            await Task.Run(async()=>
            {
                byte[] icc=PhotoSpace.Profile(delivery.Space);
                var image=delivery.Space==0?readyMaster??PhotoPixels.Grade(rgba,frame.Width,frame.Height,items,mask,token,reference):
                    await WideMaster63(input.Path,basic,delivery.Space,icc,rgba,frame.Width,frame.Height,items,mask,reference,token,project);
                if(finishCrop!=null&&project==null)image=finishCrop.Master(image,token);
                token.ThrowIfCancellationRequested();
                if(StackInput.Read(input.Path)!=input)throw new IOException("原片已变化，未写入导出文件");
                await TimeCraft.PhotoOutput.SaveAsync(target,input.Path,image,icc,delivery.Settings,token,delivery.Space);
            },token);
            if(closed||load.IsCancellationRequested||source!=input.Path)return;
            Status(delivery.Label+" 已导出");
            ToolTipService.SetToolTip(State,target);
        }
        finally
        {
            photoSaving=false;outputStop=null;
            if(!closed){RefreshPhotoProgress(busy);DisplayView();}
        }
    }

    async void PhotoExportClick(object sender,RoutedEventArgs e)
    {
        var token=load.Token;
        try
        {
            if(photoSaving){StopPhotoOutput();return;}
            if(await PickPhotoOutput() is not {} choice||token.IsCancellationRequested)return;
            if(await TimeFolder() is not string folder||token.IsCancellationRequested||closed)return;
            lastOutput=choice;
            await ExportPhoto(PhotoOutput(folder,choice.Extension),choice);
        }
        catch(OperationCanceledException){if(!closed&&!token.IsCancellationRequested)Status("已取消导出");}
        catch(Exception ex){if(!closed&&!token.IsCancellationRequested){Status("未导出");Warn(ex.Message);}}
    }
}
