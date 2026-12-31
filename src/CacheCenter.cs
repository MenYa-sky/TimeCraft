using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TimeCraft;

public sealed partial class MainWindow
{
    CacheUsage? cacheView;
    CacheVolume? displayed;
    bool editingCache;
    CancellationTokenSource cacheScan=new();
    WorkItem? recycleItem;
    int selectionCount;
    long selectionBytes;

    async void OpenCache(object sender,RoutedEventArgs e)
    {
        if(projectCommand||closePrompt||closed)return;
        JobsPanel.Visibility=Visibility.Collapsed;
        RefreshJobs();
        CachePanel.Visibility=Visibility.Visible;
        await RefreshCache();
    }
    void CloseCache(object sender,RoutedEventArgs e)
    {
        cacheScan.Cancel();
        CachePanel.Visibility=Visibility.Collapsed;
        cacheView=null;
    }
    async void ScanCache(object sender,RoutedEventArgs e)=>await RefreshCache();

    async Task RefreshCache(string message="")
    {
        var ct=Renew(ref cacheScan);
        cacheView=null;
        displayed=null;
        CacheRefresh.IsEnabled=CacheClean.IsEnabled=false;
        CacheNotice.Text="正在后台核对占用和闲置代理…";
        CacheEligible.Text="核对中";
        CacheSelection(inLibrary?PickedAssets():[]);
        ShowMemory();
        try
        {
            var (volume,usage)=await Task.Run(()=>{
                App.Cache.Reload();
                var snapshot=CacheVolume.Shared;
                return (snapshot,snapshot.Inspect(ct,verify:true));
            },ct);
            if(closed||ct.IsCancellationRequested)return;
            displayed=volume;
            CacheAutomatic.IsChecked=volume.AutoRecycle;
            CachePath.Text=volume.Root;
            ToolTipService.SetToolTip(CachePath,volume.Root);
            cacheView=usage;
            ShowUsage(usage);
            CacheNotice.Text=recycleItem!=null?$"回收任务 #{recycleItem.Number} 已提交":message!=""?message:
                $"更新于 {DateTime.Now:HH:mm:ss}"+(usage.Skipped>0?$"  ·  跳过 {usage.Skipped} 个链接":"");
        }
        catch(Exception ex)
        {
            if(closed||ct.IsCancellationRequested)return;
            CacheNotice.Text="未能完整统计  ·  "+ex.Message;
            CacheEligible.Text="不可用";
            CacheTotal.Text="缓存统计不可用";
            CachePath.Text="";
            CacheAutomatic.IsChecked=CacheVolume.Shared.AutoRecycle;
            CacheBreakdown.Children.Clear();
            CachePercent.Text=CacheRemaining.Text=CacheDisk.Text="";
            CacheBar.Visibility=Visibility.Collapsed;
        }
        finally{if(!closed&&!ct.IsCancellationRequested)CacheRefresh.IsEnabled=true;}
    }

