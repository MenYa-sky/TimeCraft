namespace TimeCraft;

internal sealed partial record TargetTrack
{
    void ValidatePose(int f,GroupPose pose)
    {
        var p=Project(pose);
        if(!pose.Valid||!Box.Visible(Mode,p.X-Box.Cx,p.Y-Box.Cy,Width,Height))
            throw new InvalidDataException($"第 {f+1} 帧目标或组中心超出画幅，请减小偏移");
    }

    static double Ramp(double t)
    {
        t=Math.Clamp(t,0,1);
        return t*t*(3-2*t);
    }

    // Interpolate only the correction. Easing the measured motion itself
    // would make the target decelerate at each key.
    internal GroupMotion Compose(IReadOnlyDictionary<int,(double X,double Y)> fixes)
    {
        var path=Automatic();
        if(fixes.Count==0)return path;
        var offsets=new SortedList<int,(double X,double Y)>{{Anchor,default}};
        foreach(var (f,value) in fixes)
        {
            if(f<First||f>Last||f==Anchor||!double.IsFinite(value.X)||!double.IsFinite(value.Y))
                throw new InvalidDataException("不能在此帧修正跟踪位置");
            offsets[f]=value;
        }
        var keys=path.Keys;
        var eases=path.Eases??new();
        void Put(int frame,double x,double y)
        {
            var p=path.At(frame,Smooth);
            p=p with{X=p.X+x/Width,Y=p.Y+y/Height};
            ValidatePose(frame,p);
            keys[frame]=p;
            if(frame<Last)eases[frame]=MotionEase.Linear;
        }
        offsets.TryAdd(First,default);offsets.TryAdd(Last,default);
        for(int i=1;i<offsets.Count;i++)
        {
            int a=offsets.Keys[i-1],b=offsets.Keys[i];
            var l=offsets.Values[i-1];var r=offsets.Values[i];
            // Two nearby anchors share a smooth transition. Farther apart,
            // each influence fades back to the measured path in 12 frames.
            for(int f=a;f<=b;f++)
            {
                bool left=fixes.ContainsKey(a),right=fixes.ContainsKey(b);
                if(!(left&&f-a<=12||right&&b-f<=12))continue;
                double u=Ramp((double)(f-a)/Math.Min(12,b-a));
                double v=Ramp((double)(b-f)/Math.Min(12,b-a));
                if(left&&right&&b-a<=24){u=Ramp((double)(f-a)/(b-a));v=1-u;}
                Put(f,l.X*(1-u)+r.X*(1-v),l.Y*(1-u)+r.Y*(1-v));
            }
        }
        return path with{Keys=keys,Eases=eases};
    }

    // A single bad match must not be spread across the 31-frame filter.
    static bool IsolatedJump(SkyMap a,SkyMap b,SkyMap c,TargetBox box,int w,int h,double k)
    {
        int outliers=0;
        for(int j=0;j<9;j++)
        {
            double x=(box.X+box.Width*(j%3)*.5)/w,y=(box.Y+box.Height*(j/3)*.5)/h;
            var l=SkyLens.Project(a,x,y,k,(double)w/h);
            var p=SkyLens.Project(b,x,y,k,(double)w/h);
            var r=SkyLens.Project(c,x,y,k,(double)w/h);
            double speed=.5*double.Hypot((l.X-r.X)*w,(l.Y-r.Y)*h);
            double error=double.Hypot((p.X-(l.X+r.X)*.5)*w,(p.Y-(l.Y+r.Y)*.5)*h);
            if(error>2.5+1.8*speed&&++outliers>=3)return true;
        }
        return false;
    }

    void CheckRange(int first,int last)
    {
        if(first<First||last>Last||first>=last)throw new InvalidDataException("请在跟踪范围内选择至少两帧");
    }

