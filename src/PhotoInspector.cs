using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    Rect navImage,photoBounds;
    uint? navPointer;
    int photoPage;
    long lastReadout;
    bool showClip;
    CancellationTokenSource clipRead=new();
    Task clipReadTask=Task.CompletedTask;
    sealed record ClipArea(Display Owner,int X,int Y,int Width,int Height,int Step,int Stride);
    ClipArea? warningArea;

    void InitializePhotoView()
    {
        Highlight(BasicJump,true);
        PhotoNav.SizeChanged+=(_,_)=>{if(ready&&workspace==Workbench.Photo)Draw();};
        PhotoNav.PointerCaptureLost+=(_,_)=>navPointer=null;
        PhotoNav.PointerCanceled+=(_,_)=>navPointer=null;
        PhotoNav.PointerReleased+=(_,e)=>{navPointer=null;PhotoNav.ReleasePointerCapture(e.Pointer);};
        PhotoNav.PointerPressed+=(_,e)=>{
            if(ZoomMaster==null||busy||photoSaving||photoPointer!=null)return;
            navPointer=e.Pointer.PointerId;
            if(!PhotoNav.CapturePointer(e.Pointer)){navPointer=null;return;}
            CenterAtNavigation(e.GetCurrentPoint(PhotoNav).Position);e.Handled=true;
        };
        PhotoNav.PointerMoved+=(_,e)=>{
            if(navPointer==e.Pointer.PointerId)CenterAtNavigation(e.GetCurrentPoint(PhotoNav).Position);
        };
        Stage.PointerExited+=(_,_)=>{if(!live)HistogramInfo.Text="R   G   B";};
        foreach(var (value,control,label) in new[]{(TempValue,Temperature,"色温"),(EvValue,Exposure,"曝光"),(ContrastValue,Contrast,"对比度")})
        {
            ToolTipService.SetToolTip(value,"单击输入"+label+"，双击滑块恢复默认值");
            value.Tapped+=(_,_)=>OpenNumber(control,label,value);
            control.DoubleTapped+=(_,e)=>{
                if(photoSaving||!control.IsEnabled)return;
                SetBasicNumber(control,null);
                e.Handled=true;
            };
        }
        RegisterAction(new("photo.clip","高光和暗部警告","照片处理","\uE7BA","J",()=>ClipClick(ClipToggle,new()),
            ()=>workspace==Workbench.Photo&&ZoomMaster!=null&&!photoSaving),VirtualKey.J,VirtualKeyModifiers.None);
        Closed+=(_,_)=>clipRead.Cancel();
    }

    void OpenNumber(Slider slider,string name,TextBlock value)
    {
        if(!slider.IsEnabled||photoSaving||photoGradeSource==null||slider==Temperature&&photoColor?.Balance!=null)return;
        var current=source;
        var editor=new NumberBox{Header=$"{name}   {slider.Minimum} 至 {slider.Maximum}",Value=slider.Value,
            Minimum=slider.Minimum,Maximum=slider.Maximum,SmallChange=slider.StepFrequency,
            SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Inline};
        var panel=new StackPanel{Spacing=10,MinWidth=222};
        var actions=new Grid{ColumnSpacing=8};
        actions.ColumnDefinitions.Add(new());actions.ColumnDefinitions.Add(new());
        var reset=new Button{Content=slider==Temperature?"原片白平衡":"重置此项",HorizontalAlignment=HorizontalAlignment.Stretch};
        var apply=new Button{Content="应用",Style=(Style)Application.Current.Resources["Gold"],HorizontalAlignment=HorizontalAlignment.Stretch};
        Grid.SetColumn(apply,1);actions.Children.Add(reset);actions.Children.Add(apply);
        panel.Children.Add(editor);panel.Children.Add(actions);
        var popup=new Flyout{Content=panel};
        void Accept(bool clear)
        {
            if(source!=current||!slider.IsEnabled||photoSaving){popup.Hide();return;}
            if(!clear&&!double.IsFinite(editor.Value))return;
            SetBasicNumber(slider,clear?null:editor.Value);
            popup.Hide();
        }
        apply.Click+=(_,_)=>Accept(false);reset.Click+=(_,_)=>Accept(true);
        editor.KeyUp+=(_,key)=>{if(key.Key==VirtualKey.Enter){Accept(false);key.Handled=true;}};
        popup.Opened+=(_,_)=>editor.Focus(FocusState.Programmatic);
        popup.ShowAt(value);
    }

    void SetBasicNumber(Slider slider,double? value)
    {
        if(slider==Temperature&&photoColor?.Balance!=null||value is {} n&&!double.IsFinite(n))return;
        if(slider==Temperature&&value==null)White.SelectedIndex=0;
        else
        {
            double v=value??0;
            double amount=Math.Round(v/slider.StepFrequency,MidpointRounding.AwayFromZero)*slider.StepFrequency;
            if(slider==Temperature&&amount==slider.Value)White.SelectedIndex=1;
            else slider.Value=Math.Clamp(amount,slider.Minimum,slider.Maximum);
        }
    }

    void CenterAtNavigation(Point p)
    {
        if(navImage.Width<=0||navImage.Height<=0||ZoomMaster is not {} d)return;
        double u=Math.Clamp((p.X-navImage.X)/navImage.Width,0,1);
        double v=Math.Clamp((p.Y-navImage.Y)/navImage.Height,0,1);
        detail.Cancel();
        if(zoom<=FitScale)zoom=Math.Max(FitScale*1.5,1/Dpi);
        offsetX=(.5-u)*d.Width*zoom;offsetY=(.5-v)*d.Height*zoom;
        Draw();
    }

    void DrawNavigator(Display d,Rect bounds)
    {
        photoBounds=bounds;
        if(!ReferenceEquals(Navigator.Source,d.Bitmap))Navigator.Source=d.Bitmap;
        double w=PhotoNav.ActualWidth,h=PhotoNav.ActualHeight;
        if(w<=0||h<=0||bounds.Width<=0||bounds.Height<=0)return;
        double z=Math.Min(w/d.Width,h/d.Height);
        double nw=d.Width*z,nh=d.Height*z;
        navImage=new((w-nw)/2,(h-nh)/2,nw,nh);
        double u0=Math.Clamp(-bounds.X/bounds.Width,0,1),u1=Math.Clamp((View.ActualWidth-bounds.X)/bounds.Width,0,1);
        double v0=Math.Clamp(-bounds.Y/bounds.Height,0,1),v1=Math.Clamp((View.ActualHeight-bounds.Y)/bounds.Height,0,1);
        NavRect.Visibility=u1-u0<.999||v1-v0<.999?Visibility.Visible:Visibility.Collapsed;
        Canvas.SetLeft(NavRect,navImage.X+u0*nw);Canvas.SetTop(NavRect,navImage.Y+v0*nh);
        NavRect.Width=Math.Max(1,(u1-u0)*nw);NavRect.Height=Math.Max(1,(v1-v0)*nh);
    }
    void ReadPixel66(Point point)
    {
        if(live||photoGradeMaskDisplay!=null||Environment.TickCount64-lastReadout<40)return;
        lastReadout=Environment.TickCount64;
        if(ZoomMaster is not {} d||!photoBounds.Contains(point)||photoBounds.Width<=0||
            (layer==Layer.Split&&point.X<seamRatio*View.ActualWidth))
        {HistogramInfo.Text="R   G   B";return;}
        int x=Math.Clamp((int)((point.X-photoBounds.X)*d.Width/photoBounds.Width),0,d.Width-1);
        int y=Math.Clamp((int)((point.Y-photoBounds.Y)*d.Height/photoBounds.Height),0,d.Height-1);
        using var stream=d.Bitmap.PixelBuffer.AsStream();
        stream.Position=4L*(y*d.Width+x);
        Span<byte> b=stackalloc byte[4];stream.ReadExactly(b);
        HistogramInfo.Text=$"R {b[2]}  G {b[1]}  B {b[0]}";
    }

    void PhotoSection(object sender,RoutedEventArgs e)
    {
        if(!ReferenceEquals(sender,BasicJump)&&photoGradeSource==null)return;
        photoPage=ReferenceEquals(sender,BasicJump)?0:ReferenceEquals(sender,LayerJump)?1:ReferenceEquals(sender,LocalJump)?2:3;
        Highlight(BasicJump,photoPage==0);Highlight(LayerJump,photoPage==1);
        Highlight(LocalJump,photoPage==2);Highlight(ColorJump,photoPage==3);
        PhotoSettingsBody.Padding=new Thickness(0);
        if(photoPage==0){PhotoSettingsScroll.ChangeView(null,0,null,true);return;}
        PhotoGradePanel.IsExpanded=true;
        int pending=photoPage;
        DispatcherQueue.TryEnqueue(()=>
        {
            if(closed||workspace!=Workbench.Photo||pending!=photoPage)return;
            PhotoSettingsScroll.UpdateLayout();
            var target=(FrameworkElement)(pending==2?PhotoShelfHost:pending==3?PhotoGradeHost:PhotoGradePanel);
            double offset=target.TransformToVisual(PhotoSettingsBody).TransformPoint(default).Y;
            double y=Math.Max(0,offset-(pending==2?76:8));
            // A short layer with no local masks may have its last two
            // headings below the maximum offset. Reserve only the missing tail.
            double tail=y+PhotoSettingsScroll.ViewportHeight-PhotoSettingsBody.ActualHeight;
            if(tail>0)
            {
                PhotoSettingsBody.Padding=new Thickness(0,0,0,Math.Ceiling(tail+1));
                PhotoSettingsScroll.UpdateLayout();
            }
            PhotoSettingsScroll.ChangeView(null,y,null,true);
        });
    }
    void ClipClick(object sender,RoutedEventArgs e)
    {
        showClip=!showClip;
        Highlight(ClipToggle,showClip);
        Draw();
    }
    static Frame ClipPixels(Stream source,ClipArea region,CancellationToken ct)
    {
        var (_,x,y,w,h,k,stride)=region;
        int width=(w+k-1)/k,height=(h+k-1)/k;
        byte[] pixels=new byte[4*width*height],line=new byte[4*w];
        for(int row=0;row<h;row++)
        {
            ct.ThrowIfCancellationRequested();
            source.Position=((y+row)*(long)stride+x)*4;
            source.ReadExactly(line);
            for(int col=0;col<w;col++)
            {
                int p=col*4;
                int peak=Math.Max(line[p],Math.Max(line[p+1],line[p+2]));
                if(peak is >1 and <255)continue;
                int i=((row/k)*width+col/k)*4;
                if(peak==255){pixels[i]=29;pixels[i+1]=38;pixels[i+2]=196;}
                else if(pixels[i+2]!=196){pixels[i]=196;pixels[i+1]=88;pixels[i+2]=32;}
                pixels[i+3]=196;
            }
        }
        return new(pixels,width,height,width,height,"端点提示",0);
    }
    void ClearClips()
    {
        if(warningArea!=null)clipRead.Cancel();
        warningArea=null;ClipLayer.Source=null;ClipLayer.Visibility=Visibility.Collapsed;
    }
    void DisplayClips(Display d,Rect bounds)
    {
        if(!showClip||workspace!=Workbench.Photo||live||photoGradeMaskDisplay!=null||!ready){ClearClips();return;}
        double sx=bounds.Width/d.Width,sy=bounds.Height/d.Height;
        double left=layer==Layer.Split?seamRatio*View.ActualWidth:0;
        int x0=Math.Clamp((int)Math.Floor((left-bounds.X)/sx),0,d.Width);
        int y0=Math.Clamp((int)Math.Floor(-bounds.Y/sy),0,d.Height);
        int x1=Math.Clamp((int)Math.Ceiling((View.ActualWidth-bounds.X)/sx),0,d.Width);
        int y1=Math.Clamp((int)Math.Ceiling((View.ActualHeight-bounds.Y)/sy),0,d.Height);
        if(x1<=x0||y1<=y0){ClearClips();return;}
        int step=Math.Max(1,(Math.Max(x1-x0,y1-y0)+2303)/2304);
        var area=new ClipArea(d,x0,y0,x1-x0,y1-y0,step,d.Width);
        ClipLayer.Width=step*Math.Ceiling((x1-x0)/(double)step)*sx;
        ClipLayer.Height=step*Math.Ceiling((y1-y0)/(double)step)*sy;
        Canvas.SetLeft(ClipLayer,bounds.X+x0*sx);Canvas.SetTop(ClipLayer,bounds.Y+y0*sy);
        double edge=Math.Max(0,left-bounds.X-x0*sx);
        ClipLayer.Clip=new RectangleGeometry{Rect=new Rect(edge,0,Math.Max(0,(x1-x0)*sx-edge),(y1-y0)*sy)};
        if(area==warningArea)return;
        ClipLayer.Visibility=Visibility.Collapsed;ClipLayer.Source=null;
        warningArea=area;
        clipReadTask=ReadClipLayer(area,Renew(ref clipRead));
    }
    async Task ReadClipLayer(ClipArea area,CancellationToken ct)
    {
        try
        {
            await Task.Delay(85,ct);
            using var input=area.Owner.Bitmap.PixelBuffer.AsStream();
            var result=await Task.Run(()=>ClipPixels(input,area,ct),ct);
            if(!closed&&!ct.IsCancellationRequested&&warningArea==area)
            {
                ClipLayer.Source=result.ToImage();ClipLayer.Visibility=Visibility.Visible;
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed&&!ct.IsCancellationRequested){ClearClips();Warn(ex.Message);}}
    }
}