    void ShowUsage(CacheUsage usage)
    {
        string Size(long n)=>CacheUsage.Size(n);
        CacheTotal.Text=$"{Size(usage.Total)}  /  {Size(usage.Limit)}";
        CachePercent.Text=$"已用 {(double)usage.Total/usage.Limit:P1}";
        ToolTipService.SetToolTip(CacheTotal,$"{usage.Total:N0} / {usage.Limit:N0} 字节\n{CacheVolume.Shared.Root}");
        CacheBar.Visibility=Visibility.Visible;
        CacheBreakdown.Children.Clear();
        void Row(int index,string name,long bytes)
        {
            CacheBar.ColumnDefinitions[index].Width=new GridLength(bytes/1000d,GridUnitType.Star);
            var row=new Grid();
            row.Children.Add(new Border{Background=((Border)CacheBar.Children[index]).Background,Height=9,Width=9,
                CornerRadius=new CornerRadius(2),HorizontalAlignment=HorizontalAlignment.Left});
            row.Children.Add(new TextBlock{Text=name,Foreground=Muted,FontSize=13,Margin=new Thickness(18,0,0,0)});
            row.Children.Add(new TextBlock{Text=Size(bytes),FontSize=13,HorizontalAlignment=HorizontalAlignment.Right});
            ToolTipService.SetToolTip(row,$"{bytes:N0} 字节");
            CacheBreakdown.Children.Add(row);
        }
        Row(0,"照片与序列代理",usage.Proxies);
        Row(1,"显影临时文件及其他",usage.Other);
        CacheBar.ColumnDefinitions[2].Width=new GridLength(usage.Remaining/1000d,GridUnitType.Star);
        CacheRemaining.Text=(usage.Total>usage.Limit?$"已超出 {Size(usage.Total-usage.Limit)}":$"剩余额度 {Size(usage.Remaining)}")+
            $"  ·  代理可写 {Size(usage.Available)}";
        CacheDisk.Text=$"硬盘可用 {Size(usage.Free)}  ·  写入预留 {Size(usage.Reserve)}";
        CacheEligible.Text=$"{usage.Entries.Length:N0} 个  ·  {Size(usage.Reclaimable)}";
        CacheClean.IsEnabled=usage.Entries.Length>0&&recycleItem==null;
        UpdateCacheForecast();
    }
    void CacheSelection(Asset[] chosen)
    {
        selectionCount=chosen.Length;
        selectionBytes=chosen.Length>=3&&ContiguousTake(chosen,takes).Count>0?
            CacheUsage.Estimate(chosen.Length,Reader.IsRaw(chosen[0].FileName)):0;
        ToolTipService.SetToolTip(LibraryProxy,selectionBytes>0?
            $"预计新增 {CacheUsage.Size(selectionBytes)}，已有代理可复用。详情见任务中心的缓存管理。":"选择同一段至少 3 张连续 NEF 或 TIFF");
        if(CachePanel.Visibility==Visibility.Visible)UpdateCacheForecast();
    }
    void UpdateCacheForecast()
    {
        long queued=jobs.Waiting.Sum(j=>j.ProxyEstimate);
        long available=cacheView?.Available??0;
        string Forecast(long bytes,long free)=>cacheView==null?$"预计新增 {CacheUsage.Size(bytes)}":CacheUsage.Forecast(bytes,free);
        CacheEstimate.Text=inLibrary&&selectionBytes>0?$"选片 {selectionCount:N0} 张  ·  "+Forecast(selectionBytes,available):
            inLibrary&&selectionCount>=3?"选区不符合要求。请选择同一段连续的 NEF 或 TIFF。":
            "在素材页选择至少 3 张连续的 NEF 或 TIFF 查看预估。";
        CacheEstimate.Foreground=inLibrary&&cacheView!=null&&selectionBytes>available?Gold:WhiteText;
        CacheQueued.Text=queued>0?"等待中的代理任务  ·  "+Forecast(queued,available):
            jobs.Running?.ProxyEstimate>0?"代理正在生成，可刷新查看实际占用。":"没有等待中的代理任务";
        CacheQueued.Foreground=cacheView!=null&&queued>available?Gold:Muted;
    }
    void ShowMemory()=>CacheMemory.Text=$"选片 {CacheUsage.Size(browser.ResidentBytes)}  ·  剪辑 {CacheUsage.Size(editProxy.ResidentBytes)}";
    void ReleasePreviewCache(object sender,RoutedEventArgs e)
    {
        browser.Clear();editProxy.Clear();ShowMemory();
        CacheNotice.Text="已释放预览缓存，新预览会按需读入";
    }
    void AutoCacheChanged(object sender,RoutedEventArgs e)=>CacheVolume.Shared.AutoRecycle=CacheAutomatic.IsChecked==true;

