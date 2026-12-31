using Microsoft.UI.Xaml;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckDetail22(string[] args,StreamWriter log,Action<bool,string> check)
    {
        if(args.Length!=12)throw new ArgumentException("请提供堆栈任务、v7 配方、输出目录、起始帧号及 7 张风光 NEF");
        int start=int.Parse(args[4])-1,mid=start+60,end=start+120;
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Time);
        await OpenTime(args[1],start);await timeStripTask;
        check(clip?.Origin!=null&&clip.Count>end&&timeLoaded==start,"open prior sequence "+TimeNotice.Text);
        var current=clip!;
        var prior=TimeKeys.Read(args[2],current);
        check(prior.Version==7&&GradeRender.Pack(prior,start).Length==prior.Grades!.Length*72,"v7 stride");
        keys=prior.Snapshot();
        GradeTabClick(GradeColor,e);GradeParent.SelectedIndex=1;
        timeGradeEditor.SelectTone(16);await timeSeekTask;await Task.Delay(120);
        var skyBefore=ActiveGrade!;
        var legacy=current.Apply(timeBase!,prior,start);
        GradeKeyClick(GradeKey,e);await timeSeekTask;
        check(keys.Version==8&&GradeRender.Pack(keys,start).Length==keys.Grades!.Length*78&&
            legacy.Bgra.SequenceEqual(current.Apply(timeBase!,keys,start).Bgra),"neutral v8 matches v7 exactly");
        GradeKeyClick(GradeKey,e);
        check(keys.Version==7&&GradeFrames.Count==0,"remove last new key downgrades to v7");
        void Slide(int channel,double value)
        {
            timeGradeEditor.SelectTone(channel);
            ToneSlider(timeGradeEditor,ToneCurves.Labels[channel]).Value=value;
        }
        Slide(16,-.22);SeekTime(end);Slide(16,.08);
        SeekTime(mid);Slide(17,.06);
        check(ToneIndex==17&&GradeFrames.SequenceEqual(new[]{mid})&&ActiveGrade!.Frames(16).Count==2&&
            Math.Abs(ActiveGrade.ToneAt(16,mid,true)+.07)<.0001,"temperature and tint interpolate separately");
        await timeSeekTask;await Snapshot("balance.png");
        Slide(18,.09);Slide(19,.08);
        SeekTime(start);Slide(20,.35);SeekTime(end);Slide(20,.58);SeekTime(mid);Slide(21,.65);
        var sky=ActiveGrade!;
        check(sky.Tones!.Count==22&&sky.Keys.Count==0&&skyBefore.Tones!.All(p=>sky.Tones[p.Key].SequenceEqual(p.Value)),
            "all 22 lanes coexist without adding grouped keys");
        timeGradeEditor.SelectTone(20);
        GradeJump(GradePrev,e);check(frameIndex==start,"jump to previous luma noise key");
        GradeJump(GradeNext,e);check(frameIndex==end,"jump to next luma noise key");
        SeekTime(mid);GradeKeyClick(GradeKey,e);
        check(GradeFrames.Count==3&&Math.Abs(ActiveGrade!.ToneAt(20,mid,true)-.465)<.0001,"insert evaluated luma noise key");
        GradeKeyClick(GradeKey,e);
        await timeSeekTask;await Snapshot("detail.png");
        GradeParent.SelectedIndex=2;Slide(16,.10);Slide(20,.42);Slide(21,.54);
        GradeParent.SelectedIndex=0;Slide(17,.02);
        GradeTabClick(GradeLocal,e);GradeParent.SelectedIndex=1;
        var mask=LocalGrade!;
        var geometry=JsonSerializer.Serialize(mask.Keys);
        SeekTime(start);Slide(18,-.03);Slide(20,.08);
        SeekTime(end);Slide(18,.12);Slide(20,.20);
        SeekTime(mid);Slide(16,-.06);Slide(17,.03);Slide(19,.07);Slide(21,.27);
        check(LocalGrade!.Id==mask.Id&&JsonSerializer.Serialize(LocalGrade.Keys)==geometry&&
            LocalGrade.Frames(18).Count==2&&LocalGrade.Frames(20).Count==2,"local detail and WB preserve mask geometry");
        GradeList.SelectedIndex=1;
        check(GradeFrames.Count==0&&ToneSlider(timeGradeEditor,"颜色降噪").Value==0,"second sky mask starts neutral");
        Slide(21,.09);GradeList.SelectedIndex=0;
        check(LocalGrade!.Id==mask.Id&&Math.Abs(ToneSlider(timeGradeEditor,"颜色降噪").Value-.27)<.0001,
            "selected mask restores its own slider");
        var snapshot=keys.Snapshot();
        var saved=JsonSerializer.Serialize(snapshot);
        GradeTabClick(GradeColor,e);
        foreach(int f in new[]{end,start,mid-1,mid+1,mid}){SeekTime(f);await timeSeekTask;}
        check(JsonSerializer.Serialize(keys)==saved&&GradeFrames.Count==1&&ActiveGrade!.Id==sky.Id&&
            snapshot.WithLight(prior.Light!).Version==8,"switching layers, random seeks, deflicker and UI readback");
        bool Reject(TimeKeys bad)
        {
            try{TimeKeys.Validate(bad,current);return false;}catch(InvalidDataException){return true;}
        }
        TimeKeys Bad(int id,float v)=>snapshot.WithGrades([sky with{Tones=new(){{id,new(){{mid,v}}}}}]);
        check(Reject(snapshot with{Version=7})&&Reject(prior with{Version=8})&&Reject(Bad(22,0))&&
            Reject(Bad(16,1.1f))&&Reject(Bad(17,float.NaN))&&Reject(Bad(18,-1.1f))&&
            Reject(Bad(19,-.1f))&&Reject(Bad(20,-.01f))&&Reject(Bad(21,1.01f)),"reject bad versions, indices and values");
        var frozen=await current.Read(mid,360,CancellationToken.None);
        await Task.Run(()=>{
            var track=GradeTrack.Create(1,2,0,GradePoint.Neutral with{RadiusX=2,RadiusY=2},0);
            float[] last={-.23f,.12f,.14f,.18f,.60f,.70f};
            for(int k=0;k<6;k++)track=track.SetTone(16+k,start,0).SetTone(16+k,end,last[k]);
            var recipe=TimeKeys.Create(current.Id).WithGrades([track]);
            var ridge=current.PreviewRidge(frozen.Width,frozen.Height);
            var previous=frozen.Bgra;
            int changed=0,leaks=0,peak=0;
            for(int f=start;f<=end;f++)
            {
                var pixels=current.Apply(frozen,recipe,f).Bgra;
                for(int i=0;i<pixels.Length/4;i++)
                {
                    int k=i*4;
                    if(!pixels.AsSpan(k,3).SequenceEqual(frozen.Bgra.AsSpan(k,3)))
                    {
                        if(i/frozen.Width+.5>=ridge[i%frozen.Width])leaks++;
                        else changed++;
                    }
                    for(int c=k;c<k+3;c++)peak=Math.Max(peak,Math.Abs(previous[c]-pixels[c]));
                }
                previous=pixels;
            }
            check(changed>100&&leaks==0&&peak<=5,$"121 fixed frames, sky changes={changed}, ground leaks={leaks}, peak step={peak}/255");
        });
        await CheckGradedOutputs(args,log,check,current,snapshot,start,8);
    }
}
