using Microsoft.UI.Xaml;
namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckRaw59(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        async Task Settle()
        {
            EndInteraction();
            for(int i=0;i<3000&&(busy||pending||refining);i++)await Task.Delay(20);
            await photoGradeTask;
            if(busy||pending||photoGradeDirty||changed)throw new IOException("白平衡显影未完成");
        }
        static (int changed,int brighter,int saturated) Delta(Frame a,Frame b)
        {
            if(a.Width!=b.Width||a.Height!=b.Height)throw new InvalidDataException("图片尺寸不一致");
            int different=0,lift=0,high=0;
            for(int i=0;i<a.Bgra.Length;i+=4)
            {
                int x=a.Bgra[i]+a.Bgra[i+1]+a.Bgra[i+2],y=b.Bgra[i]+b.Bgra[i+1]+b.Bgra[i+2];
                if(x!=y)different++;
                if(x<320&&y>x)lift++;
                if(x>=680&&y!=x)high++;
            }
            return(different,lift,high);
        }

        var automatic=new RawStyle("auto",Balance:"auto");
        check(RejectProfile(()=>(automatic with{Green=double.NaN}).Validate())&&
            RejectProfile(()=>(automatic with{Balance="manual",Temperature=0}).Validate())&&
            RejectProfile(()=>(automatic with{Shadows=101}).Validate())&&
            RejectProfile(()=>ValidateInput58(automatic,args[3])),"白平衡、暗部边界与 TIFF 拒绝异常设置");
        SetWorkspace(Workbench.Photo);
        await OpenAsync(args[1]);await Settle();
        var early=photoGradeSource!;
        var camera=engine?.Balance??throw new IOException("缺少原始色温");
        await ChangeRawPhoto(automatic);
        var gray=photoGradeSource!;
        var read=engine?.Balance??throw new IOException("自动白平衡没有返回色温");
        log.WriteLine($"拍摄 {camera.Kelvin:F2} K G {camera.Green:F6}，自动 {read.Kelvin:F2} K G {read.Green:F6}");
        check(MatchDisplay(early,gray)>0&&White.Visibility==Visibility.Collapsed&&
            CurrentRecipe.Color==automatic&&CurrentRecipe.Kelvin==0,"实拍自动白平衡有响应，关闭冲突色温");
        var locked=Temperature.Value;
        SetBasicNumber(Temperature,locked+400);
        check(!TempValue.IsHitTestVisible&&Temperature.Value==locked&&CapturePhoto().Basic.Kelvin==0,
            "数值编辑不会绕过 RAW 白平衡互斥");
        var manual=automatic with{Balance="manual",Temperature=(int)Math.Round(read.Kelvin),Green=read.Green};
        var panel=new RawPanel59(manual,read,true);
        check(panel.Apply(manual)==manual&&new RawPanel59(null,null,false).Apply(null)==null,"面板保留已存精度和旧配方默认值");
        await ChangeRawPhoto(manual);
        var result=engine!.Balance!;
        var gap=MatchDisplay(gray,photoGradeSource!);
        check(result.Kelvin==manual.Temperature&&Math.Abs(result.Green-manual.Green)<.00001&&gap<.2,
            $"自动读数手动回填  ·  RGB MAE {gap:F5}/255");
        var recovered=manual with{Highlights=true};
        var normal=photoGradeSource!;
        await ChangeRawPhoto(recovered);
        var difference=Delta(normal,photoGradeSource!);
        log.WriteLine($"高光恢复像素亮度改变 {difference.changed}，其中 RGB 总和 ≥680 有 {difference.saturated}");
        check(CurrentRecipe.Color==recovered&&CapturePhoto().Basic.Color==recovered&&
            recovered.Fingerprint!=manual.Fingerprint,"高光恢复开关与原始配方隔离");
        check(ReplayEdit(false),"撤销 RAW 高光");
        await Settle();
        check(CurrentRecipe.Color==manual&&MatchDisplay(normal,photoGradeSource!)==0&&ReplayEdit(true),"撤销重现原始像素，可重做");
        await Settle();
        check(CurrentRecipe.Color==recovered,"恢复高光选项");
        await OpenAsync(args[2]);await Settle();
        var dark=photoGradeSource!;
        var lift=new RawStyle("auto",Shadows:72);
        await ChangeRawPhoto(lift);
        var lifted=Delta(dark,photoGradeSource!);
        check(lifted.brighter>0&&lifted.saturated==0,$"星空提升暗部 {lifted.brighter} 像素，亮部变化 {lifted.saturated} 像素");
        await Snapshot("raw59.png");
        ReleaseEngine(true);
        string folder=Path.GetDirectoryName(args[1])!;
        var files=Enumerable.Range(9812,3).Select(n=>Path.Combine(folder,$"DSC_{n}.NEF")).ToArray();
        await CheckSequenceColor(files,automatic with{Highlights=true,Shadows=42},App.Results,ct,log,check);
    }
}
