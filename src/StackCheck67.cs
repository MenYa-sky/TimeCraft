using Microsoft.UI.Xaml;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckStack67(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Stack);
        if(!args.Contains("--batch-only"))
        {
            SetStackPreset(MixedStack,new());
            check(SkyN==5&&LandN==2&&ReplayEdit(false)&&SkyN==5&&LandN==5&&ReplayEdit(true)&&LandN==2,"不同张数一次更改与撤销重做");
            SetStackPreset(ShortStack,new());
            await SelectCenter(Path.Combine(args[1],"DSC_6784.NEF"));await inputTask;
            check(beforeStack!=null&&stackFiles.Length==5&&StartStack.IsEnabled,"中心与前后各两张已就绪");
            await ProcessStack();await stackCompareTask;
            check(stackRgb!=null&&StackPairReady&&checkCenter?.Raw==centerInput&&StackSeam.Visibility==Visibility.Visible,
                $"原尺寸单张对照 {stackError}");
            InspectStack(RidgeSpot,new());
            int x=skyLine.Length/2;
            check(Math.Abs(stackRect.Width*StackDpi-beforeStack!.PixelWidth)<1&&
                Math.Abs(stackRect.Y+(double)skyLine[x]/beforeStack.PixelHeight*stackRect.Height-StackView.ActualHeight/2)<2,
                "定位原片 100% 分界线");
            await Snapshot("stack67-single.png");
            InspectStack(SkySpot,new());var sky=stackY;
            InspectStack(LandSpot,new());check(stackY<sky,"地景与天空分别定位");
            check(StackToPhoto.IsEnabled&&StackToPhoto.Visibility==Visibility.Visible,"单张交接可用");
            var dir=Directory.CreateDirectory(args[3]).FullName;
            check(singleKept==1&&GroundTotal.Text.Contains("实际 1")&&GroundTrackLabel.Text.Contains("5 → 1"),"单张地景光照保护后张数");
            var target=args.Length>4?args[4]:await PublishStack(dir);log.WriteLine("TIFF "+target);
            var rgb=stackRgb!;
            bool same=await Task.Run(()=>
            {
                using var bytes=File.OpenRead(target);bytes.Seek(-rgb.Length,SeekOrigin.End);
                var block=new byte[1048576];
                for(int i=0;i<rgb.Length;i+=block.Length)
                {
                    int n=Math.Min(block.Length,rgb.Length-i);
                    bytes.ReadExactly(block,0,n);
                    if(!rgb.AsSpan(i,n).SequenceEqual(block.AsSpan(0,n)))return false;
                }
                return true;
            });
            check(same,"堆栈与已交接 TIFF 的全部 RGB16 像素一致");
            await using(var input=File.OpenRead(target))
            {
                var tif=await BitmapDecoder.CreateAsync(input.AsRandomAccessStream());
                check(tif.PixelWidth==beforeStack.PixelWidth&&tif.PixelHeight==beforeStack.PixelHeight&&
                    input.Length>6L*tif.PixelWidth*tif.PixelHeight,$"原尺寸 TIFF {tif.PixelWidth}×{tif.PixelHeight}  {input.Length:N0} 字节");
            }
            await DeliverPhoto(target);
            check(!stacking&&workspace==Workbench.Photo&&source==target&&developed!=null&&
                Library.Paths.Equals(sequence[0],target)&&StackToPhoto.IsEnabled,"16 位 TIFF 进入照片处理，堆栈保留");
            SetWorkspace(Workbench.Stack);
            var previous=original;
            var view=developed;
            var count=photoGeneration;
            var corrupt=Path.Combine(App.Results,"invalid-stack67.tif");
            await File.WriteAllBytesAsync(corrupt,[73,73,42,0,16,0,0,0]);
            Exception? failure=null;
            try{await DeliverPhoto(corrupt);}
            catch(Exception ex){failure=ex;}
            check(failure!=null&&stacking&&source==target&&original==previous&&developed==view&&photoGeneration==count,
                "损坏成片未覆盖原照片、预览或会话");
        }
        var still=await Task.Run(()=>PrepareStill(WithCompletedBatch41(new(),args[2],args[1]),p=>p));
        await RestoreStill(still);await inputTask;await seekTask;
        check(batchResult!=null&&BatchCount==11&&StackCompare.IsEnabled&&BatchToTime.IsEnabled,"从完成记录恢复，选择批量同帧对比");
        StackLayer(StackCompare,new());
        BatchCursor.Value=1;await seekTask;await stackCompareTask;
        check(StackPairReady&&batchLoaded==1&&checkCenter?.Raw==batchInputs[Radius]&&
            Math.Abs(stackRect.Width/stackRect.Height-(double)afterStack!.PixelWidth/afterStack.PixelHeight)<.001,
            $"首帧滑动窗口的中心 {StackBeforeTag.Text}");
        BatchCursor.Value=3;BatchCursor.Value=5;await seekTask;
        await Task.Delay(220);BatchCursor.Value=4;
        check(StackSeam.Visibility==Visibility.Collapsed&&StackB.Visibility==Visibility.Collapsed,"异步载入期间不串用上一帧");
        await seekTask;await stackCompareTask;
        check(StackPairReady&&batchLoaded==4&&checkCenter?.Raw==batchInputs[3+Radius]&&checkCenter.Anchor==batchInputs[Radius]&&checkCenter.Offset==3&&
            StackBeforeTag.Text.Contains("DSC_6782")&&StackAfterTag.Text.Contains("1/4"),$"快进和回退后仍匹配第 4 帧中心原片 {StackBeforeTag.Text}");
        InspectStack(RidgeSpot,new());
        check(Math.Abs(stackRect.Width*StackDpi-afterStack!.PixelWidth)<1,"代理对照两图共用代理 100% 尺度");
        await Snapshot("stack67-batch.png");
        BatchCursor.Value=9;await seekTask;
        StackLayer(StackMask,new());await stackCompareTask;
        check(checkCenter==null&&stackMode==StackViewMode.Mask&&StackSeam.Visibility==Visibility.Collapsed,"取消未结束的对比仍停留在蒙版");
        check(GroundTrackLabel.Text.Contains("7 → 1")&&GroundSpan.Text.Contains("6787"),"批量地景的实际取片与计划");
        await OpenBatchTime();await timeSeekTask;
        check(TimeDetails.Text.Contains("地景 1 张（计划 7 张）"),"延时工作台继承实际取片数量");
        check(inTime&&timeLoaded==8&&Library.Paths.Equals(TimeOriginals,Path.TrimEndingDirectorySeparator(args[1]))&&clip?.Count==11&&clip.Centers[8]=="DSC_6787.NEF","堆栈送往延时摄影时保留第 9 帧和原片关联");
        await Snapshot("stack67-time.png");
    }
}
