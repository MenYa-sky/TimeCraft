using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly EditTimeline film=new();
    EditSource? editBound;
    EditSource? BoundSource=>editBound!=null&&ReferenceEquals(editBound.Clip,clip)&&film.Contains(editBound)?editBound:null;
    bool editBusy,editUpdating,editPlaying;
    bool editDirty=>film.Dirty;
    CancellationTokenSource editJob=new(),editRead=new(),editThumbs=new();
    Task editPending=Task.CompletedTask,editSeekTask=Task.CompletedTask,editThumbTask=Task.CompletedTask;
    static bool NeedsRaw(EditSource s)=>s.Clip.Source==null&&s.Clip.Scale==4;
    static string SourceTitle(EditSource s)=>Path.GetFileNameWithoutExtension(s.Clip.Centers[0])+" – "+
        Path.GetFileNameWithoutExtension(s.Clip.Centers[^1]);
    static string SourceType(EditSource s)=>s.Clip.Source is {} data?(data.Raw?"NEF":"TIFF"):
        NeedsRaw(s)?"星空堆栈":"全尺寸堆栈";
    void EditMessage(string text="")
    {
        EditNotice.Text=text;
        EditAlert.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
    }
    void EnterEdit()
    {
        if(!editBusy)RefreshEdit();
    }
    void LeaveEdit()
    {
        CancelLaneDrag();editProxyItem=null;editSelection++;
        StopEditPlayback();editThumbs.Cancel();audioRead.Cancel();
    }
    void EditShortcut(VirtualKey key,VirtualKeyModifiers mods)
    {
        if(mods!=VirtualKeyModifiers.Control||editBusy)return;
        if(key==VirtualKey.S)EditSaveClick(this,new RoutedEventArgs());
        if(key==VirtualKey.O)EditOpenClick(this,new RoutedEventArgs());
        if(key==VirtualKey.Enter)EditExportClick(this,new RoutedEventArgs());
    }
    void EditControls()
    {
        RefreshHistory();
        bool enabled=!editBusy;
        EditFit.IsEnabled=EditZoom.IsEnabled=EditMagnet.IsEnabled=enabled&&film.Total>0;
        var selected=film.Selected;
        bool has=selected!=null;
        EditBackend.Text=editDirty?"剪辑未保存":"4K   ·   30 fps";
        EditWelcome.Visibility=has?Visibility.Collapsed:Visibility.Visible;
        EditHint.Text=film.Sources.Length>0?"点击素材右侧的 ＋ 将它加到时间线。":
            "在延时摄影中打开序列，完成调色和去闪后点「加入剪辑」。也可以打开已保存的剪辑工程。";
        EditSourceCount.Text=$"{film.Sources.Length} 段延时";
        EditAdd.IsEnabled=enabled&&!timeBusy&&clip!=null;
        EditPrepare.IsEnabled=enabled&&!timeBusy;
        EditNew.IsEnabled=EditOpen.IsEnabled=EditBin.IsHitTestVisible=enabled;
        EditSave.IsEnabled=enabled&&(film.Sources.Length>0||film.Project.Music.Length>0||film.Project.Captions.Length>0||film.Project.HasCards||editDirty);
        EditTransport.IsHitTestVisible=enabled&&has;
        EditTransport.Opacity=enabled&&has?1:.5;
        EditScrub.IsEnabled=enabled&&film.Total>1;
        EditDevice.IsEnabled=EditCodec.IsEnabled=EditFraming.IsEnabled=EditQuality.IsEnabled=enabled;
        EditCpuStack.IsEnabled=enabled&&film.Project.Sources.Any(s=>s.Clip is {Source:null,Scale:4});
        UpdateEditDevice();
        EditZoom.IsEnabled=enabled&&has;
        EditUndo.IsEnabled=enabled&&film.CanUndo;
        EditRedo.IsEnabled=enabled&&film.CanRedo;
        EditCopy.IsEnabled=EditRemove.IsEnabled=enabled&&has;
        EditTrimPanel.IsHitTestVisible=enabled&&has;
        EditTrimPanel.Opacity=enabled&&has?1:.45;
        EditGrade.IsEnabled=enabled&&has&&!timeBusy;
        EditLink.IsEnabled=enabled;
        EditExport.IsEnabled=editBusy||has&&!timeBusy;
        EditExport.Content=editBusy?"取消任务":"导出 4K 成片";
        EditCount.Text=$"{film.Cuts.Length} 段   ·   {film.Total} 帧";
        EditDuration.Text=TimeClip.Code(film.Total);
        editUpdating=true;
        try
        {
            EditFraming.SelectedIndex=film.Project.Options.Fill?1:0;
            EditCodec.SelectedIndex=film.Project.Options.Hevc?0:1;
            EditImage.Stretch=film.Project.Options.Fill?Microsoft.UI.Xaml.Media.Stretch.UniformToFill:Microsoft.UI.Xaml.Media.Stretch.Uniform;
            EditScrub.Maximum=Math.Max(1,film.Total-1);
        }
        finally{editUpdating=false;}
        FillStudio();SyncEdit(true);
    }
    void SyncEdit(bool selectionChanged)
    {
        int i=film.Index;
        EditPosition.Text=EditCode.Text=TimeClip.Code(film.Cursor);
        editUpdating=true;
        try{EditScrub.Value=film.Cursor;}finally{editUpdating=false;}
        EditSplit.IsEnabled=!editBusy&&film.CanSplit;
        EditPrev.IsEnabled=!editBusy&&i>0;
        EditNext.IsEnabled=!editBusy&&i>=0&&i+1<film.Cuts.Length;
        var cut=film.Selected;
        EditFrameInfo.Text=cut==null?"":$"{i+1:D2}  /  {film.Cuts.Length:D2}    ·    {cut.Source.Clip.Centers[film.Position.Frame]}    ·    源帧 {film.Position.Frame+1}";
        if(studioPage==1)SyncMusic();
        if(selectionChanged)
        {
            FillBlend();
            EditLink.Visibility=cut!=null&&NeedsRaw(cut.Source)?Visibility.Visible:Visibility.Collapsed;
            EditName.Text=cut==null?"未选择片段":$"{i+1:D2}    {SourceTitle(cut.Source)}";
            EditDetail.Text="";
            if(cut!=null)
            {
                var s=cut.Source;
                string mode=s.Keys.Light switch
                {
                    {Enabled:true,Layers:{Split:true,Stale:true}}=>"分层去闪暂停",
                    {Enabled:true,Layers:{Split:true}}=>"分层去闪",
                    {Enabled:true}=>"全局去闪",
                    _=>"去闪关"
                };
                EditDetail.Text=$"{SourceType(s)}   ·   源 {s.Clip.Count} 帧   ·   {mode}\n"+
                    $"使用 {cut.Count} 帧   ·   {cut.Count/30.0:F2} 秒   ·   {s.Keys.EveryKey().Distinct().Count()} 个关键帧";
                EditLink.Content=s.Originals==null?"关联原始 NEF 目录":"重新关联 NEF 目录";
                ToolTipService.SetToolTip(EditLink,s.Originals);
                EditIn.Maximum=EditOut.Maximum=s.Clip.Count;
                EditIn.Value=cut.Low+1;EditOut.Value=cut.High;
                ShotButton.Content="变速与运镜   ·   "+cut.Playback;
            }
            else{EditIn.Value=EditOut.Value=1;}
            MarkEditSelection();
        }
        MoveEditHead();
    }
    void RefreshEdit()
    {
        if(editPointer!=null)CancelLaneDrag();
        StopEditPlayback();EditControls();
        if(!inEdit||closed)return;
        EditMessage();BuildEditBin();DrawEditLane();QueueBeats();
        if(film.Total==0)EditImage.Source=null;
        else SeekEdit(film.Cursor);
    }
    void ModifyFilm(Action apply)
    {
        if(editBusy)return;
        try
        {
            StopEditPlayback();
            apply();
            RefreshEdit();
        }
        catch(Exception ex){EditMessage(ex.Message);}
    }
    void EditAction(object sender,RoutedEventArgs e)=>ModifyFilm(()=>film.Change((string)((Button)sender).Tag));
    void EditTrimClick(object sender,RoutedEventArgs e)
    {
        if(film.Selected is not {} cut)return;
        ModifyFilm(()=>{
            switch(((Button)sender).Tag)
            {
                case "in":film.TrimLocal(film.Position.Local,cut.Count);break;
                case "out":film.TrimLocal(0,film.Position.Local+1);break;
                case "reset":film.Trim(0,cut.Source.Clip.Count,true);break;
                default:
                    var a=EditIn.Value;var b=EditOut.Value;
                    if(a!=Math.Truncate(a)||b!=Math.Truncate(b))throw new InvalidOperationException("请输入整数帧号");
                    film.Trim((int)a-1,(int)b);break;
            }
        });
    }
    void EditSettingChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||editUpdating||!inEdit||editBusy)return;
        ModifyFilm(()=>film.SetOptions(film.Project.Options with{Hevc=EditCodec.SelectedIndex==0,Fill=EditFraming.SelectedIndex==1}));
    }
    void EditDeviceChanged(object sender,SelectionChangedEventArgs e)
    {
        if(EditDeviceHint!=null)UpdateEditDevice();
    }
    void UpdateEditDevice()
    {
        var options=film.Project.Options;
        bool gpu=EditDevice.SelectedIndex==1;
        EditQuality.Content=$"{(gpu?"软件预设":"导出预设")}  ·  CRF {options.Crf}";
        EditDeviceHint.Text=gpu?VideoExport.NvidiaHint(options.Hevc):"沿用软件编码预设。设备选择不写入工程。";
    }
    void EditPrepareClick(object sender,RoutedEventArgs e)=>SetWorkspace(Workbench.Time);
    void EditAddClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||editBusy||clip==null)return;
        try
        {
            EndBrush();StopTimePlay();StopEditPlayback();
            bool update=ReferenceEquals(sender,TimeUpdateEdit);
            var previous=BoundSource;
            var current=new EditSource(clip,keys.Snapshot(),TimeOriginals);
            if(update)
            {
                if(previous==null)throw new InvalidOperationException("当前序列没有对应的剪辑素材");
                film.Replace(previous,current);
            }
            else film.Append(current);
            editBound=current;timeTransferred=true;timeSaveEpoch++;timeHistory.EndGroup();
            clip.Source?.ReleasePreviews();
            if(inEdit)RefreshEdit();else SetWorkspace(Workbench.Edit);
            EditMessage(update?"已更新引用该素材的全部片段，剪辑点保持不变":"已添加到片尾，请保存剪辑工程");
        }
        catch(Exception ex){if(inTime)TimeMessage(ex.Message);else EditMessage(ex.Message);}
    }
    async void EditGradeClick(object sender,RoutedEventArgs e)
    {
        if(film.Selected is {} cut)await ReturnToTime(cut.Source,film.Position.Frame);
    }
    async Task ReturnToTime(EditSource source,int index)
    {
        if(timeBusy||editBusy||!inEdit)return;
        StopEditPlayback();
        try
        {
            if(!await ReplaceTimeEdits()||closed||!inEdit||timeBusy||!film.Contains(source))return;
            timeRead.Cancel();timeThumbs.Cancel();undoSky=null;
            if(!ReferenceEquals(clip,source.Clip))timeBatchOriginals=null;
            ResetGradeSelection();clip=source.Clip;keys=source.Keys.Snapshot();editBound=source;
            timeDirty=editDirty;timeTransferred=true;
            originalTime=overlayTime=compareLight=false;lightDraft=null;
            activeLayer=clip.Source==null?1:0;
            frameIndex=index;timeBase=null;timeLoaded=-1;TimeImage.Source=TimePoster.Source=null;
            TimeStrip.Children.Clear();
            SetWorkspace(Workbench.Time);
            TimeMessage("修改后点「更新剪辑」同步所有引用，或点「加入剪辑」另建一份");
            await timeSeekTask;
        }
        catch(Exception ex){if(inEdit)EditMessage(ex.Message);else TimeMessage(ex.Message);}
    }
}
