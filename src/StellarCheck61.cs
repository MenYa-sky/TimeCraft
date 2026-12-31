using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

internal sealed partial class Develop
{
    internal async Task ProbeStellar(MasterRender job,MasterRender legacy,MasterRender stellar,BatchPlan plan,
        Action<int,MasterImage,MasterImage,MasterImage> compare,Action<string> report,CancellationToken ct)
    {
        await StackMaster(job,plan,(index,input)=>{
            MasterImage Render(MasterRender j)=>FromMap(j,index,plan.Width,plan.Height,ct);
            compare(index,input,Render(legacy),Render(stellar));
        },report,ct);
    }
}

public sealed partial class MainWindow
{
    async Task CheckStellar61(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        int center=1;
        var e=new RoutedEventArgs();
        await CheckReferenceAlpha61(check,ct);
        SetWorkspace(Workbench.Photo);
        await OpenAsync(args[3]);await photoGradeTask;
        var old=CapturePhoto();
        PhotoScopeClick(PhotoSky,e);SetPhotoStellar(true);
        var idle=CapturePhoto();
        check(idle.Items[1].Stellar&&idle.Version==PhotoRecipe.StellarVersion&&
            !idle.Items[0].Stellar&&!idle.Items[2].Stellar&&!HasPhotoGrade&&HasPhotoEdits,"单张天空选择模式不改变像素");
        SetPhotoTone(20,.55f);SetPhotoTone(21,.70f);SetPhotoTone(19,.15f);
        await photoGradeTask;
        var tuned=CapturePhoto();
        var storage=Path.Combine(App.Results,Guid.NewGuid().ToString("N")+".tcphoto");
        tuned.Save(storage);
        var packed=GradeRender.PackPhoto(PhotoRecipe.Read(storage).Items);
        check(Math.Abs(packed[78+76]-2.55f)<1e-5&&packed[76]==0&&packed[156+76]==0&&
            RejectProfile(()=>(tuned with{Version=3}).Validate()),"配方 v9 保留模式，编码只标识选中层，拒绝版本错配");
        SetPhotoStellar(false);await photoGradeTask;
        check(!PhotoItem.Stellar&&ReplayEdit(false)&&PhotoItem.Stellar,"模式可独立撤销");
        await photoGradeTask;
        await ApplyPhoto(old);
        check(!HasPhotoEdits&&CapturePhoto().Version==old.Version,"旧配方恢复原算法");
        ReleaseEngine(true);

        SetWorkspace(Workbench.Time);
        await OpenTime(args[1],center);await timeStripTask;await timeSeekTask;
        check(clip?.Origin!=null&&clip.Scale==4&&timeLoaded==center,"打开门涯弱线堆栈");
        var current=clip!;
        GradeTabClick(GradeColor,e);GradeParent.SelectedIndex=1;
        timeGradeEditor.SelectTone(20);await timeSeekTask;
        keys=TimeKeys.Create(current.Id);SetTimeStellar(true);await timeSeekTask;
        check(ActiveGrade is {Stellar:true,Keys.Count:0,Tones:null}&&GradeFrames.Count==0&&
            GradeRender.Pack(keys,center)[76]==2,"延时天空独立设置，不写入虚假关键帧");
        var star=ActiveGrade!.SetTone(20,0,.45f).SetTone(20,2,.65f).SetTone(21,0,.70f)
            .SetTone(19,0,.15f).SetTone(18,0,.06f);
        var neutral=TimeKeys.Create(current.Id);
        var legacy=neutral.WithGrades([star with{Stellar=false}]);
        var treatment=neutral.WithGrades([star]);
        var data=JsonSerializer.SerializeToUtf8Bytes(treatment.ForStorage());
        var stored=JsonSerializer.Deserialize<TimeKeys>(data)!;
        var recipe=TimeKeys.ValidateStored(stored,current,ct);
        check(stored.Version==TimeKeys.StellarVersion&&recipe.Grades![0].Stellar&&recipe.Version==8&&
            Math.Abs(GradeRender.Pack(recipe,1)[76]-2.55f)<1e-5&&legacy.ForStorage().Version==8&&
            RejectProfile(()=>TimeKeys.ValidateStored(stored with{Version=8,InnerVersion=null},current,ct)),
            "延时存储、重开和两键插值，旧版写出保持原样");
        var mask=GradeTrack.Create(1,2,0,GradePoint.Neutral,0).SetTone(20,0,.8f) with{Stellar=true};
        var composite=recipe.WithGrades([star,mask,mask.Duplicate("副本") with{Hidden=true}]);
        var mixed=TimeKeys.ValidateStored(composite.ForStorage(),current);
        var combined=GradeRender.Pack(mixed,center);
        check(combined[78+76]>2.7&&combined[156+76]==0&&mixed.Grades![2].Stellar,"局部蒙版可复制，隐藏时不影响画面");
        keys=recipe;TimeEdited();await timeSeekTask;
        await Snapshot("stellar61.png");
        var proxy=current.Apply(await current.Read(center,1280,ct),recipe,center);
        if(args.Length<5)return;
        string dest=Directory.CreateDirectory(args[4]).FullName;
        await Task.Run(async()=>{
            var plan=current.Origin!.Bind(current,args[2],ct);
            var job=new MasterRender(current,neutral,center,center+1);
            using var worker=new Develop(plan.Inputs[plan.Radius].Path,plan.Color);
            Frame? oldPair=null;Frame? newPair=null;
            await worker.ProbeStellar(job,job with{Keys=legacy},job with{Keys=recipe},plan,(i,original,before,after)=>{
                check(i==center&&original.Width==current.Width&&original.Height==current.Height,
                    $"门涯中心帧 {Path.GetFileName(plan.Inputs[plan.Radius+i].Path)}  {original.Width}×{original.Height}");
                // The stack JPEG uses area resampling. A landscape RAW
                // proxy instead samples a sensor grid with a fixed stride.
                var reduced=Rebin(after,proxy);
                var stats=Measure57(proxy,reduced,current.PreviewRidge(proxy.Width,proxy.Height));
                log.WriteLine($"天地分区 RGB MAE {stats.Sky:F4} / {stats.Ground:F4}，边界 {stats.Edge:F4}，EV {stats.Ev:F5}");
                log.WriteLine("实际天空点状信号 · 代理与回算缩小");
                CompareStellarPeaks(proxy,reduced,log,check);
                double error=MatchDisplay(proxy,reduced);
                check(error<5,$"星空降噪代理与回算缩小 RGB MAE {error:F4}/255");
                oldPair=StarPair(original,before);
                newPair=StarPair(original,after);
                log.WriteLine("原算法与基准");
                MeasureStars(original,before,current.Origin.Boundary,log,(ok,label)=>log.WriteLine("对照 "+ok+" · "+label));
                log.WriteLine("星空保护与基准");
                MeasureStars(original,after,current.Origin.Boundary,log,check);
            },log.WriteLine,ct);
            plan.Validate(ct);
            async Task Save(Frame pair,string label)
            {
                using var output=new FileStream(Path.Combine(dest,label+".png"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                await output.WriteAsync(await Landscape.Pack(pair,false),ct);
            }
            await Save(oldPair!,"原图与常规降噪");
            await Save(newPair!,"原图与星空保护");
        });
    }
}
