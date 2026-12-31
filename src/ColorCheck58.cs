using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static bool RejectProfile(Action action)
    {
        try{action();return false;}catch(Exception ex)when(ex is IOException or InvalidDataException){return true;}
    }

    static void CheckRgbSpaces(Action<bool,string> check)
    {
        var srgb=PhotoSpace.Profile(0);
        foreach(int index in new[]{1,2})
        {
            byte[] target=PhotoSpace.Profile(index);
            check(target.Length>128&&!srgb.SequenceEqual(target)&&target.AsSpan(36,4).SequenceEqual("acsp"u8),
                PhotoSpace.Names[index]+" 独立 RGB 配置");
            ushort[] pixels=[14000,23000,44000,65535,44000,20000,12000,12955,6800,5500,3000,900];
            byte[] data=MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
            PhotoSpace.ConvertRgba(data,srgb,target);
            bool changed=!data.AsSpan().SequenceEqual(MemoryMarshal.AsBytes(pixels.AsSpan()));
            PhotoSpace.ConvertRgba(data,target,srgb);
            ushort[] result=MemoryMarshal.Cast<byte,ushort>(data).ToArray();
            check(changed&&pixels.Select((p,i)=>Math.Abs(p-result[i])<((i%4==3)?1:18)).All(x=>x),
                $"16 位色彩转换可逆性与透明度  ·  最大码差 {pixels.Select((p,i)=>Math.Abs(p-result[i])).Max()}");
        }
    }

    async Task CheckColor58(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var files=Enumerable.Range(9812,3).Select(n=>Path.Combine(Path.GetDirectoryName(args[1])!,$"DSC_{n}.NEF")).ToArray();
        string root=Directory.CreateDirectory(Path.Combine(App.Results,"色彩-"+Guid.NewGuid().ToString("N"))).FullName;
        var dcp=RawStyle.Import(args[3]);
        var icc=RawStyle.Import(Path.Combine(AppContext.BaseDirectory,"engine","iccprofiles","output","RTv4_sRGB.icc"));
        check(RawStyle.Library().Contains(dcp)&&RawStyle.Library().Contains(icc)&&RawStyle.Import(args[3])==dcp,
            "按内容去重，重新读取本机色彩库");
        check(RejectProfile(()=>new RawStyle("icc",new string('A',64),@"..\x.icc").Validate())&&
            RejectProfile(()=>(dcp with{Look=true}).Validate(true))&&RejectProfile(()=>new RawStyle("matrix","AA").Validate())&&
            RejectProfile(()=>ValidateInput58(dcp,args[2]))&&RejectProfile(()=>{using var bad=(dcp with{Digest=new string('B',64)}).Hold();}),
            "拒绝越界名称、错误格式、不兼容和缺失配置");
        CheckRgbSpaces(check);
        static string Hash(Frame f)=>Convert.ToHexString(SHA256.HashData(f.Bgra));
        SetWorkspace(Workbench.Photo);
        await OpenAsync(args[1]);await photoGradeTask;
        var initial=CapturePhoto();
        var plain=Hash(photoGradeSource!);
        string identity=photoIdentity;
        await ChangeRawPhoto(dcp);
        var photo=CapturePhoto();
        string adjusted=Hash(photoGradeSource!);
        double mae=MatchDisplay(photoGradeSource!,await Base58(args[1],null,ct));
        check(!changed&&photo.Basic.Color==dcp&&photo.Version==PhotoRecipe.ColorVersion&&
            plain!=adjusted&&photoIdentity==identity&&mae>0,"指定 DCP 与自动显影有区别，天地分界基准不变");
        log.WriteLine($"技术校准示例 {dcp.Name} 与自动输入 RGB MAE {mae:F4}/255，仅核验管线响应");
        string recipe=Path.Combine(root,"相机配方.tcphoto");
        photo.Save(recipe);
        check(PhotoRecipe.Read(recipe).Basic==photo.Basic&&!File.ReadAllText(recipe).Contains("CameraProfiles"),"重开配方不依赖来源路径");
        await Snapshot("color58.png");
        await ApplyPhoto(initial);await photoGradeTask;
        check(plain==Hash(photoGradeSource!)&&CurrentRecipe.Color==null,"回到自动显影逐像素一致");
        await ApplyPhoto(PhotoRecipe.Read(recipe));
        check(adjusted==Hash(photoGradeSource!)&&identity==photoIdentity,"复制配置后颜色复现，保留中性引导");
        await ChangeRawPhoto(dcp with{Look=true});
        log.WriteLine("含风格表与技术转换相同 "+(Hash(photoGradeSource!)==adjusted));
        check(CapturePhoto().Basic.Color?.Look==true,"单张 DCP 风格许可独立保存");
        await OpenAsync(args[2]);await photoGradeTask;
        await ChangeRawPhoto(new("embedded"));
        var embedded=photoGradeSource!;
        await ChangeRawPhoto(icc);
        var diff=MatchDisplay(embedded,photoGradeSource!);
        check(CapturePhoto().Basic.Color==icc&&diff<2,"真实 Lightroom sRGB TIFF 嵌入与显式 ICC 显影  ·  MAE "+diff.ToString("F3"));
        ReleaseEngine(true);
        await CheckSequenceColor(files,dcp,root,ct,log,check);
        var inputs=StackInput.Window(args[4],1);
        var guide=await PrepareGuide(inputs[1],ct);
        var plan=new BatchPlan(inputs,new(1,1,24,guide.Result.Ridge!,false),
            guide.Preview.PixelWidth,guide.Preview.PixelHeight,4,Color:dcp);
        var movie=await RenderGuardPlan(plan,Path.Combine(root,"线性堆栈"),ct);
        var recorded=BatchJournal.Read(movie.Folder);
        check(recorded.Version==11&&plan.Matches(recorded.Plan)&&!plan.Matches(recorded.Plan with{Color=null})&&
            movie.Origin!.Bind(movie,Path.GetDirectoryName(args[4])!,ct).Color==dcp,"星空计划重开、断点隔离与原片绑定");
        log.WriteLine("验收目录 "+root);
    }

    static async Task<Frame> Base58(string file,RawStyle? style,CancellationToken ct)
    {
        await using var worker=new Develop(file,style);
        return (await worker.RunAsync(new(0,0,0,style),2560,false,ct)).Image;
    }

    static async Task CheckSequenceColor(string[] files,RawStyle style,string root,CancellationToken ct,
        StreamWriter log,Action<bool,string> check)
    {
        IProgress<int> progress=new Progress<int>();
        var (origin,_)=await Landscape.Import(files,progress,ct);
        var (current,light)=await Landscape.Import(files,progress,ct,color:style);
        var (warm,_)=await Landscape.Import(files,progress,ct,color:style);
        check(origin.Id!=current.Id&&origin.Source!.ContentId!=current.Source!.ContentId&&
            origin.Source.CacheKey(1)!=current.Source.CacheKey(1)&&warm.Source!.Hits==files.Length&&
            current.Source.Color==style&&warm.Id==current.Id,"不同颜色不共享代理，同配置全部命中");
        var recipe=TimeKeys.Create(current.Id).WithLight(light) with{Version=3,Mask=current.Source!.AutoMask,ContentId=current.Source.ContentId};
        var source=new EditSource(current,recipe,null);
        var project=new EditProject([source],[new(source,0,current.Count)],new(true,false));
        var packed=project.Pack(ct);
        var reopened=await EditProject.Unpack(packed,p=>p,_=>{},ct);
        var clip=reopened.Sources[0].Clip;
        check(clip.Source!.Color==style&&clip.Id==current.Id&&clip.Source.Hits==current.Count,
            "工程重开按保存的相机配置复用线性代理");
        var f=await clip.Read(1,1280,ct);
        var proxy=clip.Apply(f,recipe,1);
        var replay=await Task.Run(()=>new MasterRender(clip,recipe,1,2).RenderProof(null,null,_=>{},ct));
        var score=MatchDisplay(proxy,Rebin(replay.Current,proxy,true));
        log.WriteLine($"线性代理与原片回算 RGB MAE {score:F4}/255");
        check(score<5,"使用指定配置从 RAW 回算，与同配方代理对照");
    }
}
