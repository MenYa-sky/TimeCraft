namespace TimeCraft;

public sealed partial class MainWindow
{
    static (double X,double Y)[] Grid38(TargetBox box)=>
        (from y in new[]{.1,.5,.9} from x in new[]{.1,.5,.9}
            select (box.X+box.Width*x,box.Y+box.Height*y)).ToArray();

    static (double X,double Y) Sample38(GroupMotion motion,int i,(double X,double Y) p)
    {
        var r=motion.Map(i,true).Project(p.X/motion.Width,p.Y/motion.Height);
        return (r.X*motion.Width,r.Y*motion.Height);
    }

    static void CheckProjection38(Action<bool,string> check)
    {
        const int w=320,h=200;
        var model=new SkyMap(1.06,.04,.08,-.03,1.04,.03,.17,-.035);
        var group=new GroupMotion(.4,.5,w,h,new());
        var warp=new SkyWarp(model,-1.7,(double)w/h,SkyMap.Identity,SkyMap.Identity);
        var pose=warp.Pose(group);
        var current=group.Set(1,pose).Map(1,true);
        var back=current.Inverse();
        var p=current.Project(.72,.38);var q=back.Project(p.X,p.Y);
        check(double.Hypot(q.X-.72,q.Y-.38)<1e-9&&pose.Warp!=null,"带径向校正的组姿态正逆映射");
        var source=new byte[w*h];
        for(int y=68;y<84;y++)Array.Fill(source,(byte)255,y*w+222,16);
        var before=source.ToArray();
        var moved=current.Warp(source,w,h,0,default);
        int at=(int)(p.Y*h)*w+(int)(p.X*w);
        check(moved[at]>240&&source.SequenceEqual(before)&&moved.SequenceEqual(current.Warp(source,w,h,0,default)),
            "栅格广角变换命中投影点，保留源平面，重复计算一致");
        var edited=new byte[w*h];
        new RepairStroke(1,6,10,[new(p.X*w,p.Y*h)]).Apply(edited,w,h,default,pose:current);
        check(edited[76*w+230]>240,"在投影画面修正原始蒙版");
        var invalid=pose with{Warp=warp with{K=-5}};
        check(!invalid.Valid&&!(pose with{Warp=warp with{Map=default}}).Valid,"拒绝损坏的镜头参数和奇异矩阵");
    }

    static void ReviewWide(TargetTrack track,GroupMotion motion,StreamWriter log,Action<bool,string> check)
    {
        double maximum=0;
        int worst=0;
        foreach(var p in Grid38(track.Box))
        {
            var a=Sample38(motion,track.First,p);
            var b=Sample38(motion,track.First+1,p);
            for(int i=track.First+2;i<=track.Last;i++)
            {
                var c=Sample38(motion,i,p);
                double jitter=double.Hypot(a.X-2*b.X+c.X,a.Y-2*b.Y+c.Y);
                if(!double.IsFinite(jitter))throw new InvalidDataException("星区超出投影范围");
                if(jitter>maximum){maximum=jitter;worst=i;}
                a=b;b=c;
            }
        }
        log.WriteLine($"广域 {track.First+1}..{track.Last+1}，k={track.Lens:F3}，{track.Points.Length} 颗，{track.Fits.Count} 实测，补 {track.Bridged}，重定位 {track.Recovered}，{motion.Frames.Count} 键");
        log.WriteLine($"至少 {track.Fits.Values.Min(p=>p.Regions)} 区、{track.Fits.Values.Min(p=>p.Inliers)} 颗，校正坐标最大拟合残差 {track.Fits.Values.Max(p=>p.Rms):F3}");
        check(maximum<.65,$"九位置运动二阶差分最大 {maximum:F4} px，第 {worst} 帧");
    }

