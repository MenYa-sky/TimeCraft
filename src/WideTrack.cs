namespace TimeCraft;

internal sealed partial record TargetTrack
{
    internal GroupMotion? WideKeys {get;init;}
    internal Dictionary<int,SkyFit> Fits {get;init;}=new();
    internal int Recovered {get;init;}
    internal double Lens {get;init;}
    const int MaxCloud=90;

    internal static async Task<TargetTrack> AnalyzeWide(StarField reference,Func<int,Task<StarField>> read,int count,
        TargetBox box,int anchor,GroupMotion original,bool smooth,int direction,bool replace,Action<int,int,int> progress,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (first,last)=Limits(original,anchor,count,direction,replace);
        if(first==last)throw new InvalidDataException("没有可分析的帧，请调整跟踪方向或替换设置");
        int w=original.Width,h=original.Height;
        var start=original.At(anchor,smooth);
        var initial=original.Placement(start);
        if(start.Warp!=null&&initial.Map!=SkyMap.Identity)
            throw new InvalidDataException("请在原广角跟踪参考帧重新分析，或先清除组动画，避免叠加镜头校正");
        var pre=initial.Flat;
        // Estimate the lens once on the side with more frames. Keep only this
        // short prefix in memory and reuse its detections for the actual fit.
        int sign=last-anchor>=anchor-first?1:-1;
        var calibration=new WideMatcher(reference,box);
        var prefix=new Dictionary<int,StarField>();
        int done=0;
        for(int n=1;n<=Math.Min(100,Math.Max(last-anchor,anchor-first));n++)
        {
            int i=anchor+sign*n;
            var field=await read(i).ConfigureAwait(false);
            prefix[i]=field;
            calibration.Next(field,ct);
            progress(++done,last-first,i);
        }
        double k=SkyLens.Estimate(calibration.LastPairs,w,h,ct);
        var fits=new Dictionary<int,SkyFit>();
        var excluded=new HashSet<int>();
        int recovered=0,bridged=0,rejected=0;
        var poses=new SortedList<int,GroupPose>();
        GroupPose Place(SkyMap map)=>new SkyWarp(map,k,(double)w/h,pre,SkyMap.Identity).Pose(original);
        poses[anchor]=start with{Warp=new(SkyMap.Identity,k,(double)w/h,pre,pre.Inverse())};
        foreach(int step in new[]{sign,-sign})
        {
            int end=step<0?first:last;
            if(end==anchor)continue;
            var tracker=new WideMatcher(reference,box,k);
            var maps=new List<SkyMap>{SkyMap.Identity};
            int gap=0;
            for(int i=anchor+step;step<0?i>=end:i<=end;i+=step)
            {
                ct.ThrowIfCancellationRequested();
                if(!prefix.Remove(i,out var field))
                {
                    field=await read(i).ConfigureAwait(false);
                    progress(++done,last-first,i);
                }
                var hit=tracker.Next(field,ct);
                if(hit==null||!hit.Map.Valid||!hit.Map.Inverse().Valid)
                {
                    if(++gap>MaxCloud)break;
                    continue;
                }
                var p=SkyLens.Project(hit.Map,start.X,start.Y,k,(double)w/h);
                if(!(p.X is >=0 and <=1&&p.Y is >=0 and <=1))break;
                if(gap!=0)
                {
                    // Never extrapolate a trailing cloud. The far endpoint
                    // must be independently supported by multiple star regions.
                    var left=maps[^1];
                    for(int j=1;j<=gap;j++)maps.Add(SkyMap.CenterMix(left,hit.Map,(double)j/(gap+1)));
                    bridged+=gap;recovered++;gap=0;
                }
                fits[i]=hit;
                maps.Add(hit.Map);
            }
            rejected+=gap;
            if(maps.Count==1)continue;
            for(int j=1;j+1<maps.Count;j++)
            {
                int i=anchor+j*step;
                if(!fits.ContainsKey(i)||!fits.ContainsKey(i+step)||j>1&&!fits.ContainsKey(i-step))continue;
                if(!IsolatedJump(maps[j-1],maps[j],maps[j+1],box,w,h,k))continue;
                maps[j]=SkyMap.CenterMix(maps[j-1],maps[j+1],.5);
                fits.Remove(i);excluded.Add(i);rejected++;bridged++;
            }
            var stable=FilterWide(maps,ct);
            var dense=stable.Select(Place).ToArray();
            dense[0]=poses[anchor];
            // Compare the actual group interpolator against nine projected
            // locations. A centre-only tolerance can miss large edge errors.
            void Segment(int a,int b)
            {
                ct.ThrowIfCancellationRequested();
                int fa=anchor+a*step,fb=anchor+b*step;
                bool split=b-a>48;
                if(!split&&b>a+1)
                {
                    var path=original with{Keys=new(){{fa,dense[a]},{fb,dense[b]}},Eases=null};
                    for(int i=a+1;i<b&&!split;i++)
                    {
                        var approx=path.Placement(path.At(anchor+i*step,false));
                        var actual=original.Placement(dense[i]);
                        for(int j=0;j<9;j++)
                        {
                            var q=pre.Inverse().Project((box.X+box.Width*(j%3)*.5)/w,(box.Y+box.Height*(j/3)*.5)/h);
                            var l=actual.Project(q.X,q.Y);var r=approx.Project(q.X,q.Y);
                            if(double.Hypot((l.X-r.X)*w,(l.Y-r.Y)*h)>.25){split=true;break;}
                        }
                    }
                }
                if(split){int m=(a+b)/2;Segment(a,m);Segment(m,b);}
                else poses[fb]=dense[b];
            }
            Segment(0,dense.Length-1);
        }
        if(poses.Count<2)throw new InvalidDataException("未找到可靠的跨区匹配。请避开山脊和云层，扩大星空选框。");
        var samples=poses.Keys.Select(i=>new TrackObservation(i,0,0,1)).ToArray();
        return new(anchor,box,w,h,original,smooth,samples,bridged,rejected,first,last)
        {
            Mode=TargetMode.Wide,WideKeys=original with{Keys=poses,Eases=null},Lens=k,
            Fits=fits,Excluded=excluded,Recovered=recovered,Points=calibration.Points
        };
    }

