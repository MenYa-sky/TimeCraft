using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace TimeCraft;

public sealed partial class MainWindow
{
    Asset[] PickedAssets()
    {
        if(LibraryTiles.SelectedItems.Count==0)return [];
        var selected=LibraryTiles.SelectedItems.Cast<string>().ToHashSet(Library.Paths);
        return visibleAssets.Where(a=>selected.Contains(a.FileName)).ToArray();
    }
    Asset? CurrentAsset=>LibraryTiles.SelectedItem is string key?assetMap.GetValueOrDefault(key):null;
    void LibrarySelected(object sender,SelectionChangedEventArgs e)
    {
        if(ready&&!libraryUpdating&&inLibrary)UpdateSelection();
    }
    void UpdateSelection()
    {
        var first=CurrentAsset;
        int count=LibraryTiles.SelectedItems.Count;
        if(first!=null)libraryCursor=first.FileName;
        LibraryCounts.Text=$"已选 {count:N0} 项    /    当前 {visibleAssets.Length:N0} 项    ·    共 {libraryEntries.Length:N0} 项";
        LibraryName.Text=first?.Name??"未选择素材";
        ToolTipService.SetToolTip(LibraryName,first?.FileName??"");
        LibraryFileInfo.Text=first==null?"":$"{first.Suffix}   ·   {first.Size/1048576.0:0.##} MiB\n{first.Folder}";
        LibraryExif.Text=first?.Type!=AssetType.Photo?"—":string.Join("\n",new[]{
            first.Tags.Model.Length>0?first.Tags.Model:"相机未记录",
            first.Tags.Lens.Length>0?first.Tags.Lens:"镜头未记录",
            first.Tags.Settings,first.Tags.Taken?.ToString("yyyy-MM-dd  HH:mm:ss")??"拍摄时间未记录"}.Where(v=>v.Length>0));
        LibraryLinks.Text=first==null?"—":Usage(first);
        LibraryMarkTitle.Text=count<2?"标记":libraryMode!="grid"&&first?.Type!=AssetType.Audio?"仅标记当前画面":$"批量标记   ·   {count:N0} 项";
        LibraryRemove.IsEnabled=LibrarySend.IsHitTestVisible=count>0&&!librarySending;
        if(libraryFull&&(first==null||first.Type==AssetType.Audio))ToggleLibraryFull();
        LibraryBreak.IsEnabled=count==1&&first!=null&&Reader.Supports(first.FileName);
        LibraryBreak.Content=first?.Cut==true?"撤销此处分段":"从此帧分段";
        var chosen=count>1?PickedAssets():first==null?[]:new[]{first};
        LibraryLookButton.IsEnabled=chosen.Length>0&&!librarySending&&chosen.All(a=>Reader.Supports(a.FileName));
        CacheSelection(chosen);
        PreparePair(chosen);
        var candidate=compareCandidate!=null?assetMap.GetValueOrDefault(compareCandidate):null;
        if(candidate!=null)
        {
            LibraryMarkTitle.Text="只标记右图  ·  "+candidate.Name;
            LibraryName.Text=candidate.Name;
            ToolTipService.SetToolTip(LibraryName,candidate.FileName);
            LibraryFileInfo.Text=$"{candidate.Suffix}   ·   {candidate.Size/1048576.0:0.##} MiB\n{candidate.Folder}";
            LibraryExif.Text=string.Join("\n",new[]{candidate.Tags.Model,candidate.Tags.Lens,candidate.Tags.Settings,
                candidate.Tags.Taken?.ToString("yyyy-MM-dd  HH:mm:ss")}.Where(v=>v?.Length>0));
            LibraryLinks.Text=Usage(candidate);
        }
        int Common(Func<Asset,int> prop)=>candidate!=null?prop(candidate):first==null||(libraryMode=="grid"||first.Type==AssetType.Audio)&&chosen.Any(a=>prop(a)!=prop(first))?-1:prop(first);
        int rating=Common(a=>a.Stars),flag=Common(a=>a.Flag),color=Common(a=>a.Color);
        for(int i=0;i<6;i++)
        {
            var star=(Button)LibraryRatings.Children[i];
            if(i>0)star.Content=i<=rating?"★":"☆";
            star.Foreground=i>0&&i<=rating?Gold:Muted;
            ((Button)LibraryColors.Children[i]).Background=i==color?Brush(72,74,86):null;
            if(i<3)Highlight((Button)LibraryFlags.Children[i],i==flag);
        }
        LibraryFlags.IsHitTestVisible=LibraryColors.IsHitTestVisible=LibraryRatings.IsHitTestVisible=count>0;
        LibraryOne.IsEnabled=count==1&&first?.Type==AssetType.Photo;
        LibraryCompare.IsEnabled=count==2&&chosen.All(a=>a.Type==AssetType.Photo);
        LibraryViewer.IsEnabled=LibraryFull.IsEnabled=first!=null&&first.Type!=AssetType.Audio;
        if(first==null||first.Type==AssetType.Audio)libraryMode="grid";
        else if(libraryMode=="compare"&&!LibraryCompare.IsEnabled||libraryMode=="one"&&!LibraryOne.IsEnabled)libraryMode="view";
        ApplyViewerLayout();
        viewerTask=RenderLibrary(compareAnchor!=null?assetMap[compareAnchor]:first,chosen);
    }
    string Usage(Asset a)
    {
        var labels=new List<string>();
        if(a.Look!=null)labels.Add("已同步调色配方");
        bool Is(string? path)=>Library.Paths.Equals(a.FileName,path);
        bool InClip(TimeClip c,string? root)=>c.Source!=null?c.Files.Any(f=>Is(f.Path)):
            root!=null&&Library.Paths.Equals(root,a.Folder)&&c.Origin!.Inputs.Any(f=>Library.Paths.Equals(f.Path,a.Name));
        if(Is(source)||Is(referencePath))labels.Add("照片处理");
        if((batchMode?batchInputs:stackFiles).Any(f=>Is(f.Path))||Is(centerInput?.Path))
            labels.Add(!batchMode?"单张堆栈":batchResult==null?"批量堆栈":$"堆栈成片   ·   {BatchCount:N0} 帧");
        if(clip!=null&&InClip(clip,TimeOriginals))
        {
            labels.Add($"延时摄影   ·   {clip.Count:N0} 帧");
            if(clip.Source is {} data)labels.Add(data.ProxySummary);
            else if(clip.Scale==4)labels.Add("堆栈代理   ·   1/4 分辨率");
        }
        foreach(var s in film.Sources.Where(s=>InClip(s.Clip,s.Originals)))
            labels.Add($"剪辑   ·   {film.Cuts.Count(c=>ReferenceEquals(c.Source,s))} 个片段");
        if(film.Project.Music.Any(m=>Is(m.Path)))labels.Add("剪辑   ·   配乐");
        if(a.Type==AssetType.Video||a.Type==AssetType.Photo&&!Reader.Supports(a.FileName))
            labels.Add("仅供素材浏览和标记");
        return labels.Count==0?"尚未引用":string.Join("\n",labels.Distinct());
    }