    // Keep the base motion under every manual pin unchanged. The same
    // offsets can then be applied again without a second translation.
    TargetTrack Splice(int first,int last,Func<int,GroupPose> at,IEnumerable<int> pins,CancellationToken ct)
    {
        var old=Automatic();
        var keys=old.Keys;
        var eases=old.Eases??new();
        var fixedFrames=pins.Append(Anchor).Order().ToArray();
        int next=0;
        // Splitting an eased segment changes its time parameter. Preserve
        // the original samples up to the nearest existing boundary keys.
        int left=old.Frames.LastOrDefault(f=>f<first,First);
        int right=old.Frames.FirstOrDefault(f=>f>last,Last);
        if(left<First||old.EaseAt(left)==MotionEase.Linear)left=Math.Max(First,first-1);
        if(right>Last||old.EaseAt(old.Frames.Last(f=>f<=last))==MotionEase.Linear)right=Math.Min(Last,last+1);
        for(int i=left;i<=right;i++)
        {
            ct.ThrowIfCancellationRequested();
            var pose=old.At(i,Smooth);
            while(next<fixedFrames.Length&&fixedFrames[next]<i)next++;
            int distance=Math.Min(next>0?i-fixedFrames[next-1]:int.MaxValue,
                next<fixedFrames.Length?fixedFrames[next]-i:int.MaxValue);
            double weight=Ramp(distance/10d);
            int fade=Math.Clamp((last-first+1)/3,1,12);
            if(first>First)weight=Math.Min(weight,Ramp((i-first+1d)/fade));
            if(last<Last)weight=Math.Min(weight,Ramp((last-i+1d)/fade));
            if(weight>0)
            {
                var p=at(i);
                pose=weight>=1?p:new GroupPose(
                    pose.X+weight*(p.X-pose.X),pose.Y+weight*(p.Y-pose.Y),
                    pose.Scale*Math.Pow(p.Scale/pose.Scale,weight),
                    Math.IEEERemainder(pose.Degrees+weight*Math.IEEERemainder(p.Degrees-pose.Degrees,360),360))
                    {Warp=SkyWarp.Blend(pose.Warp,p.Warp,weight)};
                ValidatePose(i,pose);
            }
            keys[i]=pose;
            if(i<Last&&(i<right||!old.Frames.Contains(i)))eases[i]=MotionEase.Linear;
        }
        var path=old with{Keys=keys,Eases=eases};
        return this with{Refined=path,WideKeys=Mode==TargetMode.Wide?path:null};
    }

    internal async Task<TargetTrack> RefitWide(StarField reference,Func<int,Task<StarField>> read,int first,int last,
        IEnumerable<int> pins,Action<int,int,int> report,CancellationToken ct)
    {
        CheckRange(first,last);
        var measured=await WideRefit.Measure(this,reference,read,first,last,report,ct).ConfigureAwait(false);
        var fits=new Dictionary<int,SkyFit>(Fits);
        var excluded=new HashSet<int>(Excluded);
        var old=Automatic();
        // Reuse existing observations for filter support outside the window.
        // The image reader never has to seek there.
        int a=Math.Max(First,first-15),b=Math.Min(Last,last+15);
        SkyMap Prior(int i)=>old.At(i,Smooth).Warp!.Map;
        var maps=new List<SkyMap>();
        for(int i=a;i<=b;i++)
        {
            if(i>=first&&i<=last&&i!=Anchor)
            {
                fits.Remove(i);
                excluded.Remove(i);
                if(measured.TryGetValue(i,out var fit))fits[i]=fit;
            }
            maps.Add(i==Anchor?SkyMap.Identity:fits.TryGetValue(i,out var hit)?hit.Map:Prior(i));
        }
        for(int i=Math.Max(first,a+1);i<=Math.Min(last,b-1);i++)
        {
            if(!fits.ContainsKey(i)||i-1!=Anchor&&!fits.ContainsKey(i-1)||i+1!=Anchor&&!fits.ContainsKey(i+1))continue;
            int j=i-a;
            if(!IsolatedJump(maps[j-1],maps[j],maps[j+1],Box,Width,Height,Lens))continue;
            fits.Remove(i);excluded.Add(i);
        }
        if(!measured.Keys.Any(fits.ContainsKey))throw new InvalidDataException("选段内没有可靠的星区匹配，原轨迹已保留");
        // Only bridge bounded gaps with observations on both sides.
        bool Known(int i)=>i==Anchor||fits.ContainsKey(i);
        for(int i=first;i<=last;i++)
        {
            if(Known(i))continue;
            int start=i;
            while(i<=last&&!Known(i))i++;
            bool bridge=i-start<=MaxCloud&&start>a&&i<=b&&Known(start-1)&&Known(i);
            for(int j=start;j<i;j++)maps[j-a]=bridge?
                SkyMap.CenterMix(maps[start-1-a],maps[i-a],(double)(j-start+1)/(i-start+1)):Prior(j);
        }
        var stable=FilterWide(maps,ct,false);
        var pre=Original.Placement(Original.At(Anchor,Smooth)).Flat;
        GroupPose Pose(int i)=>new SkyWarp(stable[i-a],Lens,(double)Width/Height,pre,SkyMap.Identity).Pose(Original);
        var next=this with{Fits=fits,Excluded=excluded,Bridged=Last-First-fits.Count,
            Rejected=Rejected-Excluded.Count+excluded.Count};
        return next.Splice(first,last,Pose,pins,ct);
    }

