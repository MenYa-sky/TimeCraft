using Microsoft.UI.Xaml;
using System.Diagnostics;

namespace TimeCraft;

internal sealed partial class Develop
{
    // Compare to the exact same original window before ACK releases the
    // stacker's shared memory. No second alignment, no intermediate TIFF.
    internal Task ProbeEdge(MasterRender neutral,BatchPlan plan,Func<MasterImage,TimeKeys> resolve,
        Action<MasterImage> verify,Action<string> report,CancellationToken ct)=>
        StackMaster(neutral,plan,(i,guide)=>{
            var job=new MasterRender(neutral.Clip,resolve(guide),i,i+1);
            verify(FromMap(job,i,plan.Width,plan.Height));
        },report,ct);
}

public sealed partial class MainWindow
{
    async Task CheckEdge27(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        bool day=args[0]=="--edge27-day";
        var root=Path.Combine(args[2],(day?"Day-":"Night-")+NewTimeName());
        Directory.CreateDirectory(root);
        string? originals=day?null:args[3];
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int mid=cut.Start+cut.Count/2;
        await ReturnToTime(cut.Source,mid);
        await timeStripTask;await timeSeekTask;
        check(clip!=null&&timeLoaded==mid&&EdgeBuild.IsEnabled&&keys.Version is 9 or 10,
            $"open v{keys.Version} in workbench, frame {mid+1}");
        var current=clip!;
        var coarse=keys.WithoutEdge();
        var clock=Stopwatch.StartNew();
        bool probed=!day&&keys.Edge==null;
        if(probed)
        {
            var raw=timeBase!;
            TimeKeys? next=null;
            Frame? detail=null;
            await Task.Run(async ()=>{
                var plan=current.Origin!.Bind(current,originals!,ct);
                var neutral=new MasterRender(current,TimeKeys.Create(current.Id),mid,mid+1);
                using var worker=new Develop(plan.Inputs[plan.Radius].Path);
                await worker.ProbeEdge(neutral,plan,guide=>{
                    log.WriteLine($"Stack ready {clock.Elapsed.TotalSeconds:F2}s");
                    next=EdgeSet.Create(current,coarse,mid,guide,log.WriteLine,ct);
                    log.WriteLine($"Maps ready {clock.Elapsed.TotalSeconds:F2}s");
                    var file=Path.Combine(root,"keyframes.json");
                    next.Write(file);
                    detail=EdgeCrop(guide,current,next,log,check);
                    return TimeKeys.Read(file,current);
                },image=>VerifyPrecisionMaster(current.Apply(raw,next!,mid),image,false,check),log.WriteLine,ct);
                plan.Validate(ct);
            });
            await File.WriteAllBytesAsync(Path.Combine(root,"mountain.png"),await Landscape.Pack(detail!,false));
            keys=next!;TimeEdited();
        }
        else if(keys.Edge==null)await BuildTimeEdge(originals);
        await timeSeekTask;
        check(keys is {Version:10,Edge:not null}&&EdgeRestore.IsEnabled&&timeLoaded==mid,
            $"original refinement {clock.Elapsed.TotalSeconds:F2}s "+TimeNotice.Text);
        var recipe=keys.Snapshot();
        var edge=recipe.Edge!;
        var frame=await current.Read(mid,1280,ct);
        var preview=current.Apply(frame,recipe,mid);
        var path=Path.Combine(root,"keyframes.json");
        if(!probed)recipe.Write(path);
        log.WriteLine(path);
        var restored=await Task.Run(()=>TimeKeys.Read(path,current));
        var source=new EditSource(current,restored,originals);
        var project=await Task.Run(()=>new EditProject([source],[new(source,cut.Start,cut.End)],new(true,false)).Save(root,ct));
        log.WriteLine(project);
        var filmSource=(await Task.Run(()=>EditProject.Load(project,_=>{},ct))).Sources.Single();
        check(filmSource.Keys.Version==10&&filmSource.Keys.Edge!.Reference==mid&&
            recipe.Grades!.Where(t=>t.Kind>=3).All(t=>t.Masks!.Values.All(m=>m.Detail!=null)),
            $"V10 full-size maps {edge.Width}x{edge.Height}, JSON {new FileInfo(path).Length} bytes");
        var editor=new EditProxy();
        foreach(int i in new[]{mid,cut.End-1,cut.Start,mid})
            check(current.Apply(await current.Read(i,1280,ct),recipe,i).Bgra.SequenceEqual((await editor.Read(filmSource,i,ct)).Bgra),
                $"editor proxy exact after seek {i+1}");
        overlayTime=true;activeLayer=1;TimeControls();SeekTime(mid);await timeSeekTask;
        EdgePanel.StartBringIntoView();await Task.Delay(300);
        await Snapshot(day?"edge-day.png":"edge-night.png");
        if(day)
        {
            var beforeSky=keys.Mask!;
            ReplaceSky(beforeSky.Edit(softEdge:!beforeSky.Soft));await skyEditTask;await timeSeekTask;
            check(keys.Edge?.Sky.Retouched==true&&keys.Grades!.Where(t=>t.Masks!=null)
                .All(t=>t.Masks!.Values.All(m=>m.Detail!=null)),"manual sky changes preserve local detail");
            UndoSky(this,new RoutedEventArgs());await timeSeekTask;
            check(keys.Edge==edge&&current.Apply(frame,keys,mid).Bgra.SequenceEqual(preview.Bgra),
                "undo recovers refined sky and original appearance");
        }
        RestoreEdgeClick(this,new RoutedEventArgs());await timeSeekTask;
        check(keys.Version==9&&keys.Edge==null&&current.Apply(frame,keys,mid).Bgra.SequenceEqual(current.Apply(frame,coarse,mid).Bgra),
            "restore exact V9 look including adjustments and masks");
        bool Reject(TimeKeys bad)
        {
            try{TimeKeys.Validate(bad,current);return false;}catch(InvalidDataException){return true;}
        }
        check(Reject(recipe with{Version=9})&&Reject(recipe with{Edge=edge with{Reference=-1}})&&
            Reject(recipe with{Edge=edge with{Sky=new([1,2,3],edge.Sky.Digest)}}),"reject corrupt or mismatched refinement");
        await Task.Run(()=>CheckEdgeMaps(current,recipe,frame,cut,check));
        if(day)
        {
            var neutral=TimeKeys.Create(current.Id) with{Mask=recipe.Mask,ContentId=current.Source?.ContentId};
            Frame? detail=null;
            await Task.Run(()=>new MasterRender(current,neutral,mid,mid+1).Render(null,(_,image)=>
                detail=EdgeCrop(image,current,recipe,log,check),_=>{},ct));
            await File.WriteAllBytesAsync(Path.Combine(root,"building.png"),await Landscape.Pack(detail!,false));
            var simple=recipe.WithGrades([]);
            check(current.Apply(frame,simple,mid,1).Bgra.Length==frame.Bgra.Length,"sky-only V10 without advanced grading");
            await Task.Run(()=>new MasterRender(current,simple,mid,mid+1).Render(null,(_,image)=>
                VerifyPrecisionMaster(current.Apply(frame,simple,mid),image,true,check),_=>{},ct));
        }
        if(!probed)
        {
            var job=new MasterRender(current,restored,mid,mid+1);
            clock.Restart();
            await Task.Run(()=>job.Render(originals,(_,image)=>{
                log.WriteLine($"Master {clock.Elapsed.TotalSeconds:F2}s");
                VerifyPrecisionMaster(preview,image,day&&current.Source?.Raw==true,check);
            },log.WriteLine,ct));
        }
        if(day)
        {
            timeDirty=false;
            SetWorkspace(Workbench.Edit);
            await OpenEditProject(project);await editSeekTask;await editThumbTask;
            check(film.Cuts.Single().Source.Keys.Version==10,"original sources with V10 in editor");
            var movie=await ExportEdit(App.Results);
            check(movie!=null&&File.Exists(movie),"4K original render "+EditNotice.Text);
            await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
        }
        else await CheckGradeDemo(project,root,log,check);
    }