    sealed record LibraryEdit(Asset[] Entries,string[] Selection,string? Cursor);
    readonly UndoHistory<LibraryEdit> libraryHistory=new();
    LibraryEdit LibrarySnapshot()=>new(libraryEntries,LibraryTiles.SelectedItems.Cast<string>().ToArray(),libraryCursor);
    void RememberLibrary(string title)
    {
        libraryHistory.Record(title,LibrarySnapshot);
        RefreshHistory();
    }
    void ReplayLibrary(int index)
    {
        var state=libraryHistory.MoveTo(index,LibrarySnapshot());
        libraryEntries=state.Entries;libraryCursor=state.Cursor;
        RebuildLibrary(state.Selection);
        LibraryMessage($"已恢复素材编辑第 {index} 步 · 原文件保留");
    }
    void MarkLibrary(Func<Asset,Asset> change,string? only=null)
    {
        if(librarySending||projectCommand||!inLibrary)return;
        var selection=LibraryTiles.SelectedItems.Cast<string>().ToHashSet(Library.Paths);
        if(selection.Count==0)return;
        // Replace, never mutate, entries held by an in-flight project snapshot.
        var next=libraryEntries.Select(a=>selection.Contains(a.FileName)&&(only==null||Library.Paths.Equals(only,a.FileName))?change(a):a).ToArray();
        int i=Array.FindIndex(next,a=>selection.Contains(a.FileName)&&a!=assetMap[a.FileName]);
        if(i<0)return;
        var previous=libraryEntries[i];
        var label=previous.Cut!=next[i].Cut?"手动分段":previous.Stars!=next[i].Stars?"星级":
            previous.Color!=next[i].Color?"颜色":"旗标";
        int changedCount=next.Zip(libraryEntries).Count(p=>p.First!=p.Second);
        RememberLibrary($"{label} · {changedCount} 项");
        libraryEntries=next;
        assetMap=libraryEntries.ToDictionary(a=>a.FileName,Library.Paths);
        int take=LibraryTakes.SelectedIndex;
        libraryUpdating=true;
        try
        {
            RefreshTakes();
            if(take>=1&&take<=takes.Count)LibraryTakes.SelectedIndex=take;
        }
        finally{libraryUpdating=false;}
        FilterLibrary([..selection]);
        LibraryMessage($"已更新 {changedCount:N0} 项，标记保存在工程内");
    }
    void SplitTake(object sender,RoutedEventArgs e)
    {
        if(!LibraryBreak.IsEnabled)return;
        bool clear=CurrentAsset!.Cut;
        MarkLibrary(a=>a with{Cut=!a.Cut});
        LibraryTakes.SelectedIndex=0;
        LibraryMessage(clear?"已撤销此处的手动分段":"已标记新段起点。少于 3 张的片段仍可在全部素材中查看");
    }
    void SelectAssetRange(int from,int to)
    {
        if(from<1||to<from||to>visibleAssets.Length)throw new ArgumentException("区间超出当前列表");
        libraryUpdating=true;
        try
        {
            LibraryTiles.SelectedIndex=-1;
            LibraryTiles.SelectRange(new ItemIndexRange(from-1,(uint)(to-from+1)));
            LibraryTiles.ScrollIntoView(visibleAssets[from-1].FileName);
        }
        finally{libraryUpdating=false;}
        UpdateSelection();
    }
    async void LibraryRange(object sender,RoutedEventArgs e)
    {
        if(visibleAssets.Length==0)return;
        if((string)((Button)sender).Tag=="all"){SelectAssetRange(1,visibleAssets.Length);return;}
        var rows=visibleAssets;
        var from=new NumberBox{Header="起始位置",Minimum=1,Maximum=rows.Length,Value=Math.Max(1,LibraryTiles.SelectedIndex+1)};
        var to=new NumberBox{Header="结束位置（包含）",Minimum=1,Maximum=rows.Length,Value=rows.Length};
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(new TextBlock{Text=$"当前筛选与排序共 {rows.Length:N0} 项。位置从 1 开始，与文件编号无关。",TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(from);panel.Children.Add(to);
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="选择连续区间",Content=panel,PrimaryButtonText="选择",CloseButtonText="取消"};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary||rows!=visibleAssets)return;
        if(!double.IsInteger(from.Value)||!double.IsInteger(to.Value)||from.Value>to.Value)
        {LibraryMessage("请填写有效的起止位置");return;}
        SelectAssetRange((int)from.Value,(int)to.Value);
    }
    async void RemoveLibrary(object sender,RoutedEventArgs e)
    {
        if(libraryScan!=null||librarySending||projectCommand)return;
        var set=PickedAssets().Select(a=>a.FileName).ToHashSet(Library.Paths);
        if(set.Count==0)return;
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title=$"从素材库移除 {set.Count:N0} 项？",
            Content="将移除库中的条目和标记。磁盘文件以及其他工作台的现有引用会保留。",
            PrimaryButtonText="移除条目",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary||libraryScan!=null||librarySending||projectCommand||!inLibrary)return;
        RemoveEntries(set);
    }
    void RemoveEntries(HashSet<string> set)
    {
        RememberLibrary($"移除 {set.Count} 项素材");
        libraryEntries=libraryEntries.Where(a=>!set.Contains(a.FileName)).ToArray();
        libraryCursor=null;RebuildLibrary();LibraryMessage($"已移除 {set.Count:N0} 个库条目，原文件已保留");
    }
}
