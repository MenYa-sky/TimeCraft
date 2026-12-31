using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static Frame CleanPhoto60(Display image)
    {
        var bytes=GC.AllocateUninitializedArray<byte>(checked(4*image.Width*image.Height));
        using(var stream=image.Bitmap.PixelBuffer.AsStream())stream.ReadExactly(bytes);
        return new(bytes,image.Width,image.Height,image.OriginWidth,image.OriginHeight,"当前调色",0);
    }

    static async Task<Frame> DecodeReference60(Stream input,CancellationToken ct)
    {
        using var stream=input.AsRandomAccessStream();
        var decoder=await BitmapDecoder.CreateAsync(BitmapDecoder.TiffDecoderId,stream);
        int w=checked((int)decoder.OrientedPixelWidth),h=checked((int)decoder.OrientedPixelHeight);
        if(w<=0||h<=0||(long)w*h>105_000_000)throw new IOException("参考 TIFF 尺寸超限");
        return await TiffPixels.Reduce(decoder,false,w,h,2048,ct,alpha:true);
    }

    static async Task<(ColorProofPair Identity,ColorProofResult? Proof)> MeasureReference60(
        Frame current,string raw,string tiff,CancellationToken ct,bool confirmSecond=false)
    {
        ct.ThrowIfCancellationRequested();
        using var left=File.Open(raw,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var right=File.Open(tiff,FileMode.Open,FileAccess.Read,FileShare.Read);
        var sourceInfo=ColorProofMetadata.Read(left,Path.GetFileName(raw));
        var refInfo=ColorProofMetadata.Read(right,Path.GetFileName(tiff));
        var pair=ColorProofMetadata.Pair(sourceInfo,refInfo);
        if(!pair.Verified&&!(confirmSecond&&pair.Level==ColorProofPairLevel.SameSecond))return(pair,null);
        if(!pair.Verified)pair=pair with{Reason="人工指定同源 · 无亚秒信息"};
        ct.ThrowIfCancellationRequested();
        right.Position=0;
        var reference=await DecodeReference60(right,ct);
        return(pair,ColorProof.Compare(current,reference,ct));
    }

    StackPanel ProofView60(ColorProofPair identity,ColorProofResult proof,ColorProof.CurveSuggestion? fit=null)
    {
        var metrics=proof.Metrics!;
        var d=metrics.DeltaE76;
        var bias=metrics.ChannelBias;
        var guidance=proof.Guidance!;
        var panel=new StackPanel{Spacing=10};
        void Label(string text,double size=13)
        {
            panel.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,FontSize=size,
                Foreground=size>13?WhiteText:Muted,IsTextSelectionEnabled=true});
        }
        Label(identity.Reason+"  ·  有效重叠 "+proof.Coverage.ToString("P1"));
        var preview=new Image{Stretch=Stretch.Uniform,MaxHeight=Math.Clamp(Root.ActualHeight*.34,130,360)};
        var strip=new ComboBox{ItemsSource=new[]{"当前调色","对齐参考","色差热图"},HorizontalAlignment=HorizontalAlignment.Stretch};
        var images=new[]{proof.Current!.ToImage(),proof.Reference!.ToImage(),proof.Difference!.ToImage()};
        strip.SelectionChanged+=(_,_)=>{if(strip.SelectedIndex>=0)preview.Source=images[strip.SelectedIndex];};
        strip.SelectedIndex=2;
        panel.Children.Add(strip);panel.Children.Add(preview);
        Label("差异从黑到黄再到红。红色表示 ΔE76 ≥ 20，透明区域不计入统计。");
        Label($"ΔE76   中位 {d.Median:F1}   ·   P95 {d.P95:F1}      平均 ΔL* {metrics.MeanDeltaL:+0.0;-0.0;0.0}",16);
        Label($"参考减当前   R {bias.Red:+0.0;-0.0;0.0}   G {bias.Green:+0.0;-0.0;0.0}   B {bias.Blue:+0.0;-0.0;0.0}   / 255");
        Label($"暗部剪切    当前 {metrics.Current.ShadowClipPercent:F2}%    参考 {metrics.Reference.ShadowClipPercent:F2}%\n"+
            $"高光剪切    当前 {metrics.Current.HighlightClipPercent:F2}%    参考 {metrics.Reference.HighlightClipPercent:F2}%");
        if(guidance.MidtoneExposureEv is double ev)
            Label($"中间调曝光参考   {ev:+0.00;-0.00;0.00} EV"+(guidance.ExposureBounded?"（已限至 ±1 EV）":""));
        if(guidance.NeutralDeltaA is double a&&guidance.NeutralDeltaB is double b)
            Label($"近中性色偏移    Δa* {a:+0.0;-0.0;0.0}    Δb* {b:+0.0;-0.0;0.0}");
        if(fit!=null)Label($"可试用全局 RGB 曲线。预览中预留区域的色差中位数 {fit.Before:F1} → {fit.After:F1}。应用后可编辑或撤销。");
        Label("按 sRGB 预览、D65 白点统计。数字包含调色风格、采样和对齐误差，不代表相机绝对精度。");
        return panel;
    }

    async void AnalyzeReference60(object sender,RoutedEventArgs e)
    {
        if(!Proof60Button.IsEnabled||PhotoDeveloped is not {} display||source==null||referencePath==null)return;
        if(changed||busy||live||photoGradePending||photoGradeDirty||photoSaving)
        {Warn("请在当前调色精算完成后再对照");return;}
        var raw=source;
        var tiff=referencePath;
        var ct=refLoad.Token;
        long version=photoGradeVersion;
        bool Stale()=>closed||workspace!=Workbench.Photo||ct.IsCancellationRequested||raw!=source||tiff!=referencePath||
            version!=photoGradeVersion||!ReferenceEquals(display,PhotoDeveloped)||changed||busy||live||photoGradeDirty;
        Proof60Button.IsEnabled=false;
        Proof60Button.Content="正在对齐参考图…";
        Warn();
        try
        {
            var current=CleanPhoto60(display);
            var result=await Task.Run(()=>MeasureReference60(current,raw,tiff,ct),ct);
            if(Stale())return;
            if(result.Identity.Level==ColorProofPairLevel.SameSecond)
            {
                var confirm=new ContentDialog{XamlRoot=Root.XamlRoot,Title="核对参考来源",
                    Content=Path.GetFileName(raw)+"   ·   "+Path.GetFileName(tiff)+"\n"+result.Identity.Reason+
                        "。仅在确认参考 TIFF 由这张原片导出时继续。",
                    PrimaryButtonText="确认同源并对照",CloseButtonText="返回"};
                if(await confirm.ShowAsync()!=ContentDialogResult.Primary||Stale())return;
                result=await Task.Run(()=>MeasureReference60(current,raw,tiff,ct,true),ct);
                if(Stale())return;
            }
            if(!result.Identity.Verified&&result.Proof==null){Warn(result.Identity.Reason+"。仍可用分屏目视对照。");return;}
            if(result.Proof is not {Accepted:true} proof){Warn(result.Proof?.Message??"参考图对照失败");return;}
            ColorProof.CurveSuggestion? fit=null;
            if(!HasPhotoGrade&&!photoGradeItems[0].IsHidden)
                fit=await Task.Run(()=>ColorProof.FitCurves(proof,ct),ct);
            if(Stale())return;
            var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="色彩对照",
                Content=new ScrollViewer{MaxHeight=Math.Max(180,Root.ActualHeight-250),Content=ProofView60(result.Identity,proof,fit)},
                CloseButtonText="完成"};
            if(fit!=null)dialog.PrimaryButtonText="试用 RGB 曲线";
            if(await dialog.ShowAsync()==ContentDialogResult.Primary&&fit!=null&&!Stale()&&!HasPhotoGrade&&!photoSaving)
            {
                var recipe=CapturePhoto();
                recipe.Items[0]=recipe.Items[0] with{Point=fit.Point.Copy()};
                await ApplyPhoto(recipe);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!Stale())Warn(ex.Message);}
        finally
        {
            if(!closed){Proof60Button.IsEnabled=true;Proof60Button.Content="分析色差";}
        }
    }
}