    // Select the most changed 360x320 region and place its reference,
    // old projection and new alpha side by side at native pixel scale.
    static Frame EdgeCrop(MasterImage image,TimeClip clip,TimeKeys keys,StreamWriter log,Action<bool,string> check)
    {
        var set=keys.Edge!;
        int w=set.Width,h=set.Height;
        var alpha=set.Sky.Decode(w*h,null);
        var prior=keys.Mask?.PhotoWeights(w,h,default,set.Step);
        int Before(int i)=>prior!=null?prior[i]:i/w<clip.Origin!.Boundary[i%w]?255:0;
        const int cw=360,ch=320;
        int cols=(w+cw-1)/cw;
        var scores=new long[cols*((h+ch-1)/ch)];
        int changed=0;
        for(int i=0;i<alpha.Length;i++)
        {
            int delta=Math.Abs(alpha[i]-Before(i));
            if(delta==0)continue;
            changed++;scores[i/w/ch*cols+i%w/cw]+=delta;
        }
        check(changed>0,$"native sky weights changed {changed}/{alpha.Length}, abs delta {scores.Sum()}");
        if(clip.Origin is {} origin)
        {
            // A compact, dim peak with a uniform surrounding sky near
            // the original ridge. These are candidates, not a star catalogue.
            int candidates=0,retained=0;
            int Y(int i)=>image.Rgb16[i*6+3];
            for(int x=3;x<w-3;x++)
            for(int y=Math.Max(3,origin.Boundary[x]-26);y<Math.Min(h-3,origin.Boundary[x]-3);y++)
            {
                int i=y*w+x;
                int peak=Y(i);
                if(peak<=Y(i-1)||peak<=Y(i+1)||peak<=Y(i-w)||peak<=Y(i+w))continue;
                int low=Math.Min(Math.Min(Y(i-3),Y(i+3)),Math.Min(Y(i-w*3),Y(i+w*3)));
                int high=Math.Max(Math.Max(Y(i-3),Y(i+3)),Math.Max(Y(i-w*3),Y(i+w*3)));
                if(low<15||high-low>6||peak-high is <3 or >12)continue;
                candidates++;
                if(alpha[i]>=192)retained++;
            }
            log.WriteLine($"Faint compact candidates within 26 px of ridge: {retained}/{candidates} sky alpha >=192");
        }
        int best=Array.IndexOf(scores,scores.Max());
        int left=Math.Min(w-cw,best%cols*cw),top=Math.Min(h-ch,best/cols*ch);
        log.WriteLine($"1:1 crop x={left}, y={top}, neutral / projected / refined");
        var data=new byte[cw*ch*12];
        for(int y=0;y<ch;y++)
        for(int x=0;x<cw;x++)
        {
            int i=(top+y)*w+left+x,k=4*(3*cw*y+x);
            for(int c=0;c<3;c++)
            {
                data[k+c]=(byte)Math.Min(255,(clip.Source==null?4:1)*image.Rgb16[i*6+5-2*c]);
                data[k+4*cw+c]=(byte)Before(i);
                data[k+8*cw+c]=alpha[i];
            }
            data[k+3]=data[k+4*cw+3]=data[k+8*cw+3]=255;
        }
        return new(data,3*cw,ch,3*cw,ch,"",0);
    }

