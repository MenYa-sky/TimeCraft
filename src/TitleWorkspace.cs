using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TimeCraft;

public sealed partial class MainWindow
{
    CaptionStyle captionDraft=CaptionStyle.Plain;
    void StyleLabel()=>StyleButton.Content=$"字幕样式  ·  {CaptionStyle.Labels[captionDraft.Face]}  ·  #{captionDraft.Rgb:X6}";
    void UpdateCards()
    {
        OpeningButton.Content=film.Project.Opening!=null?"编辑片头":"设置片头";
        ClosingButton.Content=film.Project.Closing!=null?"编辑片尾":"设置片尾";
        OpeningButton.IsEnabled=film.Total>0||film.Project.Opening!=null;
        ClosingButton.IsEnabled=film.Total>0||film.Project.Closing!=null;
        StyleButton.IsEnabled=film.Total>0;
        var (enter,leave)=film.Project.CardLengths(film.Total);
        int a=film.Project.Opening?.Length??0,b=film.Project.Closing?.Length??0;
        CardInfo.Text=film.Project.HasCards?$"片头 {enter} 帧  ·  片尾 {leave} 帧"+
            (a+b>film.Total?"  ·  已按当前片长缩短显示":""):"片头与片尾跟随成片首尾，可叠字或使用黑底。";
    }
    ContentDialog TitleDialog(string kind,Frame video,Subtitle sample,FilmCard? card,out Func<CaptionStyle> style,out Func<FilmCard> readCard)
    {
        bool textOnly=kind=="style",first=kind=="opening";
        var initial=textOnly?sample.Look:card?.Style??new CaptionStyle(0,false,0xf9f2e6,2,0,12);
        var panel=new StackPanel{Spacing=8};
        var display=new Image{Width=372,Height=209.25,HorizontalAlignment=HorizontalAlignment.Center,Stretch=Stretch.Uniform};
        panel.Children.Add(display);
        var message=new TextBlock{FontSize=12,Foreground=Muted,TextWrapping=TextWrapping.Wrap};
        panel.Children.Add(message);
        var text=new TextBox{Header=first?"片头标题":"片尾文字",AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MaxLength=120,
            MinHeight=58,MaxHeight=112,Text=card?.Text??""};
        var length=LayerNumber("时长 · 帧",card?.Length??Math.Clamp(film.Total/4,1,90),1,18000);
        var shade=LayerNumber("画面压暗 %",card?.Shade??40,0,100);
        var size=LayerNumber("字号 · 4K",card?.Size??(first?164:100),44,260);
        if(!textOnly)
        {
            panel.Children.Add(text);
            LayerLine(panel,length,size,shade);
        }
        var face=new ComboBox{Header="字体",HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=CaptionStyle.Labels,SelectedIndex=initial.Face};
        var rgb=new TextBox{Header="文字颜色",Text=$"#{initial.Rgb:X6}",MaxLength=7};
        var heavy=new CheckBox{Content="加粗",IsChecked=initial.Bold};
        LayerLine(panel,face,rgb,heavy);
        var outline=LayerNumber("描边 · 像素",initial.Outline,-1,16);
        var box=LayerNumber("黑底 %",initial.Backdrop,0,100);
        var fade=LayerNumber("淡变 · 帧",initial.Fade,0,900);
        LayerLine(panel,outline,box,fade);
        var plain=new Button{Content="白字描边",HorizontalAlignment=HorizontalAlignment.Stretch};
        var night=new Button{Content="暖金细字",HorizontalAlignment=HorizontalAlignment.Stretch};
        var frost=new Button{Content="浅蓝黑底",HorizontalAlignment=HorizontalAlignment.Stretch};
        LayerLine(panel,plain,night,frost);
        panel.Children.Add(new TextBlock{Text="描边 −1 自动、0 关闭。淡变分别作用于首尾，短片段自动缩短。"+
            (textOnly?"样式先加入草稿，再用添加或更新字幕保存。":"压暗 100% 可做黑底标题卡。标题叠在现有画面上，不改变片长。"),
            TextWrapping=TextWrapping.Wrap,Foreground=Muted,FontSize=12});
        CaptionStyle Read()
        {
            var hex=rgb.Text.Trim();
            if(hex.StartsWith('#'))hex=hex[1..];
            if(hex.Length!=6||!int.TryParse(hex,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out int color))
                throw new InvalidDataException("颜色请输入六位十六进制，例如 #F9DEA0");
            var look=new CaptionStyle(face.SelectedIndex,heavy.IsChecked==true,color,Units(outline),Units(box),Units(fade));
            look.Validate();return look;
        }
        FilmCard ReadCard()=>new FilmCard(text.Text.Trim().ReplaceLineEndings("\n"),Units(length),Units(shade),Units(size),Read()).Validate();
        style=Read;readCard=ReadCard;
        var dialog=VideoDialog(panel,textOnly?"字幕样式":first?"片头标题":"片尾标题",()=>
        {
            if(textOnly)Read();else ReadCard();
        });
        dialog.PrimaryButtonText=textOnly?"使用此样式":"应用";
        if(card!=null)dialog.SecondaryButtonText=first?"移除片头":"移除片尾";
        void Preview()
        {
            try
            {
                var look=Read();
                var cue=textOnly?sample with{Style=look}:new Subtitle(0,Units(length),
                    string.IsNullOrWhiteSpace(text.Text)?first?"片头标题":"片尾标题":text.Text,Units(size),1,look);
                var image=EditPixels.Preview(video,null,BlendKind.Cut,1,null,film.Project.Options.Fill,video:true);
                if(!textOnly)VideoMixer.FadePreview(image.Bgra,1-Units(shade)/100d,default);
                EditPixels.PreviewTitle(image,cue);
                FilmTransfer.ToScreen(image.Bgra);
                display.Source=image.ToImage();
                message.Text="预览显示最亮时刻，按成片 4K 字号等比缩小。";
            }
            catch(Exception ex){message.Text=ex.Message;}
        }
        var timer=DispatcherQueue.CreateTimer();
        timer.Interval=TimeSpan.FromMilliseconds(170);timer.IsRepeating=false;
        timer.Tick+=(_,_)=>Preview();
        void Refresh(){timer.Stop();timer.Start();}
        dialog.Opened+=(_,_)=>Preview();dialog.Closed+=(_,_)=>timer.Stop();
        foreach(var field in new[]{outline,box,fade,size,length,shade})field.ValueChanged+=(_,_)=>Refresh();
        face.SelectionChanged+=(_,_)=>Refresh();heavy.Click+=(_,_)=>Refresh();
        text.TextChanged+=(_,_)=>Refresh();rgb.TextChanged+=(_,_)=>Refresh();
        void ApplyLook(int font,string color,int stroke,int background,bool bold)
        {
            face.SelectedIndex=font;rgb.Text=color;outline.Value=stroke;box.Value=background;heavy.IsChecked=bold;Refresh();
        }
        plain.Click+=(_,_)=>ApplyLook(0,"#FFFFFF",-1,0,false);
        night.Click+=(_,_)=>ApplyLook(2,"#FFDEA0",2,0,false);
        frost.Click+=(_,_)=>ApplyLook(0,"#CEF0FF",0,55,true);
        return dialog;
    }

