using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    bool inLibrary=>workspace==Workbench.Library;
    Asset[] libraryEntries=[],visibleAssets=[];
    Dictionary<string,Asset> assetMap=new(Library.Paths);
    List<Asset[]> takes=[];
    string[] assetFolders=[];
    string? libraryCursor;
    string lastSearch="";
    bool libraryUpdating,librarySending,libraryDirty=true;
    CancellationTokenSource? libraryScan;
    readonly DispatcherTimer librarySearchDelay=new(){Interval=TimeSpan.FromMilliseconds(180)};
    static readonly SolidColorBrush[] badgeBrushes=[Brush(111,119,128),Brush(236,105,99),Brush(251,199,83),
        Brush(100,201,146),Brush(100,170,244),Brush(185,142,246)];

    void InitializeLibrary()
    {
        librarySearchDelay.Tick+=(_,_)=>{librarySearchDelay.Stop();if(inLibrary&&LibrarySearch.Text!=lastSearch)FilterLibrary();};
        LibraryWorkspace.KeyDown+=LibraryKeys;
        InitializePicks();
        LibraryTiles.Loaded+=(_,_)=>{if(inLibrary)ApplyViewerLayout();};
        LibraryStage.SizeChanged+=(_,_)=>SizeViewer();
        void Mark(StackPanel group,string label,string hint,int value)
        {
            var button=new Button{Content=label,Style=(Style)Application.Current.Resources["Tool"],
                MinWidth=25,Padding=new Thickness(5,1,5,1),FontSize=group==LibraryFlags?13:17};
            if(group==LibraryColors)button.Foreground=badgeBrushes[value];
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button,hint);
            ToolTipService.SetToolTip(button,hint);
            button.Click+=(_,_)=>ApplyMark(a=>group==LibraryRatings?a with{Stars=value}:
                group==LibraryColors?a with{Color=value}:a with{Flag=value});
            group.Children.Add(button);
        }
        string[] names=["清除颜色","红色","黄色","绿色","蓝色","紫色"];
        for(int i=0;i<6;i++)
        {
            Mark(LibraryRatings,i==0?"×":"☆",i==0?"清除星级":$"{i} 星",i);
            Mark(LibraryColors,i==0?"×":"●",names[i],i);
        }
        string[] flags=["取消旗标","选中","拒绝"];
        for(int i=0;i<3;i++)Mark(LibraryFlags,flags[i],flags[i],i);
        Highlight(LibraryTab,false);
        LibraryLayout();
    }
    void LibraryLayout()
    {
        double w=Root.ActualWidth;
        if(w<=0)return;
        var pair=PaneSizes(Workbench.Library,w);
        LibraryLeft.Width=new GridLength(pair.Left);
        LibraryRight.Width=new GridLength(pair.Right);
        RefreshGrips();
        ArrangeStudio(w);
        SizeViewer();
    }
    void LibraryMessage(string s){LibraryNotice.Text=s;ToolTipService.SetToolTip(LibraryNotice,s);}
    LibraryState? CaptureLibrary()=>libraryEntries.Length==0&&!inLibrary&&stackLimit==null&&libraryStrip==null?null:
        LibraryState.Capture(libraryEntries,Array.FindIndex(libraryEntries,a=>Library.Paths.Equals(a.FileName,libraryCursor)));
    void RestoreLibrary(LibraryState? state)
    {
        libraryHistory.Clear();
        libraryEntries=state?.Items??[];
        libraryCursor=state is {Focus:>=0}?state.Items[state.Focus].FileName:null;
        libraryDirty=true;
        libraryMode="grid";PreparePair([]);
        browser.Clear();
        libraryUpdating=true;
        try{LibraryTiles.ItemsSource=null;}
        finally{libraryUpdating=false;}
        assetMap.Clear();visibleAssets=[];takes.Clear();
    }
    void EnterLibrary()
    {
        if(libraryDirty)RebuildLibrary();
        else if(lastSearch!=LibrarySearch.Text)FilterLibrary();
        else{ApplyViewerLayout();UpdateSelection();}
        LibraryLayout();
    }
    void LeaveLibrary()
    {
        if(libraryFull)ToggleLibraryFull();
        librarySearchDelay.Stop();viewerJob.Cancel();readAhead.Cancel();
        pairReady=false;keptReference=null;
        LibraryLarge.Source=LibrarySecond.Source=LibraryThumb.Source=null;
    }
    void CloseLibrary()
    {
        librarySearchDelay.Stop();libraryScan?.Cancel();
        viewerJob.Cancel();readAhead.Cancel();
        foreach(var job in tileJobs.Values.ToArray())job.Cancel();
        browser.Clear();
    }

    async void PickLibrary(object sender,RoutedEventArgs e)
    {
        if(libraryScan!=null){libraryScan.Cancel();return;}
        if(!inLibrary||projectCommand||librarySending)return;
        try
        {
            string[] paths;
            if(ReferenceEquals(sender,LibraryFolder))
            {
                if(await TimeFolder() is not {} root)return;
                paths=[root];
            }
            else
            {
                var picker=new FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
                foreach(var extension in Library.Extensions)picker.FileTypeFilter.Add(extension);
                paths=(await picker.PickMultipleFilesAsync()).Select(f=>f.Path).ToArray();
            }
            if(inLibrary&&!closed&&paths.Length>0)await ImportLibrary(paths);
        }
        catch(Exception ex){if(!closed)LibraryMessage(ex.Message);}
    }
    async void CollectLibrary(object sender,RoutedEventArgs e)
    {
        try
        {
            var scene=CaptureScene() with{LibraryData=null};
            var paths=scene.Files().Where(p=>Library.TypeOf(p)!=null).Distinct(Library.Paths).ToArray();
            if(paths.Length==0){LibraryMessage("当前工程尚未引用照片或音频");return;}
            await ImportLibrary(paths);
        }
        catch(Exception ex){LibraryMessage(ex.Message);}
    }
    async Task ImportLibrary(string[] paths)
    {
        if(libraryScan!=null||projectCommand||closePrompt||librarySending||closed)return;
        using var scan=libraryScan=new();
        var ct=scan.Token;
        bool recursive=LibraryRecursive.IsChecked==true;
        LibraryProgress.Visibility=Visibility.Visible;
        LibraryFolder.Content="取消导入";
        LibraryFiles.IsEnabled=false;
        LibraryMessage("正在查找素材，按文件路径去重…");
        var progress=new Progress<int>(n=>{if(libraryScan==scan)LibraryMessage($"正在读取拍摄信息  ·  {n:N0} 项");});
        var existing=libraryEntries;
        try
        {
            var result=await Task.Run(()=>Library.Read(paths,existing,recursive,ct,progress),ct);
            ct.ThrowIfCancellationRequested();
            if(closed)return;
            if(result.Added.Length>0)
            {
                RememberLibrary($"导入 {result.Added.Length} 项素材");
                libraryEntries=[..libraryEntries,..result.Added];
                libraryCursor=result.Added[0].FileName;
                libraryDirty=true;
                if(inLibrary)RebuildLibrary();
            }
            LibraryMessage($"新增 {result.Added.Length:N0} 项    ·    已在库中 {result.Duplicates:N0} 项    ·    跳过 {result.Skipped:N0} 项    {result.Problem}");
        }
        catch(OperationCanceledException){LibraryMessage("已取消导入，未更改素材库");}
        catch(Exception ex){if(!closed)LibraryMessage("无法导入  "+ex.Message);}
        finally
        {
            libraryScan=null;RefreshHistory();
            LibraryFolder.Content="＋  导入文件夹";LibraryFiles.IsEnabled=true;
            LibraryProgress.Visibility=Visibility.Collapsed;
        }
    }

    void RebuildLibrary(string[]? restoreSelection=null)
    {
        int kind=LibraryKinds.SelectedIndex,folder=LibraryFolders.SelectedIndex,take=LibraryTakes.SelectedIndex;
        string? directory=folder>0&&folder<=assetFolders.Length?assetFolders[folder-1]:null;
        libraryUpdating=true;
        try
        {
            assetMap=libraryEntries.ToDictionary(a=>a.FileName,Library.Paths);
            assetFolders=libraryEntries.Select(a=>a.Folder).Distinct(Library.Paths).Order(Library.Paths).ToArray();
            LibraryFolders.ItemsSource=new[]{"全部目录"}.Concat(assetFolders).ToArray();
            LibraryKinds.ItemsSource=new[]{"全部素材","照片","视频","音频"}.Select((k,i)=>
                $"{k}     {(i==0?libraryEntries.Length:libraryEntries.Count(a=>(int)a.Type==i)):N0}").ToArray();
            RefreshTakes();
            if(restoreSelection==null)ResetFilters();
            else
            {
                LibraryKinds.SelectedIndex=Math.Max(0,kind);
                LibraryFolders.SelectedIndex=directory==null?0:1+Array.FindIndex(assetFolders,p=>Library.Paths.Equals(p,directory));
                LibraryTakes.SelectedIndex=take>0&&take<=takes.Count?take:0;
            }
            libraryDirty=false;
        }
        finally{libraryUpdating=false;}
        FilterLibrary(restoreSelection??(libraryCursor==null?[]:[libraryCursor]),true);
    }
    void RefreshTakes()
    {
        takes=Library.Takes(libraryEntries);
        LibraryTakesTitle.Text=$"拍摄序列   ·   {takes.Count}";
        LibraryTakes.ItemsSource=new[]{"全部素材"}.Concat(takes.Select(r=>
            $"{Path.GetFileName(r[0].Folder)}  ·  {r.Length:N0} 张\n{Path.GetFileNameWithoutExtension(r[0].Name)} – {Path.GetFileNameWithoutExtension(r[^1].Name)}")).ToArray();
        LibraryTakes.SelectedIndex=0;
    }
    void ResetFilters()
    {
        LibraryKinds.SelectedIndex=LibraryTakes.SelectedIndex=LibraryFolders.SelectedIndex=0;
        QuickFilter.SelectedIndex=LibraryStarFilter.SelectedIndex=LibraryFlagFilter.SelectedIndex=LibraryColorFilter.SelectedIndex=LibraryOrder.SelectedIndex=0;
        LibrarySearch.Text="";
    }
    void LibraryReset(object sender,RoutedEventArgs e)
    {
        libraryUpdating=true;ResetFilters();libraryUpdating=false;FilterLibrary();
    }
    void LibraryFind(object sender,TextChangedEventArgs e)
    {
        if(!ready||libraryUpdating||!inLibrary)return;
        librarySearchDelay.Stop();librarySearchDelay.Start();
    }
    void LibraryKindChange(object sender,SelectionChangedEventArgs e)=>LibraryFilterChange(sender,e);
    void LibraryFilterChange(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||libraryUpdating||!inLibrary)return;
        libraryUpdating=true;
        if(ReferenceEquals(sender,LibraryTakes)&&LibraryTakes.SelectedIndex>0)
        {
            LibraryKinds.SelectedIndex=LibraryFolders.SelectedIndex=0;
            LibraryOrder.SelectedIndex=0;
        }
        if(ReferenceEquals(sender,LibraryKinds)||ReferenceEquals(sender,LibraryFolders))LibraryTakes.SelectedIndex=0;
        libraryUpdating=false;
        FilterLibrary();
    }
    void FilterLibrary(string[]? select=null,bool focus=false)
    {
        var selected=(select??LibraryTiles.SelectedItems.Cast<string>().ToArray()).ToHashSet(Library.Paths);
        int k=LibraryKinds.SelectedIndex,t=LibraryTakes.SelectedIndex,f=LibraryFolders.SelectedIndex;
        int star=LibraryStarFilter.SelectedIndex,flag=LibraryFlagFilter.SelectedIndex,color=LibraryColorFilter.SelectedIndex;
        librarySearchDelay.Stop();
        var text=lastSearch=LibrarySearch.Text;
        IEnumerable<Asset> rows=t>0?takes[t-1]:libraryEntries;
        int quick=QuickFilter.SelectedIndex;
        rows=rows.Where(a=>QuickMatch(a,quick)&&(k<=0||(int)a.Type==k)&&(star<=0||(star==6?a.Stars==0:a.Stars>=star))&&
            (flag<=0||a.Flag==flag%3)&&(color<=0||a.Color==color%6)&&
            (f<=0||Library.Paths.Equals(assetFolders[f-1],a.Folder))&&a.Matches(text));
        visibleAssets=(LibraryOrder.SelectedIndex switch{
            1=>rows.OrderBy(a=>a.Tags.Taken??DateTime.MaxValue).ThenBy(a=>a.FileName,Library.Paths),
            2=>rows.OrderByDescending(a=>a.Stars).ThenBy(a=>a.FileName,Library.Paths),
            _=>rows.OrderBy(a=>a.FileName,Library.Paths)
        }).ToArray();
        libraryUpdating=true;
        try
        {
            LibraryTiles.ItemsSource=visibleAssets.Select(a=>a.FileName).ToArray();
            for(int i=0;i<visibleAssets.Length;)
            {
                if(!selected.Contains(visibleAssets[i].FileName)){i++;continue;}
                int start=i++;
                while(i<visibleAssets.Length&&selected.Contains(visibleAssets[i].FileName))i++;
                LibraryTiles.SelectRange(new ItemIndexRange(start,(uint)(i-start)));
            }
            if(focus&&LibraryTiles.SelectedIndex<0&&visibleAssets.Length>0)LibraryTiles.SelectedIndex=0;
            LibraryWelcome.Visibility=visibleAssets.Length==0?Visibility.Visible:Visibility.Collapsed;
            LibraryWelcomeTitle.Text=libraryEntries.Length==0?"添加拍摄素材":"没有匹配的素材";
            LibraryWelcomeHint.Text=libraryEntries.Length==0?"拖入文件或文件夹，原片保留在原位置":"请调整搜索条件或清除筛选";
        }
        finally{libraryUpdating=false;}
        if(LibraryTiles.SelectedIndex>=0)LibraryTiles.ScrollIntoView(LibraryTiles.SelectedItem);
        ApplyViewerLayout();UpdateSelection();
    }
}
