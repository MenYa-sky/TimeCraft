using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckMaskEditing(string name,Action<bool,string> check)
    {
        Point At(double x,double y)=>new(photoRect.Left+x*photoRect.Width,photoRect.Top+y*photoRect.Height);
        void Gesture(int handle,bool alt,bool shift,params Point[] pts)
        {
            photoPointer=500;
            BeginPhotoGesture(pts[0],handle,alt);
            foreach(var pt in pts.Skip(1))UpdatePhotoGesture(pt,shift);
            CommitPhotoGesture();
        }
        var args=new RoutedEventArgs();
        var neutral=PhotoNeutral;
        var r=new Rect(100,50,800,400);
        photoHandles.Draw(PhotoPins,r,1,neutral);
        check(photoHandles.Hit(new Point(500,250))==0&&photoHandles.Hit(new Point(400,172))==2&&
            photoHandles.Hit(new Point(422,328))==4,"linear center, outer edge and feather hits");
        var p=PhotoHandles.Drag(r,1,neutral,3,new(500,328),new(500,354),false);
        var tilted=PhotoHandles.Drag(r,1,p,1,new(560,250),new(500,310),true);
        check(Math.Abs(p.RadiusY-.4)<.00001&&tilted.Angle==90,"linear extent and snapped rotation");
        photoHandles.Draw(PhotoPins,r,2,neutral);
        var scaled=PhotoHandles.Drag(r,2,neutral,5,new(692,250),new(740,250),true);
        check(photoHandles.Hit(new(692,250))==5&&Math.Abs(scaled.RadiusX-.30)<.00001&&
            Math.Abs(scaled.RadiusY-.375)<.00001,"radial axes with aspect lock");
        Draw();
        var radial=PhotoPoint;
        Gesture(0,false,false,At(radial.X,radial.Y),At(.53,.74));
        check(Math.Abs(PhotoPoint.X-.53)<.0001&&Math.Abs(PhotoPoint.Y-.74)<.0001,"move radial center with image coordinates");
        var pin=At(PhotoPoint.X,PhotoPoint.Y);
        Gesture(1,false,true,new Point(pin.X,pin.Y-120),new Point(pin.X+45,pin.Y-120));
        check(PhotoPoint.Angle==15,"rotated ellipse tracks drag");
        PhotoGradeOverlay.IsChecked=true;
        await photoGradeTask;
        await Task.Delay(250);
        await Snapshot("radial-"+name+".png");
        PhotoScopeClick(PhotoSky,args);
        var auto=photoMatte!;
        int w=auto.Width,h=auto.Height;
        int ridge=Enumerable.Range(0,h).FirstOrDefault(y=>auto.Sky[y*w+w/2]==0,h/2);
        double y0=Math.Clamp((ridge-3.0)/h,.05,.95);
        var refresh=RenderAsync();
        PhotoBoundaryClick(TracePhotoEdge,args);
        Gesture(-1,false,false,At(.485,y0),At(.5,y0+.002),At(.52,y0));
        var manual=photoMatte!;
        await refresh;
        check(ReferenceEquals(manual,photoMatte),"in-flight development keeps the latest manual boundary");
        check(manual.Corrected&&manual.Sky[(int)((y0+.006)*h)*w+w/2-w/100]==0&&
              Enumerable.Range(0,h).All(y=>manual.Sky[y*w]==auto.Sky[y*w]),"trace only replaces covered columns");
        PhotoBoundaryClick(PaintPhotoSky,args);
        Gesture(-1,false,false,At(.5,.95));
        check(photoMatte!.Sky[(int)(.95*h)*w+w/2]==255,"sky correction adds a circular dab");
        Gesture(-1,true,false,At(.5,.95));
        check(photoMatte!.Sky[(int)(.95*h)*w+w/2]==0,"Alt reverses correction");
        MaskHistory(false);MaskHistory(false);
        check(ReferenceEquals(photoMatte,manual),"undo two boundary edits");
        RestorePhotoBoundary(this,args);
        check(ReferenceEquals(photoMatte,auto),"restore automatic mask");
        MaskHistory(false);
        check(ReferenceEquals(photoMatte,manual),"undo restore");
        PhotoGradeList.SelectedIndex=1;
        var linear=PhotoPoint;
        Gesture(0,false,true,At(linear.X,linear.Y),At(.52,.43));
        check(PhotoPoint.X==linear.X&&Math.Abs(PhotoPoint.Y-.43)<.0001,"Shift locks linear center drag");
        ComposePhoto(3,2);
        var component=PhotoPoint;
        Gesture(0,false,false,At(component.X,component.Y),At(.43,.29));
        check(PhotoItem.Point.Ev==.28f&&PhotoComponent?.Op==3&&Math.Abs(PhotoPoint.X-.43)<.0001,
            "secondary radial intersection moves independently");
        ComposePhoto(2,1);
        check(PhotoComponent?.Op==2&&PhotoKind==1,"gradient subtraction");
        RemovePhotoPartClick(this,args);
        SetPhotoPart(-1);
        await photoGradeTask;
        await Task.Delay(250);
        await Snapshot("linear-"+name+".png");

        AddPhotoBrush(this,args);
        SetPhotoGradePoint(PhotoNeutral with{Ev=.55f});
        PhotoTip.Value=42;
        Gesture(-1,false,false,At(.35,.3),At(.45,.33),At(.6,.26));
        PhotoTip.Value=16;
        Gesture(-1,true,false,At(.45,.33));
        check(PhotoComponents.Length==2&&PhotoComponents[0].Path.Length==6&&PhotoComponents[1].Op==2,
            "continuous stroke and temporary eraser");
        MaskHistory(false);check(PhotoComponents.Length==1,"undo eraser");
        MaskHistory(true);check(PhotoComponents.Length==2,"redo eraser");
        ComposePhoto(3,1);
        var items=photoGradeItems.ToArray();
        check(PhotoComponents.Length==3&&PhotoKind==1&&PhotoItem.Kind==3,"brush combined with a linear intersection");
        var probe=new Frame(new byte[600*400*4],600,400,600,400,"",0);
        var allSky=new SkyMask(2,2,[255,255,255,255],true,false,false);
        var allGround=new SkyMask(2,2,[0,0,0,0],true,false,false);
        var tint=GradeRender.PhotoOverlay(probe,items,allSky,photoGradeSelected,default);
        int Red(int x,int y)=>tint.Bgra[(y*600+x)*4+2];
        check(Red(354,106)>0&&Red(270,132)==0&&Red(10,10)==0,"combined weights keep paint, erase center and exclude exterior");
        check(GradeRender.PhotoOverlay(probe,items,allGround,photoGradeSelected,default).Bgra.All(v=>v==0),
            "sky brush cannot bleed into ground");
        SetPhotoTool(1);
        await photoGradeTask;
        PhotoGradePanel.StartBringIntoView();
        await Task.Delay(350);
        ShowTip(At(.42,.32));
        await Snapshot("brush-"+name+".png");
        HideTip();
        var target=At(.42,.32);
        ZoomAt(FitScale*2,target);offsetX+=12;offsetY-=14;Draw();
        Gesture(-1,false,false,At(.42,.32));
        check(Math.Abs(PhotoComponents[^1].Path[0]-.42)<.00001&&Math.Abs(PhotoComponents[^1].Path[1]-.32)<.00001,
            "zoom and pan preserve normalized coordinates");
        Switch(Layer.Split);
        check(layer==Layer.Split&&!IsPhotoArea(At(.35,.45))&&IsPhotoArea(At(.6,.45)),"split left protected");
        Gesture(-1,false,false,At(.6,.44),At(.35,.44),At(.6,.58));
        check(PhotoComponents[^1].Path.Length==2,"no phantom path on split re-entry");
        MaskHistory(false);
        Switch(Layer.Developed);FitView();
        PhotoGradeOverlay.IsChecked=false;
        await photoGradeTask;
        var invalid=CapturePhoto();
        invalid.Items[^1].Parts![0].Path[0]=float.NaN;
        bool rejected=false;
        try{invalid.Validate();}catch(InvalidDataException){rejected=true;}
        check(rejected&&float.IsFinite(PhotoComponents[0].Path[0]),"malformed stroke rejected, snapshot owns coordinates");
    }
}
