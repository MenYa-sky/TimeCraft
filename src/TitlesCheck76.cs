using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckTitles76(string[] args,StreamWriter log,Action<bool,string> check)
    {
        EditPixels.CheckTitleOverlap(check);
        var ct=CancellationToken.None;
        var old=await EditProject.Load(args[1],_=>{},ct);
        var music=await EditProject.Load(args[2],_=>{},ct);
        check(!old.Options.Custom&&!old.HasCards&&music.Music[0].Marks?.Added.Length==1&&old.Overlays.Length==2,
            "v4 画中画与 v5 节拍存档保留原样");
        var source=old.Sources[0];
        var shot=new EditCut(source,0,5,Motion:new(25,false,1,1.06,.5,.5,.50,.47));
        var film76=new EditProject([source],[shot],new(false,true,18,2));
        var style=new CaptionStyle(0,true,0xffda8c,3,0,2);
        var intro=new FilmCard("晨 光",7,43,196,style);
        var outro=new FilmCard("黄浦江  ·  上海",6,100,136,style with{Rgb=0xbcecff,Outline=0,Fade=1});
        var text=new Subtitle(6,15,"窗外天将明\nSHANGHAI",96,0,new(0,false,0xa6e2ff,0,62,1));
        var folder=args.Length>=4?Directory.CreateDirectory(args[3]).FullName:App.Results;
        var pulse=Path.Combine(folder,"节拍样音-"+Guid.NewGuid().ToString("N")[..8]+".wav");
        AudioCheck.WriteWave(pulse,30,10,6);
        var f=new FileInfo(pulse);
        film.Reset(film76);film.SetCard(true,intro);film.SetCard(false,outro);film.SetCaptions([text]);
        film.SetMusic([new(pulse,f.Length,f.LastWriteTimeUtc.Ticks,1,2,24,.65,false,[],new([6],[]))]);
        film.Seek(4);SetWorkspace(Workbench.Edit);ShowStudio(2);
        await editSeekTask;await editThumbTask;await audioLoad;
        var edited=film.Project;
        check(film.Total==20&&edited.CardLengths(film.Total)==(7,6)&&edited.CardAt(6,20)?.Title.Text==intro.Text&&
            edited.CardAt(7,20)==null&&edited.CardAt(14,20)?.Title.Text==outro.Text&&edited.CardAt(20,20)==null,
            "首尾标题锚定、边界不多出一帧");
        film.Retime(new(100));
        check(film.Total==5&&film.Project.CardLengths(5)==(3,2)&&film.Project.Closing!.Length==6&&
            film.Project.CardAt(3,5)?.Title.Text==outro.Text&&film.Project.CardAt(0,1)?.Title.Text==intro.Text,
            "缩短成片时按比例收拢片头片尾，时长仍保留");
        film.History(true);
        check(ReferenceEquals(film.Project,edited)&&film.Total==20,"撤销改速恢复片头片尾原时长");
        film.SetCard(false,null);film.History(true);check(film.Project.Closing==outro,"移除片尾及撤销");
        film.Change("remove");RefreshEdit();
        check(film.Total==0&&ClosingButton.IsEnabled&&OpeningButton.IsEnabled,"零帧时已有片头片尾仍可单独移除");
        film.History(true);RefreshEdit();
        await editSeekTask;await editThumbTask;await audioLoad;
        SelectTitle(0);
        check(captionDraft==text.Look&&StyleButton.Content.ToString()!.Contains("A6E2FF"),"字幕面板载回字体、颜色与背景");
        var raw=await editProxy.Read(source,1,ct);
        var dialog=TitleDialog("opening",raw,text,intro,out var read,out var readCard);
        var show=dialog.ShowAsync();await Task.Delay(505);Root.UpdateLayout();
        try
        {
            check(read()==style&&readCard()==intro,"标题卡样式窗口无修改回读");
            await Snapshot("opening76.png",(FrameworkElement)dialog.Content);
        }
        finally{dialog.Hide();await show;}
        var custom=VideoPreset.Save("星空-"+Guid.NewGuid().ToString("N")[..8],edited.Options);
        var list=VideoPreset.Read(out int bad);
        check(bad==0&&list.Length>=6&&list.Single(p=>p.Id==custom.Id).Settings==edited.Options&&
            list.Select(p=>p.Settings.Hevc).Distinct().Count()==2,"五个内置预设与自定义 4K 输出选项复用");
        bool Reject(Action apply){try{apply();return false;}catch(Exception ex)when(ex is InvalidDataException or IOException){return true;}}
        check(Reject(()=>VideoPreset.Save(custom.Name,edited.Options))&&Reject(()=>film.SetOptions(new(true,true,3,0)))&&
            Reject(()=>film.SetCard(true,intro with{Style=style with{Rgb=-1}}))&&Reject(()=>film.SetCaptions([text with{Style=style with{Face=20}}])),
            "拒绝重名预设、错误编码参数、非法颜色与未知字体");
        var quality=FilmPresetDialog(edited.Options,out var value);
        var open=quality.ShowAsync();await Task.Delay(400);Root.UpdateLayout();
        try{check(value()==edited.Options,"输出预设界面回读");await Snapshot("preset76.png",(FrameworkElement)quality.Content);}
        finally{quality.Hide();await open;}
        var saved=edited.Save(folder,ct);
        log.WriteLine(saved);
        var restored=await EditProject.Load(saved,_=>{},ct);
        var bytes=restored.Pack(ct);
        using var doc=JsonDocument.Parse(bytes);
        check(doc.RootElement.GetProperty("Version").GetInt32()==6&&restored.Options==film76.Options&&restored.Opening==intro&&
            restored.Closing==outro&&restored.Captions.Single()==text&&restored.Music[0].Marks!.Added.Single()==6,
            "v6 保存实际选项、全部文字样式与手工拍点");
        var wrong=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\"Version\":6,","\"Version\":5,"));
        bool refused=false;
        try{await EditProject.Unpack(wrong,s=>s,_=>{},ct);}catch(InvalidDataException){refused=true;}
        check(refused,"拒绝将有片头的工程回写为旧格式");
        film.Reset(restored);film.Seek(10);RefreshEdit();ShowStudio(2);SelectTitle(0);
        await editSeekTask;await editThumbTask;await audioLoad;
        await Snapshot("titles76.png");
        var plain=restored with{Captions=[],Opening=null,Closing=null};
        async Task<Frame> View(EditProject p,int t)=>await EditComposition.Read(editProxy,p,0,t,t,ct,20);
        var frame0=await View(restored,0);
        var raw0=await View(plain,0);
        var expected=EditPixels.Preview(raw0,null,BlendKind.Cut,1,null,true,video:true);
        FilmTransfer.ToScreen(expected.Bgra);
        check(expected.Bgra.SequenceEqual(frame0.Bgra),"首帧淡入起始完全透明");
        SeekEdit(16);await editSeekTask;await Snapshot("closing76.png");
        var end=editFrame!;
        int coloured=0,black=0;
        for(int i=0;i<end.Bgra.Length;i+=4)
        {
            if(end.Bgra[i]>end.Bgra[i+2]+25)coloured++;
            if(end.Bgra[i]+end.Bgra[i+1]+end.Bgra[i+2]==0)black++;
        }
        check(coloured>300&&black>1280*720*.92,$"黑底片尾浅蓝字 {coloured} 像素，纯黑背景 {black} 像素");
        foreach(bool hevc in new[]{false,true})CheckTitleColor(hevc,text,check);
        if(args.Length<4)return;
        var movie=await Task.Run(()=>VideoExport.ExportTimeline(restored,folder,s=>{if(s.Contains("转换与编码"))log.WriteLine(s);},ct));
        await InspectVideo(movie,film.Total,restored.Options,log,check);
        await CompareFilm(movie,restored,log,check,ct);
        var pcm=await MixRead(MixTool("-i",movie,"-map","0:a:0","-ar","48000","-f","f32le","pipe:1"),ct);
        check(pcm.Length>=32000*8&&pcm.Length<(32000+1024)*8&&pcm.Any(b=>b!=0),"4K H.264 成片含立体声 AAC，时长匹配");
    }
    static void CheckTitleColor(bool hevc,Subtitle text,Action<bool,string> check)
    {
        var settings=new VideoSettings(hevc,true);
        byte[] plane=new byte[settings.FrameBytes];
        const int pixels=3840*2160;
        if(hevc)
        {
            var data=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,ushort>(plane);
            data[..pixels].Fill(64);data[pixels..].Fill(512);
        }
        else{plane.AsSpan(0,pixels).Fill(16);plane.AsSpan(pixels).Fill(128);}
        var baseline=plane.ToArray();
        EditPixels.Output(plane,null,BlendKind.Cut,1,text,settings,default,text.Start);
        check(plane.SequenceEqual(baseline),$"{settings.Depth} 位渐变首帧完全透明");
        EditPixels.Output(plane,null,BlendKind.Cut,1,text,settings,default,text.Start+1);
        int center=hevc?512:128;
        int At(int i)=>hevc?BitConverter.ToUInt16(plane,i*2):plane[i];
        int blue=0;
        for(int i=0;i<pixels/4;i++)
            if(At(pixels+i)>center+6&&At(pixels*5/4+i)<center-6)blue++;
        check(blue>1000,$"{settings.Depth} 位有色文字的 4:2:0 色度方向和覆盖 {blue}");
    }
}

internal static partial class EditPixels
{
    internal static void CheckTitleOverlap(Action<bool,string> check)
    {
        var lower=new Coverage([255,255,255,255,0,0,0,0],0,0,2,2){Color=0xffff00};
        var upper=new Coverage([0,0,0,0,255,255,255,255],0,0,2,2){Color=0x0000ff};
        void Inspect<T>(int scale) where T:unmanaged,System.Numerics.IBinaryInteger<T>
        {
            var buffer=new T[LumaSamples+2*ChromaSamples];
            OverlayBoth<T>(buffer,lower,upper,scale,default);
            check(int.CreateChecked(buffer[LumaSamples])==128*scale&&int.CreateChecked(buffer[LumaSamples+ChromaSamples])==128*scale&&
                int.CreateChecked(buffer[0])>int.CreateChecked(buffer[Width]),$"双色叠字共用同一色度块，{(scale==4?10:8)} 位蓝黄各半为中性");
        }
        Inspect<byte>(1);Inspect<ushort>(4);
    }
}
