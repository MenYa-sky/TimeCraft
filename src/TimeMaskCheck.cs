using Microsoft.UI.Xaml;
using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static void VerifyPrecisionMaster(Frame preview,MasterImage master,bool rawGrid,Action<bool,string> check)
    {
        var reduced=Rebin(master,preview,rawGrid);
        double error=0;
        for(int k=0;k<reduced.Bgra.Length;k++)if(k%4!=3)error+=Math.Abs(reduced.Bgra[k]-preview.Bgra[k]);
        double mae=error/(3d*preview.Width*preview.Height);
        check(mae<5,$"master {master.Width}x{master.Height} vs proxy RGB MAE {mae:F4}/255");
    }

    static async Task CheckRaw26(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var clip=TimeClip.Open(args[1],ct);
        var recipe=TimeKeys.Read(args[2],clip);
        int i=int.Parse(args[4])-1;
        check(recipe.Version==9&&clip.Scale==4&&recipe.Grades!.Count(t=>t.Kind>=3)>=3,"stack V9 with three frozen selections");
        var preview=clip.Apply(await clip.Read(i,1280,ct),recipe,i);
        var job=new MasterRender(clip,recipe,i,i+1);
        var clock=Stopwatch.StartNew();
        await Task.Run(()=>job.Render(args[3],(f,image)=>{
            check(f==i&&image.Width==clip.Width&&image.Height==clip.Height,$"replayed frame {i+1}, {clock.Elapsed.TotalSeconds:F2}s");
            VerifyPrecisionMaster(preview,image,false,check);
        },log.WriteLine,ct));
    }

    // Measure only the selection on a fixed image. A real flash in the
    // footage is allowed to change RGB, not the underlying coverage.
    static void CheckMaskContinuity(TimeClip current,Frame frame,GradeTrack mask,int start,Action<bool,string> check)
    {
        var test=mask with{Keys=new(){{start,GradePoint.Neutral}},Tones=null};
        var recipe=TimeKeys.Create(current.Id).WithGrades([test]);
        var dark=frame with{Bgra=new byte[frame.Bgra.Length]};
        var ridge=current.PreviewRidge(dark.Width,dark.Height);
        int peak=0,leaks=0,reversals=0,changed=0;
        byte[]? prev=null;
        var first=current.Apply(dark,recipe,start,5).Bgra;
        var last=current.Apply(dark,recipe,start+120,5).Bgra;
        for(int f=start;f<=start+120;f++)
        {
            var pixels=current.Apply(dark,recipe,f,5).Bgra;
            for(int i=0;i<pixels.Length/4;i++)
            {
                int k=i*4+2;
                if(pixels[k]!=0&&i/dark.Width+.5>=ridge[i%dark.Width])leaks++;
                if(prev==null)continue;
                int d=pixels[k]-prev[k];
                if(d!=0)changed++;
                if(d*(last[k]-first[k])<0)reversals++;
                peak=Math.Max(peak,Math.Abs(d));
            }
            prev=pixels;
        }
        check(changed>50&&peak<=2&&reversals==0&&leaks==0,
            $"121 frames kind {mask.Kind}: changes={changed} max step={peak}, reversals={reversals}, ground leaks={leaks}");
        var held=recipe.WithGrades([test with{Masks=new(){{start,test.Masks!.Values[0]}}}]);
        var flash=dark with{Bgra=Enumerable.Repeat((byte)255,dark.Bgra.Length).ToArray()};
        check(current.Apply(flash,held,start,5).Bgra.SequenceEqual(current.Apply(flash,held,start+75,5).Bgra)&&
            first.SequenceEqual(current.Apply(dark,held,start+75,5).Bgra),"held endpoints are independent of seeks and flash history");
    }

    async Task CheckGrade26(string[] args,StreamWriter log,Action<bool,string> check)
    {
        int start=int.Parse(args[4])-1,mid=start+60,end=start+120;
        var ct=CancellationToken.None;
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Time);
        await OpenTime(args[1],start);await timeStripTask;await timeSeekTask;
        check(clip?.Origin!=null&&timeLoaded==start&&clip.Count>end,"open fixed stack "+TimeNotice.Text);
        var current=clip!;
        var prior=TimeKeys.Read(args[2],current);
        check(prior.Version==8&&prior.Light!=null,"V8 stack with independent deflicker");
        keys=prior.Snapshot();
        GradeTabClick(GradeLocal,e);GradeParent.SelectedIndex=1;await timeSeekTask;
        async Task Seek(int frame){SeekTime(frame);await timeSeekTask;}
        GradeAdd(GradeLuma,e);await timeSeekTask;
        check(LocalGrade?.Kind==4&&GradeSelectionActive&&GradeFrames.SequenceEqual([start])&&keys.Version==9,
            "independent luminance track "+TimeNotice.Text);
        GradeLow.Value=6;GradeHigh.Value=35;GradeSoft.Value=3;
        await timeSeekTask;
        var before=LocalGrade!.Keys;
        await Seek(end);GradeLow.Value=18;await timeSeekTask;
        check(ReferenceEquals(before,LocalGrade!.Keys)&&GradeFrames.SequenceEqual([start,end]),"range controls only key selection");
        await Seek(mid);
        GradeKeyClick(GradeKey,e);await timeSeekTask;
        check(GradeFrames.SequenceEqual([start,mid,end]),"insert interpolated selection key");
        GradeKeyClick(GradeKey,e);await timeSeekTask;
        check(GradeFrames.SequenceEqual([start,end]),"remove current selection key only");
        GradeJump(GradePrev,e);await timeSeekTask;
        check(frameIndex==start,"previous selection key");
        GradeJump(GradeNext,e);await timeSeekTask;
        check(frameIndex==end,"next selection key");
        await Seek(mid);
        GradeMaskTabClick(GradeAdjustmentTab,e);
        GradeChange(GradePoint.Neutral with{Ev=.24f});GradeToneChange(16,-.08f);await timeSeekTask;
        var light=LocalGrade!;
        check(light.Keys.ContainsKey(mid)&&light.Tones![16].ContainsKey(mid)&&!light.Masks!.ContainsKey(mid),
            "color, white balance and selection frames remain independent");
        GradeMaskTabClick(GradeSelectionTab,e);
        await Seek(start);
        GradeAdd(GradeChroma,e);await timeSeekTask;
        check(LocalGrade?.Kind==5,"new color selection");
        var chroma=LocalGrade!;
        var sample=GradeMaskGuide(timeBase!).Pick(.52,.27);
        SetGradeRange(chroma,timeBase!,new(Color:sample,Tolerance:.015f,Soft:.012f));await timeSeekTask;
        GradeChange(GradePoint.Neutral with{Saturation=.15f});await timeSeekTask;
        await Seek(end);GradeTolerance.Value=12;await timeSeekTask;
        chroma=LocalGrade!;
        check(chroma.Masks!.Count==2&&chroma.SelectionAt(mid,true).Tolerance is >.06f and <.08f,"color tolerance transition");
        GradeInvertClick(this,e);await timeSeekTask;
        check(LocalGrade!.MaskInvertedAt(end,true)&&!LocalGrade.MaskInvertedAt(start,true),"invert one endpoint");
        GradeInvertClick(this,e);await timeSeekTask;
        await Seek(start);
        GradeAdd(GradeBrush,e);await timeSeekTask;
        check(LocalGrade?.Kind==3&&GradeSelectionActive&&GradeCanvas.Visibility==Visibility.Visible,"brush canvas");
        void Stroke(int op,float x,bool edge)
        {
            var area=GradeArea();
            var path=new List<float>{x,.34f,x+.18f,.39f};
            var reference=edge?new PhotoSelection(Color:GradeMaskGuide(timeBase!).Pick(x,.34),Tolerance:.19f):null;
            var tip=new PhotoPart(op,edge?6:3,GradePoint.Neutral,.08f,[],reference);
            gradePointer=500;
            gradeStroke=new(LocalGrade!.Id,frameIndex,timeBase!,area,tip,path);
            CommitGradeStroke();
        }
        Stroke(1,.26f,true);await timeSeekTask;
        GradeChange(GradePoint.Neutral with{Ev=.32f});await timeSeekTask;
        var original=LocalGrade!.Masks!.Values[0];
        await Seek(end);
        Stroke(1,.55f,false);await timeSeekTask;
        Stroke(2,.26f,false);await timeSeekTask;
        var brush=LocalGrade!;
        check(brush.Masks!.Count==2&&brush.Masks[start]==original&&brush.Masks[end]!=original,
            "edge brush, add and erase preserve earlier key");
        var shot=keys.Snapshot();
        check(!ReferenceEquals(shot.Grades![^1].Masks![start].Packed,original.Packed)&&
            shot.WithLight(prior.Light!).Version==9&&shot.WithGrades(prior.Grades!).Version==8,"snapshot isolation and V8 downgrade");
        var root=Path.Combine(args[3],"Masks-"+NewTimeName());
        Directory.CreateDirectory(root);
        var path=Path.Combine(root,"keyframes.json");
        shot.Write(path);
        var read=TimeKeys.Read(path,current);
        log.WriteLine(path);
        var source=new EditSource(current,read,null);
        var project=new EditProject([source],[new(source,start,end+1)],new(true,false)).Save(root,ct);
        log.WriteLine(project);
        bool Reject(TimeKeys bad)
        {
            try{TimeKeys.Validate(bad,current);return false;}catch(InvalidDataException){return true;}
        }
        check(Reject(shot with{Version=8})&&Reject(shot.WithGrades([brush with{Masks=null}]))&&
            Reject(shot.WithGrades([brush.SetMask(start,original with{Packed=[1,2,3]})]))&&
            Reject(shot.WithGrades([brush.SetMask(start,original with{Width=9})]))&&
            Reject(shot.WithGrades([brush.SetMask(current.Count,original)])),"reject bad version, missing keys, corrupt planes, sizes and frames");
        var stagger=shot.WithGrades([light.SetMask(mid,light.MaskAt(mid,true)),chroma,brush]);
        byte[] block;
        using(var left=TimeCoverage.At(stagger,start))
        {
            var frozen=left.Planes.ToArray();
            using var right=TimeCoverage.At(stagger,end);
            check(!ReferenceEquals(left.Planes,right.Planes)&&frozen.SequenceEqual(left.Planes),
                "parallel reads retain their own endpoint planes");
            block=right.Planes;
        }
        using(var next=TimeCoverage.At(stagger,mid))
        using(var fresh=TimeCoverage.At(stagger.Snapshot(),mid))
            check(ReferenceEquals(next.Planes,block)&&next.Planes.SequenceEqual(fresh.Planes),
                "staggered keys reuse the buffer without stale planes");
        var restored=(await EditProject.Load(project,_=>{},ct)).Cuts.Single();
        var cache=new EditProxy();
        foreach(int i in new[]{end,mid,start,mid})
        {
            var raw=await current.Read(i,1280,ct);
            var actual=await cache.Read(restored.Source,i,ct);
            check(actual.Bgra.SequenceEqual(current.Apply(raw,shot,i).Bgra),$"stack editor proxy equality at source frame {i+1}");
        }
        await Seek(mid);
        GradeList.SelectedIndex=GradeList.Items.Count-3;await timeSeekTask;
        GradeMasks.StartBringIntoView();await Task.Delay(300);
        await Snapshot("selection26.png");
        var small=await current.Read(mid,360,ct);
        await Task.Run(()=>{
            var faded=TimeKeys.Create(current.Id).WithGrades([light with{Keys=new(){{start,GradePoint.Neutral with{Opacity=0}}},Tones=null}]);
            check(current.Apply(small,faded,start).Bgra.SequenceEqual(small.Bgra)&&
                !current.Apply(small,faded,start,5).Bgra.SequenceEqual(small.Bgra),
                "selection inspection works at zero adjustment opacity");
            foreach(var t in new[]{light,chroma,brush})CheckMaskContinuity(current,small,t,start,check);
        });
        // Play the actual workbench loop, including source decoding,
        // asynchronous delivery and selected-track UI updates.
        overlayTime=false;
        await Seek(start);
        var seen=new List<int>();
        var clock=Stopwatch.StartNew();
        long listener=TimeImage.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Image.SourceProperty,(_,_)=>{
            if(!timePlaying)return;
            seen.Add(timeLoaded);
            if(timeLoaded>=end)StopTimePlay();
        });
        try{await PlayTime();}
        finally{TimeImage.UnregisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.Image.SourceProperty,listener);}
        check(seen.SequenceEqual(Enumerable.Range(start,121)),
            $"workbench presented {seen.Count} consecutive frames, {clock.Elapsed.TotalSeconds:F2}s, {seen.Count/clock.Elapsed.TotalSeconds:F2} updates/s");
        await CheckDay26(args[5..],root,check,log);
    }

    async Task CheckDay26(string[] photos,string root,Action<bool,string> check,StreamWriter log)
    {
        var ct=CancellationToken.None;
        timeDirty=false;
        await OpenTime("",0,photos);await timeStripTask;await timeSeekTask;
        check(clip?.Source?.Raw==true&&keys.Mask!=null,"ordinary NEF import "+TimeNotice.Text);
        var day=clip!;
        var first=await day.Read(0,1280,ct);
        int j=day.Count/2;
        var middle=await day.Read(j,1280,ct);
        var last=await day.Read(day.Count-1,1280,ct);
        GradeTrack Track(int kind,int parent,float ev)
        {
            TimeSelection Sample(Frame frame,float x)
            {
                var parameters=new PhotoSelection(Low:x-.3f,High:.93f,Color:GradeMaskGuide(frame).Pick(x,.27),Tolerance:.12f);
                var m=TimeSelection.Range(frame,kind,parameters);
                return kind==3?m.Paint(frame,new(1,3,GradePoint.Neutral,.14f,[x,.27f,x+.2f,.7f])):m;
            }
            return GradeTrack.Create(parent,kind,0,GradePoint.Neutral with{Ev=ev},0)
                with{Masks=new(){{0,Sample(first,.32f)},{day.Count-1,Sample(last,.58f)}}};
        }
        var sky=Track(4,1,.65f);
        var color=Track(5,1,-.3f);
        var brush=Track(3,1,.45f);
        var plain=TimeKeys.Create(day.Id) with{Mask=keys.Mask};
        var adjusted=day.Apply(middle,plain.WithGrades([sky,color,brush]),j);
        var weights=keys.Mask!.Weights;
        int ground=0,spill=0;
        for(int i=0;i<weights.Length;i++)if(weights[i]==0)
        {
            ground++;
            if(!adjusted.Bgra.AsSpan(4*i,3).SequenceEqual(middle.Bgra.AsSpan(4*i,3)))spill++;
        }
        check(ground>100&&spill==0&&!adjusted.Bgra.SequenceEqual(middle.Bgra),$"NEF sky-only effect: ground={ground}, leaks={spill}");
        keys=keys.WithGrades([sky,color,brush,Track(4,2,.22f)]);
        var source=new EditSource(day,keys.Snapshot(),null);
        var path=new EditProject([source],[new(source,0,day.Count)],new(true,false)).Save(root,ct);
        log.WriteLine(path);
        var restored=(await EditProject.Load(path,_=>{},ct)).Sources[0];
        var preview=day.Apply(middle,keys,j);
        check(preview.Bgra.SequenceEqual((await new EditProxy().Read(restored,j,ct)).Bgra),"ordinary editor V9 project proxy equality");
        var job=new MasterRender(day,keys.Snapshot(),j,j+1);
        await Task.Run(()=>job.Render(null,(_,image)=>VerifyPrecisionMaster(preview,image,true,check),_=>{},ct));
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(path);await editSeekTask;await editThumbTask;
        check(film.Total==day.Count&&film.Cuts.Single().Source.Keys.Version==9,"V9 loaded into editor");
        var movie=await ExportEdit(App.Results);
        check(movie!=null&&File.Exists(movie),"4K original render "+EditNotice.Text);
        await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
    }
}