    async void StyleTitleClick(object sender,RoutedEventArgs e)
    {
        if(!inEdit||editBusy||commandOpen||projectCommand||closePrompt)return;
        StopEditPlayback();commandOpen=true;
        string kind=(string)((Button)sender).Tag;
        bool first=kind=="opening";
        var project=film.Project;
        int total=film.Total;
        var card=first?project.Opening:project.Closing;
        if(kind=="style")card=null;
        try
        {
            if(total==0)
            {
                if(card==null)return;
                var clear=new ContentDialog{XamlRoot=Root.XamlRoot,Title=first?"移除片头":"移除片尾",
                    Content=card.Text,PrimaryButtonText="移除",CloseButtonText="保留"};
                if(await clear.ShowAsync()==ContentDialogResult.Primary&&!closed&&inEdit&&!editBusy&&ReferenceEquals(project,film.Project))
                    ModifyFilm(()=>film.SetCard(first,null));
                return;
            }
            var (enter,leave)=project.CardLengths(total);
            int duration=card==null?Math.Clamp(total/4,1,90):first?enter:leave;
            int at=kind=="style"?film.Cursor:first?duration/2:total-1-duration/2;
            var mark=film.Locate(at);
            var basis=kind=="style"?project with{Captions=[]}:project with{Opening=null,Closing=null,Captions=[]};
            var image=await EditComposition.Read(editProxy,basis,mark.Index,mark.Local,at,CancellationToken.None,total);
            if(closed||!inEdit||!ReferenceEquals(project,film.Project))return;
            var sample=new Subtitle(0,Math.Max(1,total),string.IsNullOrWhiteSpace(TitleText.Text)?"星空与晨光":TitleText.Text,
                kind=="style"?Units(TitleSize):88,Math.Max(0,TitlePosition.SelectedIndex),captionDraft);
            var dialog=TitleDialog(kind,image,sample,card,out var style,out var readCard);
            var answer=await dialog.ShowAsync();
            if(closed||answer==ContentDialogResult.None)return;
            if(!inEdit||editBusy||!ReferenceEquals(project,film.Project)){EditMessage("工程已改变，请重新选择字幕");return;}
            if(kind=="style"){captionDraft=style();StyleLabel();return;}
            var next=answer==ContentDialogResult.Secondary?null:readCard();
            ModifyFilm(()=>{
                film.SetCard(first,next);
                var (a,b)=film.Project.CardLengths(total);
                if(next!=null)film.Seek(first?a/2:total-1-b/2);
            });
        }
        catch(Exception ex){if(!closed)EditMessage(ex.Message);}
        finally{commandOpen=false;}
    }
}
