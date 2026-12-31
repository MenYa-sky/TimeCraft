using System.Security.Cryptography;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Compare the proxy the editor actually drew to a linear-light reduction
    // of the graded RGB16 frame delivered to the encoder. Codec error is not
    // included in these numbers. Check the resulting MP4 separately.
    readonly record struct StarMatch57(double Whole,double Sky,double Ground,double Edge,int P95,double Ev);
    static StarMatch57 Measure57(Frame reference,Frame sample,float[] ridge)
    {
        if(sample.Width!=reference.Width||sample.Height!=reference.Height||ridge.Length!=reference.Width)
            throw new IOException("取样画幅不一致");
        long[] hist=new long[256],sums=new long[3],counts=new long[3];
        for(int y=0;y<reference.Height;y++)
        for(int x=0;x<reference.Width;x++)
        {
            int at=(y*reference.Width+x)*4;
            int zone=Math.Abs(y+.5-ridge[x])<6?2:y+.5<ridge[x]?0:1;
            counts[zone]+=3;
            for(int k=0;k<3;k++)
            {
                int delta=Math.Abs(sample.Bgra[at+k]-reference.Bgra[at+k]);
                hist[delta]++;sums[zone]+=delta;
            }
        }
        int percentile=0;
        long total=counts.Sum(),sum=0;
        while(percentile<255&&(sum+=hist[percentile])<.95*total)percentile++;
        double Mean(int i)=>sums[i]/(double)Math.Max(1,counts[i]);
        return new(sums.Sum()/(double)total,Mean(0),Mean(1),Mean(2),percentile,
            LightCurve.Measure(sample)[0]-LightCurve.Measure(reference)[0]);
    }

    static TimeKeys NightGrade57(TimeKeys original,int n)
    {
        var keys=original.Snapshot();
        keys.Tracks[1][0]=new(.16f,.5f,.6f);
        keys.Tracks[1][n-1]=new(.36f,.5f,.6f);
        keys.Tracks[3][0]=new(.32f,.5f,.6f);
        keys.Tracks[3][n-1]=new(.17f,.5f,.6f);
        var sky=GradeTrack.Create(1,0,0,GradePoint.Neutral with{Warmth=-.07f,Saturation=.12f},0)
            .SetTone(20,0,.24f).SetTone(20,n-1,.34f).SetTone(21,0,.28f).SetTone(19,0,.12f);
        var radial=GradePoint.Neutral with{X=.45f,Y=.25f,Ev=.17f};
        var milkyWay=GradeTrack.Create(1,2,0,radial,0).Set(n-1,radial with{X=.5f,Ev=.08f});
        var slope=GradeTrack.Create(2,1,0,GradePoint.Neutral with{Y=.76f,Ev=.13f},0);
        return keys.WithGrades([sky,milkyWay,slope]);
    }

    async Task CheckNight57(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        string raw=args[1],survey=args[2];
        string root=Directory.CreateDirectory(Path.Combine(App.Results,"原片一致性-"+Guid.NewGuid().ToString("N"))).FullName;
        var all=await Task.Run(()=>SurveyCheck.Originals(raw));
        var review=await Task.Run(()=>ReadGuardArchive(survey,all,"",ct));
        bool flash=args[3]=="--flash";
        TimeClip current;
        if(flash)
        {
            var photos=all[(6776-6301)..(6793-6301)];
            var guide=await PrepareGuide(photos[3],ct);
            var protect=SurveyProtection.Map(review,photos,new(true,false,true));
            var plan=new BatchPlan(photos,new(2,3,45,guide.Result.Ridge!,false,protect.Lines),
                guide.Preview.PixelWidth,guide.Preview.PixelHeight,4);
            current=await RenderGuardPlan(plan,Path.Combine(root,"短闪"),ct);
        }
        else current=await Task.Run(()=>TimeClip.Open(args[3],ct));
        log.WriteLine("代理 "+current.Folder);
        int n=current.Count,mid=n/2;
        var original=await Task.Run(()=>current.Origin!.Bind(current,raw,ct));
        var centers=original.Inputs[original.Radius..(original.Radius+n)];
        check(!original.Legacy&&current.Scale==4&&current.Sky==5&&current.Land==(flash?7:5)&&
            current.Centers[mid]==(flash?"DSC_6784.NEF":"DSC_6538.NEF"),"原片范围、窗口、中心曝光与代理一一对应");
        if(flash)
        {
            var masks=current.Origin!.GroundMasks??throw new IOException("未记录地景实际取片");
            log.WriteLine("地景实际张数 "+string.Join(" ",masks.Select(m=>System.Numerics.BitOperations.PopCount((uint)m))));
            check(masks.Any(m=>m!=127)&&masks.All(m=>(m&8)!=0)&&
                (masks[mid+2]&(1<<1))==0&&(masks[mid]&(1<<5))==0,"红光曝光与暗帧不互相混入地景");
        }
        var pins=SurveyProtection.Map(review,centers,new(true,false,true));
        var ungraded=TimeKeys.Create(current.Id);
        var light=await Task.Run(()=>LayerLight.Analyze(current,ungraded,new Progress<int>(),ct,new(null,null,2,2),pins),ct);
        check(light.Layers!.Sky.Manual[mid]==1&&light.LayerEv(mid,true)==0&&
            (flash?light.Layers.Ground.Manual[mid]==1&&light.LayerEv(mid,false)==0:
            light.Layers.Ground.Manual[mid]==0&&current.MeteorProtected(mid)),"两次实测补偿，流星只标天空，光照标天地");
        var graded=NightGrade57(ungraded.WithLight(light),n);
        string recipe=Path.Combine(root,"星空配方.json");
        graded.Write(recipe);
        var saved=TimeKeys.Read(recipe,current);
        check(saved.Light!.Layers!.Sky.Manual.SequenceEqual(light.Layers.Sky.Manual)&&
            saved.Light.Layers.Ground.Manual.SequenceEqual(light.Layers.Ground.Manual),"工程帧映射与独立保护重开后逐帧一致");
        SetWorkspace(Workbench.Time);await OpenTime(current.Folder);await timeStripTask;await timeSeekTask;
        if(clip?.Id!=current.Id)throw new IOException(TimeNotice.Text);
        keys=saved;timeBatchOriginals=raw;TimeControls();SeekTime(mid);await timeSeekTask;
        await Snapshot(flash?"pulse57.png":"streak57.png");
        var frames=new Frame[n];
        for(int i=0;i<n;i++)
        {
            var view=await current.Read(i,1280,ct);
            frames[i]=current.Apply(view,saved,i);
            var direct=current.Apply(view,graded,i);
            check(frames[i].Bgra.SequenceEqual(direct.Bgra),$"配方保存前后预览像素不变 {i+1}");
        }
        if(flash)
        {
            static double Red(Frame f)
            {
                double sum=0;int count=0;
                for(int y=f.Height*148/160;y<f.Height*159/160;y++)
                for(int x=f.Width*8/240;x<f.Width*232/240;x++){
                    int p=4*(y*f.Width+x);sum+=f.Bgra[p+2]-f.Bgra[p+1];count++;
                }
                return sum/count;
            }
            double[] pulse=frames.Select(Red).ToArray();
            log.WriteLine("代理底部红绿差 "+string.Join(" ",pulse.Select(x=>x.ToString("F2"))));
            check(pulse[mid]>pulse[mid+2]+5&&pulse[mid+3]>pulse[mid+2]+5&&
                pulse[mid+2]<pulse[0]+4,"短闪前后地景没有连续拖红");
        }
        var settings=new VideoSettings(true,false);
        string? midDigest=null;
        double? last=null;
        var metrics=new List<StarMatch57>();
        var rows=new List<string>{"中心原片,像素宽,像素高,RGB平均绝对差,天空,地景,天地线两侧6px,绝对差P95,亮度差EV,天空补偿,地景补偿,天空人工锁,地景人工锁"};
        void Observe(int i,MasterImage image)
        {
            var proxy=frames[i];
            var reduced=Rebin(image,proxy);
            var score=Measure57(proxy,reduced,current.PreviewRidge(proxy.Width,proxy.Height));
            if(i==mid)midDigest=Convert.ToHexString(SHA256.HashData(image.Rgb16));
            metrics.Add(score);
            var row=FormattableString.Invariant($"{current.Centers[i]},{image.Width},{image.Height},{score.Whole:F4},{score.Sky:F4},{score.Ground:F4},{score.Edge:F4},{score.P95},{score.Ev:F5},{light.LayerEv(i,true):F6},{light.LayerEv(i,false):F6},{light.Layers.Sky.Manual[i]},{light.Layers.Ground.Manual[i]}");
            rows.Add(row);log.WriteLine(row);
            check(image.Width==current.Width&&image.Height==current.Height&&score.Whole<5&&score.Edge<8&&Math.Abs(score.Ev)<.15&&
                (last==null||Math.Abs(last.Value-score.Ev)<.10),"全幅、分界带及时间方向亮度差均在试算范围内");
            if(i==mid&&!flash)
            {
                var trail=original.Recipe.Active.First(t=>t.Index==i+original.Radius);
                double a=GuardContrast(proxy,trail),b=GuardContrast(reduced,trail);
                check(a>1&&b>1,$"弱亮线在代理和回算中可测  {a:F2} / {b:F2}");
            }
            last=score.Ev;
        }
        var job=new MasterRender(current,saved.Snapshot(),0,n);
        var movie=await Task.Run(()=>VideoExport.Export(job,settings,root,raw,_=>{},ct,inspect:Observe));
        await InspectVideo(movie,n,settings,log,check);
        File.WriteAllLines(Path.Combine(root,"画质核验.csv"),rows,new System.Text.UTF8Encoding(true));
        check(metrics.Count==n&&!Directory.EnumerateFiles(root,"*.tif*",SearchOption.AllDirectories).Any()&&
            !Directory.EnumerateFiles(root,"*.part",SearchOption.AllDirectories).Any(),"全段直接写入视频，无 TIFF 中间序列或临时残片");
        log.WriteLine($"汇总 对照帧 {metrics.Count}  RGB平均 {metrics.Average(m=>m.Whole):F4}  分界最高 {metrics.Max(m=>m.Edge):F4}  最大亮度差 {metrics.Max(m=>Math.Abs(m.Ev)):F5} EV");
        var proof=new MasterRender(current,saved.Snapshot(),mid,mid+1);
        var replay=await Task.Run(()=>proof.RenderProof(raw,null,_=>{},ct));
        check(midDigest!=null&&midDigest==Convert.ToHexString(SHA256.HashData(replay.Current.Rgb16)),
            "从单帧原片试算与从序列回算的中心帧 RGB16 逐字节相同");
        log.WriteLine("验收目录 "+root);
    }
}
