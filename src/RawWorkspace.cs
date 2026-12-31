using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    RawStyle? photoColor,stackColor,sequenceColor;

    static void ValidateInput58(RawStyle? color,string file)
    {
        color?.Validate();
        if(!Reader.IsRaw(file)&&color?.NeedsRaw==true)
            throw new InvalidDataException("TIFF 请使用嵌入颜色或输入 ICC，当前设置要求 RAW 原片");
    }

    void ShowRawLabels()
    {
        void Label(Button control,string title,RawStyle? style)
        {
            string name=style?.Label??"自动匹配";
            if(style?.Balance!=null)name+=style.Balance=="manual"?$" · {style.Temperature} K":" · 自动白平衡";
            if(style?.Highlights==true)name+=" · 高光";
            if(style?.Shadows>0)name+=$" · 暗部 {style.Shadows}";
            control.Content=title+"  ·  "+(name.Length<=17?name:name[..14]+"…");
            ToolTipService.SetToolTip(control,style?.Digest==null?name:name+"  ·  "+style.Digest[..10]);
        }
        Label(PhotoColorButton,"相机色彩",photoColor);
        Label(StackColorButton,"堆栈显影",stackColor);
        Label(TimeColorButton,"导入 RAW",sequenceColor);
        bool basic=photoColor?.Balance==null;
        White.Visibility=Temperature.Visibility=basic?Visibility.Visible:Visibility.Collapsed;
        TempValue.IsHitTestVisible=basic;
        ToolTipService.SetToolTip(TempValue,basic?"单击输入色温，双击滑块恢复默认值":"请在「相机色彩」中调整 RAW 白平衡");
        RawWbReadout.Visibility=basic?Visibility.Collapsed:Visibility.Visible;
        if(!basic)RawWbReadout.Text=photoColor!.Balance switch{
            "auto"=>"自动估算","camera"=>"相机记录",_=>"RAW 手动"};
        RefreshWhiteReading();
    }

    void SetPhotoColor(RawStyle? value)
    {
        if(photoColor!=value)
        {
            // A pending drag may belong to a different profile and cannot
            // receive requests for the new one, even in a fast undo/redo.
            if(engine!=null&&engine.Color!=value)
            {
                Renew(ref rendering);
                ReleaseEngine(true);
                busy=false;changed=true;
            }
            photoColor=value;
        }
        ShowRawLabels();
    }

    void SetStackColor(RawStyle? value)
    {
        if(stackColor!=value)
        {
            stackEngine?.Dispose();stackEngine=null;
            stackColor=value;
        }
        ShowRawLabels();
    }

    async Task ChangeRawPhoto(RawStyle? style)
    {
        if(source==null||closed||busy||photoSaving||photoColor==style)return;
        ValidateInput58(style,source);
        var token=load.Token;
        var before=CurrentRecipe;
        string path=source;
        // Probe untrusted input in the isolated decoder first. Keep the
        // original worker and history intact if the selection cannot render.
        Develop? probe=null;
        try
        {
            if(style!=null)
            {
                probe=new Develop(path,style);
                var candidate=before with{Color=style,Kelvin=style.Balance==null?before.Kelvin:0};
                Status("正在核对相机配置…",true);
                using var cancel=token.Register(probe.Dispose);
                await Task.Run(()=>probe.RunAsync(candidate,2560,false,token),token);
            }
            if(token.IsCancellationRequested||closed||source!=path||CurrentRecipe!=before||busy||photoSaving)return;
            RememberMask("更改相机显影");
            detail.Cancel();FinishLive();CancelPhotoGrade(false);
            SetPhotoColor(style);
            if(style?.Balance!=null){updating=true;White.SelectedIndex=0;updating=false;}
            engine=probe;probe=null;
            photoGradeVersion++;photoMaster=null;photoGradeDisplay=null;photoGradeMaskDisplay=null;
            Labels();
            await RenderAsync();
            if(!token.IsCancellationRequested)await photoGradeTask;
        }
        finally{if(probe!=null)await probe.DisposeAsync();}
    }

    async void RawSettingsClick(object sender,RoutedEventArgs e)
    {
        bool photo=ReferenceEquals(sender,PhotoColorButton),batch=ReferenceEquals(sender,StackColorButton);
        if(photo&&(busy||source==null||photoSaving)||batch&&StackLocked)return;
        var initial=photo?photoColor:batch?stackColor:sequenceColor;
        var current=initial;
        string? savedSource=source;
        bool raw=!photo||Reader.IsRaw(source!);
        RawPanel59? panel=null;
        try
        {
            while(!closed)
            {
                var choices=new List<RawStyle?>{null};
                if(raw)choices.Add(new("matrix"));
                choices.Add(new("embedded"));
                var library=await Task.Run(RawStyle.Library);
                if(closed)return;
                choices.AddRange(library.Where(p=>raw||p.Input=="icc"));
                int index=current==null||current.Input=="auto"?0:choices.FindIndex(s=>s?.Input==current.Input&&s.Digest==current.Digest);
                if(index<0){index=choices.Count;choices.Add(current);}
                var picker=new ComboBox{Header="输入配置",HorizontalAlignment=HorizontalAlignment.Stretch,
                    ItemsSource=choices.Select(p=>p==null?"自动匹配":p.Digest==null?p.Label:p.Name+"   ·   "+p.Digest[..8]).ToArray(),
                    SelectedIndex=index};
                var look=new CheckBox{Content="使用 DCP 风格表和曲线",IsChecked=current?.Look==true};
                var note=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=13,Opacity=.78};
                void Update()
                {
                    if(picker.SelectedIndex<0)return;
                    var chosen=choices[picker.SelectedIndex];
                    look.Visibility=photo&&chosen?.Input=="dcp"?Visibility.Visible:Visibility.Collapsed;
                    note.Text=chosen?.Input switch{
                        "matrix"=>"直接使用相机色彩矩阵，跳过相机配置文件。",
                        "embedded"=>"检查文件内嵌的色彩配置。缺失时将提示错误。",
                        "dcp"=>"请确认 DCP 与相机型号匹配。"+(!photo?"线性处理只应用技术校准，不叠加风格。":""),
                        "icc"=>"请确认是适用于当前输入的 RGB ICC。显示器配置不适合作为相机配置。",
                        _=>raw?"优先使用引擎配套的相机配置，缺少匹配时使用相机矩阵。":"读取 TIFF 色彩信息，预览统一转换到 sRGB。"};
                }
                picker.SelectionChanged+=(_,_)=>Update();Update();
                var content=new StackPanel{Spacing=10,MinWidth=310};
                content.Children.Add(picker);content.Children.Add(look);content.Children.Add(note);
                if(raw)
                {
                    panel=new RawPanel59(current,photo?engine?.Balance:null,photo);
                    content.Children.Add(panel.Controls);
                }
                if(!photo)content.Children.Add(new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=13,Opacity=.8,
                    Text=batch?"应用后需重新堆栈。原有文件保留，天地线继续使用原来的位置。":
                    "用于接下来导入和发送的 RAW 序列，不改变已打开的序列。TIFF 序列按文件内嵌配置读取。"});
                var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=photo?"照片显影":batch?"堆栈显影":"导入 RAW 序列",
                    Content=new ScrollViewer{Content=content,MaxHeight=Math.Clamp(Root.ActualHeight-235,180,500)},PrimaryButtonText="应用",SecondaryButtonText="导入配置…",CloseButtonText="取消",
                    DefaultButton=ContentDialogButton.Primary};
                var result=await dialog.ShowAsync();
                if(closed||result==ContentDialogResult.None||picker.SelectedIndex<0)return;
                current=choices[picker.SelectedIndex];
                if(current?.Input=="dcp")current=current with{Look=photo&&look.IsChecked==true};
                if(panel!=null)current=panel.Apply(current);
                if(result==ContentDialogResult.Secondary)
                {
                    var open=new FileOpenPicker();
                    WinRT.Interop.InitializeWithWindow.Initialize(open,WinRT.Interop.WindowNative.GetWindowHandle(this));
                    if(raw)open.FileTypeFilter.Add(".dcp");
                    open.FileTypeFilter.Add(".icc");open.FileTypeFilter.Add(".icm");
                    if((await open.PickSingleFileAsync())?.Path is string path)
                    {
                        var imported=await Task.Run(()=>RawStyle.Import(path));
                        current=panel==null?imported:panel.Apply(imported);
                    }
                    continue;
                }
                if(initial==current)return;
                current?.Validate(!photo);
                using var guard=current?.Hold();
                if(photo)
                {
                    if(source==savedSource&&photoColor==initial)await ChangeRawPhoto(current);
                }
                else if(batch)
                {
                    if(StackLocked||stackColor!=initial)return;
                    RememberStack("更改堆栈显影");InvalidateResult();SetStackColor(current);
                    StackControls();DrawStack();
                }
                else{sequenceColor=current;ShowRawLabels();}
                return;
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(closed)return;
            if(photo){Status("请检查输入配置");Warn(ex.Message);}
            else if(batch)StackMessage(ex.Message);
            else TimeMessage(ex.Message);
        }
    }
}
