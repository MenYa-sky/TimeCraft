using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateHardLinkW(string path,string existing,nint security);

    async Task CheckCache46(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var temp=Directory.CreateDirectory(Path.Combine(App.Results,"缓存验收-"+Guid.NewGuid().ToString("N"))).FullName;
        log.WriteLine(temp);
        string Key(int i)=>Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i)));
        var packed=await Landscape.Pack(new Frame(new byte[48*32*4],48,32,48,32,"test",0),false);
        var frame=new ProxyFrame(packed,48,32,0,[-3,-4,-5,-6]);
        long unit=packed.Length+100;
        CacheVolume Volume(string name,long units=10)=>new(Path.Combine(temp,name,".cache"),unit*units+80,80);
        string FileAt(CacheVolume v,int i)=>Path.Combine(v.Folder,Key(i)+".tcp");
        void Populate(CacheVolume v,int count)
        {
            using var writer=new ProxyStore(volume:v);
            for(int i=0;i<count;i++)
            {
                writer.Store(Key(i),frame,single:true);
                if(writer.Stored!=i+1)throw new IOException("测试代理未写入 "+writer.Summary);
                File.SetLastWriteTimeUtc(FileAt(v,i),DateTime.UtcNow.AddHours(i-12));
            }
        }

        CheckRuntimeCache(temp,frame,check);
        var lru=Volume("自动回收",3);
        Populate(lru,3);
        var baseline=lru.Inspect(default,true);
        check(baseline.Total==unit*3&&baseline.Available==0&&baseline.Entries.Length==3,"总额度、预留和三个可回收测试代理");
        using(var reader=new ProxyStore(true,lru))
        using(var scanning=new CacheFiles(lru,false))
        using(var match=scanning.Verify(baseline.Entries[0],false))
            check(match!=null&&reader.Read(Key(0))!=null,"统计期间可读取最早的代理并更新使用时间");
        lru.AutoRecycle=false;
        using(var store=new ProxyStore(volume:lru))
        {
            store.Store(Key(3),frame,single:true);
            check(store.Stored==0&&store.Retired==0&&File.Exists(FileAt(lru,1)),"关闭自动回收时保留旧代理并拒绝超额写入");
        }
        lru.AutoRecycle=true;
        using(var writer=new ProxyStore(volume:lru))
        {
            writer.Store(Key(3),frame,single:true);
            check(writer.Stored==1&&writer.Retired==1&&!File.Exists(FileAt(lru,1))&&File.Exists(FileAt(lru,0))&&
                lru.Inspect(default).Total==unit*3,"实际缺一帧空间时仅回收最久未使用的一帧 "+writer.Summary);
            bool busy=false;
            try{lru.Recycle(baseline,unit,default);}catch(IOException){busy=true;}
            check(busy,"手动回收遵守代理写锁");
            using var second=new ProxyStore(volume:lru);
            second.Store(Key(4),frame,single:true);
            check(second.Stored==0&&second.Retired==0,"并发写入未绕过额度");
        }
        using(var busy=File.OpenRead(FileAt(lru,2)))
        {
            var before=lru.Inspect(default,true);
            check(before.Entries.Length==2&&before.Entries.All(e=>e.Key!=Key(2)),"排除正在读取的代理");
        }
        var noRoom=Volume("不足一帧",1);
        Populate(noRoom,1);
        string tools=Directory.CreateDirectory(Path.Combine(noRoom.Root,"tools")).FullName;
        File.WriteAllBytes(Path.Combine(tools,"build.bin"),new byte[(int)unit]);
        using(var writer=new ProxyStore(volume:noRoom))
        {
            writer.Store(Key(1),frame,single:true);
            check(writer.Stored==0&&writer.Retired==0&&File.Exists(FileAt(noRoom,0)),"全部可回收空间仍不足时保留已有代理");
        }
        var low=Volume("硬盘不足",1);
        Populate(low,1);
        long free=unit+low.Reserve;
        var pressured=new CacheVolume(low.Root,low.Limit,low.Reserve,()=>free);
        using(var writer=new ProxyStore(volume:pressured))
        {
            free--;
            writer.Store(Key(1),frame,single:true);
            check(writer.Retired==0&&writer.Stored==0&&writer.Issue.Contains("硬盘")&&File.Exists(FileAt(low,0)),
                "扫描后硬盘余量下降，不把逻辑文件大小当作可释放的物理空间");
            free++;
            writer.Store(Key(1),frame,single:true);
            check(writer.Stored==1&&writer.Retired==1,"硬盘余量恢复后按项目额度正常回收");
        }
        var repair=Volume("修复");
        Populate(repair,1);
        var bad=File.ReadAllBytes(FileAt(repair,0));bad[^1]^=1;
        File.WriteAllBytes(FileAt(repair,0),bad);
        File.WriteAllBytes(FileAt(repair,1),new byte[(int)unit]);
        using(var writer=new ProxyStore(volume:repair))
        {
            writer.Store(Key(0),frame,single:true);
            check(writer.Stored==1&&writer.Read(Key(0))!=null,"仅修复有对应标识的损坏代理");
            writer.Store(Key(1),frame,single:true);
            check(writer.Stored==1&&File.ReadAllBytes(FileAt(repair,1)).All(b=>b==0)&&!Directory.EnumerateFiles(repair.Folder,"*.part").Any(),
                "拒绝替换未知的同名文件，正常修复没有遗留临时文件");
        }
        var manual=Volume("手动回收");
        Populate(manual,6);
        var snapshot=manual.Inspect(default,true);
        using(var reader=new ProxyStore(true,manual))reader.Read(Key(0));
        var corrupt=File.ReadAllBytes(FileAt(manual,1));corrupt[^1]^=1;File.WriteAllBytes(FileAt(manual,1),corrupt);
        File.SetLastWriteTimeUtc(FileAt(manual,1),DateTime.FromFileTimeUtc(snapshot.Entries[1].Stamp));
        string unknown=FileAt(manual,7);
        File.WriteAllBytes(unknown,new byte[packed.Length+100]);
        string part=FileAt(manual,9)+".part";
        File.WriteAllText(part,"未发布");
        var saved=Directory.CreateDirectory(Path.Combine(manual.Root,"work","validation-original")).FullName;
        var plan=Path.Combine(saved,"plan.json");
        File.WriteAllText(plan,"断点");
        var other=Directory.CreateDirectory(Path.Combine(manual.Root,"tools")).FullName;
        File.WriteAllText(Path.Combine(other,"build.bin"),"依赖");
        var hard=Path.Combine(saved,"linked.tcp");
        check(CreateHardLinkW(hard,FileAt(manual,2),0),"建立隔离硬链接样本");
        var inspect=manual.Inspect(default,true);
        check(inspect.Entries.Length==4&&inspect.Other>0,"损坏、未知、硬链接、验收与构建文件不纳入回收");
        using(var hold=File.OpenRead(FileAt(manual,3)))
        {
            jobs.Pause(true);
            var cancel=QueueCleanup(manual,snapshot);jobs.Cancel(cancel);
            check(cancel.State==JobState.Cancelled&&cancel.Retry==null&&File.Exists(FileAt(manual,4))&&recycleItem==null,
                "取消等待中的清理不会产生文件变动");
            var cleanup=QueueCleanup(manual,snapshot);
            jobs.Pause(false);await cleanup.Completion;
            check(cleanup.State==JobState.Done&&Enumerable.Range(0,4).All(i=>File.Exists(FileAt(manual,i)))&&
                !File.Exists(FileAt(manual,4))&&!File.Exists(FileAt(manual,5)),"清理前新近读取、损坏、硬链接及占用中的文件均保留 "+cleanup.Detail);
        }
        check(File.Exists(unknown)&&File.Exists(part)&&File.Exists(hard)&&File.ReadAllText(plan)=="断点","其他文件、临时文件与断点未变化");
        var cancelVolume=Volume("中途停止");
        Populate(cancelVolume,3);
        using(var cancellation=new CancellationTokenSource())
        {
            bool stopped=false;
            try{cancelVolume.Recycle(cancelVolume.Inspect(default,true),3*unit,cancellation.Token,(n,b)=>cancellation.Cancel());}
            catch(OperationCanceledException){stopped=true;}
            check(stopped&&cancelVolume.Inspect(default,true).Entries.Length==2,"首个代理回收完成后取消，剩余文件不变");
        }
        using(var files=new CacheFiles(manual,false))
        {
            using var traversal=files.Verify(new(@"..\validation-original\plan",unit,0),true);
            check(traversal==null&&File.ReadAllText(plan)=="断点","回收接口拒绝非代理键和越界路径");
        }

        var still=await SampleSequence(temp);
        var paths=Directory.GetFiles(still).Order().Take(4).ToArray();
        var sequence=new CacheVolume(Path.Combine(temp,"序列",".cache"));
        var progress=new Progress<int>();
        var cold=await Task.Run(()=>Landscape.Import(paths,progress,default,cacheOnly:true,volume:sequence));
        var initial=sequence.Inspect(default,true);
        check(initial.Entries.Length==4&&cold.Clip.Source!.PersistedCount==4,"独立生成四帧真实 TIFF 代理");
        string first=cold.Clip.Source!.CacheKey(0);
        CacheEntry firstCache=initial.Entries.Single(e=>e.Key==first);
        var firstOnly=initial with{Entries=[firstCache]};
        sequence.Recycle(firstOnly,firstCache.Bytes,default);
        for(int i=1;i<4;i++)
            File.SetLastWriteTimeUtc(Path.Combine(sequence.Folder,cold.Clip.Source.CacheKey(i)+".tcp"),DateTime.UtcNow.AddHours(i-12));
        var tight=new CacheVolume(sequence.Root,initial.Total-1,0);
        int inspected=0;
        var imported=await Task.Run(()=>Landscape.Import(paths[..3],progress,default,checking:(_,_)=>inspected++,volume:tight));
        var current=imported.Clip.Source!;
        check(inspected==2&&current.Hits==2&&current.PersistedCount==3&&tight.Inspect(default).Total<=tight.Limit,
            "先保护本次尚未读取的两帧，只淘汰第四帧 "+current.ProxySummary);
        check(tight.Inspect(default,true).Entries.Length==0,"正在编辑的已持久化代理禁止回收");
        current.ReleasePreviews();
        check((await imported.Clip.Read(1,1280,default)).Width==360,"释放内存后仍可读回完整代理");
        GC.KeepAlive(current);

        SetWorkspace(Workbench.Library);
        await ImportLibrary(args.Length>1?Enumerable.Range(6779,48).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")).ToArray():paths);
        check(libraryEntries.Length==(args.Length>1?48:4),"真实选片和缩略图加载 "+LibraryNotice.Text);
        CacheSelection([libraryEntries[0],libraryEntries[1],libraryEntries[3]]);
        check(selectionBytes==0,"缺帧选区不显示可提交任务的预估");
        SelectAssetRange(1,args.Length>1?5:2);
        await viewerTask;
        for(int i=0;i<70&&tileJobs.Count>0;i++)await Task.Delay(120);
        await Snapshot("selection461.png");
        SelectAssetRange(1,libraryEntries.Length);
        await viewerTask;
        CachePanel.Visibility=Visibility.Visible;
        await RefreshCache();
        check(cacheView!=null&&cacheView.Total==cacheView.Other+cacheView.Proxies&&
            cacheView.Limit==CacheProfile.DefaultBytes&&CacheBreakdown.Children.Count==2&&CacheEstimate.Text.Contains("预计新增")&&selectionBytes==(args.Length>1?24_000_000:6_000_000),"缓存分类、空间预估及可用额度 "+CacheNotice.Text);
        log.WriteLine($"total={cacheView!.Total} proxies={cacheView.Proxies} eligible={cacheView.Reclaimable} estimate={selectionBytes} writable={cacheView.Available}");
        CacheAutomatic.IsChecked=true;AutoCacheChanged(this,new());
        await Snapshot("cache46.png");
        CacheAutomatic.IsChecked=false;AutoCacheChanged(this,new());
        ReleasePreviewCache(this,new());
        check(browser.ResidentBytes==0&&editProxy.ResidentBytes==0&&libraryEntries.Length>0,"释放预览内存并保留选片");
        SelectAssetRange(args.Length>1?23:1,args.Length>1?25:3);
        var oldFiles=Directory.Exists(App.Cache.Legacy.Folder)?Directory.GetFiles(App.Cache.Legacy.Folder,"*.tcp")
            .ToDictionary(f=>f,File.GetLastWriteTimeUtc):[];
        jobs.Pause(true);
        await TransferLibrary("proxy");
        var queued=jobs.Waiting.Single();
        check(CacheQueued.Text.Contains("预计新增")&&queued.ProxyEstimate>0,"排队前显示预计需求 "+CacheQueued.Text);
        jobs.Pause(false);await queued.Completion;
        check(queued.State==JobState.Done&&queued.Count==3,"已有代理复用或正常落盘 "+queued.Detail);
        check(oldFiles.All(it=>File.GetLastWriteTimeUtc(it.Key)==it.Value),"旧版代理保留原文件与时间 "+oldFiles.Count+" 个");
        CloseCache(this,new());
        check(CachePanel.Visibility==Visibility.Collapsed,"缓存管理面板正常关闭");
    }
}