    static SkyMap[] FilterWide(List<SkyMap> path,CancellationToken ct,bool startsAtReference=true)
    {
        var result=new SkyMap[path.Count];
        // Symmetric triangular window, with linear extrapolation at the ends.
        // The reference stays exactly fixed, including after a reverse pass.
        int n=Math.Min(15,(path.Count-1)/2);
        for(int i=0;i<path.Count;i++)
        {
            if(i%64==0)ct.ThrowIfCancellationRequested();
            int center=Math.Clamp(i,n,path.Count-1-n);
            double sum=0,second=0;
            for(int j=-n;j<=n;j++){double weight=n+1-Math.Abs(j);sum+=weight;second+=weight*j*j;}
            double a=0,b=0,c=0,d=0,e=0,f=0,g=0,h=0,z=0;
            for(int j=-n;j<=n;j++)
            {
                var p=path[center+j];
                double weight=(n+1-Math.Abs(j))*(1/sum+(second==0?0:(i-center)*j/second))/(1+.5*(p.G+p.H));
                a+=weight*p.A;b+=weight*p.B;c+=weight*p.C;d+=weight*p.D;
                e+=weight*p.E;f+=weight*p.F;g+=weight*p.G;h+=weight*p.H;z+=weight;
            }
            result[i]=i==0&&startsAtReference?SkyMap.Identity:new SkyMap(a/z,b/z,c/z,d/z,e/z,f/z,g/z,h/z);
        }
        return result;
    }

    internal SkyWarp FrameWarp(GroupPose pose)
    {
        var start=Original.Placement(Original.At(Anchor,Smooth));
        var current=Original.Placement(pose);
        return current with{Pre=start.Flat.Inverse().Then(current.Pre)};
    }
}
