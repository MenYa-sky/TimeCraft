using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    const int PhotoMaxMasks=PhotoRecipe.MaxMasks;
    static readonly GradePoint PhotoNeutral=GradePoint.Neutral;
    static PhotoAdjustment[] PhotoBases()=>[new(0,0,PhotoNeutral),new(1,0,PhotoNeutral),new(2,0,PhotoNeutral)];
    readonly List<PhotoAdjustment> photoGradeItems=[..PhotoBases()];
    readonly GradeInspector photoGradeInspector=new();
    CancellationTokenSource photoGradeCancellation=new();
    Task photoGradeTask=Task.CompletedTask;
    Frame? photoGradeSource;
    byte[]? photoFullBase;
    SkyMask? photoMatte;
    MasterImage? photoMaster;
    Display? photoGradeDisplay;
    WriteableBitmap? photoGradeMaskDisplay;
    int photoGradeSelected,photoGradeRenderedOverlay=-1;
    int[] photoOptions=[];
    int PhotoParent=>photoGradeItems[photoGradeSelected].Parent;
    long photoGradeVersion,photoGradeRenderedVersion=-1;
    bool photoGradeSync,photoGradePending,photoGradeDirty;

    bool HasPhotoGrade=>photoCrop!=null||photoGradeItems.Any(t=>t.Active);
    bool HasPhotoEdits=>photoRefine||photoMatte?.Corrected==true||HasPhotoGrade||photoGradeItems.Count>3||photoGradeItems.Any(t=>t.Tones!=null||t.Stellar);
    bool PhotoGradeShowing => photoGradeDisplay!=null && (layer is Layer.Developed or Layer.Split);
    Display? PhotoDeveloped => photoGradeDisplay??developed;
    WriteableBitmap? PhotoDevelopedBitmap => photoGradeMaskDisplay??PhotoDeveloped?.Bitmap;
    int PhotoGradeOverlayIndex => PhotoGradeOverlay.IsChecked==true && photoGradeSelected>0?photoGradeSelected:-1;

    void InitializePhotoGrade()
    {
        InitializePhotoManager();
        InitPhotoTools();
        PhotoGradeHost.Content=photoGradeInspector;
        photoGradeInspector.Changed+=SetPhotoGradePoint;
        photoGradeInspector.ToneChanged+=SetPhotoTone;
        photoGradeInspector.StellarChanged+=SetPhotoStellar;
        RefreshPhotoGradeList();
    }

    void PhotoScopeClick(object sender,RoutedEventArgs e)
    {
        if(photoGradeSource==null)return;
        int previous=PhotoGradeOverlayIndex;
        photoGradeSelected=ReferenceEquals(sender,PhotoSky)?1:ReferenceEquals(sender,PhotoGround)?2:0;
        RefreshPhotoGradeList();
        if(previous!=PhotoGradeOverlayIndex)QueuePhotoGradeOverlay();
    }

    void RefreshPhotoGradeList()
    {
        photoGradeSync=true;
        Highlight(PhotoAll,PhotoParent==0);Highlight(PhotoSky,PhotoParent==1);Highlight(PhotoGround,PhotoParent==2);
        photoOptions=Enumerable.Range(0,photoGradeItems.Count).Where(i=>photoGradeItems[i].Parent==PhotoParent).ToArray();
        RefreshPhotoMaskLists();
        RefreshPhotoGradeSelection();
        photoGradeSync=false;RefreshHistory();
    }

    void RefreshPhotoGradeSelection()
    {
        bool old=photoGradeSync;
        photoGradeSync=true;
        var item=photoGradeItems[photoGradeSelected];
        SelectPhotoTools();
        photoGradeInspector.SyncTone(item.Tones??new float[ToneCurves.Count],item.Stellar);
        PhotoBaseTools.Visibility=item.Kind==0?Visibility.Visible:Visibility.Collapsed;
        PhotoLayerEv.Value=item.Point.Ev;
        PhotoLayerEvText.Text=$"{item.Point.Ev:+0.00;-0.00;0.00} EV";
        PhotoAddMask.IsEnabled=photoGradeItems.Count<PhotoMaxMasks+3;
        PhotoRemoveMask.IsEnabled=item.Kind!=0;
        PhotoGradeOverlay.IsEnabled=photoGradeSelected>0;
        if(photoGradeSelected==0)PhotoGradeOverlay.IsChecked=false;
        photoGradeSync=old;
        if(ready)Draw();
    }

    void PhotoEvChanged(object sender,Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if(!ready||photoGradeSync||photoGradeSelected>=3)return;
        var point=photoGradeItems[photoGradeSelected].Point with{Ev=(float)e.NewValue};
        PhotoLayerEvText.Text=$"{point.Ev:+0.00;-0.00;0.00} EV";
        photoGradeInspector.Sync(point,0);
        SetPhotoGradePoint(point);
    }

    void PhotoGradeSelection(object sender,SelectionChangedEventArgs e)
    {
        int n=PhotoGradeList.SelectedIndex;
        if(!ready||photoGradeSync||n<0||n>=photoOptions.Length)return;
        int previous=PhotoGradeOverlayIndex;
        photoWarpGroup=null;
        photoGradeSelected=photoOptions[n];
        RefreshPhotoShelf();
        RefreshPhotoGradeSelection();
        if(previous!=PhotoGradeOverlayIndex)QueuePhotoGradeOverlay();
    }

    void AddPhotoLinear(object sender,RoutedEventArgs e)=>StartGradient(1);
    void AddPhotoRadial(object sender,RoutedEventArgs e)=>StartGradient(2);
    void StartGradient(int kind)
    {
        if(photoGradeSource==null||!PhotoAddMask.IsEnabled)return;
        UsePhotoSource();
        AddPhotoMask(kind);
        PhotoGradeOverlay.IsChecked=true;
    }

    void AddPhotoMask(int kind)
    {
        if(closed||photoGradeSource==null||photoGradeItems.Count>=PhotoMaxMasks+3)return;
        RememberMask("创建"+ShapeName(kind));
        photoGradeItems.Add(new(PhotoParent,kind,GradePoint.Neutral with{
            Y=PhotoParent switch{1=>.33f,2=>.76f,_=>.5f},Angle=PhotoParent==2&&kind==1?180:0}));
        photoGradeSelected=photoGradeItems.Count-1;
        RefreshPhotoGradeList();
        ChangePhotoGrade();
    }

    void RemovePhotoMask(object sender,RoutedEventArgs e)
    {
        if(closed||photoGradeSelected<3)return;
        RememberMask("删除 · "+CurrentMaskName);
        int parent=PhotoParent;
        photoGradeItems.RemoveAt(photoGradeSelected);
        photoGradeSelected=photoGradeItems.FindLastIndex(t=>t.Parent==parent);
        RefreshPhotoGradeList();
        ChangePhotoGrade();
    }


    void PhotoGradeOverlayChanged(object sender,RoutedEventArgs e)
    {
        if(ready && !photoGradeSync)
        {
            if(PhotoGradeOverlayIndex>=0)ShowPhotoGrade();
            QueuePhotoGradeOverlay();
        }
    }

    void QueuePhotoGradeOverlay()
    {
        photoGradeMaskDisplay=null;
        photoGradeRenderedOverlay=-1;
        DisplayView();
        QueuePhotoGrade();
    }

    void ShowPhotoGrade()
    {
        if(developed!=null && (layer is Layer.Original or Layer.Reference))Switch(Layer.Developed);
    }

    void SetPhotoStellar(bool enabled)
    {
        if(photoGradeSync||closed||photoGradeSource==null||PhotoItem.Stellar==enabled)return;
        RememberMask("星空细节保护 · "+CurrentMaskName);
        photoGradeItems[photoGradeSelected]=PhotoItem with{Stellar=enabled};
        ChangePhotoGrade();
    }

    void SetPhotoTone(int channel,float value)
    {
        if(photoGradeSync||closed||photoGradeSource==null||!ToneCurves.Valid(channel,value))return;
        var item=photoGradeItems[photoGradeSelected];
        if((item.Tones?[channel]??0)==value)return;
        var tones=item.Tones==null?new float[ToneCurves.Count]:(float[])item.Tones.Clone();
        RememberMask("调整色调 · "+CurrentMaskName,$"tone{channel}");
        tones[channel]=value;
        photoGradeItems[photoGradeSelected]=item with{Tones=tones.Any(v=>v!=0)?tones:null};
        ChangePhotoGrade();
    }

    void SetPhotoGradePoint(GradePoint point)
    {
        if(photoGradeSync || closed || photoGradeSource==null)return;
        var old=Geometry(PhotoItem.Point,PhotoPoint);
        if(point.SameValues(old))return;
        string name=old.Ev!=point.Ev?"曝光":old.Opacity!=point.Opacity?"不透明度":
            old.Warmth!=point.Warmth?"冷暖":old.Saturation!=point.Saturation?"饱和度":
            !old.Curves.SequenceEqual(point.Curves)?"曲线":!old.Hsl.SequenceEqual(point.Hsl)?"HSL":"渐变参数";
        RememberMask(name+" · "+CurrentMaskName,name);
        ReplacePhotoPoint(point);
        ChangePhotoGrade();
    }

    void ChangePhotoGrade()
    {
        bool commitBasic=live && refining;
        photoGradeVersion++;
        photoMaster=null;
        // Keep the last completed grade visible while its replacement is computed.
        // The selected overlay always follows the current mask selection.
        photoGradeMaskDisplay=null;
        photoGradeRenderedOverlay=-1;
        if(HasPhotoGrade)
        {
            FinishLive();
            refining=false;
            ShowPhotoGrade();
        }
        DisplayView();
        QueuePhotoGrade();
        if(commitBasic)Schedule(false);
    }

    void ResetPhotoGrade(bool clearSource)
    {
        photoCrop=photoRenderedCrop=null;photoSourceView=false;
        ResetPhotoTools(clearSource);
        var previous=ZoomMaster;
        photoGradeCancellation.Cancel();
        photoGradePending=photoGradeDirty=false;
        photoGradeVersion++;
        photoMaster=null;
        photoGradeDisplay=null;
        photoGradeMaskDisplay=null;
        photoGradeRenderedOverlay=-1;
        if(clearSource)
        {
            photoGradeSource=null;photoFullBase=null;photoMatte=null;
            PhotoSkyNote.Text="";
        }
        photoGradeItems.Clear();
        photoGradeItems.AddRange(PhotoBases());
        photoGradeSelected=0;
        photoGradeSync=true;
        PhotoGradeOverlay.IsChecked=false;
        RefreshPhotoGradeList();
        MatchZoom(previous);
        SetPhotoGradeStatus("");
        RefreshPhotoProgress(busy);
        DisplayView();
    }

    void SetPhotoGradeSource(Frame frame,byte[]? rgba16,SkyMask matte)
    {
        photoFullBase=rgba16;
        photoMatte=matte;
        photoAuto??=matte;
        RefreshBoundaryNote();
        photoGradeSource=frame;
        photoGradeVersion++;
        photoMaster=null;
        photoGradeMaskDisplay=null;
        photoGradeRenderedOverlay=-1;
        QueuePhotoGrade();
    }

    void QueuePhotoGrade()
    {
        if(closed)return;
        if((!HasPhotoGrade && PhotoGradeOverlayIndex<0) || photoGradeSource==null)
        {
            photoGradeRenderedVersion=-1;
            photoRenderedCrop=null;
            if(photoGradeDisplay!=null)
            {
                var previous=ZoomMaster;
                photoGradeDisplay=null;
                photoGradeMaskDisplay=null;
                MatchZoom(previous);
                DisplayView();
            }
            CancelPhotoGrade(false);
            return;
        }
        if(photoGradeRenderedVersion==photoGradeVersion && photoGradeRenderedOverlay==PhotoGradeOverlayIndex)
        {
            CancelPhotoGrade(false);
            return;
        }
        Renew(ref photoGradeCancellation);
        photoGradePending=photoGradeDirty=true;
        SetPhotoGradeStatus("正在更新调色预览…");
        RefreshPhotoProgress(busy);
        if(photoGradeTask.IsCompleted)photoGradeTask=RunPhotoGrade();
    }

    void CancelPhotoGrade(bool user=true)
    {
        photoGradeCancellation.Cancel();
        photoGradePending=false;
        photoGradeDirty=user && photoGradeDirty;
        SetPhotoGradeStatus(photoGradeDirty?"调色已取消 · 保留上次预览":PhotoGradeQuality);
        RefreshPhotoProgress(busy);
    }

    async Task RunPhotoGrade()
    {
        // A single loop limits memory and work even when native grading
        // cannot interrupt one in-flight pass.
        while(!closed && photoGradePending && photoGradeSource is Frame input)
        {
            var token=photoGradeCancellation.Token;
            try
            {
                await Task.Delay(70,token);
                var items=photoGradeItems.ToArray();
                int overlay=PhotoGradeOverlayIndex,look=photoLook;
                long version=photoGradeVersion;
                bool needGrade=photoGradeRenderedVersion!=version;
                var full=photoFullBase;
                var matte=photoMatte!;
                var existing=photoMaster;
                var crop=PhotoSourceSpace?null:photoCrop;
                // A first guided edit may be made after zooming in on an
                // already adjusted photograph. Avoid another RAW pass until then.
                if(full!=null&&NeedsPhotoGuide&&photoGuide?.Precise!=true)
                {
                    await using var neutralSession=photoColor==null?null:new Develop(source!);
                    var worker=neutralSession??engine??throw new IOException("请重新打开照片");
                    var neutral=await Task.Run(()=>worker.RunAsync(default,0,false,token,true),token);
                    token.ThrowIfCancellationRequested();
                    if(!ReferenceEquals(input,photoGradeSource))continue;
                    photoGuide=new(neutral.Rgba16!,neutral.Image.Width,neutral.Image.Height);
                }
                var reference=CurrentPhotoRef;
                var overlayReference=PhotoOverlayRef;
                var (grade,bins,tinted,master)=await Task.Run(()=>
                {
                    Frame? clean=null;
                    MasterImage? precise=null;
                    int[][]? histogram=null;
                    if(needGrade||overlay>=0&&crop!=null&&full!=null)
                    {
                        if(full!=null)
                        {
                            precise=PhotoPixels.Grade(full,input.Width,input.Height,items,matte,token,reference);
                            clean=input with{Bgra=PhotoPixels.Display8(precise.Rgb16,input.Width,input.Height,3,token)};
                        }
                        else clean=PhotoPixels.Preview(input,items,matte,token,reference);
                    }
                    Frame? mask=null;
                    if(overlay>=0)
                    {
                        var accepted=clean??(existing!=null
                            ?input with{Bgra=PhotoPixels.Display8(existing.Rgb16,input.Width,input.Height,3,token)}
                            :PhotoPixels.Preview(input,items,matte,token,reference));
                        mask=PhotoPixels.Overlay(accepted,items,matte,overlay,token,overlayReference,look);
                        mask=mask.Framed(crop,token,mask:true);
                    }
                    if(!needGrade){clean=null;precise=null;}
                    else if(crop!=null&&precise!=null)
                    {
                        precise=crop.Master(precise,token);
                        clean=new(PhotoPixels.Display8(precise.Rgb16,precise.Width,precise.Height,3,token),
                            precise.Width,precise.Height,precise.Width,precise.Height,input.Kind,input.Millis);
                    }
                    else if(clean!=null)clean=clean.Framed(crop,token);
                    if(clean!=null)histogram=Display.Histogram(clean);
                    token.ThrowIfCancellationRequested();
                    return (clean,histogram,mask,precise);
                },token);
                token.ThrowIfCancellationRequested();
                if(closed)return;

                var previous=ZoomMaster;
                if(grade!=null)
                {
                    photoMaster=master;
                    photoRenderedCrop=crop;
                    string caption=master!=null?"原尺寸调色 · RGB16":"快速调色预览";
                    if(photoCrop!=null)caption+=crop!=null?" · 已取景":" · 原图定位";
                    photoGradeDisplay=new(grade.ToImage(),caption,grade.OriginalWidth,grade.OriginalHeight,bins!);
                }
                photoGradeMaskDisplay=tinted?.ToImage();
                photoGradeRenderedVersion=version;
                photoGradeRenderedOverlay=overlay;
                photoGradePending=photoGradeDirty=false;
                MatchZoom(previous);
                SetPhotoGradeStatus(PhotoGradeQuality);
                RefreshPhotoProgress(busy);
                DisplayView();
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception ex)
            {
                if(token.IsCancellationRequested)continue;
                if(closed)return;
                photoGradePending=false;
                SetPhotoGradeStatus("调色预览失败 · 可重试");
                RefreshPhotoProgress(busy);
                Warn(ex.Message);
                App.Diagnostic(ex);
                if(verifying)throw;
            }
        }
    }

    string PhotoGradeQuality=>!HasPhotoGrade?"":photoMaster!=null?"原尺寸精算 · 与 TIFF 共用调色结果":"快速预览 · 按 100% 查看原尺寸细节";

    void SetPhotoGradeStatus(string message)
    {
        PhotoGradeStatus.Text=message;
        PhotoGradeStatus.Visibility=message.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    void RefreshPhotoProgress(bool active)
    {
        Progress.IsIndeterminate=active||photoGradePending||photoSaving;
        RefreshPhotoActions();
        Progress.Value=!Progress.IsIndeterminate&&developed!=null&&!changed&&!photoGradeDirty?100:0;
        RenderButton.IsEnabled=original!=null&&!photoSaving;
        RenderButton.Content=busy?"取消显影":photoGradePending?"取消调色":changed?"应用调整":
            photoGradeDirty?"应用调色":"重新显影";
    }
}
