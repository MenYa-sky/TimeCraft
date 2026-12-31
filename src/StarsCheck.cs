namespace TimeCraft;

public sealed partial class MainWindow
{
    static void CheckStarGeometry(Action<bool,string> check)
    {
        var box=new TargetBox(100,100,160,160);
        var source=Enumerable.Range(0,36).Select(i=>new Star(115+25*(i%6),118+24*(i/6),100+i)).ToArray();
        var field=new StarField(600,400,source);
        var matcher=new StarMatcher(field,box);
        for(int i=1;i<=200;i++)
        {
            if(i is >=110 and <=112)
            {
                if(matcher.Next(field with{Stars=[]},default)!=null)throw new InvalidDataException("空星场误匹配");
                continue;
            }
            double turn=i*.18,scale=1+i*.001,a=scale*Math.Cos(turn*Math.PI/180),b=scale*Math.Sin(turn*Math.PI/180);
            var stars=source.Select((p,k)=>k%7==0?new Star(50+k,90,360):new Star(
                180+i*.45+a*(p.X-180)-b*(p.Y-180),180+i*.18+b*(p.X-180)+a*(p.Y-180),p.Flux*1.5)).Reverse().ToArray();
            var r=matcher.Next(field with{Stars=stars},default);
            if(r is not {} hit||Math.Abs(hit.Dx-i*.45)+Math.Abs(hit.Dy-i*.18)+Math.Abs(hit.Scale-scale)+Math.Abs(hit.Degrees-turn)>1e-6)
                throw new InvalidDataException($"偏离星点真值，第 {i} 帧");
        }
        check(true,"200 帧星点真值、变亮、干扰点及连续三帧遮挡恢复");
        var p=new GroupPose(.6,.6,1.5,172);
        var motion=new GroupMotion(.6,.6,600,400,new(){{0,p}});
        var result=TargetTrack.AnalyzeStars(field,i=>Task.FromResult(field with{Stars=source.Select(v=>{
            double a=1+.002*i,b=.006*i;
            return new Star(180+i*.3+a*(v.X-180)-b*(v.Y-180),180+b*(v.X-180)+a*(v.Y-180),v.Flux);
        }).ToArray()}),41,box,0,motion,true,1,false,(_,_,_)=>{},default).GetAwaiter().GetResult();
        var projected=result.Compose(new Dictionary<int,(double,double)>{{20,(1,-2)}});
        var end=result.Project(projected.At(40,true));
        var mid=result.Project(projected.At(20,true));
        check(result.Last==40&&Math.Abs(end.X-192)<1e-6&&Math.Abs(end.Y-180)<1e-6&&
            Math.Abs(mid.X-187)<.3&&Math.Abs(mid.Y-178)<.3&&projected.At(40,true).Degrees<0,
            "离心组锚、非单位起始姿态、跨过 180° 和局部修正");
    }

