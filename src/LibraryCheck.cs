using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckLibrary44(string[] args,StreamWriter log,Action<bool,string> check)
    {
        async Task ReadyView()
        {
            for(int attempt=0;attempt<8;attempt++)
            {
                var requested=viewerTask;
                await requested;
                if(requested==viewerTask)return;
            }
            throw new IOException("浏览请求仍在反复切换");
        }
        SetWorkspace(Workbench.Library);
        if(args[0]=="--transfer44"){await CheckTransfers(args,log,check);return;}
        bool full=args[0]=="--library44";
        int n=full?1200:36,start=full?6301:6785,pos=6802-start+1;
        var paths=Enumerable.Range(start,n).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")).ToArray();
        var timer=Stopwatch.StartNew();
        await ImportLibrary([..paths.Reverse(),paths[0]]);
        log.WriteLine($"scan_ms={timer.ElapsedMilliseconds} {LibraryNotice.Text}");
        check(libraryEntries.Length==n&&visibleAssets.Length==n&&libraryMode=="grid"&&
            libraryEntries.Select(x=>x.FileName).SequenceEqual(paths,Library.Paths),"门涯选段按路径去重并按文件名排列");
        check(takes.Sum(t=>t.Length)<=n&&takes.Any(r=>r.Length>=11),"连续拍摄分组 "+string.Join(",",takes.Select(t=>t.Length)));
        SelectAssetRange(pos,pos);
        var sample=CurrentAsset!;
        check(sample.Name=="DSC_6802.NEF"&&sample.Tags.Model=="NIKON Z 7_2"&&sample.Tags.Settings.Contains("10000")&&
            sample.Tags.Taken==new DateTime(2024,8,12,0,17,31),"真实 NEF 标签 "+sample.Tags);
        MarkLibrary(a=>a with{Stars=5,Color=3,Flag=1});
        await ReadyView();
        for(int i=0;i<80&&tileJobs.Count>0;i++)await Task.Delay(150);
        await Snapshot("library-grid.png");
        var tile=(LibraryTiles.ContainerFromItem(paths[pos-1]) as GridViewItem)?.ContentTemplateRoot as Grid;
        check(LibraryThumb.Source!=null&&tile!=null&&((Image)tile.Children[1]).Source!=null,"选片网格与检查器缩略图");
        LibraryFlagFilter.SelectedIndex=1;LibraryStarFilter.SelectedIndex=4;LibraryColorFilter.SelectedIndex=3;
        check(visibleAssets.Length==1&&CurrentAsset?.Name==sample.Name,"星级、颜色与旗标交叉筛选");
        LibraryReset(this,new());
        LibrarySearch.Text="DSC_6802";await Task.Delay(350);
        check(visibleAssets.Length==1,"搜索定位");
        LibraryReset(this,new());
        SelectAssetRange(pos,pos);
        SplitTake(this,new());
        check(CurrentAsset?.Cut==true&&takes.All(r=>r[0].Name.CompareTo("DSC_6802.NEF")>=0||r[^1].Name.CompareTo("DSC_6802.NEF")<0),"手动截断序列");
        SetLibraryMode("view");await ReadyView();
        log.WriteLine($"mode={libraryMode} grid={TileRow.Height.Value} selected={CurrentAsset?.Name} large={(LibraryLarge.Source as WriteableBitmap)?.PixelWidth} {LargeHint.Text}");
        check(LibraryLarge.Source is WriteableBitmap{PixelWidth:>600}&&TileRow.Height.Value>0,"大图与胶片栏 "+LibraryNotice.Text);
        await Snapshot("library-view.png");
        StepLibrary(1);StepLibrary(1);StepLibrary(-1);await ReadyView();
        check(CurrentAsset?.Name=="DSC_6803.NEF"&&LibraryNotice.Text.Contains("6803"),"快速往返切图，过期请求未覆盖最新一帧");
        SelectAssetRange(pos,pos+1);SetLibraryMode("compare");await ReadyView();
        check(LibrarySecond.Source!=null&&LibraryLarge.Source!=null,"两帧并排对比");
        await Snapshot("library-compare.png");
        var firstCenter=LibraryLarge.TransformToVisual(LibraryStage).TransformPoint(new Windows.Foundation.Point(
            LibraryLarge.ActualWidth/2,LibraryLarge.ActualHeight/2));
        var secondCenter=LibrarySecond.TransformToVisual(LibraryStage).TransformPoint(new Windows.Foundation.Point(
            LibrarySecond.ActualWidth/2,LibrarySecond.ActualHeight/2));
        check(Math.Abs(firstCenter.Y-secondCenter.Y)<2,"左右对比照片中心线对齐");
        SelectAssetRange(pos,pos);SetLibraryMode("one");await ReadyView();
        check(LibraryLarge.Source is WriteableBitmap{PixelWidth:>8000,PixelHeight:>5000},"100% 原尺寸浏览 "+LibraryNotice.Text);
        SetLibraryMode("full");check(libraryFull&&LibraryLeft.Width.Value==0,"全屏布局");
        SetLibraryMode("grid");await ReadyView();
        check(!libraryFull&&libraryMode=="grid"&&browser.ResidentBytes<=192L*1024*1024,"返回网格，缓存有界");
        if(!full)return;
        await SaveProject("门涯选片",true,App.Results);
        var first=vault!.Latest();
        var folder=vault.Folder;
        log.WriteLine("PROJECT="+folder);
        check(knownMedia.Length==n&&DecodeProject(first.Data).Version==3,"仅有素材库的 v3 工程已登记所有原片");
        await AutoSaveProject();
        check(vault.History().Length==1,"没有新操作时跳过重复版本");
        check(await CloseProject(),"关闭选片工程");
        await OpenManagedProject(folder,"open");await ReadyView();
        check(inLibrary&&CurrentAsset is {Name:"DSC_6802.NEF",Stars:5,Color:3,Flag:1,Cut:true}&&libraryEntries.Length==1200,
            "从磁盘重开后保留所选照片、星级、颜色、旗标、分段与 1200 个素材引用");
        check(await CloseProject(),"释放工程锁");
    }

    static async Task<string> SampleSequence(string temp)
    {
        string still=Directory.CreateDirectory(Path.Combine(temp,"图片")).FullName;
        const int w=360,h=240;
        for(int i=0;i<8;i++)
        {
            using var file=File.Create(Path.Combine(still,$"IMG_{i:D4}.tif"));
            using var dest=file.AsRandomAccessStream();
            var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.TiffEncoderId,dest);
            var pixels=new byte[4*w*h];
            for(int j=0;j<w*h;j++)
            {
                pixels[j*4]=(byte)(j/w+i);pixels[j*4+1]=(byte)(j%w/2);pixels[j*4+2]=100;pixels[j*4+3]=255;
            }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,w,h,96,96,pixels);
            await encoder.FlushAsync();
        }
        return still;
    }

    async Task CheckTransfers(string[] args,StreamWriter log,Action<bool,string> check)
    {
        string temp=Directory.CreateDirectory(Path.Combine(App.Results,"库验收-"+Guid.NewGuid().ToString("N"))).FullName;
        string still=await SampleSequence(temp);
        string track=StudioTone(444);
        await ImportLibrary([temp,track,args[2]]);
        check(libraryEntries.Length==10&&takes.Single().Length==8,"递归目录、TIFF、音频及视频混合导入 "+LibraryNotice.Text);
        LibraryKinds.SelectedIndex=2;SelectAssetRange(1,1);await viewerTask;
        check(visibleAssets.Length==1&&LibraryThumb.Source!=null,"提取本机 4K 视频首帧 "+LibraryNotice.Text);
        LibraryKinds.SelectedIndex=1;SelectAssetRange(1,3);
        MarkLibrary(a=>a with{Color=1,Stars=4});
        check(libraryEntries.Count(a=>a.Stars==4)==3,"批量标记选区");
        var rows=visibleAssets;
        bool rejected=false;
        try{CheckedTake([rows[0],rows[1],rows[3]],false,takes);}catch(IOException){rejected=true;}
        check(rejected,"拒绝缺帧序列");
        var artificial=rows.Select((a,i)=>a with{Tags=a.Tags with{Taken=new DateTime(2024,8,12).AddSeconds(i*8+(i<4?0:200))}}).ToArray();
        check(Library.Takes(artificial).Select(a=>a.Length).SequenceEqual([4,4]),"按拍摄时间间隔拆分");
        var gaps=new[]{0,1,2,30,58,59,60,61};
        var segments=artificial.Select((a,i)=>a with{Tags=a.Tags with{Taken=new DateTime(2024,8,12).AddSeconds(gaps[i])}}).ToArray();
        rejected=false;
        try{CheckedTake(segments[2..5],false,Library.Takes(segments));}catch(IOException){rejected=true;}
        check(rejected,"缩窄选择后仍保留全库时间分段边界");
        var cancel=new CancellationToken(true);
        bool stopped=false;
        try{Library.Read([temp],[],true,cancel);}catch(OperationCanceledException){stopped=true;}
        check(stopped,"中止扫描不会发布部分结果");
        await SaveProject("仅有素材",true,App.Results);
        var old=vault!.Latest();
        activeAudit=RunIntegrityCheck();await activeAudit;
        check(projectSeal?.Digests.Count==10&&DecodeProject(vault.Latest().Data).Version==3,"素材库完整校验 "+lastAudit);
        string destRoot=Directory.CreateDirectory(Path.Combine(temp,"重链")).FullName;
        foreach(string f in Directory.GetFiles(still))File.Copy(f,Path.Combine(destRoot,Path.GetFileName(f)));
        var links=new ProjectLinks();links.Add(still,destRoot);
        var data=DecodeProject(vault.Latest().Data);
        var changed=data.Media.Select(m=>Library.Paths.Equals(m.FileName,track)?m with{Digest="replacement"}:m).ToArray();
        var withoutTrack=data.Integrity!.Retain(changed,data.Media);
        check(withoutTrack?.Digests.Count==9&&!withoutTrack.Digests.ContainsKey(track)&&data.Integrity.Digests.Count==10,
            "同路径替换只失效变更文件的摘要，历史基线不变");
        var mapped=await PrepareProject(data,links);
        CheckRelink(mapped.Scene,mapped.Media,data.Integrity!,data.Integrity!.Remap(links),links);
        check(mapped.Scene.LibraryData!.Items.Count(a=>a.Folder==destRoot)==8,"目录重链后校验全部图片");
        await OpenManagedProject(vault.Folder,"history",old.Version);
        check(libraryEntries.Length==10&&projectSeal?.Digests.Count==10,"历史回退保留已知摘要");
        LibraryKinds.SelectedIndex=1;SelectAssetRange(2,6);
        await TransferLibrary("time");
        check(inTime&&clip?.Count==5&&clip.Files[0].Path==rows[1].FileName&&clip.Files[^1].Path==rows[5].FileName,"延时只导入选中的 5 张 TIFF "+TimeNotice.Text);
        SetWorkspace(Workbench.Library);
        await TransferLibrary("edit");
        check(inEdit&&film.Total==5&&ReferenceEquals(film.Sources.Single().Clip,clip),"现有延时版本直接进入剪辑");
        SetWorkspace(Workbench.Library);SelectAssetRange(1,3);
        await TransferLibrary("edit");
        check(inEdit&&film.Total==8&&clip?.Count==5,"追加新区间，原延时不变 "+EditNotice.Text);
        SetWorkspace(Workbench.Library);LibraryKinds.SelectedIndex=3;SelectAssetRange(1,1);
        var stamp=File.GetLastWriteTimeUtc(track);
        File.SetLastWriteTimeUtc(track,stamp.AddSeconds(30));
        rejected=false;
        try{await TransferLibrary("edit");}catch(IOException){rejected=true;}
        finally{File.SetLastWriteTimeUtc(track,stamp);}
        check(rejected&&film.Project.Music.Length==0&&inLibrary,"拒绝变动的配乐并保留时间线");
        await TransferLibrary("edit");
        check(film.Project.Music.Single().Path==track,"素材配乐进入时间线");
        SetWorkspace(Workbench.Library);
        await ImportLibrary(Enumerable.Range(6797,11).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")).ToArray());
        LibrarySearch.Text="DSC_";await Task.Delay(350);
        SelectAssetRange(1,3);await TransferLibrary("photo");await stripTask;
        check(workspace==Workbench.Photo&&source!=null&&sequence.Length==3&&original!=null,"指定胶片栏交接照片");
        SetWorkspace(Workbench.Library);SelectAssetRange(1,11);
        await TransferLibrary("single");await inputTask;
        check(centerInput!=null&&stackFiles.Length==11&&stackLimit?.Length==11&&beforeStack!=null,"单张堆栈保留选片边界 "+stackError);
        SkyRadius.Value=6;await inputTask;
        check(stackFiles.Length==0&&!StartStack.IsEnabled,"增大半径不引入选区外原片");
        SkyRadius.Value=5;await inputTask;
        SetWorkspace(Workbench.Library);
        await TransferLibrary("batch");
        check(batchMode&&batchInputs.Length==11&&beforeStack!=null,"批量堆栈接收 11 张 "+stackError);
        SetWorkspace(Workbench.Library);await SaveProject("五工作台",true);
        string folder=vault.Folder;
        check(await CloseProject(),"保存并关闭五工作台");
        await OpenManagedProject(folder,"open");
        check(inLibrary&&libraryEntries.Length==21&&film.Total==8&&clip?.Count==5&&batchInputs.Length==11&&sequence.Length==3,
            "五工作台同时恢复，素材库与胶片栏、批量堆栈、延时和剪辑保持一致");
        check(await CloseProject(),"关闭并释放验收工程");
    }
}
