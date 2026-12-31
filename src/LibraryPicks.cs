using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    string? compareAnchor,compareCandidate;
    bool compareDetail,pairSync,pairReady;
    double pairX=.5,pairY=.5;
    string? keptReference;
    long keptSize,keptTime;
    bool keptZoom;
    // Never route a key-repeat, focus in an editor, or a stale pair
    // selection to all of the original photos.
    bool Comparing=>libraryMode=="compare";

    static bool QuickMatch(Asset asset,int mode)=>mode switch
    {
        1=>asset.Flag!=2,2=>asset.Flag==0&&asset.Stars==0&&asset.Color==0,
        3=>asset.Look!=null,4=>asset.Type==AssetType.Photo&&asset.Look==null,
        5=>Reader.IsRaw(asset.FileName),6=>Reader.Supports(asset.FileName)&&!Reader.IsRaw(asset.FileName),_=>true
    };

    void InitializePicks()
    {
        Root.PreviewKeyDown+=PickKey;
        LargeScroll.ViewChanged+=PairMoved;
        CompareScroll.ViewChanged+=PairMoved;
        deskActions.Add(new("library.compare","固定参考对比","素材","\uE8A1","C",()=>SetLibraryMode("compare"),
            ()=>inLibrary&&LibraryCompare.IsEnabled));
        deskActions.Add(new("library.search","搜索素材","素材","\uE721","Ctrl+F",FocusLibrarySearch,()=>inLibrary));
        deskActions.Add(new("library.advance","标记后自动前进","素材","\uE893","",()=>
            AdvancePick.IsChecked=AdvancePick.IsChecked!=true,()=>inLibrary));
        ToolTipService.SetToolTip(LibraryGridButton,"网格  ·  G");
        ToolTipService.SetToolTip(LibraryViewer,"大图  ·  E 或双击");
        ToolTipService.SetToolTip(LibraryFull,"全屏  ·  F11");
        ToolTipService.SetToolTip(LibraryCompare,"选两张后按 C，固定左图并用左右键切换右图");
    }

    void FocusLibrarySearch()
    {
        LibrarySearch.Focus(FocusState.Programmatic);
        LibrarySearch.SelectAll();
    }
    static bool PickTyping(DependencyObject? element)
    {
        if(TextEditing(element))return true;
        for(var node=element;node!=null;node=VisualTreeHelper.GetParent(node))
            if(node is ComboBox or Slider or MenuFlyoutItem)return true;
        return false;
    }
    static bool PickOnce(VirtualKey key)=>key is VirtualKey.G or VirtualKey.E or VirtualKey.C or VirtualKey.Z or
        VirtualKey.F11 or VirtualKey.Escape or VirtualKey.Enter||PickMark(key)!=null;
    void PickKey(object sender,KeyRoutedEventArgs e)
    {
        if(e.Handled||!inLibrary||librarySending||projectCommand||commandOpen||closePrompt||projectFault||!WorkbenchHeader.IsHitTestVisible||
            PickTyping(e.OriginalSource as DependencyObject))return;
        if(KeyHeld(VirtualKey.LeftWindows)||KeyHeld(VirtualKey.RightWindows))return;
        var key=Pressed(e.Key);
        if(key.Modifiers==0&&e.Key is VirtualKey.Left or VirtualKey.Right&&libraryMode!="grid")
        {
            StepLibrary(e.Key==VirtualKey.Left?-1:1);e.Handled=true;return;
        }
        if(!pickBindings.TryGetValue(key,out var pick))return;
        if(e.KeyStatus.WasKeyDown){e.Handled=true;return;}
        if(pick==VirtualKey.F){FocusLibrarySearch();e.Handled=true;return;}
        if(pick==VirtualKey.F11){SetLibraryMode("full");e.Handled=true;return;}
        e.Handled=ApplyPickKey(pick);
    }
    static Func<Asset,Asset>? PickMark(VirtualKey key)
    {
        int n=(int)key-(int)VirtualKey.Number0;
        if(n is <0 or >9)n=(int)key-(int)VirtualKey.NumberPad0;
        if(n is >=0 and <=5)return a=>a with{Stars=n};
        if(n is >=6 and <=9)return a=>a with{Color=n-5};
        return key switch{
            VirtualKey.P=>a=>a with{Flag=1},VirtualKey.X=>a=>a with{Flag=2},VirtualKey.U=>a=>a with{Flag=0},
            VirtualKey.V=>a=>a with{Color=5},VirtualKey.B=>a=>a with{Color=0},_=>null
        };
    }
    bool ApplyPickKey(VirtualKey key)
    {
        if(!inLibrary||projectCommand||librarySending||commandOpen)return false;
        if(PickMark(key) is {} mark)
        {
            if(CurrentAsset==null)return false;
            ApplyMark(mark);return true;
        }
        switch(key)
        {
            case VirtualKey.G:SetLibraryMode("grid");return true;
            case VirtualKey.E:SetLibraryMode("view");return true;
            case VirtualKey.C:SetLibraryMode("compare");return true;
            case VirtualKey.Z:if(Comparing)TogglePairZoom();else SetLibraryMode(libraryMode=="one"?"view":"one");return true;
            default:return false;
        }
    }

    void ApplyMark(Func<Asset,Asset> change)
    {
        if(projectCommand||librarySending||!inLibrary||CurrentAsset==null)return;
        bool pair=Comparing;
        string? focus=pair?compareCandidate:CurrentAsset.FileName;
        if(pair&&focus==null)return;
        bool advance=(libraryMode!="grid"||LibraryTiles.SelectedItems.Count==1)&&AdvancePick.IsChecked==true;
        int at=Array.FindIndex(visibleAssets,a=>Library.Paths.Equals(a.FileName,focus));
        string? left=pair?compareAnchor:null;
        if(at<0)return;
        var previous=visibleAssets;
        bool zoom=compareDetail;
        double x=pairX,y=pairY;
        var before=libraryEntries;
        MarkLibrary(change,libraryMode!="grid"?focus:null);
        // Iterate in the order visible before marking, including when
        // the marked item moves in star order or falls out of a filter.
        if(!advance&&visibleAssets.Any(a=>Library.Paths.Equals(a.FileName,focus)))return;
        var now=visibleAssets.Select(a=>a.FileName).ToHashSet(Library.Paths);
        for(int i=at+1;i<previous.Length;i++)
        {
            var item=previous[i];
            if(!now.Contains(item.FileName)||Library.Paths.Equals(item.FileName,left)||item.Type!=previous[at].Type)continue;
            if(pair&&left!=null&&now.Contains(left))
            {
                compareDetail=zoom;pairX=x;pairY=y;
                SelectPair(left,item.FileName);
            }
            else
            {
                int index=Array.FindIndex(visibleAssets,a=>Library.Paths.Equals(a.FileName,item.FileName));
                SelectAssetRange(index+1,index+1);
            }
            return;
        }
        // Never let the anchor become the implicit next rating target.
        if(pair&&left!=null&&now.Contains(left)&&!now.Contains(focus!))
        {
            for(int i=at-1;i>=0;i--)
            {
                var item=previous[i];
                if(!now.Contains(item.FileName)||item.Type!=AssetType.Photo||Library.Paths.Equals(item.FileName,left))continue;
                compareDetail=zoom;pairX=x;pairY=y;
                SelectPair(left,item.FileName);
                LibraryMessage("已到末尾，回到上一张可见候选");return;
            }
            LibraryTiles.SelectedIndex=-1;
            UpdateSelection();LibraryMessage("没有其他可对比的候选，已停止标记");return;
        }
        if(!ReferenceEquals(libraryEntries,before))LibraryMessage("已标记到当前筛选末尾");
    }

    void PreparePair(Asset[] chosen)
    {
        if(!Comparing||chosen.Length!=2||!chosen.All(a=>a.Type==AssetType.Photo))
        {
            compareAnchor=compareCandidate=keptReference=null;compareDetail=pairReady=false;
            pairX=pairY=.5;
            return;
        }
        var first=chosen.FirstOrDefault(a=>Library.Paths.Equals(a.FileName,compareAnchor))??CurrentAsset??chosen[0];
        compareAnchor=first.FileName;
        var next=chosen.First(a=>!Library.Paths.Equals(a.FileName,compareAnchor));
        compareCandidate=next.FileName;
        PairLeftName.Text="参考  ·  "+first.Name;
        PairRightName.Text="候选  ·  "+next.Name;
        PairZoom.Content=compareDetail?"适合窗口":"同步 100%";
    }
    void SelectPair(string left,string right)
    {
        int a=Array.FindIndex(visibleAssets,t=>Library.Paths.Equals(left,t.FileName));
        int b=Array.FindIndex(visibleAssets,t=>Library.Paths.Equals(right,t.FileName));
        if(a<0||b<0||a==b||visibleAssets[a].Type!=AssetType.Photo||visibleAssets[b].Type!=AssetType.Photo)return;
        libraryUpdating=true;
        try
        {
            compareAnchor=left;libraryMode="compare";
            LibraryTiles.SelectedIndex=-1;
            LibraryTiles.SelectRange(new ItemIndexRange(a,1));
            LibraryTiles.SelectRange(new ItemIndexRange(b,1));
            LibraryTiles.ScrollIntoView(visibleAssets[b].FileName);
        }
        finally{libraryUpdating=false;}
        UpdateSelection();
    }
    void PairStep(int delta)
    {
        if(compareAnchor==null||compareCandidate==null||delta==0)return;
        int index=Array.FindIndex(visibleAssets,a=>Library.Paths.Equals(a.FileName,compareCandidate));
        if(index<0)return;
        for(int i=index+Math.Sign(delta);i>=0&&i<visibleAssets.Length;i+=Math.Sign(delta))
        {
            var item=visibleAssets[i];
            if(item.Type!=AssetType.Photo||Library.Paths.Equals(item.FileName,compareAnchor))continue;
            SelectPair(compareAnchor,item.FileName);return;
        }
        LibraryMessage(delta>0?"已到最后一张候选照片":"已到第一张候选照片");
    }
    void PairAction(object sender,RoutedEventArgs e)
    {
        if(ReferenceEquals(sender,PairZoom))TogglePairZoom();
        else if(ReferenceEquals(sender,PairSwap)&&compareCandidate!=null&&compareAnchor!=null)SelectPair(compareCandidate,compareAnchor);
    }
    void TogglePairZoom()
    {
        if(!Comparing||!LibraryCompare.IsEnabled)return;
        compareDetail=!compareDetail;
        UpdateSelection();
    }
    void PairMoved(object? sender,ScrollViewerViewChangedEventArgs e)
    {
        if(pairSync||!pairReady||!Comparing||!compareDetail||sender is not ScrollViewer from)return;
        var to=from==LargeScroll?CompareScroll:LargeScroll;
        var expected=PairOffset(from);
        double x=MoveAxis(pairX,expected.X,from.HorizontalOffset,from.ViewportWidth,from.ExtentWidth);
        double y=MoveAxis(pairY,expected.Y,from.VerticalOffset,from.ViewportHeight,from.ExtentHeight);
        if(x==pairX&&y==pairY)return;
        pairX=x;pairY=y;
        SyncPosition(to);
    }
    // A clamped axis on the smaller photo does not change the shared centre
    // when the user scrolls only the other axis.
    static double MoveAxis(double center,double expected,double actual,double viewport,double extent)=>
        extent>viewport&&Math.Abs(actual-expected)>.75?Math.Clamp((actual+viewport*.5)/extent,0,1):center;
    (double X,double Y) PairOffset(ScrollViewer view)=>(
        Math.Clamp(pairX*view.ExtentWidth-view.ViewportWidth*.5,0,view.ScrollableWidth),
        Math.Clamp(pairY*view.ExtentHeight-view.ViewportHeight*.5,0,view.ScrollableHeight));
    bool PairOffsetChanged(ScrollViewer view)
    {
        var (left,top)=PairOffset(view);
        return Math.Abs(left-view.HorizontalOffset)>.75||Math.Abs(top-view.VerticalOffset)>.75;
    }
    void SyncPosition(ScrollViewer view)
    {
        if(!PairOffsetChanged(view))return;
        var (left,top)=PairOffset(view);
        pairSync=true;
        try{view.ChangeView(left,top,null,true);}
        finally{pairSync=false;}
    }
}