    async Task CheckStars37(string[] args,StreamWriter log,Action<bool,string> check)
    {
        bool review=args[0]=="--review39";
        bool wide=review||args[0] is "--wide38" or "--review40";
        if(wide)await Task.Run(()=>{SkyFitCheck.Check(check);WideMatcherCheck.Check(check);CheckProjection38(check);});
        else await Task.Run(()=>{PointMatcherCheck.Check(check);SimilarityPathCheck.Check(check);CheckStarGeometry(check);});
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.First();
        await ReturnToTime(cut.Source,wide?0:585);await timeStripTask;await timeSeekTask;
        GradeTabClick(GradeLocal,new());SelectTimeLayer(1);await timeSeekTask;
        GradeAdd(GradeRadial,new());await timeSeekTask;
        GradeChange(GradePoint.Neutral with{X=.5f,Y=wide?.36f:.338f,RadiusX=wide?.275f:.072f,RadiusY=wide?.19f:.09f,Ev=.6f});await timeSeekTask;
        if(wide){SeekTime(585);await timeSeekTask;}
        var member=LocalGrade!;
        check(member.Parent==1&&clip!.Count==1170,"门涯全段天空径向蒙版");
        BeginTargetClick(this,new());
        var s=tracking!;
        TargetModeChoice.SelectedIndex=wide?3:2;
        s.Box=wide?new(285,142,710,332):new(576,224,128,128);SyncTargetOptions();DrawTarget();
        await Snapshot(wide?"wide38-select.png":"stars37-select.png");
        await AnalyzeTarget(s);
        check(s.Result is {First:0,Last:1169}&&s.Result.Mode==(wide?TargetMode.Wide:TargetMode.Stars),$"1170 帧星点跟踪 {TargetStatus.Text} {TargetWarning.Text}");
        var track=s.Result!;
        var motion=s.Motion!;
        if(wide)ReviewWide(track,motion,log,check);else ReviewTrack37(track,motion,log,check);
        if(args[0]=="--review40"){await CheckSave40(s,args[2],log,check);return;}
        TargetScrub.Value=0;await targetSeekTask;
        FixTarget(s,1.25,-.75);DrawTarget();
        check(s.Motion!.At(0,true).Scale==motion.At(0,true).Scale&&s.Motion.At(0,true).Degrees==motion.At(0,true).Degrees&&
            Math.Abs((s.Motion.At(0,true).X-motion.At(0,true).X)*track.Width-1.25)<1e-8,"手工修正保留星群缩放和旋转");
        TargetUndoClick(this,new());await Snapshot(wide?"wide38.png":"stars37.png");
        if(review)
        {
            await CheckReview(s,check,log);
            motion=s.Motion!;
        }
        ApplyTarget(s);await timeSeekTask;
        check(LocalGrade?.Motion?.Same(motion)==true&&MotionLane,"星点群结果应用至天空局部蒙版");
        var current=clip!;
        var snapshot=keys.Snapshot();
        var json=Path.Combine(args[2],(review?"Review-":wide?"Wide-":"Stars-")+NewTimeName()+".json");
        var back=await Task.Run(()=>{snapshot.Write(json);return TimeKeys.Read(json,current);});
        log.WriteLine(json);
        check(motion.Same(back.Grades!.Single(g=>g.Id==member.Id).Motion),"星点组键配方重开");
        if(wide)
        {
            check(snapshot.ForStorage().Version==TimeKeys.TrackingVersion,"带跟踪记录的广角投影使用 v18 配方");
            int layer=Array.FindIndex(snapshot.Grades!,t=>t.Id==member.Id);
            await Task.Run(()=>{
                foreach(int testFrame in review?new[]{0,810,1169}:new[]{0,1169})
                {
                var a=ProofMask.Render(current,snapshot,testFrame,layer+5,current.Width,current.Height,default);
                var b=ProofMask.Render(current,back,testFrame,layer+5,current.Width,current.Height,default);
                check(a.SequenceEqual(b),$"广角蒙版原片 {current.Width}×{current.Height} 第 {testFrame+1} 帧回读相同");
                var projected=motion.Map(testFrame,true).Project(.5,.36);
                check(a[(int)(projected.Y*current.Height)*current.Width+(int)(projected.X*current.Width)]>190,"原片蒙版命中跟踪中心");
                }
            });
        }
        var source=cut.Source with{Keys=snapshot};
        var project=await Task.Run(()=>new EditProject([source],[new(source,0,current.Count)],new(true,false)).Save(args[2],default));
        log.WriteLine(project);
        var read=(await Task.Run(()=>EditProject.Load(project,_=>{},default))).Sources.Single();
        if(review)
        {
            await Task.Run(async ()=>{
                var forward=new EditProxy();
                var expected=new Dictionary<int,byte[]>();
                foreach(int i in Enumerable.Range(765,91))
                {
                    var image=await forward.Read(read,i,default);
                    expected[i]=System.Security.Cryptography.SHA256.HashData(image.Bgra);
                }
                var other=new EditProxy();
                for(int n=0;n<91;n++)
                {
                    int i=765+n*29%91;
                    var image=await other.Read(read,i,default);
                    if(!expected[i].SequenceEqual(System.Security.Cryptography.SHA256.HashData(image.Bgra)))
                        throw new InvalidDataException($"修正段乱序访问不一致，第 {i+1} 帧");
                }
                check(true,"修正段和两侧共 91 帧，顺序与乱序剪辑代理逐帧摘要一致");
            });
        }
        var proxy=new EditProxy();
        foreach(int i in review?new[]{1169,0,585,308,910,584,586,810,809,811,769,851}:new[]{1169,0,585,308,910,584,586})
        {
            var raw=await current.Read(i,1280,default);
            var image=await Task.Run(()=>current.Apply(raw,snapshot,i));
            check((await proxy.Read(read,i,default)).Bgra.SequenceEqual(image.Bgra),"剪辑工程重开逐字节对照 "+(i+1));
        }
    }

    static void ReviewTrack37(TargetTrack track,GroupMotion motion,StreamWriter log,Action<bool,string> check)
    {
        var path=Enumerable.Range(track.First,track.Last-track.First+1).Select(i=>track.Project(motion.At(i,true))).ToArray();
        double radius=double.Hypot(track.Box.Width,track.Box.Height)/2;
        double jerk=0;int worst=0;
        for(int i=1;i<path.Length-1;i++)
        {
            var p=path[i-1];var q=path[i];var r=path[i+1];
            double change=double.Hypot(r.X-2*q.X+p.X,r.Y-2*q.Y+p.Y)+radius*double.Hypot(r.Scale-2*q.Scale+p.Scale,
                q.Scale*Math.IEEERemainder(r.Degrees-2*q.Degrees+p.Degrees,360)*Math.PI/180);
            if(change>jerk){jerk=change;worst=i;}
        }
        log.WriteLine($"参考点 {track.Points.Length}，匹配 {track.Matches.Count}，最少 {track.Matches.Values.Min(h=>h.Inliers)} 点，最大拟合 RMS {track.Matches.Values.Max(h=>h.Rms):F3} px");
        foreach(int i in new[]{0,path.Length/2,path.Length-1})
        {
            var p=path[i];
            log.WriteLine($"第 {i+1} 帧中心 {p.X:F3},{p.Y:F3} 缩放 {p.Scale:F6} 角度 {p.Degrees:F4}°");
        }
        check(jerk<.8,$"逐帧中心及框角运动二阶差分指标最大 {jerk:F4} px（第 {worst+1} 帧），关键帧 {motion.Frames.Count}");
    }
}