    static void CheckEdgeMaps(TimeClip current,TimeKeys recipe,Frame frame,EditCut cut,Action<bool,string> check)
    {
        var set=recipe.Edge!;
        int n=set.Width*set.Height;
        var sky=set.Sky.Decode(n,null);
        var small=set.SkyProxy(frame.Width,frame.Height);
        var before=LayerLight.Matte(current,recipe.Mask,frame.Width,frame.Height);
        int changed=0;
        for(int i=0;i<before.Length;i++)if(before[i]!=small[i])changed++;
        check(changed>0&&set.Reduce(sky,frame.Width,frame.Height).SequenceEqual(small),
            $"sky exact reduction, changed proxy weights {changed}");
        var tracks=recipe.Grades!.Where(t=>t.Masks!=null).ToArray();
        var sample=new EdgeSet(2,1,0,0,set.Sky);
        check(sample.Reduce([0,255],1,1,1,[255,0])[0]==0&&sample.Reduce([0,255],1,1,2,[255,0])[0]==255,
            "mixed sky and ground pixel clips before reduction");
        int k=0;
        using(var full=TimeCoverage.At(recipe,cut.Start,true))
        using(var reduced=TimeCoverage.At(recipe,cut.Start))
        {
            foreach(var t in tracks)
            {
                for(int endpoint=0;endpoint<2;endpoint++,k++)
                {
                    var data=full.Planes.AsSpan(n*k,n).ToArray();
                    var area=set.Reduce(data,reduced.Width,reduced.Height,t.Parent,sky);
                    check(area.AsSpan().SequenceEqual(reduced.Planes.AsSpan(k*area.Length,area.Length)),
                        $"kind {t.Kind}, endpoint {endpoint}: exact reduction");
                }
            }
        }
        if(cut.Count!=121)
        {
            var brush=tracks.First(t=>t.Kind==3);
            int mid=cut.Start+cut.Count/2;
            var rawKey=brush.MaskAt(mid,true);
            var added=set.Retain(brush,mid,true,rawKey);
            var single=recipe.WithGrades([brush]);
            var keyed=recipe.WithGrades([brush.SetMask(mid,added)]);
            var old=current.Apply(frame,single,mid,5).Bgra;
            var updated=current.Apply(frame,keyed,mid,5).Bgra;
            int peak=0;
            for(int p=0;p<old.Length;p++)peak=Math.Max(peak,Math.Abs(old[p]-updated[p]));
            using var initial=TimeCoverage.At(single,mid);
            using var inserted=TimeCoverage.At(keyed,mid);
            int pixels=initial.Width*initial.Height;
            float worst=0;
            for(int p=0;p<pixels;p++)
            {
                float mixed=initial.Planes[p]+initial.Mix[0]*(initial.Planes[p+pixels]-initial.Planes[p]);
                worst=Math.Max(worst,Math.Abs(mixed-inserted.Planes[p]));
            }
            check(added.Detail!=null&&worst<=1&&peak<=2,
                $"insert brush key, max alpha delta {worst:F2}/255, graded overlay delta {peak}/255");
            var tip=new PhotoPart(1,3,GradePoint.Neutral,.04f,[.1f,.1f]);
            var painted=added.Paint(frame,tip);
            var keep=set.Retain(keyed.Grades![0],mid,true,painted,frame,tip);
            var a=new byte[n];var b=new byte[n];
            set.Read(added,a,true,brush.Parent);set.Read(keep,b,true,brush.Parent);
            int center=(set.Height/10)*set.Width+set.Width/10;
            check(keep.Detail?.Retouched==true&&b[center]==255&&!a.SequenceEqual(b)&&a.AsSpan(n/2).SequenceEqual(b.AsSpan(n/2)),
                "full brush stroke fills center and preserves distant native pixels");
            var erase=tip with{Op=2};
            var cleared=set.Retain(brush.SetMask(mid,keep),mid,true,keep.Paint(frame,erase),frame,erase);
            set.Read(cleared,b,true,brush.Parent);
            check(b[center]==0&&a.AsSpan(n/2).SequenceEqual(b.AsSpan(n/2)),"full eraser clears native center");
            // Deliberately place a residual on a transparent coarse
            // center. Subtracting only the coarse delta would leave 140.
            var blank=TimeSelection.Range(frame,3,new());
            var hole=new byte[n];hole[center]=140;
            var residual=blank with{Detail=EdgePlane.Encode(hole,new byte[n])};
            var clean=set.Retain(brush.SetMask(mid,residual),mid,true,residual.Paint(frame,erase),frame,erase);
            set.Read(clean,b,true,brush.Parent);
            check(b[center]==0,"eraser clears detail even when proxy was already empty");
            return;
        }
        var dark=new Frame(new byte[360*240*4],360,240,360,240,"",0);
        var parent=set.SkyProxy(360,240);
        foreach(var t in tracks)
        {
            var single=recipe.WithGrades([t with{Keys=new(){{cut.Start,GradePoint.Neutral}},Tones=null}]);
            var first=current.Apply(dark,single,cut.Start,5).Bgra;
            var last=current.Apply(dark,single,cut.End-1,5).Bgra;
            var prev=first;
            int peak=0,reverse=0,spill=0,changes=0;
            for(int f=cut.Start+1;f<cut.End;f++)
            {
                var pixels=current.Apply(dark,single,f,5).Bgra;
                for(int i=2;i<pixels.Length;i+=4)
                {
                    int d=pixels[i]-prev[i];
                    if(d!=0)changes++;
                    if(d*(last[i]-first[i])<0)reverse++;
                    if(parent[i/4]==0&&pixels[i]!=0)spill++;
                    peak=Math.Max(peak,Math.Abs(d));
                }
                prev=pixels;
            }
            check(changes>0&&peak<=2&&reverse==0&&spill==0,
                $"121 frames kind {t.Kind}: changes={changes} max step={peak}, reversals={reverse}, ground leaks={spill}");
        }
    }
}
