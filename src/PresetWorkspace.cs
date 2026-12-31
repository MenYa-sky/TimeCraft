using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

internal sealed class LookPanel
{
    internal readonly StackPanel Host=new(){Spacing=6,MinWidth=286};
    internal readonly TextBox Name=new(){Header="预设名称",PlaceholderText="例如  ·  暮色暖调",MaxLength=48};
    internal readonly TextBox Folder=new(){Header="分组",Text="我的预设",MaxLength=48};
    readonly Dictionary<LookParts,CheckBox> boxes=[];
    internal LookParts Selection=>boxes.Where(t=>t.Value.IsChecked==true).Aggregate((LookParts)0,(f,t)=>f|t.Key);

    internal LookPanel(LookParts initial,bool save,bool sequence,LookParts allowed=LookParts.All)
    {
        if(save){Host.Children.Add(Name);Host.Children.Add(Folder);}
        if(sequence)allowed&=LookParts.Grading;
        void Add(LookParts group,string title,params (LookParts Flag,string Label)[] options)
        {
            if(!allowed.Has(group))return;
            Host.Children.Add(new TextBlock{Text=title,Opacity=.8,FontSize=13,Margin=new Thickness(0,5,0,0)});
            foreach(var (flag,label) in options)
            {
                if(!allowed.Has(flag))continue;
                var c=new CheckBox{Content=label,IsChecked=initial.Has(flag),MinHeight=28};
                boxes[flag]=c;Host.Children.Add(c);
            }
        }
        Add(LookParts.Raw|LookParts.Exposure,"显影",(LookParts.Raw,"相机色彩、白平衡与明暗恢复"),(LookParts.Exposure,"基本曝光与对比度"));
        Add(LookParts.Layers,"应用图层",(LookParts.Global,"全局"),(LookParts.Sky,"天空"),(LookParts.Ground,"地景"));
        Add(LookParts.Adjustments,"图层参数",(LookParts.Tone,"图层曝光与色调"),(LookParts.Color,"冷暖、HSL 与颜色分级"),
            (LookParts.Curves,"RGB 曲线"),(LookParts.Detail,"纹理、降噪、锐化和星空保护"));
        Add(LookParts.Local|LookParts.Crop,"替换目标设置",(LookParts.Local,"整套局部蒙版与组内参数"),(LookParts.Crop,"裁剪、旋转与镜头校正"));
        Host.Children.Add(new TextBlock{Text=sequence?
            "仅修改当前帧的分层调色。星空保护是整条轨道的开关。保留去闪、局部蒙版、跟踪与其他关键帧。":
            "保留每张照片自己的天地分界。仅在相机、镜头和构图适用时同步显影与取景。",FontSize=12,
            Opacity=.74,TextWrapping=TextWrapping.Wrap});
    }
}

public sealed partial class MainWindow
{
    LookParts copiedParts=LookParts.All;

    void LookMessage(string message)
    {
        if(inLibrary)LibraryMessage(message);
        else if(inTime)TimeMessage(message);
        else Status(message);
    }