    static async Task CheckWideRaw(StarField[] fields,StackInput[] inputs,StreamWriter log,Action<bool,string> check)
    {
        const int w=1620,h=1080,anchor=600;
        var box=new TargetBox(360,180,900,420);
        var reference=fields[anchor];
        var original=new GroupMotion(.5,390d/h,w,h,new());
        async Task<TargetTrack> Run(bool clouds)
        {
            Task<StarField> Read(int i)
            {
                var f=fields[i];
                if(clouds)
                {
                    if(i is >=310 and <355 or >=780 and <840)f=f with{Stars=[]};
                    if(i is >=930 and <990)f=f with{Stars=f.Stars.Where(p=>p.X<820||p.X>1140).ToArray()};
                }
                return Task.FromResult(f);
            }
            return await TargetTrack.AnalyzeWide(reference,Read,fields.Length,box,anchor,original,true,0,false,(_,_,_)=>{},default);
        }
        var track=await Run(false);
        var motion=track.Compose(new Dictionary<int,(double,double)>());
        ReviewWide(track,motion,log,check);
        check(!track.Partial&&track.Fits.Count==1199,"原始序列双向匹配全部 1199 帧");
        var obscured=await Run(true);
        var restored=obscured.Compose(new Dictionary<int,(double,double)>());
        ReviewWide(obscured,restored,log,check);
        check(!obscured.Partial&&obscured.Recovered==2&&obscured.Bridged==105&&
            obscured.Fits.ContainsKey(309)&&obscured.Fits.ContainsKey(840),"模拟两段完全遮挡后首个可见帧重定位，另有局部遮挡 60 帧");
        double gap=0,recovery=0,partial=0;
        var comparisons=new List<double>();
        var baseline=new List<double>();
        foreach(var p in Grid38(box))
        {
            var local=new TargetBox((int)p.X-75,(int)p.Y-75,150,150);
            foreach(int sign in new[]{-1,1})
            {
                var matcher=new StarMatcher(reference,local);
                int misses=0;
                for(int i=anchor+sign;i>=0&&i<fields.Length;i+=sign)
                {
                    var a=Sample38(motion,i,p);var b=Sample38(restored,i,p);
                    double delta=double.Hypot(a.X-b.X,a.Y-b.Y);
                    if(i is >=310 and <355 or >=780 and <840)gap=Math.Max(gap,delta);
                    if(i is 309 or 840)recovery=Math.Max(recovery,delta);
                    if(i is >=930 and <990)partial=Math.Max(partial,delta);
                    if(misses>3)continue;
                    if(matcher.Next(fields[i],default) is not {} hit){misses++;continue;}
                    misses=0;
                    var pose=motion.At(i,true);
                    var simple=motion.Affine(pose).Pixel(p.X,p.Y,w,h);
                    double x=p.X+hit.Dx,y=p.Y+hit.Dy;
                    comparisons.Add(double.Hypot(a.X-x,a.Y-y));
                    baseline.Add(double.Hypot(simple.X-x,simple.Y-y));
                }
            }
        }
        comparisons.Sort();baseline.Sort();
        int n=comparisons.Count;
        check(gap<3&&recovery<2&&partial<3,$"九点对照无遮挡轨迹，完全遮挡期最大 {gap:F3}，重定位帧 {recovery:F3}，局部遮挡 {partial:F3} px");
        check(n>7000&&comparisons[n/2]<baseline[n/2],$"与九个局部星群中心比较 {n} 次，单一相似变换中位 {baseline[n/2]:F3}、P95 {baseline[n*95/100]:F3}，广域中位 {comparisons[n/2]:F3}、P95 {comparisons[n*95/100]:F3}，最大 {comparisons[^1]:F3} px");
        using var worker=new Develop(inputs[0].Path);
        foreach(int i in new[]{0,300,600,900,1199})
        {
            var image=(await worker.LandscapeAsync(inputs[i],default)).Image;
            var field=StarField.Detect(image.Bgra,image.Width,image.Height,default);
            var distances=new List<double>();var used=new HashSet<Star>();
            foreach(var p in track.Points)
            {
                var projected=Sample38(motion,i,p);
                double D(Star s)=>double.Hypot(s.X-projected.X*image.Width/w,s.Y-projected.Y*image.Height/h);
                var near=field.Stars.MinBy(D);
                if(D(near)<6&&used.Add(near))distances.Add(D(near));
            }
            distances.Sort();
            check(distances.Count>100&&distances[distances.Count/2]<3,$"RAW 显影 {inputs[i].Path.Split(Path.DirectorySeparatorChar)[^1]} {image.Width}×{image.Height}，6 px 内唯一近邻 {distances.Count}，中位 {distances.ElementAtOrDefault(distances.Count/2):F3} px");
        }
    }
}
