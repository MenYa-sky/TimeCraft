using Microsoft.UI.Xaml;
using System.Diagnostics;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // A real-time viewing copy of a saved validation cut. This entry point only
    // exercises the editor proxy path. The normal 4K exporter still requires originals.
    static async Task CheckGradeDemo(string path,string root,StreamWriter log,Action<bool,string> check)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct=timeout.Token;
        var project=await EditProject.Load(path,_=>{},ct);
        var cut=project.Cuts.Single();
        check(cut.Count==121&&cut.Source.Keys.Version is 6 or 7 or 8 or 9 or 10&&cut.Source.Keys.Grades!=null&&
            project.Music.Length==0&&project.Captions.Length==0,"grade test cut");
        var proxy=new EditProxy();
        var first=await proxy.Read(cut.Source,cut.Start,ct);
        string movie=Path.Combine(root,"TimeCraft-Grade-Preview-"+NewTimeName()+".mp4");
        var start=new ProcessStartInfo(VideoExport.Encoder){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=AppContext.BaseDirectory,RedirectStandardInput=true,RedirectStandardError=true,
            StandardInputEncoding=new System.Text.UTF8Encoding(false)};
        start.Environment.Remove("FFREPORT");
        foreach(var arg in new[]{"-n","-nostdin","-hide_banner","-loglevel","error","-xerror","-f","rawvideo",
            "-pixel_format","bgra","-video_size",$"{first.Width}x{first.Height}","-framerate","30","-i","pipe:0",
            "-an","-vf","pad=ceil(iw/2)*2:ceil(ih/2)*2,scale=out_color_matrix=bt709:out_range=tv,format=yuv420p,setparams=range=limited:color_primaries=bt709:color_trc=iec61966-2-1:colorspace=bt709",
            "-color_range","tv","-colorspace","bt709","-color_primaries","bt709","-color_trc","iec61966-2-1",
            "-c:v","libx264","-threads","4","-preset","fast","-crf","14","-movflags","+faststart+write_colr",movie})
            start.ArgumentList.Add(arg);
        using var group=new RenderGroup();
        using var encoder=Process.Start(start)??throw new IOException("无法启动预览编码");
        try{group.Attach(encoder);}catch{encoder.Kill(true);throw;}
        using var stop=ct.Register(group.Dispose);
        var errors=encoder.StandardError.ReadToEndAsync();
        for(int i=cut.Start;i<cut.End;i++)
        {
            var frame=i==cut.Start?first:await proxy.Read(cut.Source,i,ct);
            if(frame.Width!=first.Width||frame.Height!=first.Height)throw new IOException("预览尺寸不一致");
            await encoder.StandardInput.BaseStream.WriteAsync(frame.Bgra,ct);
        }
        encoder.StandardInput.Close();
        await encoder.WaitForExitAsync(ct);
        string details=await errors;
        check(encoder.ExitCode==0&&File.Exists(movie),$"H.264 graded preview {cut.Count} frames at 30 fps {details}");
        log.WriteLine(movie);
    }

    async Task CheckGrade20(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        SetWorkspace(Workbench.Time);
        var e=new RoutedEventArgs();
        int start=int.Parse(args[4])-1,end=start+120,mid=start+60;
        await OpenTime(args[1],start);await timeStripTask;
        check(clip?.Origin!=null&&clip.Count>end&&timeLoaded==start,"open stack "+TimeNotice.Text);
        var current=clip!;
        var old=TimeKeys.Read(args[2],current);
        check(old.Version==5&&old.Grades==null,"read v5 recipe");
        keys=old.Snapshot();
        GradeTabClick(GradeColor,e);
        GradeParent.SelectedIndex=0;
        // Recreate the combined starting point of a pre-v23 recipe.
        GradeChange(GradePoint.Neutral);
        SeekTime(end);
        var color=GradePoint.Neutral;
        color.Curves[1]=.28f;color.Curves[2]=.54f;color.Curves[17]=.53f;
        color.Hsl[15]=8;color.Hsl[16]=.15f;
        GradeChange(color);
        SeekTime(mid);await timeSeekTask;
        var at=ActiveGrade!.At(mid,true);
        check(ActiveGrade.Parent==0&&at.Hsl[15]==4&&Math.Abs(at.Curves[2]-.52f)<.00001,"curve and HSL midpoint");
        await Snapshot("grade-color.png");
        GradeTabClick(GradeLocal,e);GradeParent.SelectedIndex=1;
        SeekTime(start);GradeAdd(GradeRadial,e);
        var first=GradePoint.Neutral with{X=.34f,Y=.37f,Angle=170,RadiusX=.31f,RadiusY=.5f,Ev=.65f};
        first.Hsl[16]=.2f;first.Curves[11]=.26f;
        GradeChange(first);
        SeekTime(end);
        var last=first with{X=.66f,Y=.31f,Angle=-170,RadiusX=.42f,Opacity=.8f,Ev=.35f};
        GradeChange(last);
        var radial=LocalGrade!;
        check(Math.Abs(radial.At(mid,true).Angle)==180&&radial.At(start,true)==first&&radial.At(-1,true)==radial.Keys.Values[0]&&
            radial.At(end+1,true)==last&&radial.At(start+30,true).X<radial.At(start+30,false).X,
            "shortest rotation, exact endpoints, clamping and smooth/linear");
        SeekTime(mid);GradeAdd(GradeLinear,e);
        GradeChange(GradePoint.Neutral with{Ev=-.25f,Angle=15,Warmth=-.22f});
        var second=LocalGrade!;
        check(second.Id!=radial.Id&&second.Keys.Keys[0]==start&&second.At(start,true).Opacity==0&&
            second.At(start+30,true).Opacity==.5f,"new sky mask fades from previous anchor");
        SeekTime(end);GradeFadeClick(GradeFade,e);
        check(LocalGrade!.At(end,true).Opacity==0&&AllGrades.Any(t=>ReferenceEquals(t,radial)),"fade isolated by mask identity");
        GradeParent.SelectedIndex=2;SeekTime(start);
        GradeAdd(GradeRadial,e);GradeChange(GradePoint.Neutral with{X=.42f,Y=.82f,RadiusX=.68f,Ev=.6f});
        SeekTime(mid);
        GradeKeyClick(GradeKey,e);GradeKeyClick(GradeKey,e);
        check(LocalGrade!.Keys.Count==(start>0?2:1)&&AllGrades.Length==4,"remove only selected key");
        GradeParent.SelectedIndex=1;
        check(LocalGrade?.Id==second.Id&&GradeList.SelectedIndex==1,"return to same mask after changing parent");
        GradeList.SelectedIndex=0;
        GradeJump(GradeNext,e);check(frameIndex==end,"next independent key");
        GradeJump(GradePrev,e);check(frameIndex==start,"previous independent key");
        SeekTime(mid);await timeSeekTask;
        await Task.Delay(120);
        check(LocalGrade!.Id==radial.Id&&timeLoaded==mid&&GradeCanvas.Visibility==Visibility.Visible&&
            GradeHost.ActualWidth>150&&gradeLane.Children.Count>1,$"selected track, guide={GradeCanvas.Visibility} inspector={GradeHost.ActualWidth} lane={gradeLane.Children.Count}");
        if(!overlayTime)TimeCompare(TimeMask,e);
        await timeSeekTask;
        await Snapshot("grade-mask.png");
        TimeCompare(TimeMask,e);await timeSeekTask;
        var snapshot=keys.Snapshot();
        check(!ReferenceEquals(snapshot.Grades![0].Keys.Values[0].Hsl,keys.Grades![0].Keys.Values[0].Hsl)
            &&snapshot.WithLight(old.Light!).Version==6&&snapshot.WithGrades([]).Version==5,"snapshot and version retention");
        bool Reject(params GradeTrack[] tracks)
        {
            try{TimeKeys.Validate(snapshot.WithGrades(tracks),current);return false;}
            catch(InvalidDataException){return true;}
        }
        check(Reject(radial,radial)&&Reject(radial.Set(0,first with{Curves=[]}))&&
            Reject(radial.Set(0,first with{Feather=float.NaN}))&&Reject(radial.Set(current.Count,first))&&
            Reject(Enumerable.Range(0,33).Select(_=>radial with{Id=Guid.NewGuid()}).ToArray()),"reject invalid masks and keys");
        var skyOnly=TimeKeys.Validate(TimeKeys.Create(current.Id).WithGrades([radial]),current);
        var frozen=await current.Read(mid,360,ct);
        await Task.Run(()=>{
            var ridge=current.PreviewRidge(frozen.Width,frozen.Height);
            var crossing=radial.Set(mid,first with{X=.5f,Y=.6f,RadiusX=2,RadiusY=2,Feather=.1f,Ev=1.5f});
            var across=current.Apply(frozen,skyOnly.WithGrades([crossing]),mid).Bgra;
            int unchangedGround=0,changedSky=0;
            for(int i=0;i<across.Length/4;i++)
            {
                bool same=across.AsSpan(i*4,3).SequenceEqual(frozen.Bgra.AsSpan(i*4,3));
                if(i/frozen.Width+.5>=ridge[i%frozen.Width])
                {
                    if(!same)throw new InvalidDataException("sky edit crossed ridge");
                    unchangedGround++;
                }
                else if(!same)changedSky++;
            }
            check(unchangedGround>0&&changedSky>0,$"oversized radial crosses ridge, ground untouched={unchangedGround}, sky changed={changedSky}");
            byte[]? previous=null;
            int spill=0,changedPixels=0,peak=0;
            for(int f=start;f<=end;f++)
            {
                var pixels=current.Apply(frozen,skyOnly,f).Bgra;
                for(int k=0;k<pixels.Length;k+=4)
                {
                    int i=k/4;
                    if(!pixels.AsSpan(k,3).SequenceEqual(frozen.Bgra.AsSpan(k,3)))
                    {
                        if(i/frozen.Width+.5>=ridge[i%frozen.Width])spill++;
                        else changedPixels++;
                    }
                    if(previous!=null)for(int c=k;c<k+3;c++)peak=Math.Max(peak,Math.Abs(previous[c]-pixels[c]));
                }
                previous=pixels;
            }
            check(spill==0&&changedPixels>100&&peak<=8,$"121 fixed frames, sky changes={changedPixels} ground leaks={spill} peak step={peak}/255");
        });

        string root=Path.Combine(args[3],"Grade-"+NewTimeName());
        Directory.CreateDirectory(root);
        log.WriteLine(root);
        string path=Path.Combine(root,"keyframes.json");
        snapshot.Write(path);
        var read=TimeKeys.Read(path,current);
        var source=new EditSource(current,read,null);
        var file=new EditProject([source],[new(source,start,end+1)],new(true,false)).Save(root,ct);
        var loaded=await EditProject.Load(file,_=>{},ct);
        var restored=loaded.Cuts[0].Source;
        check(loaded.Cuts[0].Start==start&&loaded.Cuts[0].Count==121&&restored.Keys.Version==6,
            "trimmed edit project with independent tracks");
        await Task.Run(async ()=>{
            var proxy=new EditProxy();
            var clock=Stopwatch.StartNew();
            int changed=0;
            var grading=new Stopwatch();
            for(int f=start;f<=end;f++)
            {
                var raw=await current.Read(f,1280,ct);
                grading.Start();
                var image=current.Apply(raw,snapshot,f);
                grading.Stop();
                if(!image.Bgra.SequenceEqual(raw.Bgra))changed++;
                if(f==mid)await Develop.SaveProxy(Path.Combine(root,"graded.jpg"),image,ct.ThrowIfCancellationRequested);
            }
            check(changed==121,$"real graded frames={changed} in {clock.ElapsedMilliseconds}ms including read, grade={grading.ElapsedMilliseconds}ms");
            foreach(int f in new[]{end,mid,start,end-1,start+1,mid})
            {
                var raw=await current.Read(f,1280,ct);
                var image=current.Apply(raw,snapshot,f);
                check((await proxy.Read(restored,f,ct)).Bgra.SequenceEqual(image.Bgra),
                    $"random access after project reload frame={f+1}");
            }
        });

        timeDirty=false;
        await OpenTime("",0,args[5..]);await timeStripTask;
        check(clip?.Source?.Raw==true&&keys.Mask!=null&&gradeTab==0,"open ordinary NEF "+TimeNotice.Text);
        var day=clip!;
        GradeTabClick(GradeColor,e);TimeCompare(TimeMask,e);await timeSeekTask;
        check(overlayTime&&GradeLayer==0&&GradeParent.SelectedIndex==0,"inspect sky matte without switching global grade");
        TimeCompare(TimeMask,e);await timeSeekTask;
        int j=day.Count/2;
        var layer=GradeTrack.Create(1,2,0,first with{RadiusY=1,RadiusX=1},0).Set(day.Count-1,last);
        var rawDay=await day.Read(j,1280,ct);
        var plain=TimeKeys.Create(day.Id) with{Mask=keys.Mask};
        var sky=day.Apply(rawDay,plain.WithGrades([layer]),j);
        int ground=0,leak=0;
        for(int k=0;k<keys.Mask!.Weights.Length;k++)
            if(keys.Mask.Weights[k]==0)
            {
                ground++;
                if(!sky.Bgra.AsSpan(k*4,3).SequenceEqual(rawDay.Bgra.AsSpan(k*4,3)))leak++;
            }
        check(ground>100&&leak==0&&!sky.Bgra.SequenceEqual(rawDay.Bgra),$"ordinary matte ground={ground} leaks={leak}");
        keys=keys.WithGrades([GradeTrack.Create(0,0,0,color,0),layer,
            GradeTrack.Create(2,1,0,GradePoint.Neutral with{Angle=180,Ev=.28f},0)]);
        var daySource=new EditSource(day,keys.Snapshot(),null);
        var dayFile=new EditProject([daySource],[new(daySource,0,day.Count)],new(true,false)).Save(root,ct);
        var reopened=(await EditProject.Load(dayFile,_=>{},ct)).Sources[0];
        var sample=day.Apply(rawDay,keys,j);
        check(reopened.Clip.Apply(rawDay,reopened.Keys,j).Bgra.SequenceEqual(sample.Bgra),"v6 ordinary project round-trip");
        var job=new MasterRender(day,keys.Snapshot(),j,j+1);
        await Task.Run(()=>job.Render(null,(f,image)=>{
            var q=Rebin(image,sample,true);
            double sum=0;
            for(int k=0;k<q.Bgra.Length;k++)if(k%4!=3)sum+=Math.Abs(q.Bgra[k]-sample.Bgra[k]);
            double mae=sum/(3d*q.Width*q.Height);
            check(mae<5&&f==j,$"NEF master {image.Width}x{image.Height} proxy MAE={mae:F4}/255");
        },_=>{},ct));
    }
}
