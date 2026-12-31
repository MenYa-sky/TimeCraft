using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);
    readonly StudioStore studioStore=new(App.Verifying?Path.Combine(App.Results,"profile"):App.Work);
    StudioOptions studio=StudioOptions.Default;
    string? studioWarning;
    bool quietDesk,preferLeft;
    double studioScale;
    readonly List<(Workbench Desk,int Side,ResizeGrip Grip)> paneGrips=[];

    static RectInt32 InitialFrame(RectInt32 work,double scale,StudioOptions options)
    {
        scale=double.IsFinite(scale)&&scale is >=.75 and <=8?scale:1;
        int w=Math.Max(1,Math.Min((int)Math.Round((options.Width==0?1620:options.Width)*scale),(int)(work.Width*.94)));
        int h=Math.Max(1,Math.Min((int)Math.Round((options.Height==0?1050:options.Height)*scale),(int)(work.Height*.94)));
        return new(work.X+(work.Width-w)/2,work.Y+(work.Height-h)/2,w,h);
    }
    void StartFrame(RectInt32 bounds)
    {
        try{studio=studioStore.Read();}
        catch(Exception ex){studioWarning="未能读取工作区，已临时采用默认设置。"+ex.Message;}
        double dpi=GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this))/96d;
        AppWindow.MoveAndResize(InitialFrame(bounds,dpi,studio));
    }
    void StartCustomDesk()
    {
        deskActions.Add(new("tools.workspace","工作区与快捷键","工具","\uE713","",()=>OpenStudioOptions(this,new())));
        RegisterAction(new("tools.focus","显示或隐藏侧栏","工具","\uE8A9","F9",ToggleQuiet),VirtualKey.F9,VirtualKeyModifiers.None);
        IndexShortcuts();
        try{if(studioWarning==null)studio=studioStore.Read(ValidateShortcuts);UseShortcuts(studio);}
        catch(Exception ex)
        {
            studioWarning="快捷键不可用，已临时采用默认设置。"+ex.Message;
            studio=studio with{Commands=new()};UseShortcuts(studio);
        }
        SetupPaneGrips();
        Root.Loaded+=(_,_)=>{
            studioScale=Root.XamlRoot.RasterizationScale;
            Root.XamlRoot.Changed+=DpiChange;
            LayoutStudio();
            if(studioWarning!=null)ProjectStatus(studioWarning,true);
        };
        Closed+=(_,_)=>{if(Root.XamlRoot is {} root)root.Changed-=DpiChange;};
    }
    void DpiChange(XamlRoot root,XamlRootChangedEventArgs args)
    {
        if(closed||!ready||Math.Abs(root.RasterizationScale-studioScale)<.0001)return;
        studioScale=root.RasterizationScale;
        LayoutStudio();
        if(InProof)PaintProof();
        else if(stacking)DrawStack();
        else if(workspace==Workbench.Photo)Draw();
        else if(inTime)DrawTimeTracks();
        if(SurveyPanel.Visibility==Visibility.Visible)DrawComparison();
    }
    void ShowOtherPane(object sender,RoutedEventArgs e)
    {
        if(libraryFull||commandOpen||projectCommand||closePrompt)return;
        preferLeft=!preferLeft;quietDesk=false;
        QuietCommand.Text="隐藏侧栏";LayoutStudio();
    }
    void FocusDeskClick(object sender,RoutedEventArgs e)=>ToggleQuiet();
    void ToggleQuiet()
    {
        if(libraryFull||commandOpen||closePrompt||projectCommand)return;
        quietDesk=!quietDesk;
        QuietCommand.Text=quietDesk?"恢复侧栏":"隐藏侧栏";
        LayoutStudio();
    }

    static int LeftMin(Workbench area)=>area is Workbench.Library or Workbench.Edit?160:196;
    static int RightMin(Workbench area)=>area switch{Workbench.Library=>210,Workbench.Edit=>220,_=>234};
    static int FoldAt(Workbench area)=>area is Workbench.Library or Workbench.Edit?724:850;
    static (int Left,int Right) Columns(Workbench area,double width,DeskLayout profile,bool hidden,bool showLeft=false)
    {
        if(hidden)return (0,0);
        int left=area switch
        {
            Workbench.Library=>width<1010?175:218,
            Workbench.Edit=>width<850?160:width<1100?194:248,
            _=>width<1120?200:238
        };
        int right=area switch
        {
            Workbench.Library=>width<1160?211:268,
            Workbench.Edit=>width<1000?220:282,
            _=>width<1000?234:294
        };
        int minLeft=LeftMin(area),minRight=RightMin(area);
        int space=Math.Max(0,(int)width-(area==Workbench.Library?304:358));
        bool fold=width<FoldAt(area)||space<minLeft+minRight;
        if(profile.Right>0)right=profile.Right;
        if(profile.Left>0)left=profile.Left;
        if(fold&&showLeft)return (Math.Clamp(left,minLeft,Math.Max(minLeft,space)),0);
        right=Math.Clamp(right,minRight,Math.Max(minRight,space-(fold?0:minLeft)));
        left=fold?0:Math.Clamp(left,minLeft,Math.Max(minLeft,space-right));
        return (left,right);
    }
    DeskLayout Profile(Workbench area)=>studio.Layouts.GetValueOrDefault(area.ToString());
    (int Left,int Right) PaneSizes(Workbench area,double width)=>Columns(area,width,Profile(area),
        quietDesk||area==Workbench.Library&&libraryFull,preferLeft);

    double BottomSize(Workbench area,double height,double desired,bool measured=false)
    {
        int bottom=Profile(area).Bottom;
        double min=area==Workbench.Edit?168:measured?260:205;
        double max=Math.Min(600,Math.Max(min,Math.Floor(height-230)));
        return Math.Clamp(bottom==0?desired:bottom,min,max);
    }

    void LayoutStudio()
    {
        double w=Root.ActualWidth,h=Root.ActualHeight;
        if(w<=0||h<=0||closed)return;
        void Size(Workbench a,ColumnDefinition left,ColumnDefinition right)
        {
            var pair=PaneSizes(a,w);
            left.Width=new GridLength(pair.Left);right.Width=new GridLength(pair.Right);
        }
        Size(Workbench.Photo,LeftColumn,RightColumn);
        Size(Workbench.Stack,StackLeft,StackRight);
        Size(Workbench.Time,TimeLeft,TimeRight);
        Size(Workbench.Edit,EditLeft,EditRight);
        CompactPaneCommand.Visibility=w<FoldAt(workspace)?Visibility.Visible:Visibility.Collapsed;
        CompactPaneCommand.Text=preferLeft?"显示右侧面板":"显示左侧面板";
        PlaceSkyPanel(TimeLeft.Width.Value==0&&TimeRight.Width.Value>0);
        NarrowCenter.Visibility=StackLeft.Width.Value==0?Visibility.Visible:Visibility.Collapsed;
        TimeRail.Width=new GridLength(w<950?140:200);
        EditRail.Width=new GridLength(w<950?122:160);
        SizeEditBottom(h);LightLayout();
        LibraryLayout();
        RefreshGrips();
        if(ready&&stacking)RefreshTracks();
    }

    void SaveStudio(StudioOptions options,bool hotkeys)
    {
        ValidateShortcuts(options);
        studioStore.Save(options);
        studio=options;
        if(hotkeys)UseShortcuts(options);
        studioWarning=null;
        LayoutStudio();
    }

    sealed class ResizeGrip:Grid
    {
        internal ResizeGrip(bool bottom)
        {
            ProtectedCursor=InputSystemCursor.Create(bottom?InputSystemCursorShape.SizeNorthSouth:InputSystemCursorShape.SizeWestEast);
            Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var line=new Border{Background=Gold,Opacity=0};
            if(bottom){Height=6;line.Height=2;line.VerticalAlignment=VerticalAlignment.Top;}
            else{Width=6;line.Width=2;line.HorizontalAlignment=HorizontalAlignment.Center;}
            Children.Add(line);
            PointerEntered+=(_,_)=>line.Opacity=.7;
            PointerExited+=(_,_)=>line.Opacity=0;
            PointerCaptureLost+=(_,_)=>line.Opacity=0;
        }
    }
    void RefreshGrips()
    {
        foreach(var (area,side,grip) in paneGrips)
        {
            var sizes=PaneSizes(area,Root.ActualWidth);
            bool active=side==0?sizes.Left!=0:side==1?sizes.Right!=0:true;
            grip.Visibility=active?Visibility.Visible:Visibility.Collapsed;
        }
    }
    void SetupPaneGrips()
    {
        foreach(var (desk,box) in new[]{(Workbench.Library,LibraryWorkspace),(Workbench.Photo,PhotoWorkspace),
            (Workbench.Stack,StackWorkspace),(Workbench.Time,TimeWorkspace),(Workbench.Edit,EditWorkspace)})
        {
            AttachGrip(desk,box,0);AttachGrip(desk,box,1);
            if(desk==Workbench.Time||desk==Workbench.Edit)AttachGrip(desk,box,2);
        }
    }
    void AttachGrip(Workbench area,Grid box,int side)
    {
        bool bottom=side==2;
        var grip=new ResizeGrip(bottom);
        string label=bottom?"时间线高度":side==0?"左栏宽度":"右栏宽度";
        AutomationProperties.SetName(grip,label);
        ToolTipService.SetToolTip(grip,"拖动设置"+label+"，双击恢复自适应");
        if(bottom)
        {
            Grid.SetRow(grip,1);Grid.SetColumnSpan(grip,3);
            grip.VerticalAlignment=VerticalAlignment.Top;
        }
        else
        {
            Grid.SetColumn(grip,1);
            grip.HorizontalAlignment=side==0?HorizontalAlignment.Left:HorizontalAlignment.Right;
            if(area==Workbench.Library)Grid.SetRowSpan(grip,box.RowDefinitions.Count);
        }
        paneGrips.Add((area,side,grip));box.Children.Add(grip);
        uint? pointer=null;double origin=0,initial=0;
        StudioOptions start=studio;
        StudioOptions Changed(int value)
        {
            var pane=Profile(area);
            var updated=side switch{0=>pane with{Left=value},1=>pane with{Right=value},_=>pane with{Bottom=value}};
            return studio with{Layouts=new(studio.Layouts){[area.ToString()]=updated}};
        }
        double Coord(PointerRoutedEventArgs e)
        {
            var p=e.GetCurrentPoint(Root).Position;
            return side==0?p.X:side==1?-p.X:-p.Y;
        }
        void End(bool save)
        {
            if(pointer==null)return;
            pointer=null;
            if(!save||closed||workspace!=area){studio=start;LayoutStudio();return;}
            if(ReferenceEquals(start,studio))return;
            try{SaveStudio(studio,false);}
            catch(Exception ex){studio=start;LayoutStudio();ProjectStatus("未能保存布局。"+ex.Message,true);}
        }
        grip.PointerPressed+=(_,e)=>{
            if(pointer!=null||commandOpen||workspace!=area||!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed||!grip.CapturePointer(e.Pointer))return;
            pointer=e.Pointer.PointerId;start=studio;origin=Coord(e);
            initial=bottom?box.RowDefinitions[1].ActualHeight:box.ColumnDefinitions[side==0?0:2].ActualWidth;
            e.Handled=true;
        };
        grip.PointerMoved+=(_,e)=>{
            if(pointer!=e.Pointer.PointerId)return;
            int value=(int)Math.Round(initial+Coord(e)-origin);
            if(Math.Abs(value-initial)<2&&ReferenceEquals(start,studio))return;
            value=side switch{0=>Math.Clamp(value,LeftMin(area),420),1=>Math.Clamp(value,RightMin(area),520),_=>Math.Clamp(value,area==Workbench.Time?205:168,600)};
            studio=Changed(value);LayoutStudio();e.Handled=true;
        };
        grip.PointerReleased+=(_,e)=>{
            if(pointer!=e.Pointer.PointerId)return;
            End(true);grip.ReleasePointerCapture(e.Pointer);e.Handled=true;
        };
        grip.PointerCaptureLost+=(_,_)=>End(false);
        grip.PointerCanceled+=(_,_)=>End(false);
        grip.DoubleTapped+=(_,e)=>{
            if(pointer!=null)return;
            try{SaveStudio(Changed(0),false);}
            catch(Exception ex){ProjectStatus("未能恢复布局。"+ex.Message,true);}
            e.Handled=true;
        };
    }
}