    async Task<bool> ShowLookDialog(string title,FrameworkElement panel,string action,string back="取消")
    {
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=title,Content=new ScrollViewer{
            MaxHeight=Math.Clamp(Root.ActualHeight-236,170,630),Content=panel},
            PrimaryButtonText=action,CloseButtonText=back};
        return await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed;
    }

    async void NewLookClick(object sender,RoutedEventArgs e)
    {
        try
        {
            bool time=inTime;
            if(time?clip==null||timeBusy:source==null||busy||photoSaving)return;
            var value=time?LookTransfer.FromTime(keys,frameIndex):CapturePhoto();
            var panel=new LookPanel(time?LookParts.Grading:LookParts.Typical,true,time);
            if(!await ShowLookDialog("新建调色预设",panel.Host,"保存"))return;
            var item=LookPreset.New(panel.Name.Text,panel.Folder.Text,value,panel.Selection);
            await Task.Run(()=>item.Save());
            if(!closed)LookMessage("已保存预设  ·  "+item.Folder+"  /  "+item.Name);
        }
        catch(Exception ex){if(!closed)LookMessage(ex.Message);}
    }

    void CopyTimeLook(object sender,RoutedEventArgs e)
    {
        if(!inTime||clip==null||timeBusy)return;
        copiedPhoto=LookTransfer.FromTime(keys,frameIndex);
        copiedParts=LookParts.Grading;
        RefreshPhotoActions();
        TimeMessage($"已复制第 {frameIndex+1} 帧的全局、天空与地景调色");
    }

    async void PasteSelectedClick(object sender,RoutedEventArgs e)
    {
        try
        {
            if(copiedPhoto==null){LookMessage("请先在照片或延时中复制调色");return;}
            await SelectLook(copiedPhoto,copiedParts,"选择性粘贴");
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed)LookMessage(ex.Message);}
    }

    async Task SelectLook(PhotoRecipe recipe,LookParts available,string title)
    {
        var side=workspace;
        bool time=inTime,library=inLibrary;
        var from=source;var state=keys;
        int frame=frameIndex;
        var pick=library?PickedAssets().Select(t=>t.FileName).ToArray():[];
        if(library&&pick.Length==0)throw new IOException("请在素材库中选择照片");
        if(time)
        {
            if(clip==null||timeBusy)return;
            LookTransfer.Validate(available&LookParts.Grading);
            StopTimePlay();
        }
        var panel=new LookPanel(available==LookParts.All?LookParts.Typical:available,false,time,available);
        if(library)panel.Host.Children.Insert(0,new TextBlock{Text=$"所选 {pick.Length:N0} 张 · 仅更新工程，原片保留",
            TextWrapping=TextWrapping.Wrap});
        if(!await ShowLookDialog(title,panel.Host,library?"同步":time?$"应用到第 {frame+1} 帧":"应用")||workspace!=side)return;
        var parts=panel.Selection;
        LookTransfer.Validate(parts);
        if(library)
        {
            if(!PickedAssets().Select(a=>a.FileName).SequenceEqual(pick,Library.Paths))throw new IOException("选区已变化，请重新选择");
            await SyncLibraryLooks(pick,recipe,parts);
        }
        else if(time)
        {
            if(!ReferenceEquals(state,keys)||frame!=frameIndex||clip==null||timeBusy)return;
            var next=LookTransfer.Stamp(keys,frame,recipe,parts);
            if(ReferenceEquals(keys,next)){TimeMessage("当前帧已使用这些参数");return;}
            TimeKeys.ValidateStored(next.ForStorage(),clip);
            RememberTimeMask("应用分层预设 · 第 "+(frame+1)+" 帧");
            keys=next;TimeEdited();TimeMessage("已应用所选分层调色");
        }
        else if(from==source&&source!=null&&!busy&&!photoSaving)
            await ApplyPhoto(LookTransfer.Merge(CapturePhoto(),recipe,parts));
    }

    async void LookShelfClick(object sender,RoutedEventArgs e)
    {
        try{await ShowLookShelf();}
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed)LookMessage(ex.Message);}
    }

    async Task ShowLookShelf()
    {
        var origin=workspace;
        bool archive=false;
        Guid? focus=null;
        while(!closed&&workspace==origin)
        {
            int skipped=0;
            var all=await Task.Run(()=>LookPreset.ReadAll(out skipped));
            if(closed||workspace!=origin)return;
            var host=new StackPanel{Spacing=8,MinWidth=292};
            var filter=new TextBox{PlaceholderText="查找名称或分组",MaxLength=48};
            var archived=new CheckBox{Content="显示已归档",IsChecked=archive};
            var chooser=new ListView{Height=Math.Clamp(Root.ActualHeight*.32,120,290),SelectionMode=ListViewSelectionMode.Single};
            var star=new Button{Content="收藏"};var rename=new Button{Content="重命名 / 移动"};var hide=new Button{Content="归档"};
            var tools=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
            foreach(var button in new[]{star,rename,hide})tools.Children.Add(button);
            var note=new TextBlock{FontSize=12,Opacity=.78,TextWrapping=TextWrapping.Wrap};
            host.Children.Add(filter);host.Children.Add(archived);host.Children.Add(chooser);host.Children.Add(tools);host.Children.Add(note);
            var dialog=new ContentDialog{Title="调色预设库",XamlRoot=Root.XamlRoot,Content=new ScrollViewer{Content=host,
                MaxHeight=Math.Max(190,Root.ActualHeight-240)},PrimaryButtonText="选择参数…",CloseButtonText="关闭"};
            LookPreset[] visible=[];LookPreset? chosen=null;
            void Selected()
            {
                int n=chooser.SelectedIndex;
                chosen=n>=0&&n<visible.Length?visible[n]:null;
                star.IsEnabled=rename.IsEnabled=hide.IsEnabled=chosen!=null;
                dialog.IsPrimaryButtonEnabled=chosen is {Archived:false}&&
                    (!inTime||chosen.Parts.Has(LookParts.Layers)&&chosen.Parts.Has(LookParts.Adjustments));
                star.Content=chosen?.Favorite==true?"取消收藏":"收藏";hide.Content=archive?"恢复":"归档";
                note.Text=(skipped>0?$"跳过 {skipped} 个损坏的预设。":"")+(chosen==null?
                    all.Length==0?"在照片或延时工作台选择「新建预设」保存一组调整。":"当前筛选没有预设。":
                    archive?"恢复后可再次使用。":inTime&&!dialog.IsPrimaryButtonEnabled?
                    "此预设未包含可用于延时的分层调整。":"应用时还可选择具体参数。");
            }
            void Fill()
            {
                archive=archived.IsChecked==true;
                visible=all.Where(p=>p.Archived==archive&&(p.Name+" "+p.Folder).Contains(filter.Text.Trim(),StringComparison.OrdinalIgnoreCase)).ToArray();
                chooser.ItemsSource=visible.Select(p=>(p.Favorite?"★  ":"")+p.Folder+"   /   "+p.Name).ToArray();
                chooser.SelectedIndex=visible.Length==0?-1:Math.Max(0,Array.FindIndex(visible,t=>t.Id==focus));
                Selected();
            }
            filter.TextChanged+=(_,_)=>Fill();archived.Click+=(_,_)=>Fill();chooser.SelectionChanged+=(_,_)=>Selected();
            int edit=0;
            star.Click+=(_,_)=>{edit=1;dialog.Hide();};
            rename.Click+=(_,_)=>{edit=2;dialog.Hide();};
            hide.Click+=(_,_)=>{edit=3;dialog.Hide();};
            Fill();
            var reply=await dialog.ShowAsync();
            if(chosen==null||closed||workspace!=origin)return;
            var target=chosen;
            if(edit==0)
            {
                if(reply==ContentDialogResult.Primary)await SelectLook(target.Recipe,target.Parts,target.Name);
                return;
            }
            if(edit==2)
            {
                var group=new TextBox{Header="分组",Text=target.Folder,MaxLength=48};
                var name=new TextBox{Header="预设名称",Text=target.Name,MaxLength=48};
                var row=new StackPanel{Spacing=10};row.Children.Add(group);row.Children.Add(name);
                if(!await ShowLookDialog("编辑预设",row,"保存"))continue;
                target=target with{Folder=group.Text.Trim(),Name=name.Text.Trim()};
            }
            if(edit==1)target=target with{Favorite=!target.Favorite};
            if(edit==3)target=target with{Archived=!target.Archived};
            var updated=target with{Revision=checked(target.Revision+1)};
            await Task.Run(()=>updated.Save());focus=target.Id;
        }
    }

    async void LibraryPresetClick(object sender,RoutedEventArgs e)
    {
        try
        {
            var chosen=PickedAssets();
            if(!inLibrary||librarySending||chosen.Length==0)return;
            var controls=new StackPanel{Spacing=10,MinWidth=300};
            var actions=new List<string>();
            var modes=new List<int>();
            void Add(int mode,string label){modes.Add(mode);actions.Add(label);}
            if(copiedPhoto!=null)Add(0,"复制的调色参数");
            if(source!=null&&photoGradeSource!=null&&!busy&&!changed&&!photoGradeDirty)Add(1,"照片工作台   ·   "+Path.GetFileName(source));
            Add(2,"预设库");
            if(chosen.Any(a=>a.Look!=null))Add(3,"清除所选照片的同步配方");
            var picker=new ComboBox{ItemsSource=actions,SelectedIndex=0,Header="配方来源",HorizontalAlignment=HorizontalAlignment.Stretch};
            controls.Children.Add(picker);
            controls.Children.Add(new TextBlock{Text="同步后从素材库发送到照片处理即可查看。原文件、已打开的照片和已有延时序列保持原样。在素材工作台可一次撤销。",TextWrapping=TextWrapping.Wrap});
            if(!await ShowLookDialog($"批量调色  ·  {chosen.Length:N0} 张",controls,"继续")||!inLibrary||picker.SelectedIndex<0)return;
            if(!chosen.SequenceEqual(PickedAssets()))throw new IOException("选区已变化，请重新选择");
            switch(modes[picker.SelectedIndex])
            {
                case 0:await SelectLook(copiedPhoto!,copiedParts,"同步已复制参数");break;
                case 1:await SelectLook(CapturePhoto(),LookParts.All,"同步当前调色");break;
                case 2:await ShowLookShelf();break;
                case 3:await SyncLibraryLooks(chosen.Select(t=>t.FileName).ToArray(),null,0);break;
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed)LibraryMessage(ex.Message);}
    }
}
