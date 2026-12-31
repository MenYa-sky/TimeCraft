using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckPick65(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Library);
        string[] shots=Enumerable.Range(6789,28).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")).ToArray();
        await ImportLibrary(shots);
        SelectAssetRange(2,2);await viewerTask;
        check(libraryMode=="grid"&&visibleAssets.Length==28&&CurrentAsset?.FileName==shots[1],"默认网格及排序");
        check(PickTyping(LibrarySearch)&&PickTyping(QuickFilter)&&!PickTyping(LibraryTiles),"搜索及下拉菜单不触发标记");
        check(PickOnce(VirtualKey.Z)&&PickOnce(VirtualKey.F11)&&PickOnce(VirtualKey.P)&&!PickOnce(VirtualKey.Right),
            "长按屏蔽模式切换与重复标记，允许方向键连发");
        check(MoveAxis(.03,0,0,700,1100)==.03&&Math.Abs(MoveAxis(.5,600,800,600,1800)-1100.0/1800)<1e-6,
            "异尺寸照片在边界纵向平移不牵动横向");
        ApplyPickKey(VirtualKey.E);await viewerTask;
        check(libraryMode=="view"&&LibraryLarge.Source!=null,"大图浏览");
        AdvancePick.IsChecked=true;
        ApplyPickKey(VirtualKey.P);ApplyPickKey(VirtualKey.Number5);ApplyPickKey(VirtualKey.Number8);ApplyPickKey(VirtualKey.X);
        await viewerTask;
        check(CurrentAsset?.FileName==shots[5]&&assetMap[shots[1]].Flag==1&&assetMap[shots[2]].Stars==5&&
            assetMap[shots[3]].Color==3&&assetMap[shots[4]].Flag==2,"选中、星级、颜色和拒绝后自动前进");
        QuickFilter.SelectedIndex=1;SelectAssetRange(6,6);
        var removing=CurrentAsset!.FileName;
        string? after=visibleAssets[6].FileName;
        ApplyPickKey(VirtualKey.X);
        check(visibleAssets.Length==26&&CurrentAsset?.FileName==after&&!visibleAssets.Any(t=>t.FileName==removing),"标记后落出筛选仍按原顺序前进");
        LibraryReset(this,new());SelectAssetRange(3,4);
        ApplyPickKey(VirtualKey.C);await viewerTask;
        check(Comparing&&compareAnchor==shots[2]&&compareCandidate==shots[3]&&LibraryLarge.Source!=null&&LibrarySecond.Source!=null,
            "固定左图，右侧显示候选");
        var held=LibraryLarge.Source;
        ApplyPickKey(VirtualKey.Number4);await viewerTask;
        check(Comparing&&compareAnchor==shots[2]&&compareCandidate==shots[4]&&assetMap[shots[2]].Stars==5&&assetMap[shots[3]].Stars==4&&
            ReferenceEquals(held,LibraryLarge.Source),"对比评分只写候选并复用参考预览");
        StepLibrary(-1);StepLibrary(-1);await viewerTask;
        check(compareCandidate==shots[1]&&compareAnchor==shots[2],"回退跳过已固定参考");
        AdvancePick.IsChecked=false;ApplyPickKey(VirtualKey.U);await viewerTask;
        check(assetMap[shots[1]].Flag==0&&assetMap[shots[2]].Stars==5,"取消旗标仅作用于候选");
        PairAction(PairSwap,new());await viewerTask;
        check(compareCandidate==shots[2]&&compareAnchor==shots[1],"左右交换");
        await Snapshot("pick65-compare.png");
        ApplyPickKey(VirtualKey.Z);await viewerTask;await Task.Delay(200);
        check(compareDetail&&LibraryLarge.Source is WriteableBitmap{PixelWidth:>8000}&&LibrarySecond.Source is WriteableBitmap{PixelWidth:>8000},
            "两张原尺寸浏览图同步放大");
        LargeScroll.ChangeView(943,1721,null,true);
        await Task.Delay(280);
        check(Math.Abs(LargeScroll.HorizontalOffset-CompareScroll.HorizontalOffset)<2&&
            Math.Abs(LargeScroll.VerticalOffset-CompareScroll.VerticalOffset)<2&&LargeScroll.HorizontalOffset>900,
            $"联动平移 · {LargeScroll.HorizontalOffset:F0}/{CompareScroll.HorizontalOffset:F0}，{LargeScroll.VerticalOffset:F0}/{CompareScroll.VerticalOffset:F0}");
        await Snapshot("pick65-detail.png");
        held=LibraryLarge.Source;
        StepLibrary(1);await viewerTask;await Task.Delay(150);
        check(ReferenceEquals(held,LibraryLarge.Source)&&compareCandidate==shots[3]&&Math.Abs(CompareScroll.VerticalOffset-1721)<2,
            "高倍率切换保留参考和检查位置");
        ApplyPickKey(VirtualKey.G);SelectAssetRange(1,4);ApplyPickKey(VirtualKey.V);
        check(assetMap.Values.Count(a=>a.Color==5)==4&&PickedAssets().Length==4,"退出对比后多选批量标记");
        check(ReplayEdit(false)&&assetMap.Values.All(a=>a.Color!=5)&&ReplayEdit(true)&&assetMap.Values.Count(a=>a.Color==5)==4,"标记撤销与重做");
        QuickFilter.SelectedIndex=2;check(visibleAssets.All(a=>a.Stars==0&&a.Color==0&&a.Flag==0)&&visibleAssets.Length>0,"完全未标记筛选");
        QuickFilter.SelectedIndex=6;check(visibleAssets.Length==0&&LibraryWelcome.Visibility==Visibility.Visible,"仅 TIFF 空筛选");
        LibraryReset(this,new());await viewerTask;
        check(visibleAssets.Length==28&&libraryMode=="grid"&&keptReference==null&&browser.ResidentBytes<=192L*1024*1024,
            "恢复网格并释放高分辨率对比图");
        log.WriteLine("图片缓存 "+browser.ResidentBytes);
        SelectAssetRange(9,11);ApplyPickKey(VirtualKey.E);ApplyPickKey(VirtualKey.Number2);await viewerTask;
        check(assetMap[shots[8]].Stars==2&&assetMap[shots[9]].Stars==0&&assetMap[shots[10]].Stars==0,"多选后大图评分只改当前照片");
        ApplyPickKey(VirtualKey.G);QuickFilter.SelectedIndex=1;
        SelectPair(shots[0],shots[^1]);ApplyPickKey(VirtualKey.X);await viewerTask;
        check(compareAnchor==shots[0]&&compareCandidate==shots[^2]&&assetMap[shots[0]].Flag==0,"最后候选被移出筛选时保留左图、返回上一候选");
        ApplyPickKey(VirtualKey.G);LibraryReset(this,new());
        LibrarySearch.Text="DSC_681";await Task.Delay(350);
        QuickFilter.SelectedIndex=1;SelectPair(shots[^5],shots[^2]);
        int leftAt=0;
        while(Comparing&&leftAt++<10)ApplyPickKey(VirtualKey.X);
        await viewerTask;
        check(CurrentAsset==null&&!ApplyPickKey(VirtualKey.X)&&assetMap[shots[^5]].Flag==0,"只剩参考图时停止标记");
    }
}
