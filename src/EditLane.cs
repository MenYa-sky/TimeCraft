using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly List<(Image Image,EditSource Source,int Frame)> binFrames=[];
    readonly List<(int Index,Border Box)> editBoxes=[];
    readonly Border playHead=new(){Width=2,IsHitTestVisible=false,Background=Gold};
    readonly Border dropHead=new(){Width=3,IsHitTestVisible=false,Background=Brush(101,222,204)};
    uint? editPointer;
    double editDownX;
    int editFrom=-1,editTo=-1;

    void BuildEditBin()
    {
        EditBin.Children.Clear();binFrames.Clear();
        foreach(var source in film.Sources)
        {
            var s=source;
            var thumb=new Image{Stretch=Stretch.UniformToFill,Height=94};
            binFrames.Add((thumb,s,s.Clip.Count/2));
            var poster=new Grid{Background=Brush(16,18,21),CornerRadius=new CornerRadius(4),Height=94};
            poster.Children.Add(thumb);
            poster.Children.Add(new Border{HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,
                Margin=new Thickness(5),CornerRadius=new CornerRadius(3),Background=Brush(22,25,29),Padding=new Thickness(5,2,5,2),
                Child=new TextBlock{Text=TimeClip.Code(s.Clip.Count),FontSize=12,Foreground=WhiteText}});
            poster.Tapped+=(_,_)=>{
                int i=Array.FindIndex(film.Cuts,c=>ReferenceEquals(c.Source,s));
                if(i<0)ModifyFilm(()=>film.Append(s));else SeekEdit(film.Offsets[i]);
            };
            var row=new Grid{ColumnSpacing=4};
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            var labels=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Spacing=2};
            labels.Children.Add(new TextBlock{Text=SourceTitle(s),FontSize=13,TextTrimming=TextTrimming.CharacterEllipsis});
            int uses=film.Project.Uses(s);
            labels.Children.Add(new TextBlock{Text=$"{SourceType(s)}   ·   {s.Clip.Count} 帧   ·   使用 {uses} 次",
                FontSize=12,Foreground=Muted,TextTrimming=TextTrimming.CharacterEllipsis});
            row.Children.Add(labels);
            var add=new Button{Content="＋",Padding=new Thickness(8,4,8,4),Foreground=Gold};
            Grid.SetColumn(add,1);row.Children.Add(add);
            ToolTipService.SetToolTip(add,"追加完整序列到片尾");
            ToolTipService.SetToolTip(labels,s.Clip.Folder);
            add.Click+=(_,_)=>ModifyFilm(()=>film.Append(s));
            var card=new StackPanel{Spacing=5};
            card.Children.Add(poster);card.Children.Add(row);
            var menu=new MenuFlyout();
            var edit=new MenuFlyoutItem{Text="编辑源序列"};
            edit.Click+=async(_,_)=>await ReturnToTime(s,0);
            var forget=new MenuFlyoutItem{Text="从素材库移除",IsEnabled=uses==0};
            forget.Click+=(_,_)=>ModifyFilm(()=>film.Forget(s));
            var inset=new MenuFlyoutItem{Text="在播放头添加画中画",IsEnabled=film.Total>0};
            inset.Click+=(_,_)=>InsertLayer(s);
            menu.Items.Add(edit);menu.Items.Add(inset);
            if(NeedsRaw(s))
            {
                var link=new MenuFlyoutItem{Text=s.Originals==null?"关联原始 NEF 文件夹":"重新关联原始 NEF 文件夹"};
                link.Click+=async(_,_)=>
                {
                    try{await LinkEdit(s);}
                    catch(Exception ex){if(!closed)EditMessage(ex.Message);}
                };
                menu.Items.Add(link);
            }
            menu.Items.Add(forget);
            card.ContextFlyout=menu;
            EditBin.Children.Add(card);
        }
    }
    async Task FillEditThumbs(List<(Image Image,EditSource Source,int Frame)> requests,CancellationToken ct)
    {
        var cache=editProxy;
        if(zoomFollow)
        {
            try{await Task.Delay(75,ct);}
            catch(OperationCanceledException){return;}
        }
        foreach(var (target,source,frame) in requests)
        {
            try
            {
                var small=await Task.Run(async()=>EditProxy.Small(await cache.Read(source,frame,ct)),ct);
                if(ct.IsCancellationRequested||closed)return;
                target.Source=small.ToImage();
            }
            catch(Exception ex)
            {
                if(ct.IsCancellationRequested||closed)return;
                ToolTipService.SetToolTip(target,ex.Message);
            }
        }
    }
    void EditResized(object sender,SizeChangedEventArgs e)
    {
        if(ready&&inEdit&&!closed)DrawEditLane();
    }
    void EditZoomChanged(object sender,RangeBaseValueChangedEventArgs e)
    {
        UpdateLaneZoom();
    }
    double EditX(int index)=>EditLane.Width*index/Math.Max(1,film.Total);
    double videoBottom;
    double captionTop=>videoBottom+(film.Project.HasCards?30:0);
    void LaneScrolled(object sender,ScrollViewerViewChangedEventArgs e)
    {
        LaneShift.Y=-EditScroll.VerticalOffset;
        if(!e.IsIntermediate&&film.Total>AudioAnalysis.MaxWindowFrames)QueueBeats();
    }
    void LaneHeaderResized(object sender,SizeChangedEventArgs e)
    {
        LaneClip.Rect=new Windows.Foundation.Rect(0,0,e.NewSize.Width,e.NewSize.Height);
        if(ready&&inEdit)DrawEditLane();
    }
    void DrawEditLane()
    {
        var ct=Renew(ref editThumbs);
        editBoxes.Clear();EditLane.Children.Clear();
        var requests=new List<(Image,EditSource,int)>();
        double w=Math.Min(100000,Math.Max(1,EditScroll.ActualWidth-1)*EditZoom.Value);
        var tracks=film.Project.Music;
        double extra=32+34*Math.Max(1,tracks.Length)+(film.Project.HasCards?30:0);
        videoBottom=videoTop-24+Math.Clamp(EditScroll.ActualHeight-12-extra-(videoTop-24),84,126);
        double h=videoBottom+extra;
        TrackLabels.Children.Clear();
        void Label(string text,double y,double height,SolidColorBrush color)
        {
            var label=new Border{Width=Math.Max(1,LaneHeader.ActualWidth),Height=height,Background=Brush(39,43,48),
                CornerRadius=new CornerRadius(4),Padding=new Thickness(9,0,2,0),
                Child=new TextBlock{Text=text,Foreground=color,FontSize=13,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis}};
            Canvas.SetTop(label,y);TrackLabels.Children.Add(label);
        }
        for(int t=film.Project.ExtraLanes+1;t>=2;t--)Label($"V{t}    叠加",LayerTop(t),29,Brush(158,200,239));
        Label("V1    主视频",videoTop,videoBottom-videoTop,Gold);
        if(film.Project.HasCards)Label("T2    首尾",videoBottom+2,27,Brush(239,192,141));
        Label("T1    字幕",captionTop+3,29,Brush(206,178,246));
        for(int i=0;i<Math.Max(1,tracks.Length);i++)
            Label($"A{i+1}    "+(i<tracks.Length&&tracks[i].Muted?"已静音":"配乐"),captionTop+35+i*34,30,Brush(108,215,193));
        EditLane.Width=w;EditLane.Height=h;
        void Place(FrameworkElement item,double x,double y)
        {
            Canvas.SetLeft(item,x);Canvas.SetTop(item,y);
            item.IsHitTestVisible=false;EditLane.Children.Add(item);
        }
        if(film.Total==0)
        {
            Place(new TextBlock{Text="将延时序列加入时间线",Foreground=Muted},15,h/2-10);
        }
        else
        {
            int unit=1;
            while(EditX(unit)<96&&unit<100_000_000)
                unit=unit switch{1=>2,2=>5,5=>10,10=>15,15=>30,_=>unit*2};
            for(long j=0;j<film.Total;j+=unit)
            {
                double x=EditX((int)j);
                Place(new Border{Width=1,Height=10,Background=Muted},x,13);
                if(x+80<w)Place(new TextBlock{Text=TimeClip.Code((int)j),Foreground=Muted,FontSize=12},x+5,1);
            }
            double nextX=-1;
            for(int i=0;i<film.Cuts.Length;i++)
            {
                var cut=film.Cuts[i];
                double x=EditX(film.Offsets[i]),width=EditX(film.Offsets[i+1])-x;
                if(x<nextX&&i!=film.Index)continue;
                nextX=x+1;
                var stack=cut.Source.Clip.Source==null;
                var track=new Grid();
                track.RowDefinitions.Add(new(){Height=new GridLength(23)});
                track.RowDefinitions.Add(new());
                track.Children.Add(new TextBlock{Text=$"{i+1:D2}     {SourceTitle(cut.Source)}     ·     {cut.Interval}   {cut.Playback}",
                    Margin=new Thickness(7,0,3,0),VerticalAlignment=VerticalAlignment.Center,FontSize=12,
                    TextTrimming=TextTrimming.CharacterEllipsis});
                var strip=new Grid{ColumnSpacing=1};
                Grid.SetRow(strip,1);track.Children.Add(strip);
                int count=Math.Clamp((int)Math.Round(width/116),1,10);
                if(width>15&&requests.Count<180)
                for(int j=0;j<count;j++)
                {
                    strip.ColumnDefinitions.Add(new());
                    var image=new Image{Stretch=Stretch.UniformToFill,Opacity=.94};
                    Grid.SetColumn(image,j);strip.Children.Add(image);
                    requests.Add((image,cut.Source,cut.SourceAt((int)((j+.5)*cut.Count/count))));
                }
                var box=new Border{Width=Math.Max(1,width-1),Height=videoBottom-videoTop,Child=track,CornerRadius=new CornerRadius(4),
                    BorderThickness=new Thickness(2),Background=stack?Brush(32,73,76):Brush(48,75,102)};
                editBoxes.Add((i,box));Place(box,x,videoTop);
                if(cut.Fade is {} fade)
                {
                    int a=Math.Clamp(fade.In-fade.Offset,0,cut.Count);
                    int b=Math.Clamp(fade.Out-(fade.Span-fade.Offset-cut.Count),0,cut.Count);
                    void Ramp(int first,int last)
                    {
                        double left=x+EditX(first),right=Math.Min(x+width,x+EditX(last));
                        if(right<=left)return;
                        double Y(int j)=>videoBottom-4-(videoBottom-videoTop-32)*cut.OpacityAt(j);
                        Place(new Microsoft.UI.Xaml.Shapes.Line{X1=0,X2=right-left,Y1=Y(first),Y2=Y(Math.Min(cut.Count-1,last)),Stroke=Gold,StrokeThickness=1.6},left,0);
                    }
                    if(a>0)Ramp(0,a);
                    if(b>0)Ramp(cut.Count-1-b,cut.Count);
                }
                if(cut.Overlap>0)
                {
                    double span=EditX(cut.Overlap);
                    Place(new Border{Width=Math.Max(2,span),Height=videoBottom-videoTop-23,Background=Gold,Opacity=.35},x,videoTop+23);
                    Place(new Border{Width=Math.Min(width,Math.Max(3,span)),Height=3,Background=Gold},x,videoTop+23);
                    if(width>48)Place(new Border{Background=Brush(70,52,33),Padding=new Thickness(5,1,5,1),
                        Child=new TextBlock{Text=BlendName(cut.Blend),Foreground=Gold,FontSize=12}},x+2,videoTop+26);
                }
            }
            void Block(int start,int end,double y,string text,SolidColorBrush color,int rowHeight)
            {
                if(start>=film.Total)return;
                double width=EditX(Math.Min(film.Total,end)-start);
                Place(new Border{Background=color,CornerRadius=new CornerRadius(3),Height=rowHeight,Width=Math.Max(1,width-1),
                    Padding=new Thickness(6,0,3,0),Child=new TextBlock{Text=text,VerticalAlignment=rowHeight==30?VerticalAlignment.Top:VerticalAlignment.Center,
                        FontSize=12,Foreground=WhiteText,TextTrimming=TextTrimming.CharacterEllipsis}},EditX(start),y);
            }
            foreach(var overlay in film.Project.Overlays)
            {
                bool selected=overlay.Id==layerId;
                string label=(overlay.Hidden?"隐藏  ·  ":"")+SourceTitle(overlay.Shot.Source)+$"   {overlay.Place.Scale:P0}";
                Block(overlay.Start,overlay.End,LayerTop(overlay.Track),label,overlay.Hidden?Brush(57,62,68):
                    selected?Brush(54,105,152):Brush(48,73,100),29);
            }
            if(film.Project.HasCards)
            {
                var (intro,outro)=film.Project.CardLengths(film.Total);
                if(intro>0)Block(0,intro,videoBottom+2,"片头   "+film.Project.Opening!.Text.Replace('\n',' '),Brush(107,74,49),27);
                if(outro>0)Block(film.Total-outro,film.Total,videoBottom+2,"片尾   "+film.Project.Closing!.Text.Replace('\n',' '),Brush(107,74,49),27);
            }
            foreach(var title in film.Project.Captions)
                Block(title.Start,title.End,captionTop+3,title.Text.Replace('\n',' '),Brush(83,65,114),29);
            if(film.Project.Captions.Length==0)
                Place(new TextBlock{Text="＋  添加字幕",Foreground=Muted,FontSize=12},8,captionTop+9);
            if(tracks.Length==0)Place(new TextBlock{Text="＋  添加配乐",Foreground=Muted,FontSize=12},8,captionTop+42);
            for(int i=0;i<tracks.Length;i++)
            {
                var t=tracks[i];double y=captionTop+35+i*34;
                if(t.Start>=film.Total)continue;
                Block(t.Start,t.Start+t.Length,y,Path.GetFileName(t.Path),t.Muted?Brush(58,60,64):
                    i==trackIndex?Brush(32,103,94):Brush(31,74,74),30);
                DrawWave(i,t,y,Place);
                int count=Math.Min(t.Length,film.Total-t.Start);
                double Y(double gain)=>y+27-6*gain;
                var line=new Microsoft.UI.Xaml.Shapes.Polyline{Stroke=t.Muted?Muted:Brush(122,235,207),StrokeThickness=1.4};
                line.Points.Add(new(EditX(t.Start),Y(SoundMix.Level(t,0))));
                foreach(var key in t.Keys.Where(k=>k.Frame<count))
                {
                    double x=EditX(t.Start+key.Frame),ky=Y(key.Gain);
                    line.Points.Add(new(x,ky));
                    Place(new Border{Width=7,Height=7,Background=Gold,CornerRadius=new CornerRadius(4)},Math.Max(0,x-3),ky-3);
                }
                line.Points.Add(new(EditX(t.Start+count),Y(SoundMix.Level(t,count-1))));
                Place(line,0,0);
            }
            playHead.Height=h;Place(playHead,0,0);
            dropHead.Height=h;dropHead.Visibility=Visibility.Collapsed;Place(dropHead,0,0);
            MarkEditSelection();MoveEditHead();
        }
        editThumbTask=FillEditThumbs([..binFrames,..requests],ct);
    }
    void MarkEditSelection()
    {
        int selected=film.Index;
        foreach(var (i,box) in editBoxes)
        {
            if(i>=film.Cuts.Length)continue;
            var stack=film.Cuts[i].Source.Clip.Source==null;
            box.BorderBrush=i==selected?Gold:stack?Brush(77,146,147):Brush(87,122,154);
            box.Background=i==selected?Brush(86,61,37):stack?Brush(32,73,76):Brush(48,75,102);
        }
    }
    void MoveEditHead()
    {
        if(!inEdit||film.Total==0||!double.IsFinite(EditLane.Width))return;
        double x=EditX(film.Cursor);
        Canvas.SetLeft(playHead,x);
        if(zoomFollow)return;
        if(x<EditScroll.HorizontalOffset||x>EditScroll.HorizontalOffset+EditScroll.ViewportWidth-2)
            EditScroll.ChangeView(Math.Max(0,x-EditScroll.ViewportWidth*.2),null,null,true);
    }
    int FrameAt(double x)=>Math.Clamp((int)(x/Math.Max(1,EditLane.Width)*film.Total),0,film.Total-1);
    void EditPointerLost(object sender,PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId==editPointer)CancelLaneDrag();
    }
}