    internal async Task<TargetTrack> Retrack(TimeClip clip,Frame reference,int first,int last,
        IEnumerable<int> pins,Action<int,int,int> report,CancellationToken ct)
    {
        CheckRange(first,last);
        if(Mode==TargetMode.Wide)
        {
            StarField Detect(Frame f)=>StarField.Detect(f.Bgra,f.Width,f.Height,ct);
            return await RefitWide(Detect(reference),async i=>Detect(await clip.Read(i,1280,ct).ConfigureAwait(false)),
                first,last,pins,report,ct).ConfigureAwait(false);
        }
        var path=Automatic();
        var best=TrackingQuality.Evaluate(this,path).Where(q=>q.Frame>=first&&q.Frame<=last&&!q.Warning)
            .OrderByDescending(q=>q.Frame==Anchor).ThenByDescending(q=>q.Confidence).FirstOrDefault();
        if(best==null)throw new InvalidDataException("请扩大选段，包含至少一帧可靠匹配");
        int seed=best.Frame;
        var center=Project(path.At(seed,Smooth));
        var box=Box with{X=(int)Math.Round(center.X-Box.Width*.5),Y=(int)Math.Round(center.Y-Box.Height*.5)};
        var frame=seed==Anchor?reference:await clip.Read(seed,1280,ct).ConfigureAwait(false);
        var local=await Analyze(clip,frame,box,seed,path,Smooth,0,true,report,ct,Mode,(first,last)).ConfigureAwait(false);
        if(local.Partial)throw new InvalidDataException("选段未能完整匹配，请缩短区间或添加人工锚点");
        var matches=new Dictionary<int,SimilarityHit>(Matches);
        var excluded=new HashSet<int>(Excluded);
        for(int i=first;i<=last;i++)
        {
            if(i==seed)continue;
            matches.Remove(i);excluded.Remove(i);
            if(local.Excluded.Contains(i))excluded.Add(i);
            if(!local.Matches.TryGetValue(i,out var m))continue;
            // Convert measurements about the local box back to the global reference.
            var (sin,cos)=Math.SinCos(m.Degrees*Math.PI/180);
            double dx=center.X-box.Cx,dy=center.Y-box.Cy;
            matches[i]=m with{
                Dx=box.Cx+m.Dx+m.Scale*(cos*dx-sin*dy)-Box.Cx,
                Dy=box.Cy+m.Dy+m.Scale*(sin*dx+cos*dy)-Box.Cy,
                Scale=m.Scale*center.Scale,Degrees=Math.IEEERemainder(m.Degrees+center.Degrees,360)};
        }
        var motion=local.Automatic();
        var next=this with{Matches=matches,Excluded=excluded,Rejected=Rejected-Excluded.Count+excluded.Count,
            Bridged=Last-First-Enumerable.Range(First,Last-First+1).Count(i=>matches.ContainsKey(i)&&!excluded.Contains(i))};
        return next.Splice(first,last,i=>motion.At(i,Smooth),pins,ct);
    }
}
