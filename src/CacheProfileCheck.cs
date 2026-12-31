using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckRuntimeCache(string temp,ProxyFrame sample,Action<bool,string> check)
    {
        string Dir(string name)=>Directory.CreateDirectory(Path.Combine(temp,name)).FullName;
        static bool Refused(Action attempt)
        {
            try{attempt();return false;}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){return true;}
        }
        var development=Dir("开发目录");
        File.WriteAllText(Path.Combine(development,"compiler.bin"),"开发工具");
        var home=Dir("本机设置");
        CacheProfile Restart()=>new(home,development,temp);
        var profile=Restart();
        var original=profile.Active;
        check(original.Unavailable==null&&original.Limit==50_000_000_000&&original.Root==profile.DefaultRoot,
            "独立运行缓存默认 50 GB "+original.Unavailable);
        var before=original.Inspect(default);
        File.WriteAllBytes(Path.Combine(development,"sample.bin"),new byte[4096]);
        check(before.Total==original.Inspect(default).Total,"开发工具和验收文件不占用运行额度");

        var parent=Dir("自选盘 中文");
        var selected=CacheProfile.InFolder(parent);
        File.WriteAllText(Path.Combine(parent,"原片.nef"),"测试占位");
        using(var writer=new ProxyStore(volume:original))
            check(Refused(()=>profile.Apply(selected,17))&&profile.Active==original,"写入中不能切换目录");
        var other=Restart();
        profile.Apply(selected,17);
        var reopened=Restart();
        check(reopened.Active.Root==selected&&reopened.Active.Limit==17_000_000_000&&
            reopened.Active.Inspect(default).Proxies==0&&CacheProfile.InFolder(selected)==selected,
            "自选父目录只使用专属子目录，重开后保留位置与 17 GB");
        check(Refused(()=>other.Acquire(other.Active).Dispose())&&other.Snapshot().Root==selected,"其他窗口拒绝过期写入，新任务同步设置");
        string key=new('B',64);
        using(var writer=new ProxyStore(volume:profile.Active))
        {
            writer.Store(key,sample,single:true);
            check(writer.Stored==1&&File.Exists(writer.FileFor(key)),"新代理写入指定目录");
        }
        var chosen=profile.Active;
        var snapshot=chosen.Inspect(default,true);
        profile.Apply(selected,2);
        check(Refused(()=>chosen.Recycle(snapshot,snapshot.Reclaimable,default))&&
            profile.Active.Inspect(default,true).Entries.Length==1&&profile.Active.Limit==2_000_000_000,
            "降低容量不立即清除代理，旧回收预览失效");
        profile.Apply(profile.DefaultRoot,50);
        check(File.Exists(Path.Combine(chosen.Folder,key+".tcp"))&&File.ReadAllText(Path.Combine(parent,"原片.nef"))=="测试占位"&&
            profile.Active.Inspect(default).Proxies==0,"恢复默认位置保留自选目录和同级文件");
        var unknown=CacheProfile.InFolder(Dir("已有同名目录"));
        Directory.CreateDirectory(unknown);
        File.WriteAllText(Path.Combine(unknown,"readme.txt"),"保留");
        check(Refused(()=>profile.Apply(unknown,7))&&Refused(()=>profile.Apply(CacheProfile.InFolder(development),7))&&
            Refused(()=>profile.Apply(selected,0))&&Refused(()=>profile.Apply(CacheProfile.InFolder(Path.Combine(selected,"work")),17))&&
            Restart().Active.Root==profile.DefaultRoot&&!File.Exists(Path.Combine(unknown,".timecraft-cache")),
            "拒绝未知同名目录、开发缓存、零容量与嵌套目录，原设置不变");

        var offline=Path.Combine(temp,"未挂载的盘",CacheProfile.Leaf);
        File.WriteAllText(Path.Combine(home,"cache-settings.json"),JsonSerializer.Serialize(new{Root=offline,Gigabytes=19}));
        var absent=Restart();
        using(var scratch=absent.EngineWork())
            check(absent.Active.Unavailable!=null&&scratch.Location==Path.Combine(home,"EngineScratch")&&!Directory.Exists(offline),
                "盘离线时暂停代理，保留显影临时目录");
        absent.Apply(profile.DefaultRoot,50);
        using(var work=absent.EngineWork())
            check(work.Location==Path.Combine(profile.DefaultRoot,"work","engine"),"恢复后显影使用运行目录");

        if(ProxyStore.LegacyKey(false,"","upgrade") is {} oldKey)
        {
            using(var writer=new ProxyStore(volume:profile.Legacy))writer.Store(oldKey,sample,single:true);
            var path=Path.Combine(profile.Legacy.Folder,oldKey+".tcp");
            File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-1));
            var stamp=File.GetLastWriteTimeUtc(path);
            using var now=new ProxyStore(volume:profile.Active);
            var migrated=now.ReadLegacy(false,"","upgrade");
            var newKey=ProxyStore.Key(false,"","upgrade");
            if(migrated!=null)now.Store(newKey,migrated,single:true);
            check(oldKey!=newKey&&now.Stored==1&&now.Read(newKey)!.Packed.SequenceEqual(sample.Packed)&&
                File.GetLastWriteTimeUtc(path)==stamp&&now.ReadLegacy(false,"","changed")==null,
                "兼容旧引擎键，原缓存保持只读，新目录按当前引擎标识落盘");
        }
        var oldIndex=Dir("过往索引");
        var newIndex=Dir("新索引");
        File.WriteAllText(Path.Combine(oldIndex,"old.recent"),"1"+parent);
        check(ReadRecent(newIndex,oldIndex).Single().Pending,"升级后仍能识别原来的恢复提示");
        File.WriteAllText(Path.Combine(newIndex,"new.recent"),"0"+parent);
        check(!ReadRecent(newIndex,oldIndex).Single().Pending,"正常关闭后新索引覆盖旧恢复提示");
    }
}
