using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    CancellationTokenSource lensRead=new();
    LensMetadata lensMetadata=LensMetadata.Empty;
    LensCatalog? lensInstalled,lensImported;
    LensEntry? lensMatch,lensChoice;
    string? lensOriginals;
    StackInput[] lensFiles=[];
    bool lensSync,lensBusy;
    int lensReference;

    void ClearLensSession()
    {
        lensFiles=[];lensMetadata=LensMetadata.Empty;lensOriginals=null;
        lensInstalled=lensImported=null;lensMatch=lensChoice=null;lensBusy=false;
        LensSearch.ItemsSource=null;
    }
    static LensMetadata ReadLensFile(StackInput file)
    {
        using var hold=Landscape.Lock(file);
        return CameraTags.ReadLens(file.Path);
    }
    static (StackInput[] Files,int Reference) LensFiles(TimeClip? current,int index,string? photo,string? originals,CancellationToken ct)
    {
        if(current==null)return ([StackInput.Read(photo!)],0);
        if(current.Source!=null)return (current.Files,index);
        if(current.Origin==null||originals==null)return ([],0);
        ct.ThrowIfCancellationRequested();
        var middle=current.Origin.Inputs[index+Math.Max(current.Sky,current.Land)/2];
        if(middle.Path!=Path.GetFileName(middle.Path)||middle.Path.IndexOfAny(Path.GetInvalidFileNameChars())>=0||
            !Reader.IsRaw(middle.Path))throw new InvalidDataException("中心原片记录无效");
        return ([middle with{Path=Path.GetFullPath(Path.Combine(originals,middle.Path))}],0);
    }
    async Task PrepareLens(string? originals,CancellationToken ct)
    {
        var current=framingClip;
        int index=frameIndex;
        var path=source;
        lensSync=true;
        LensInfo.Text="正在识别镜头…";LensNote.Text="";LensSearch.Text="";
        LensBrowse.IsChecked=LensFine.IsChecked=false;
        LensCustom.Visibility=LensManual.Visibility=Visibility.Collapsed;
        LensLink.Visibility=current is {Source:null,Origin:not null}?Visibility.Visible:Visibility.Collapsed;
        lensChoice=null;lensMatch=null;lensFiles=[];lensMetadata=LensMetadata.Empty;lensOriginals=originals;
        lensSync=false;
        string? issue=null;
        try
        {
            var info=await Task.Run(()=>{
                var db=LensCatalog.Installed;
                var (files,reference)=LensFiles(current,index,path,originals,ct);
                ct.ThrowIfCancellationRequested();
                var meta=files.Length>0?ReadLensFile(files[reference]):LensMetadata.Empty;
                return (db,files,reference,meta,match:db.Match(meta));
            },ct);
            if(closed||ct.IsCancellationRequested)return;
            (lensInstalled,lensFiles,lensReference,lensMetadata,lensMatch)=info;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
        catch(Exception ex){issue=ex.Message;}
        if(closed||ct.IsCancellationRequested)return;
        LensAuto.IsEnabled=lensMatch!=null;
        LensInfo.Text=lensMetadata.Summary.Length>0?lensMetadata.Summary:
            current is {Source:null}?"需要原始 NEF 的镜头信息":"未读到拍摄参数，可手动指定镜头";
        if(lensFiles.Length>0&&!Reader.IsRaw(lensFiles[lensReference].Path))
            LensInfo.Text+="\nTIFF 可能已校正，请避免重复应用。";
        lensChoice=lensMatch;
        var existing=frameDraft.Optics?.Profile;
        LensFocal.Value=lensMetadata.Focal>0?lensMetadata.Focal:existing?.Focal??double.NaN;
        LensAperture.Value=lensMetadata.Aperture>0?lensMetadata.Aperture:existing?.Aperture??0;
        double crop=lensInstalled?.Sensor(lensMetadata).Crop??0;
        LensSensor.Value=crop>0?crop:existing?.CameraCrop??double.NaN;
        LensChoice.Text=lensChoice?.Label??"输入镜头型号并选择配置，或导入 XML。";
        LensFine.IsChecked=frameDraft.Distortion!=0||frameDraft.Vignette!=0||
            frameDraft.Optics is {Red:not 0} or {Blue:not 0};
        ToggleLensFine(LensFine,new());
        SyncLensControls();
        if(issue!=null)LensNote.Text="无法自动读取 · "+issue;
    }
    void SyncLensControls()
    {
        lensSync=true;
        try
        {
            var options=frameDraft.Optics;
            var profile=options?.Profile;
            RemoveOptics.IsEnabled=profile!=null;
            LensSettings.Visibility=profile!=null?Visibility.Visible:Visibility.Collapsed;
            LensShape.IsEnabled=profile?.Geometry!=null;
            LensShape.IsChecked=options?.Geometry==true;
            LensCA.IsEnabled=profile?.Color!=null;
            LensCA.IsChecked=options?.Color==true;
            LensLightOn.IsEnabled=profile?.Light!=null;
            LensLightOn.IsChecked=options?.Shading>0;
            LensProtect.IsChecked=options?.ProtectShadows??true;
            LensGain.Value=options?.Shading>0?options.Shading:100;
            RedScale.Value=options?.Red??0;
            BlueScale.Value=options?.Blue??0;
            LensApplied.Text=profile==null?"":$"{profile.Name}  ·  {profile.Focal:0.##} mm"+
                (profile.Aperture>0?$"  ·  f/{profile.Aperture:0.##}":"");
            if(profile!=null)
            {
                List<string> absent=[];
                if(profile.Geometry==null)absent.Add("畸变");
                if(profile.Color==null)absent.Add("色差");
                if(profile.Light==null)absent.Add("暗角");
                LensNote.Text=absent.Count>0?"当前参数缺少标定 · "+string.Join("、",absent):
                    framingTime?"已选配置 · 整段固定参数":"已选镜头配置";
                if(lensMatch!=null&&(lensMatch.Name!=profile.Name||Math.Abs(profile.Focal-lensMetadata.Focal)>.01||
                    Math.Abs(profile.Aperture-lensMetadata.Aperture)>.01))
                    LensNote.Text="保存的配置与当前拍摄参数不同，可重新匹配";
            }
            else LensNote.Text=lensMatch!=null?"已识别 · 尚未应用":lensFiles.Length==0?"可手动选择配置":
                "未找到唯一匹配，可手动选择配置";
            ShowLensValues();
        }
        finally{lensSync=false;}
    }
    void ShowLensValues()
    {
        // Parent controls are disabled while matching. Their effective
        // IsEnabled cannot be used to infer the presence of a calibration.
        bool available=frameDraft.Optics?.Profile?.Light!=null;
        bool enabled=available&&LensLightOn.IsChecked==true;
        LensGain.IsEnabled=LensProtect.IsEnabled=enabled;
        LensGainLabel.Text=available?enabled?$"{LensGain.Value:0}%":"关闭":"无标定";
        RedLabel.Text=$"{RedScale.Value:+0.00;-0.00;0.00}‰";
        BlueLabel.Text=$"{BlueScale.Value:+0.00;-0.00;0.00}‰";
    }
    void LensOptionClick(object sender,RoutedEventArgs e)
    {
        if(LensLightOn.IsChecked==true&&LensGain.Value==0)LensGain.Value=100;
        ChangeOptics();
    }
    void LensStrengthChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(!framingOpen||lensSync||lensBusy||frameSource==null)return;
        ChangeOptics();
    }
    void ChangeOptics()
    {
        if(lensSync||lensBusy||!framingOpen||frameSource==null)return;
        ShowLensValues();
        var p=frameDraft.Optics?.Profile;
        double red=Math.Round(RedScale.Value,2),blue=Math.Round(BlueScale.Value,2);
        var optics=new LensCorrection(p,LensShape.IsChecked==true,LensCA.IsChecked==true,
            LensLightOn.IsChecked==true?(int)Math.Round(LensGain.Value):0,red,blue)
            {ProtectShadows=LensProtect.IsChecked==true};
        frameDraft=frameDraft with{Optics=p==null&&red==0&&blue==0?null:optics};
        UpdateFraming();
    }
    void RemoveLens(object sender,RoutedEventArgs e)
    {
        var options=frameDraft.Optics;
        frameDraft=frameDraft with{Optics=options==null||options.Red==0&&options.Blue==0?null:
            options with{Profile=null,Geometry=false,Color=false,Shading=0}};
        SyncLensControls();UpdateFraming();
    }
    void SetLensProfile(LensProfile? profile)
    {
        if(profile==null)
        {
            LensNote.Text="所选焦距或画幅没有可用标定，已保留原设置";return;
        }
        var optics=LensCorrection.From(profile);
        if(frameDraft.Optics is {} old)optics=optics with{Red=old.Red,Blue=old.Blue,ProtectShadows=old.ProtectShadows};
        frameDraft=frameDraft with{Optics=optics};
        SyncLensControls();UpdateFraming();
    }
    void BrowseLens(object sender,RoutedEventArgs e)=>
        LensCustom.Visibility=LensBrowse.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
    void ToggleLensFine(object sender,RoutedEventArgs e)=>
        LensManual.Visibility=LensFine.IsChecked==true?Visibility.Visible:Visibility.Collapsed;

    static void VerifyLensSequence(StackInput[] files,LensMetadata reference,CancellationToken ct)
    {
        for(int i=0;i<files.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            if(!reference.Matches(ReadLensFile(files[i])))
                throw new InvalidDataException($"第 {i+1} 张的镜头、焦距、光圈或画幅不一致，已停止自动应用");
        }
    }
    async void AutoLensClick(object sender,RoutedEventArgs e)=>await AutoLens();
    async Task AutoLens()
    {
        if(lensBusy||lensMatch is not {} lens||lensInstalled is not {} db||lensFiles.Length==0)return;
        var ct=lensRead.Token;var meta=lensMetadata;var files=lensFiles;
        var current=framingClip;var folder=lensOriginals;
        LensNote.Text=framingTime?$"正在核对 {current?.Origin?.Inputs.Length??files.Length} 张原片的镜头参数…":"正在读取校正参数…";
        SetLensBusy(true);
        try
        {
            var resolved=await Task.Run(()=>{
                var all=current?.Origin is {} origin&&folder!=null?origin.Bind(current,folder,ct).Inputs:files;
                VerifyLensSequence(all,meta,ct);
                return lens.Resolve(meta.Focal,meta.Aperture,db.Sensor(meta).Crop);
            },ct);
            if(ct.IsCancellationRequested||closed)return;
            SetLensProfile(resolved);
        }
        catch(Exception ex){if(!ct.IsCancellationRequested)LensNote.Text=ex.Message;}
        finally{if(!ct.IsCancellationRequested)SetLensBusy(false);}
    }
    void SetLensBusy(bool busy)
    {
        lensBusy=busy;
        FramingTools.IsEnabled=FramingPreview.IsEnabled=!busy;
        bool ready=framingPaint.IsCompletedSuccessfully&&FramingImage.Source!=null;
        InspectToggle.IsEnabled=!busy&&(inspecting||ready);
        FramingApply.IsEnabled=!busy&&(inspecting?inspection!=null&&inspectedDraft==frameDraft&&inspectPaintTask.IsCompletedSuccessfully:ready);
    }
    async void ChooseLensFolder(object sender,RoutedEventArgs e)
    {
        if(lensBusy)return;
        var token=lensRead.Token;
        SetLensBusy(true);
        try
        {
            if(await TimeFolder() is {} folder&&!token.IsCancellationRequested)
            {
                await PrepareLens(folder,token);
                if(inspecting&&!token.IsCancellationRequested)RequestInspection(inspectIndex);
            }
        }
        catch(Exception ex){if(!token.IsCancellationRequested)LensNote.Text=ex.Message;}
        finally{if(!token.IsCancellationRequested)SetLensBusy(false);}
    }
    void LensSearchChanged(AutoSuggestBox sender,AutoSuggestBoxTextChangedEventArgs args)
    {
        if(lensSync||args.Reason!=AutoSuggestionBoxTextChangeReason.UserInput)return;
        lensChoice=null;LensChoice.Text="请从搜索结果中选择一个型号";
        string key=LensCatalog.Key(sender.Text);
        var items=(lensImported?.Lenses??[]).Concat(lensInstalled?.Lenses??[])
            .Where(l=>l.SearchKey.Contains(key,StringComparison.OrdinalIgnoreCase)).Take(40).ToArray();
        sender.ItemsSource=items;
        if(items.Length==0)LensChoice.Text="没有匹配结果，可缩短型号或导入 XML";
    }
    void LensChosen(AutoSuggestBox sender,AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if(args.SelectedItem is LensEntry entry)SelectLensEntry(entry);
    }
    void SelectLensEntry(LensEntry entry)
    {
        lensChoice=entry;LensChoice.Text=entry.Label;
        LensSearch.Text=entry.Name;
    }
    async void OpenLensXml(object sender,RoutedEventArgs e)
    {
        if(lensBusy)return;
        var token=lensRead.Token;
        SetLensBusy(true);
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".xml");
            if((await picker.PickSingleFileAsync())?.Path is not string path||token.IsCancellationRequested)return;
            var loaded=await Task.Run(()=>LensCatalog.Import(path),token);
            if(token.IsCancellationRequested)return;
            lensImported=loaded;
            if(loaded.Lenses.Count==1)SelectLensEntry(loaded.Lenses[0]);
            else
            {
                lensChoice=null;LensSearch.Text="";LensSearch.ItemsSource=loaded.Lenses;
                LensChoice.Text=$"已导入 {loaded.Lenses.Count} 条，可搜索并选择";
                LensSearch.IsSuggestionListOpen=true;
            }
        }
        catch(Exception ex){if(!token.IsCancellationRequested)LensChoice.Text=ex.Message;}
        finally{if(!token.IsCancellationRequested)SetLensBusy(false);}
    }
    void ApplySelectedLens(object sender,RoutedEventArgs e)
    {
        if(lensChoice==null){LensChoice.Text="请选择镜头配置";return;}
        if(!double.IsFinite(LensFocal.Value)||!double.IsFinite(LensSensor.Value)||!double.IsFinite(LensAperture.Value))
        {LensChoice.Text="请填写焦距、光圈与裁切系数";return;}
        try
        {
            var resolved=lensChoice.Resolve(LensFocal.Value,LensAperture.Value,LensSensor.Value);
            if(resolved==null){LensChoice.Text="无适用的标定，请核对焦距或画幅";return;}
            SetLensProfile(resolved);LensBrowse.IsChecked=false;BrowseLens(sender,e);
        }
        catch(Exception){LensChoice.Text="无法读取标定系数，已保留原设置";}
    }
}
