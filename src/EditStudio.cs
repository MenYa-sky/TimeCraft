using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    int studioPage,trackIndex=-1,titleIndex=-1;
    bool fillingStudio;
    MusicTrack? CurrentMusic=>(uint)trackIndex<(uint)film.Project.Music.Length?film.Project.Music[trackIndex]:null;
    static int Units(NumberBox input)
    {
        double value=input.Value;
        if(!double.IsFinite(value)||value!=Math.Floor(value)||value<input.Minimum||value>input.Maximum||value>int.MaxValue)
            throw new InvalidOperationException("请填写有效的整数");
        return (int)value;
    }
    static string BlendName(BlendKind kind)=>kind switch
    {
        BlendKind.Dissolve=>"叠化",BlendKind.Black=>"黑场",BlendKind.Wipe=>"划像",BlendKind.PushLeft=>"左推",BlendKind.WipeSoft=>"柔边划像",_=>"硬切"
    };
    void EditPageClick(object sender,RoutedEventArgs e)
    {
        int page=int.Parse((string)((Button)sender).Tag);
        if(page!=studioPage&&page==2)
            SelectTitle(Array.FindIndex(film.Project.Captions,c=>c.Start<=film.Cursor&&c.End>film.Cursor));
        ShowStudio(page);
    }
    void ShowStudio(int page)
    {
        studioPage=page;
        if(page==1)SyncMusic();
        Highlight(VideoPage,page==0);Highlight(AudioPage,page==1);Highlight(TitlePage,page==2);
        VideoPanel.Visibility=page==0?Visibility.Visible:Visibility.Collapsed;
        AudioPanel.Visibility=page==1?Visibility.Visible:Visibility.Collapsed;
        CaptionPanel.Visibility=page==2?Visibility.Visible:Visibility.Collapsed;
        StudioScroll.ChangeView(null,0,null,true);
    }
    void FillStudio()
    {
        StudioScroll.IsEnabled=!editBusy;
        AddMusic.IsEnabled=film.Total>0&&film.Project.Music.Length<8;
        ApplyTitle.IsEnabled=film.Total>0;
        UpdateCards();
        ShowStudio(studioPage);
        var music=film.Project.Music;
        var titles=film.Project.Captions;
        trackIndex=music.Length==0?-1:Math.Clamp(trackIndex,0,music.Length-1);
        if(titleIndex>=titles.Length)titleIndex=-1;
        fillingStudio=true;
        try
        {
            TrackList.ItemsSource=music.Select((t,i)=>$"A{i+1}   {Path.GetFileName(t.Path)}").ToArray();
            TrackList.SelectedIndex=trackIndex;
            TitleList.ItemsSource=titles.Select(t=>$"{TimeClip.Code(t.Start)}   {t.Text.Replace('\n',' ')}").ToArray();
            TitleList.SelectedIndex=titleIndex;
        }
        finally{fillingStudio=false;}
        FillLayerList();FillMusic();FillTitle();SizeEditBottom(Root.ActualHeight);
    }
    void SizeEditBottom(double height)
    {
        double desired=film.Project.Music.Length>0?238+Math.Min(3,film.Project.Music.Length)*34:238;
        desired+=film.Project.ExtraLanes*32+(film.Project.HasCards?30:0);
        EditBottom.Height=new GridLength(BottomSize(Workbench.Edit,height,Math.Clamp(height*.36,168,desired)));
    }
    void FillBlend()
    {
        int i=film.Index;
        var cut=film.Selected;
        int max=i<1?0:Math.Min(30,Math.Min(film.Cuts[i-1].Count-film.Cuts[i-1].Overlap-1,
            cut!.Count-1-(i+1<film.Cuts.Length?film.Cuts[i+1].Overlap:0)));
        BlendList.IsEnabled=BlendFrames.IsEnabled=BlendApply.IsEnabled=i>0&&(max>0||cut!.Overlap>0);
        BlendList.SelectedIndex=(int)(cut?.Blend??BlendKind.Cut);
        FadeButton.IsEnabled=cut!=null;
        FadeButton.Content=cut?.Fade is {} f?$"淡入 {f.In} 帧  ·  淡出 {f.Out} 帧":"片段淡入与淡出";
        BlendFrames.Value=cut!=null&&cut.Overlap>0?cut.Overlap:Math.Clamp(max,1,15);
        BlendInfo.Text=i<1?"选择第二段或后面的片段":max<=0?"相邻片段需各保留一帧独立画面":$"最多 {max} 帧  ·  当前重叠 {cut!.Overlap} 帧";
    }
    void ApplyBlend(object sender,RoutedEventArgs e)
    {
        ModifyFilm(()=>{
            var kind=(BlendKind)BlendList.SelectedIndex;
            film.SetTransition(kind,kind==BlendKind.Cut?0:Units(BlendFrames));
            film.Seek(film.Offsets[film.Index]);
        });
    }
    async void AddMusicClick(object sender,RoutedEventArgs e)
    {
        if(editBusy||film.Total==0)return;
        StopEditPlayback();
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreach(var ext in new[]{".wav",".mp3",".m4a",".flac"})picker.FileTypeFilter.Add(ext);
            if(await picker.PickSingleFileAsync() is not {} file||closed||editBusy||!inEdit)return;
            await AddSound(file.Path);
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
    }
    async Task<bool> AddSound(string path,Asset? expected=null)
    {
        int start=film.Cursor;
        return await RunEditJob("正在读取配乐时长…",async(ct,_)=>{
            var file=new FileInfo(path);
            long size=file.Length,modified=file.LastWriteTimeUtc.Ticks;
            if(expected!=null&&(size!=expected.Size||modified!=expected.Modified))throw new IOException("音频与素材库记录不符");
            int duration=await Task.Run(()=>SoundMix.Duration(path,ct),ct);
            ct.ThrowIfCancellationRequested();file.Refresh();
            if(!file.Exists||file.Length!=size||file.LastWriteTimeUtc.Ticks!=modified)throw new IOException("音频文件已变化");
            if(duration<1)throw new IOException("音频不足一帧");
            var track=new MusicTrack(path,size,modified,start,0,duration,1,false,[]);
            film.SetMusic([..film.Project.Music,track]);
            trackIndex=film.Project.Music.Length-1;studioPage=1;
            return $"已添加 A{trackIndex+1}   ·   {TimeClip.Code(duration)}   ·   片尾自动截断";
        });
    }
    void ChooseTrack(object sender,SelectionChangedEventArgs e)
    {
        if(fillingStudio||TrackList.SelectedIndex<0||editBusy)return;
        trackIndex=TrackList.SelectedIndex;
        FillMusic();
        if(CurrentMusic is {} track&&track.Start<film.Total)SeekEdit(track.Start);
        DrawEditLane();
    }
    void FillMusic()
    {
        TrackTools.Visibility=CurrentMusic==null?Visibility.Collapsed:Visibility.Visible;
        if(CurrentMusic is not {} t)return;
        TrackStart.Value=t.Start+1;TrackLength.Value=t.Length;TrackOffset.Value=t.Offset;
        TrackMute.IsChecked=t.Muted;TrackGain.Value=Math.Round(t.Gain*100);TrackGain.IsEnabled=t.Keys.Length==0;
        MusicInfo.Text=t.Start>=film.Total?"音轨在片尾以外":$"{TimeClip.Code(t.Start)}  —  {TimeClip.Code(Math.Min(film.Total,t.Start+t.Length))}"+
            (t.Start+t.Length>film.Total?"   ·   片尾截断":"");
        ToolTipService.SetToolTip(MusicInfo,t.Path);
        fillingStudio=true;
        try
        {
            KeyList.ItemsSource=t.Keys.Select(k=>$"{TimeClip.Code(t.Start+k.Frame)}    {k.Gain*100:0}%"+
                (t.Start+k.Frame>=film.Total?"   ·   片尾外":"")).ToArray();
            KeyList.SelectedIndex=-1;
        }
        finally{fillingStudio=false;}
        SyncMusic();
    }
    int? SelectedTailVolumeFrame(MusicTrack track)
    {
        int index=KeyList.SelectedIndex;
        if((uint)index>=(uint)track.Keys.Length)return null;
        int local=track.Keys[index].Frame;
        return track.Start+local>=film.Total?local:null;
    }
    void SyncMusic()
    {
        if(CurrentMusic is not {} t)return;
        SyncBeats();
        int local=film.Cursor-t.Start;
        bool active=local>=0&&local<t.Length&&film.Total>0;
        double gain=SoundMix.Level(t,Math.Clamp(local,0,t.Length-1));
        var tail=SelectedTailVolumeFrame(t);
        KeyInfo.Text=tail is int selected?$"已选片尾外关键帧   ·   {TimeClip.Code(t.Start+selected)}":
            active?$"当前 {gain*100:0}%    ·    {t.Keys.Length} 个点"+(t.Keys.Length>0?"  ·  线性插值":""):"请将播放头移到音轨范围内";
        KeyGain.Value=Math.Round(100*gain);
        RemoveKey.Content=tail!=null?"移除选中的关键帧":"移除当前关键帧";
        RemoveKey.IsEnabled=tail!=null||active&&t.Keys.Any(k=>k.Frame==local);
    }
    void ChooseKey(object sender,SelectionChangedEventArgs e)
    {
        if(fillingStudio||CurrentMusic is not {} t||editBusy)return;
        int index=KeyList.SelectedIndex;
        if((uint)index>=(uint)t.Keys.Length){SyncMusic();return;}
        int frame=t.Start+t.Keys[index].Frame;
        if(frame>=film.Total)
        {
            if(editPlaying)StopEditPlayback();
            EditMessage();SyncMusic();
            return;
        }
        fillingStudio=true;KeyList.SelectedIndex=-1;fillingStudio=false;
        SeekEdit(frame);
    }
    async void MusicAction(object sender,RoutedEventArgs e)
    {
        if(CurrentMusic is not {} t||editBusy)return;
        string tag=(string)((Button)sender).Tag;
        if(tag=="apply")
        {
            try
            {
                var updated=t with{Start=Units(TrackStart)-1,Length=Units(TrackLength),Offset=Units(TrackOffset),
                    Gain=Units(TrackGain)/100d,Muted=TrackMute.IsChecked==true};
                if(t.Keys.Any(k=>k.Frame>=updated.Length))throw new IOException("请先移除修剪范围以外的音量关键帧");
                int index=trackIndex;
                void Replace()
                {
                    var tracks=film.Project.Music.ToArray();
                    tracks[index]=updated;film.SetMusic(tracks);
                }
                if(updated.Offset!=t.Offset||updated.Length!=t.Length)
                {
                    await RunEditJob("正在核对音轨长度…",async(ct,_)=>{
                        int duration=await Task.Run(()=>SoundMix.Duration(t.Path,ct),ct);
                        ct.ThrowIfCancellationRequested();
                        if((long)updated.Offset+updated.Length>duration)
                            throw new IOException($"音频共 {duration} 帧，裁头后最多可用 {Math.Max(0,duration-updated.Offset)} 帧");
                        Replace();
                        return "音轨已更新";
                    });
                }
                else ModifyFilm(Replace);
            }
            catch(Exception ex){EditMessage(ex.Message);}
            return;
        }
        ModifyFilm(()=>{
            var tracks=film.Project.Music.ToList();
            int local=film.Cursor-t.Start;
            if(tag=="remove")tracks.RemoveAt(trackIndex);
            else
            {
                int? tail=tag=="unkey"?SelectedTailVolumeFrame(t):null;
                if(tail==null&&(film.Total==0||local<0||local>=t.Length))
                    throw new IOException("请将播放头移到音轨范围内");
                int target=tail??local;
                var points=t.Keys.Where(k=>k.Frame!=target).ToList();
                if(tag=="key")points.Add(new VolumeKey(local,Units(KeyGain)/100d));
                tracks[trackIndex]=t with{Keys=points.OrderBy(k=>k.Frame).ToArray()};
            }
            film.SetMusic(tracks.ToArray());
        });
    }
    void ChooseTitle(object sender,SelectionChangedEventArgs e)
    {
        if(fillingStudio||TitleList.SelectedIndex<0||editBusy)return;
        SelectTitle(TitleList.SelectedIndex);
        SeekEdit(film.Project.Captions[titleIndex].Start);
    }
    void SelectTitle(int index)
    {
        titleIndex=index;
        fillingStudio=true;TitleList.SelectedIndex=index;fillingStudio=false;
        FillTitle();
    }
    void NewCaption(object sender,RoutedEventArgs e)
    {
        StopEditPlayback();SelectTitle(-1);TitleText.Focus(FocusState.Programmatic);
    }
    void FillTitle()
    {
        var item=titleIndex>=0?film.Project.Captions[titleIndex]:null;
        TitleText.Text=item?.Text??"";
        TitleIn.Value=(item?.Start??film.Cursor)+1;
        TitleOut.Value=item?.End??Math.Min((long)film.Total,film.Cursor+90L);
        TitleSize.Value=item?.Size??88;TitlePosition.SelectedIndex=item?.Position??0;
        captionDraft=item?.Style??CaptionStyle.Plain;
        StyleLabel();
        ApplyTitle.Content=item==null?"添加字幕":"更新字幕";
        RemoveTitle.IsEnabled=item!=null;
    }
    void TitleAction(object sender,RoutedEventArgs e)
    {
        ModifyFilm(()=>{
            var items=film.Project.Captions.ToList();
            if(titleIndex>=0)items.RemoveAt(titleIndex);
            bool remove=ReferenceEquals(sender,RemoveTitle);
            if(!remove)
            {
                var title=new Subtitle(Units(TitleIn)-1,Units(TitleOut),TitleText.Text.Trim().ReplaceLineEndings("\n"),
                    Units(TitleSize),TitlePosition.SelectedIndex,captionDraft==CaptionStyle.Plain?null:captionDraft);
                if(title.Start>=film.Total)throw new IOException("字幕起点应在成片范围内");
                items.Add(title);
                film.SetCaptions(items.OrderBy(c=>c.Start).ToArray());
                titleIndex=Array.FindIndex(film.Project.Captions,c=>c.Start==title.Start);
                film.Seek(title.Start);
            }
            else{film.SetCaptions(items.ToArray());titleIndex=-1;}
        });
    }
}
