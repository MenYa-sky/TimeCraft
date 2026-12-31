using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Exercise the actual slider event and programmatic readback separately.
    static Slider ToneSlider(GradeInspector editor,string name)
    {
        Slider? Find(DependencyObject node)
        {
            if(node is Slider s&&AutomationProperties.GetName(s)==name)return s;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
                if(Find(VisualTreeHelper.GetChild(node,i)) is {} slider)return slider;
            return null;
        }
        return Find(editor)??throw new IOException("缺少调色滑杆 "+name);
    }

    async Task CheckTone21(string[] args,StreamWriter log,Action<bool,string> check)
    {
        if(args.Length!=12)throw new ArgumentException("请提供堆栈任务、v6 配方、输出目录、起始帧号及 7 张风光 NEF");
        var ct=CancellationToken.None;
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Time);
        int start=int.Parse(args[4])-1,end=start+120,mid=start+60;
        await OpenTime(args[1],start);await timeStripTask;
        check(clip?.Origin!=null&&clip.Count>end&&timeLoaded==start,"open prior stacked sequence "+TimeNotice.Text);
        var current=clip!;
        var legacy=TimeKeys.Read(args[2],current);
        check(legacy.Version==6&&legacy.Grades!.Any(t=>t.Kind==2&&t.Parent==1),"read existing v6 mask tracks");
        keys=legacy.Snapshot();
        GradeTabClick(GradeColor,e);GradeParent.SelectedIndex=1;
        timeGradeEditor.SelectTone(0);
        await timeSeekTask;await Task.Delay(150);
        var oldPixels=current.Apply(timeBase!,legacy,start).Bgra;
        GradeKeyClick(GradeKey,e);await timeSeekTask;
        check(keys.Version==7&&ActiveGrade!.Keys.Count==0&&GradeFrames.SequenceEqual(new[]{start})&&
            oldPixels.SequenceEqual(current.Apply(timeBase!,keys,start).Bgra),"zero parameter preserves v6 output and adds no legacy keys");
        GradeKeyClick(GradeKey,e);
        check(keys.Version==6&&ActiveGrade==null,"removing the only tone returns to v6");
        ToneSlider(timeGradeEditor,"高光").Value=-.42;
        SeekTime(end);ToneSlider(timeGradeEditor,"高光").Value=-.18;
        SeekTime(mid);
        var before=ActiveGrade!.ToneAt(0,mid,true);
        ToneSlider(timeGradeEditor,"阴影").Value=.08;
        check(ToneIndex==1&&GradeFrames.SequenceEqual(new[]{mid})&&Math.Abs(before+.30f)<.0001f&&
            ActiveGrade!.Frames(0).Count==2&&ActiveGrade.ToneAt(0,mid,true)==before,
            "editing shadows selects only that lane and does not split highlights");
        timeGradeEditor.SelectTone(0);
        GradeJump(GradePrev,e);check(frameIndex==start,"previous highlight key");
        GradeJump(GradeNext,e);check(frameIndex==end,"next highlight key");
        SeekTime(mid);GradeKeyClick(GradeKey,e);
        check(GradeFrames.Count==3&&Math.Abs(ActiveGrade!.ToneAt(0,mid,true)-before)<.0001,"insert evaluated highlight value");
        GradeKeyClick(GradeKey,e);
        void Set(int channel,float value)
        {
            timeGradeEditor.SelectTone(channel);
            GradeToneChange(channel,value);
        }
        Set(2,.08f);Set(3,-.025f);Set(4,.22f);Set(5,.12f);Set(6,.06f);
        Set(7,218);Set(8,.025f);Set(9,.015f);
        Set(10,206);Set(11,.045f);Set(12,.015f);
        Set(13,41);Set(14,.06f);Set(15,.01f);
        var sky=ActiveGrade!;
        check(sky.Tones?.Count==16&&sky.Keys.Count==0&&sky.Tones[1].Count==1,"16 independent parameter lanes, no geometry or curve keys");
        timeGradeEditor.SelectTone(5);
        await timeSeekTask;
        await Snapshot("tone-sky.png");
        timeGradeEditor.SelectTone(8);
        await Task.Delay(150);
        check(Math.Abs(ToneSlider(timeGradeEditor,"阴影 色相").Value-218)<.01,"grading hue readback");
        await Snapshot("tone-color.png");

        GradeParent.SelectedIndex=2;
        Set(1,.05f);Set(3,.01f);Set(6,-.02f);
        check(ActiveGrade!.Id!=sky.Id&&sky.Tones![1][mid]==.08f,"ground grading preserves sky");
        GradeParent.SelectedIndex=0;
        Set(4,.14f);
        check(ActiveGrade!.Keys.Count==legacy.Grades!.Single(t=>t.Kind==0&&t.Parent==0).Keys.Count,
            "global vibrance leaves RGB and HSL keys intact");
        GradeTabClick(GradeLocal,e);GradeParent.SelectedIndex=1;
        var local=LocalGrade!;
        var geometry=JsonSerializer.Serialize(local.Keys);
        SeekTime(start);Set(7,350);Set(8,.012f);Set(5,.04f);
        SeekTime(end);Set(7,10);Set(5,.22f);
        SeekTime(mid);
        var graded=LocalGrade!;
        var hue=graded.ToneAt(7,mid,true);
        check((hue==0||hue==360)&&graded.ToneAt(7,start,true)==350&&graded.ToneAt(7,end,true)==10&&
            graded.ToneAt(7,start+30,true)==353.125f&&graded.ToneAt(7,start+30,false)==355f&&
            JsonSerializer.Serialize(graded.Keys)==geometry&&graded.Tones![8].Count==1,
            "local hue shortest arc and clarity animation keep mask position and opacity");
        var other=AllGrades.Single(t=>t.Parent==1&&t.Kind==1);
        GradeList.SelectedIndex=1;
        check(LocalGrade?.Id==other.Id&&GradeFrames.Count==0,"second sky mask initially has no clarity keys");
        Set(6,.03f);GradeList.SelectedIndex=0;
        timeGradeEditor.SelectTone(5);await timeSeekTask;
        check(LocalGrade?.Id==local.Id&&GradeFrames.Count==2&&GradePrev.IsEnabled&&GradeNext.IsEnabled,
            "local parameter and navigation restored by mask identity");
        await Snapshot("tone-local.png");
        var snapshot=keys.Snapshot();
        var frozenJson=JsonSerializer.Serialize(snapshot);
        foreach(int i in new[]{end,start,mid-1,mid+1,mid}){SeekTime(i);await timeSeekTask;}
        check(JsonSerializer.Serialize(keys)==frozenJson&&timeLoaded==mid,"random seeks and UI feedback write no new keys");
        check(!ReferenceEquals(snapshot.Grades!.Single(t=>t.Id==sky.Id).Tones![0],sky.Tones![0])&&
            snapshot.WithLight(legacy.Light!).Version==7,"tone snapshot and deflicker update");
        bool Reject(TimeKeys bad)
        {
            try{TimeKeys.Validate(bad,current);return false;}catch(InvalidDataException){return true;}
        }
        GradeTrack Bad(int id,int f,float v)=>sky with{Tones=new(){{id,new(){{f,v}}}}};
        check(Reject(snapshot with{Version=6})&&Reject(legacy with{Version=7})&&
            Reject(snapshot.WithGrades([Bad(ToneCurves.Count,0,0)]))&&Reject(snapshot.WithGrades([Bad(7,0,361)]))&&
            Reject(snapshot.WithGrades([Bad(8,0,-.1f)]))&&Reject(snapshot.WithGrades([Bad(2,current.Count,0)]))&&
            Reject(snapshot.WithGrades([Bad(3,0,float.NaN)])),"reject invalid versions, bounds, hue, saturation, nonfinite and out-of-range frames");

        var frozen=await current.Read(mid,360,ct);
        await Task.Run(()=>{
            var track=GradeTrack.Create(1,2,0,GradePoint.Neutral with{RadiusX=2,RadiusY=2,Feather=.2f},0)
                .SetTone(1,start,.03f).SetTone(1,end,.18f).SetTone(5,start,-.2f).SetTone(5,end,.35f)
                .SetTone(6,start,.05f).SetTone(6,end,.15f).SetTone(7,start,350).SetTone(7,end,10).SetTone(8,start,.045f);
            var test=TimeKeys.Create(current.Id).WithGrades([track]);
            var ridge=current.PreviewRidge(frozen.Width,frozen.Height);
            byte[]? previous=null;
            int leaks=0,peak=0,changed=0;
            for(int f=start;f<=end;f++)
            {
                var pixels=current.Apply(frozen,test,f).Bgra;
                for(int i=0;i<pixels.Length/4;i++)
                {
                    int k=i*4;
                    if(!pixels.AsSpan(k,3).SequenceEqual(frozen.Bgra.AsSpan(k,3)))
                    {
                        if(i/frozen.Width+.5>=ridge[i%frozen.Width])leaks++;
                        else changed++;
                    }
                    if(previous!=null)for(int c=k;c<k+3;c++)peak=Math.Max(peak,Math.Abs(previous[c]-pixels[c]));
                }
                previous=pixels;
            }
            check(changed>100&&leaks==0&&peak<=5,$"121 fixed frames, sky changes={changed}, ground leaks={leaks}, peak step={peak}/255");
        });
        await CheckGradedOutputs(args,log,check,current,snapshot,start,7);
    }

    async Task CheckGradedOutputs(string[] args,StreamWriter log,Action<bool,string> check,
        TimeClip current,TimeKeys snapshot,int start,int version)
    {
        int mid=start+60,end=start+120;
        var ct=CancellationToken.None;
        var sky=snapshot.Grades!.Single(t=>t.Kind==0&&t.Parent==1);
        string root=Path.Combine(args[3],(version==8?"Detail-":"Tone-")+NewTimeName());
        Directory.CreateDirectory(root);
        var path=Path.Combine(root,"keyframes.json");
        snapshot.Write(path);
        var read=TimeKeys.Read(path,current);
        var source=new EditSource(current,read,null);
        var project=new EditProject([source],[new(source,start,end+1)],new(true,false)).Save(root,ct);
        log.WriteLine(project);
        var restored=(await EditProject.Load(project,_=>{},ct)).Cuts.Single();
        check(restored.Start==start&&restored.Count==121&&restored.Source.Keys.Version==version,$"reopen v{version} cut");
        var proxy=new EditProxy();
        foreach(int i in new[]{end,mid,start,mid})
        {
            var raw=await current.Read(i,1280,ct);
            var expected=current.Apply(raw,snapshot,i);
            var actual=await proxy.Read(restored.Source,i,ct);
            check(expected.Bgra.SequenceEqual(actual.Bgra),$"proxy pixel equality after trim frame {i+1}");
        }
        timeDirty=false;
        await OpenTime("",0,args[5..]);await timeStripTask;
        check(clip?.Source?.Raw==true&&keys.Mask!=null,"ordinary NEF import "+TimeNotice.Text);
        var day=clip!;
        int j=day.Count/2;
        var rawDay=await day.Read(j,1280,ct);
        var skyDay=sky with{Tones=sky.Tones!.ToDictionary(p=>p.Key,p=>new SortedList<int,float>{{j,sky.ToneAt(p.Key,mid,true)}})};
        var onlySky=TimeKeys.Create(day.Id) with{Mask=keys.Mask};
        var layerResult=day.Apply(rawDay,onlySky.WithGrades([skyDay]),j);
        int ground=0,spill=0;
        var weights=keys.Mask!.Weights;
        for(int i=0;i<weights.Length;i++)if(weights[i]==0)
        {
            ground++;
            if(!layerResult.Bgra.AsSpan(i*4,3).SequenceEqual(rawDay.Bgra.AsSpan(i*4,3)))spill++;
        }
        check(ground>100&&spill==0&&!layerResult.Bgra.SequenceEqual(rawDay.Bgra),$"ordinary pure ground={ground}, leaks={spill}");
        var groundDay=GradeTrack.Create(2,1,0,GradePoint.Neutral with{Angle=180},0)
            .SetTone(1,0,.05f).SetTone(1,day.Count-1,.22f).SetTone(6,j,.08f);
        if(version==8)groundDay=groundDay.SetTone(16,0,-.16f).SetTone(16,day.Count-1,.12f).SetTone(21,j,.48f);
        keys=keys.WithGrades([skyDay,groundDay]);
        var daySource=new EditSource(day,keys.Snapshot(),null);
        var dayFile=new EditProject([daySource],[new(daySource,0,day.Count)],new(true,false)).Save(root,ct);
        var reopened=(await EditProject.Load(dayFile,_=>{},ct)).Sources[0];
        var sample=day.Apply(rawDay,keys,j);
        check(reopened.Clip.Apply(rawDay,reopened.Keys,j).Bgra.SequenceEqual(sample.Bgra),$"v{version} NEF project round trip");
        var job=new MasterRender(day,keys.Snapshot(),j,j+1);
        await Task.Run(()=>job.Render(null,(f,image)=>{
            var q=Rebin(image,sample,true);
            double sum=0;
            for(int k=0;k<q.Bgra.Length;k++)if(k%4!=3)sum+=Math.Abs(q.Bgra[k]-sample.Bgra[k]);
            double mae=sum/(3d*q.Width*q.Height);
            check(mae<5&&f==j,$"NEF master {image.Width}x{image.Height} proxy MAE={mae:F4}/255");
        },_=>{},ct));

        SetWorkspace(Workbench.Edit);
        await OpenEditProject(dayFile);await editSeekTask;await editThumbTask;
        check(film.Total==day.Count&&film.Cuts.Single().Source.Keys.Version==version,$"v{version} read by editing workspace");
        var movie=await ExportEdit(App.Results);
        check(movie!=null&&File.Exists(movie),"graded 4K timeline export "+EditNotice.Text);
        await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
    }
}