    async void ConfigureCache(object sender,RoutedEventArgs e)
    {
        if(editingCache||closed||closePrompt||projectCommand)return;
        editingCache=true;
        try
        {
            var current=CacheVolume.Shared;
            var size=new TextBox{Header="容量上限（GB）",Text=(current.Limit/CacheProfile.GB).ToString(),MaxLength=10};
            var path=new TextBlock{Text=current.Root,TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true};
            var warning=new TextBlock{Foreground=Gold,TextWrapping=TextWrapping.Wrap};
            var choose=new Button{Content="选择文件夹…"};
            var reset=new Button{Content="恢复默认设置"};
            var content=new StackPanel{Spacing=12,MinWidth=310,MaxWidth=390};
            content.Children.Add(size);
            content.Children.Add(new TextBlock{Text="缓存位置"});
            content.Children.Add(path);
            content.Children.Add(new StackPanel{Orientation=Orientation.Horizontal,Spacing=10,Children={choose,reset}});
            content.Children.Add(new TextBlock{Text="在所选位置使用专用的 TimeCraft-Cache 文件夹。更改位置后保留原目录，切回可继续使用。调低上限不会立即回收文件。",Foreground=Muted,TextWrapping=TextWrapping.Wrap,FontSize=13});
            content.Children.Add(warning);
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="运行缓存设置",Content=content,
                PrimaryButtonText="保存",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary};
            choose.Click+=async(_,_)=>{
                try
                {
                    choose.IsEnabled=dialog.IsPrimaryButtonEnabled=false;
                    if(await TimeFolder() is {} selected)path.Text=CacheProfile.InFolder(selected);
                    warning.Text="";
                }
                catch(Exception ex){warning.Text=ex.Message;}
                finally{choose.IsEnabled=dialog.IsPrimaryButtonEnabled=true;}
            };
            reset.Click+=(_,_)=>{
                size.Text=(CacheProfile.DefaultBytes/CacheProfile.GB).ToString();
                path.Text=App.Cache.DefaultRoot;
                warning.Text="";
            };
            dialog.PrimaryButtonClick+=async(_,args)=>{
                var deferral=args.GetDeferral();
                try
                {
                    if(!long.TryParse(size.Text,out long gb)||gb<1)throw new IOException("请输入至少 1 GB 的整数容量");
                    if(jobs.ActiveCount>0)throw new IOException("请等待队列任务完成后再更改缓存设置");
                    string root=path.Text;
                    await Task.Run(()=>App.Cache.Apply(root,gb));
                }
                catch(Exception ex){args.Cancel=true;warning.Text=ex.Message;}
                finally{deferral.Complete();}
            };
            if(await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed)
                await RefreshCache("设置已保存，后续写入使用当前目录与额度");
        }
        catch(Exception ex){if(!closed)CacheNotice.Text=ex.Message;}
        finally{editingCache=false;}
    }

    async void RecycleCache(object sender,RoutedEventArgs e)
    {
        if(cacheView is not {} view||displayed is not {} volume||recycleItem!=null||projectCommand||closePrompt||closed)return;
        long target=CacheTarget.SelectedIndex switch{0=>50_000_000,1=>200_000_000,_=>view.Reclaimable};
        long bytes=0;
        int count=0;
        foreach(var entry in view.Entries)
        {
            bytes+=entry.Bytes;count++;
            if(bytes>=target)break;
        }
        if(count==0)return;
        var selected=view with{Entries=view.Entries[..count]};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="回收闲置代理？",
            Content=$"仅回收本次核对的 {count:N0} 个闲置代理，最多释放 {CacheUsage.Size(bytes)}。任务执行前会复核，已变化或在用的文件将跳过。下次打开相应照片时可能需要重新显影。\n\n{volume.Folder}",
            PrimaryButtonText="加入回收队列",CloseButtonText="返回",DefaultButton=ContentDialogButton.Close};
        try
        {
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed||closePrompt||projectCommand||cacheView!=view)return;
            var item=QueueCleanup(volume,selected);
            CacheClean.IsEnabled=false;
            CacheNotice.Text=$"任务 #{item.Number} 已提交，可在任务中心取消";
            await item.Completion;
            if(!closed&&!jobsClosing&&CachePanel.Visibility==Visibility.Visible)await RefreshCache(item.Detail);
        }
        catch(Exception ex){if(!closed)CacheNotice.Text=ex.Message;}
    }

    WorkItem QueueCleanup(CacheVolume volume,CacheUsage selected)
    {
        return jobs.Submit("回收闲置代理",$"{selected.Entries.Length:N0} 个  ·  最多 {CacheUsage.Size(selected.Reclaimable)}",selected.Entries.Length,
            async item=>{
                IProgress<(int n,long bytes)> report=new Progress<(int n,long bytes)>(p=>item.Report($"已回收 {CacheUsage.Size(p.bytes)}",p.n));
                int count=0;
                long bytes=0;
                try
                {
                    await Task.Run(()=>volume.Recycle(selected,selected.Reclaimable,item.Token,(n,b)=>{
                        count=n;bytes=b;report.Report((n,b));
                    }),item.Token);
                    item.Detail=$"回收 {count} 个  ·  {CacheUsage.Size(bytes)}  ·  跳过 {item.Total-count} 个";
                }
                catch(OperationCanceledException)
                {
                    item.Count=count;
                    item.CancelNote=$"已取消，已回收 {count} 个  ·  {CacheUsage.Size(bytes)}";
                    throw;
                }
            },item=>{
                recycleItem=item;
                item.Retry=null; // A fresh preview and confirmation are required for a new retirement set.
                item.Release=()=>recycleItem=null;
            });
    }
}
