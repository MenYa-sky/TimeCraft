using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckStack(string path,bool export,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(true);
        await SelectCenter(path);
        await inputTask;
        check(beforeStack!=null&&stackFiles.Length==11&&stackFiles[5].Path==path,
            $"center / inputs {stackError} {StackTipText.Text} {stackFiles.Length}");
        log.WriteLine(string.Join("\n",stackFiles.Select(x=>Path.GetFileName(x.Path))));
        check(skyLine.Length==beforeStack!.PixelWidth,"full-size boundary");
        check(skyLine.Min()>0 && skyLine.Max()<beforeStack.PixelHeight,
            $"ridge range {skyLine.Min()}..{skyLine.Max()}");
        StackPen.IsChecked=true;EditMask(this,new RoutedEventArgs());
        var first=skyLine[skyLine.Length/2];
        Ink(new Windows.Foundation.Point(stackRect.X+stackRect.Width*.4,stackRect.Y+stackRect.Height*.35),
            new Windows.Foundation.Point(stackRect.X+stackRect.Width*.6,stackRect.Y+stackRect.Height*.4));
        check(skyLine[skyLine.Length/2]!=first,"manual stroke");
        ResetMask(this,new RoutedEventArgs());
        check(skyLine.SequenceEqual(autoLine),"restore suggested boundary");
        await Snapshot("stack-mask.png");
        var job=ProcessStack();
        await Task.Delay(320);
        CancelStack();
        await job;
        check(!stackBusy && afterStack==null && stackEngine==null && StartStack.IsEnabled,"cancel releases worker and stale result");
        await ProcessStack();
        log.WriteLine(stackLog);
        check(afterStack!=null && stackRgb!=null && ExportStack.IsEnabled,$"stack complete {stackError}");
        var w=beforeStack.PixelWidth;var h=beforeStack.PixelHeight;
        check(stackRgb!.Length==w*h*6 && afterStack!.PixelWidth==w && afterStack.PixelHeight==h,$"full size RGB16 {w} x {h}");
        check(stackLog.Split("TS5 FIT ").Length==11 && stackLog.Contains("TS5 QUALITY"),"all ten registration reports");
        if(!GpuPreview.Disabled)check(stackLog.Contains("TS5 DIFF") && stackLog.Contains("DONE GPU"),"real hardware / CPU comparison");
        check(stackMode==StackViewMode.Compare && StackSeam.Visibility==Visibility.Visible,"split result selected");
        await Snapshot("stack.png");
        StackScaleClick(StackOne,new RoutedEventArgs());
        check(Math.Abs(stackRect.Width*StackDpi-w)<.01,"native scale");
        await Snapshot("stack-native.png");
        StackScaleClick(StackFit,new RoutedEventArgs());
        async Task Pair(string name,int cx,int cy)
        {
            const int cw=540,ch=366;
            var data=new byte[cw*2*ch*4];
            int x=Math.Clamp(cx-cw/2,0,w-cw),y=Math.Clamp(cy-ch/2,0,h-ch);
            log.WriteLine($"{name} x={x} y={y} {cw}x{ch} before | after");
            void Copy(WriteableBitmap source,int k)
            {
                using var src=source.PixelBuffer.AsStream();
                for(int i=0;i<ch;i++)
                {
                    src.Position=4*((i+y)*w+x);
                    src.ReadExactly(data,(2*i+k)*4*cw,cw*4);
                }
            }
            Copy(beforeStack,0);Copy(afterStack!,1);
            await SaveSnapshot(name+".png",data,cw*2,ch);
        }
        await Pair("stars",w/3,h/3);
        await Pair("ground",w/2,h*82/100);
        foreach(int x in new[]{w/5,w/2,w*94/100})await Pair($"ridge-{x}",x,skyLine[x]);
        if(export)
        {
            var output=Path.Combine(App.Results,Path.GetFileNameWithoutExtension(path)+"-Stack-11.tif");
            bool protectedSource=false;
            try{StackTiff.CheckDirectory(path,Path.GetDirectoryName(path)!);}catch(IOException){protectedSource=true;}
            check(protectedSource,"do not export into source folder");
            StackTiff.CheckDirectory(path,App.Results);
            await Task.Run(()=>StackTiff.Save(output,w,h,stackRgb));
            await using(var file=File.OpenRead(output))
            {
                var decoder=await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
                check(decoder.PixelWidth==w&&decoder.PixelHeight==h,$"TIFF {decoder.BitmapPixelFormat} {file.Length} bytes");
            }
            var blocked=false;
            try{StackTiff.Save(output,w,h,stackRgb);}catch(IOException){blocked=true;}
            check(blocked,"export refuses overwrite");
            SetWorkspace(false);
            await OpenAsync(output);
            check(developed!=null && source==output,"stack TIFF read back in photo editor");
            await Snapshot("stack-photo.png");
            SetWorkspace(true);
            check(ExportStack.IsEnabled && afterStack!=null,"result retained across workspaces");
        }
        GroundRadius.Value=0;
        await inputTask;
        check(!ExportStack.IsEnabled && afterStack==null && stackRgb==null && SkyN==5 && LandN==0,"ground off, stale export unavailable");
        SkyRadius.Value=0;
        await inputTask;
        check(!StartStack.IsEnabled,"both off blocked");
    }
}
