using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly PhotoHandles photoHandles=new();
    Rect photoRect,gestureRect;
    uint? photoPointer;
    Point photoDown;
    int photoHandle,strokeMode;
    GradePoint? gestureStart,gestureShape;
    readonly List<float> photoPath=[];
    float strokeRadius;
    long tintRevision;
    bool tintBusy,strokeEnded,hidePhotoPins;
    bool DraggingShape=>photoPointer!=null&&photoHandle>=0;

    static bool KeyHeld(VirtualKey key)=>
        (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)&Windows.UI.Core.CoreVirtualKeyStates.Down)!=0;
    void DrawPhotoTools(Rect rect,double seam)
    {
        photoRect=rect;
        DrawPhotoSurface(rect,seam);
        bool show=PhotoEditing&&photoGradeSelected>0;
        PhotoGuides.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!show){photoHandles.Hide();return;}
        double left=Math.Max(seam,rect.Left),top=Math.Max(0,rect.Top);
        PhotoGuides.Width=View.ActualWidth;PhotoGuides.Height=View.ActualHeight;
        PhotoGuides.Clip=new RectangleGeometry{Rect=new Rect(left,top,
            Math.Max(0,Math.Min(View.ActualWidth,rect.Right)-left),
            Math.Max(0,Math.Min(View.ActualHeight,rect.Bottom)-top))};
        if(!hidePhotoPins&&PhotoWarp.IsChecked!=true&&PhotoLocal&&photoTool==0&&PhotoKind is 1 or 2)
            photoHandles.Draw(PhotoPins,rect,PhotoKind,gestureShape??PhotoPoint);
        else photoHandles.Hide();
        if(photoTool==0)HideTip();
    }

    bool IsPhotoArea(Point p)=>PhotoEditing&&photoRect.Width>0&&photoRect.Height>0&&photoRect.Contains(p)&&
        (layer!=Layer.Split||p.X>=seamRatio*View.ActualWidth);
    bool PhotoToolWheel(PointerRoutedEventArgs e)
    {
        var p=e.GetCurrentPoint(Stage);
        if(photoTool==0||photoTool==3&&!PhotoLocal||!IsPhotoArea(p.Position)||
            e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))return false;
        PhotoTip.Value=Math.Clamp(PhotoTip.Value+Math.Sign(p.Properties.MouseWheelDelta)*Math.Max(1,Math.Round(PhotoTip.Value*.1)),1,160);
        ShowTip(p.Position);e.Handled=true;return true;
    }
    void PhotoPointerExit(object sender,PointerRoutedEventArgs e)=>HideTip();
    void HideTip()=>PhotoTipRing.Visibility=PhotoTipCore.Visibility=Visibility.Collapsed;
    void ShowTip(Point p)
    {
        if(!IsPhotoArea(p)||photoTool==0||photoTool==3&&!PhotoLocal){HideTip();return;}
        void Circle(FrameworkElement ring,double r)
        {
            ring.Width=ring.Height=2*r;
            Canvas.SetLeft(ring,p.X-r);Canvas.SetTop(ring,p.Y-r);
            ring.Visibility=r<.5?Visibility.Collapsed:Visibility.Visible;
        }
        Circle(PhotoTipRing,PhotoTip.Value);
        Circle(PhotoTipCore,PhotoLocal?PhotoTip.Value*(1-PhotoSoft.Value/100):0);
    }
    bool BeginPhotoPointer(PointerRoutedEventArgs e,Point position)
    {
        if(photoPointer!=null)return true;
        if(!IsPhotoArea(position)||photoGradeSelected==0||!e.GetCurrentPoint(Stage).Properties.IsLeftButtonPressed||
            KeyHeld(VirtualKey.Space))return false;
        if(photoPicking){PickPhotoColor(position);e.Handled=true;return true;}
        int handle=photoTool==0?photoHandles.Hit(position):-1;
        if(handle<0&&photoTool==0)return false;
        if(!Stage.CapturePointer(e.Pointer))return false;
        detail.Cancel();
        photoPointer=e.Pointer.PointerId;e.Handled=true;
        BeginPhotoGesture(position,handle,KeyHeld(VirtualKey.Menu));
        return true;
    }

    void BeginPhotoGesture(Point position,int handle,bool reverse)
    {
        photoDown=position;gestureRect=photoRect;photoHandle=handle;
        gestureStart=PhotoPoint;photoPath.Clear();strokeEnded=false;
        strokeMode=reverse&&photoTool is 1 or 2?3-photoTool:photoTool;
        if(handle>=0)
        {
            gestureShape=gestureStart;
            return;
        }
        double size=Math.Min(gestureRect.Width,gestureRect.Height);
        strokeRadius=(float)Math.Clamp(PhotoTip.Value/size,.0001,.5);
        PhotoInk.Stroke=strokeMode switch{2=>Brush(89,203,224),3=>WhiteText,_=>Gold};
        PhotoInk.StrokeThickness=strokeMode==3&&!PhotoLocal?2:strokeRadius*size*2;
        PhotoInk.Points=new PointCollection();
        AddPhotoSample(position);
    }

    void AddPhotoSample(Point p)
    {
        float x=(float)Math.Clamp((p.X-gestureRect.Left)/gestureRect.Width,0,1);
        float y=(float)Math.Clamp((p.Y-gestureRect.Top)/gestureRect.Height,0,1);
        if(photoPath.Count>=2)
        {
            double dx=(x-photoPath[^2])*gestureRect.Width,dy=(y-photoPath[^1])*gestureRect.Height;
            if(dx*dx+dy*dy<.25)return;
        }
        if(photoPath.Count>=PhotoRecipe.MaxPoints*2)return;
        photoPath.Add(x);photoPath.Add(y);
        PhotoInk.Points.Add(p);
    }

    void MovePhotoPointer(PointerRoutedEventArgs e)
    {
        var pos=e.GetCurrentPoint(Stage).Position;
        if(photoPointer==null){if(photoTool!=0)ShowTip(pos);return;}
        if(e.Pointer.PointerId!=photoPointer)return;
        e.Handled=true;
        if(!PhotoEditing||!gestureRect.Equals(photoRect)){CancelPhotoGesture();return;}
        if(!strokeEnded)ShowTip(pos);
        UpdatePhotoGesture(pos,e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift));
    }

    void UpdatePhotoGesture(Point position,bool shift)
    {
        if(photoHandle<0)
        {
            // Finish at the first exit. Re-entering after crossing a split
            // or the image boundary must not paint an interpolated chord.
            if(!IsPhotoArea(position)){strokeEnded=true;HideTip();}
            if(!strokeEnded)AddPhotoSample(position);
            return;
        }
        gestureShape=PhotoHandles.Drag(gestureRect,PhotoKind,gestureStart!,photoHandle,photoDown,position,shift);
        photoHandles.Draw(PhotoPins,gestureRect,PhotoKind,gestureShape);
        if(PhotoGradeOverlayIndex>=0)PreviewGestureTint();
    }

    // Coalesce drag events. Only a small mask is sampled until release.
    async void PreviewGestureTint()
    {
        tintRevision++;
        if(tintBusy)return;
        tintBusy=true;
        try
        {
            while(!closed&&DraggingShape&&gestureShape!=null&&PhotoGradeOverlayIndex>=0)
            {
                long version=tintRevision;
                var rect=gestureRect;
                var mask=photoMatte!;
                var reference=PhotoOverlayRef;
                int selected=photoGradeSelected;
                var items=photoGradeItems.ToArray();
                items[selected]=WithGeometry(PhotoItem,gestureShape);
                double scale=768/Math.Max(rect.Width,rect.Height);
                int w=Math.Max(1,(int)Math.Round(rect.Width*scale)),h=Math.Max(1,(int)Math.Round(rect.Height*scale));
                var frame=await Task.Run(()=>
                {
                    var empty=new Frame(new byte[w*h*4],w,h,w,h,"",0);
                    var tint=PhotoPixels.Overlay(empty,items,mask,selected,CancellationToken.None,
                        reference==null?null:reference with{Guide=reference.Guide.Fit(w,h)});
                    var px=tint.Bgra;
                    int peak=items[selected].Parent switch{1=>255,2=>203,_=>230};
                    for(int i=0;i<px.Length;i+=4)
                        px[i+3]=(byte)Math.Min(255,(Math.Max(px[i+1],px[i+2])*255+peak/2)/peak);
                    return tint;
                });
                if(closed||!DraggingShape||PhotoGradeOverlayIndex<0||!rect.Equals(gestureRect))break;
                if(layer==Layer.Split)ImageB.Source=PhotoDeveloped?.Bitmap;else ImageA.Source=PhotoDeveloped?.Bitmap;
                PhotoDragTint.Source=frame.ToImage();
                PhotoDragTint.Width=rect.Width;PhotoDragTint.Height=rect.Height;
                Canvas.SetLeft(PhotoDragTint,rect.Left);Canvas.SetTop(PhotoDragTint,rect.Top);
                if(version==tintRevision)break;
            }
        }
        catch(Exception ex){if(!closed)App.Diagnostic(ex);}
        finally{tintBusy=false;}
    }

    void EndPhotoPointer(PointerRoutedEventArgs e)
    {
        e.Handled=true;
        if(!PhotoEditing||!gestureRect.Equals(photoRect)){CancelPhotoGesture();return;}
        UpdatePhotoGesture(e.GetCurrentPoint(Stage).Position,e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift));
        CommitPhotoGesture();
    }

    void CommitPhotoGesture()
    {
        var shape=gestureShape;
        var path=photoPath.ToArray();
        bool moved=shape!=null&&shape!=gestureStart;
        ClearGesture();
        if(photoHandle>=0)
        {
            if(moved)
            {
                RememberMask("变换 · "+CurrentMaskName);
                photoGradeItems[photoGradeSelected]=WithGeometry(PhotoItem,shape!);
                SyncPhotoInspector();
                ChangePhotoGrade();
            }
            else DisplayView();
        }
        else if(path.Length!=0)
        {
            if(PhotoLocal)
            {
                var tip=PhotoNeutral with{Feather=(float)(PhotoSoft.Value/100),Opacity=(float)(PhotoFlow.Value/100)};
                PhotoSelection? sample=PhotoEdgePen.IsChecked==true
                    ?new(Color:photoGuide!.Pick(path[0],path[1]),Tolerance:(float)(PhotoEdgeTolerance.Value/100)):null;
                AppendPhotoPart(new(strokeMode,sample==null?3:6,tip,strokeRadius,path,sample));
            }
            else
            {
                RememberMask("修正天地分界");
                photoMatte=PhotoBoundary.Correct(photoMatte!,path,strokeMode,strokeRadius);
                RefreshBoundaryNote();ChangePhotoGrade();
            }
        }
    }

    PhotoAdjustment WithGeometry(PhotoAdjustment item,GradePoint shape)
    {
        if(PhotoComponent is not {} part)return item with{Point=Geometry(item.Point,shape)};
        var parts=PhotoComponents.ToArray();
        parts[photoPart]=part with{Shape=shape};
        return item with{Parts=parts};
    }
    void ClearGesture()
    {
        photoPointer=null;gestureStart=gestureShape=null;photoPath.Clear();tintRevision++;
        PhotoDragTint.Source=null;PhotoInk.Points=new PointCollection();HideTip();
    }
    void CancelPhotoGesture()
    {
        if(photoPointer==null){HideTip();return;}
        ClearGesture();Stage.ReleasePointerCaptures();
        if(ready&&!closed)DisplayView();
    }
}
