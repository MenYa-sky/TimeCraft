using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly LibraryPreview browser=new();
    readonly Dictionary<Image,CancellationTokenSource> tileJobs=[];
    CancellationTokenSource viewerJob=new(),readAhead=new();
    Task viewerTask=Task.CompletedTask;
    string libraryMode="grid";
    bool libraryFull;

    void LibraryTileChanged(ListViewBase sender,ContainerContentChangingEventArgs e)
    {
        if(e.ItemContainer.ContentTemplateRoot is not Grid tile)return;
        var image=(Image)tile.Children[1];
        if(tileJobs.Remove(image,out var old))old.Cancel();
        image.Source=null;
        if(e.InRecycleQueue||e.Item is not string file||!assetMap.TryGetValue(file,out var item))return;
        var hint=(TextBlock)tile.Children[0];
        hint.Text=item.Type==AssetType.Audio?"♫   "+item.Suffix:item.Suffix;
        ((TextBlock)tile.Children[2]).Text=item.Name;
        var mark=(TextBlock)tile.Children[3];
        mark.Text=item.Marks==""?item.Suffix:item.Marks;
        mark.Foreground=item.Marks==""?Muted:Gold;
        var badge=(Border)tile.Children[4];
        badge.Background=item.Color==0?null:badgeBrushes[item.Color];
        ToolTipService.SetToolTip(tile,$"第 {e.ItemIndex+1:N0} 项   ·   {file}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e.ItemContainer,item.Name);
        if(item.Type!=AssetType.Audio)_=LoadTile(item,image,hint);
        e.Handled=true;
    }
    async Task LoadTile(Asset item,Image image,TextBlock hint)
    {
        using var job=new CancellationTokenSource();
        tileJobs[image]=job;
        try
        {
            var frame=await browser.Load(item,256,job.Token);
            if(job.IsCancellationRequested||closed||tileJobs.GetValueOrDefault(image)!=job)return;
            image.Source=frame.ToImage();hint.Text="";
        }
        catch(OperationCanceledException){}
        catch(Exception){if(!job.IsCancellationRequested&&!closed)hint.Text="预览不可用";}
        finally{if(tileJobs.GetValueOrDefault(image)==job)tileJobs.Remove(image);}
    }
    void ApplyViewerLayout()
    {
        bool grid=libraryMode=="grid",compare=libraryMode=="compare";
        StageRow.Height=grid?new GridLength(0):new GridLength(1,GridUnitType.Star);
        TileRow.Height=grid?new GridLength(1,GridUnitType.Star):new GridLength(libraryFull?0:177);
        LibraryStage.Visibility=grid?Visibility.Collapsed:Visibility.Visible;
        LibraryFit.Visibility=LibraryOne.Visibility=compare?Visibility.Collapsed:Visibility.Visible;
        PairTools.Visibility=PairLeftName.Visibility=PairRightName.Visibility=CompareScroll.Visibility=compare?Visibility.Visible:Visibility.Collapsed;
        CompareColumn.Width=compare?new GridLength(1,GridUnitType.Star):new GridLength(0);
        Highlight(LibraryGridButton,grid);Highlight(LibraryViewer,libraryMode=="view");
        Highlight(LibraryOne,libraryMode=="one");Highlight(LibraryCompare,compare);
        LibraryFull.Content=libraryFull?"退出全屏":"全屏";
        ScrollViewer.SetHorizontalScrollMode(LibraryTiles,grid?ScrollMode.Disabled:ScrollMode.Enabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(LibraryTiles,grid?ScrollBarVisibility.Disabled:ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollMode(LibraryTiles,grid?ScrollMode.Enabled:ScrollMode.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(LibraryTiles,grid?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled);
        if(LibraryTiles.ItemsPanelRoot is ItemsWrapGrid panel)
        {
            var desired=grid?Orientation.Horizontal:Orientation.Vertical;
            if(panel.Orientation!=desired)panel.Orientation=desired;
        }
        SizeViewer();
    }
    void SizeViewer()
    {
        if(!ready||!inLibrary||libraryMode=="grid")return;
        bool one=libraryMode=="one"||Comparing&&compareDetail;
        double scale=Root.XamlRoot?.RasterizationScale??1;
        double w=LibraryStage.ActualWidth/(libraryMode=="compare"?2:1);
        double h=LibraryStage.ActualHeight;
        var bitmap=LibraryLarge.Source as WriteableBitmap;
        LargeCanvas.Width=one&&bitmap!=null?bitmap.PixelWidth/scale:Math.Max(1,w-2);
        LargeCanvas.Height=one&&bitmap!=null?bitmap.PixelHeight/scale:Math.Max(1,h-2);
        if(Comparing)
        {
            var right=LibrarySecond.Source as WriteableBitmap;
            CompareCanvas.Width=one&&right!=null?right.PixelWidth/scale:Math.Max(1,w-2);
            CompareCanvas.Height=one&&right!=null?right.PixelHeight/scale:Math.Max(1,h-2);
        }
    }
    async Task RenderLibrary(Asset? first,Asset[] chosen)
    {
        var ct=Renew(ref viewerJob);
        var ahead=Renew(ref readAhead);
        pairReady=false;
        bool keep=Comparing&&first!=null&&Library.Paths.Equals(keptReference,first.FileName)&&keptSize==first.Size&&
            keptTime==first.Modified&&keptZoom==compareDetail&&LibraryLarge.Source is WriteableBitmap;
        LibraryThumb.Source=LibrarySecond.Source=null;
        if(!keep){LibraryLarge.Source=null;keptReference=null;}
        LibraryThumbHint.Text=first?.Type==AssetType.Audio?"♫   音频":first==null?"":"读取中…";
        LargeHint.Text="";
        if(first==null||first.Type==AssetType.Audio)return;
        bool compare=Comparing,one=libraryMode=="one"||compare&&compareDetail,large=libraryMode!="grid";
        if(large)LargeHint.Text="正在读取预览…";
        try
        {
            var right=compare?chosen.First(a=>a!=first):null;
            var thumb=await browser.Load(right??first,256,ct);
            if(closed||ct.IsCancellationRequested)return;
            LibraryThumb.Source=thumb.ToImage();LibraryThumbHint.Text="";
            if(!large)return;
            int edge=one?0:2048;
            if(compare)
            {
                if(keep&&await Task.Run(()=>StackInput.Read(first.FileName),ct)!=new StackInput(first.FileName,first.Size,first.Modified))
                    throw new IOException("参考照片已更改，请重新导入");
                if(ct.IsCancellationRequested||closed)return;
                var left=keep?null:browser.Load(first,edge,ct);
                var other=browser.Load(right!,edge,ct);
                if(left!=null)await Task.WhenAll(left,other);else await other;
                if(ct.IsCancellationRequested||closed)return;
                if(left!=null)LibraryLarge.Source=(await left).ToImage();
                LibrarySecond.Source=(await other).ToImage();
                keptReference=first.FileName;keptSize=first.Size;keptTime=first.Modified;keptZoom=one;
                SizeViewer();LargeHint.Text="";
                LibraryStage.UpdateLayout();
                if(one){SyncPosition(LargeScroll);SyncPosition(CompareScroll);}
                pairReady=true;
                LibraryMessage($"参考  {first.Name}    /    候选  {right!.Name}    ·    ← → 切换右图    ·    Z 同步缩放");
                return;
            }
            LibraryLarge.Source=LibraryThumb.Source;
            var frame=await browser.Load(first,edge,ct);
            if(closed||ct.IsCancellationRequested)return;
            LibraryLarge.Source=frame.ToImage();
            SizeViewer();LargeHint.Text="";
            LargeScroll.UpdateLayout();
            LargeScroll.ChangeView(one?LargeScroll.ScrollableWidth/2:0,one?LargeScroll.ScrollableHeight/2:0,null,true);
            LibraryMessage($"{first.Name}    ·    {frame.Width} × {frame.Height}    ·    {frame.Kind}"+(one?"    ·    100% 浏览":""));
            if(!compare&&!one&&first.Type==AssetType.Photo)
            {
                int i=Array.IndexOf(visibleAssets,first);
                foreach(int j in new[]{i+1,i-1})
                    if(j>=0&&j<visibleAssets.Length&&visibleAssets[j].Type==AssetType.Photo)_=WarmAsset(visibleAssets[j],ahead);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!closed&&!ct.IsCancellationRequested)
            {
                LibraryThumbHint.Text="暂无预览";LargeHint.Text="无法载入预览";
                keptReference=null;LibraryLarge.Source=LibrarySecond.Source=null;LibraryMessage(ex.Message);
            }
        }
    }
    async Task WarmAsset(Asset item,CancellationToken ct)
    {
        try{await browser.Load(item,2048,ct,ahead:true);}
        catch(Exception){/* Optional read-ahead cannot interrupt the active view. */}
    }
    void ToggleLibraryFull()
    {
        if(!verifying)AppWindow.SetPresenter(libraryFull?AppWindowPresenterKind.Default:AppWindowPresenterKind.FullScreen);
        libraryFull=!libraryFull;
        WorkbenchHeader.Visibility=libraryFull?Visibility.Collapsed:Visibility.Visible;
        Root.RowDefinitions[0].Height=new GridLength(libraryFull?0:54);
        LibraryLayout();
        ApplyViewerLayout();
    }
    void SetLibraryMode(string mode)
    {
        if(mode!="grid"&&!LibraryViewer.IsEnabled)return;
        if(mode=="compare"&&!LibraryCompare.IsEnabled||mode=="one"&&!LibraryOne.IsEnabled)return;
        if(mode=="full")
        {
            if(libraryMode=="grid")libraryMode="view";
            ToggleLibraryFull();
        }
        else
        {
            if(mode=="grid"&&libraryFull)ToggleLibraryFull();
            libraryMode=mode;
        }
        UpdateSelection();
        if(CurrentAsset is {} item)LibraryTiles.ScrollIntoView(item.FileName);
    }
    void StepLibrary(int delta)
    {
        if(Comparing){PairStep(delta);return;}
        int i=LibraryTiles.SelectedIndex+delta;
        if(i<0||i>=visibleAssets.Length)return;
        SelectAssetRange(i+1,i+1);
    }
    void ChangeLibraryView(object sender,RoutedEventArgs e)
    {
        string tag=(string)((Button)sender).Tag;
        if(tag is "back" or "next")StepLibrary(tag=="back"?-1:1);
        else SetLibraryMode(tag);
    }
    void LargeDouble(object sender,DoubleTappedRoutedEventArgs e)
    {
        if(Comparing)TogglePairZoom();else SetLibraryMode(libraryMode=="one"?"view":"one");
        e.Handled=true;
    }
    void LibraryDouble(object sender,DoubleTappedRoutedEventArgs e)
    {
        if(e.OriginalSource is not DependencyObject element)return;
        while(element!=null&&element is not GridViewItem)element=VisualTreeHelper.GetParent(element);
        if(element is not GridViewItem tile)return;
        int index=LibraryTiles.IndexFromContainer(tile);
        if(index<0||index>=visibleAssets.Length)return;
        SelectAssetRange(index+1,index+1);
        SetLibraryMode("view");
    }
    void LibraryShortcut(VirtualKey key,VirtualKeyModifiers mods)
    {
        if(key==VirtualKey.O)PickLibrary(mods.HasFlag(VirtualKeyModifiers.Shift)?LibraryFolder:LibraryFiles,new RoutedEventArgs());
        if(Comparing&&key is VirtualKey.Number0 or VirtualKey.Number1)
        {
            if((key==VirtualKey.Number1)!=compareDetail)TogglePairZoom();
            return;
        }
        if(key==VirtualKey.Number0)SetLibraryMode("view");
        if(key==VirtualKey.Number1)SetLibraryMode("one");
    }
    void LibraryKeys(object sender,KeyRoutedEventArgs e)
    {
        if(e.Handled||!inLibrary||projectCommand||PickTyping(e.OriginalSource as DependencyObject))return;
        if(e.KeyStatus.WasKeyDown&&PickOnce(e.Key)){e.Handled=true;return;}
        switch(e.Key)
        {
            case VirtualKey.Escape:SetLibraryMode(libraryFull?"full":"grid");break;
            case VirtualKey.Enter:SetLibraryMode("view");break;
            case VirtualKey.Left when libraryMode!="grid":StepLibrary(-1);break;
            case VirtualKey.Right when libraryMode!="grid":StepLibrary(1);break;
            default:return;
        }
        e.Handled=true;
    }
}
