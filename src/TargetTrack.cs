namespace TimeCraft;

internal readonly record struct TargetBox(int X,int Y,int Width,int Height)
{
    internal bool Allowed(TargetMode mode)=>mode==TargetMode.Translation
        ? Width is >=20 and <=240&&Height is >=20 and <=240 : mode==TargetMode.Wide?Width>=240&&Height>=140:Width is >=64 and <=640&&Height is >=64 and <=640;
    internal bool Visible(TargetMode mode,double dx,double dy,int w,int h)=>mode==TargetMode.Translation
        ? Contains(dx,dy,w,h) : Cx+dx>=0&&Cy+dy>=0&&Cx+dx<=w&&Cy+dy<=h;
    internal double Cx=>X+Width*.5;
    internal double Cy=>Y+Height*.5;
    internal bool Contains(double dx,double dy,int w,int h)=>
        X+dx>=0&&Y+dy>=0&&X+Width+dx<=w&&Y+Height+dy<=h;
}

internal enum TargetMode { Translation,Points,Stars,Wide }
internal readonly record struct SimilarityHit(double Dx,double Dy,double Scale,double Degrees,double Confidence,int Inliers,double Rms);

// All measurements are absolute offsets from the selected frame. Neither
// the transformed matte nor its changing centroid is used as tracking input.
internal sealed partial record TargetTrack(int Anchor,TargetBox Box,int Width,int Height,GroupMotion Original,bool Smooth,
    TrackObservation[] Samples,int Bridged,int Rejected,int RequestedFirst,int RequestedLast)
{
    internal HashSet<int> Excluded {get;init;}=new();
    internal TargetMode Mode {get;init;}
    internal (double X,double Y)[] Points {get;init;}=[];
    internal Dictionary<int,SimilarityHit> Matches {get;init;}=new();
    internal int First=>Samples[0].Frame;
    internal int Last=>Samples[^1].Frame;
    internal bool Partial=>First!=RequestedFirst||Last!=RequestedLast;
    internal int Replaced=>Original.Frames.Count(f=>f>=First&&f<=Last&&f!=Anchor);

    internal static (int First,int Last) Limits(GroupMotion original,int anchor,int count,int direction,bool replace)
    {
        int first=direction>0?anchor:0,last=direction<0?anchor:count-1;
        if(!replace)
            foreach(int f in original.Frames)
            {
                if(f<anchor)first=Math.Max(first,f+1);
                if(f>anchor){last=Math.Min(last,f-1);break;}
            }
        return (first,last);
    }

    internal static async Task<TargetTrack> Analyze(TimeClip clip,Frame reference,TargetBox box,int anchor,
        GroupMotion original,bool smooth,int direction,bool replace,Action<int,int,int> progress,CancellationToken ct,
        TargetMode mode=TargetMode.Translation,(int First,int Last)? range=null)
    {
        ct.ThrowIfCancellationRequested();
        int w=reference.Width,h=reference.Height;
        if(!box.Allowed(mode)||anchor<0||anchor>=clip.Count||w!=original.Width||h!=original.Height||!box.Contains(0,0,w,h))
            throw new InvalidDataException("选框尺寸或跟踪画幅无效，请重新框选");
        if(mode==TargetMode.Wide||mode==TargetMode.Stars&&range==null)
        {
            StarField Detect(Frame frame)=>StarField.Detect(frame.Bgra,frame.Width,frame.Height,ct);
            if(mode==TargetMode.Wide)
                return await AnalyzeWide(Detect(reference),async i=>Detect(await clip.Read(i,1280,ct).ConfigureAwait(false)),
                    clip.Count,box,anchor,original,smooth,direction,replace,progress,ct).ConfigureAwait(false);
            return await AnalyzeStars(Detect(reference),async i=>Detect(await clip.Read(i,1280,ct).ConfigureAwait(false)),
                clip.Count,box,anchor,original,smooth,direction,replace,progress,ct).ConfigureAwait(false);
        }
        return await Follow(clip.Count,box,anchor,original,smooth,direction,replace,progress,ct,mode,()=>
        {
            var stars=mode==TargetMode.Stars?new StarMatcher(StarField.Detect(reference.Bgra,w,h,ct),box):null;
            var single=mode==TargetMode.Translation?new TargetMatcher(reference,box.X,box.Y,box.Width,box.Height):null;
            var multi=mode==TargetMode.Points?new PointMatcher(reference,box):null;
            async Task<SimilarityHit?> Measure(int i)
            {
                var frame=await clip.Read(i,1280,ct).ConfigureAwait(false);
                if(frame.Width!=w||frame.Height!=h)throw new InvalidDataException($"第 {i+1} 帧的跟踪画幅发生变化");
                if(stars!=null)return stars.Next(StarField.Detect(frame.Bgra,w,h,ct),ct);
                if(multi!=null)return multi.Next(frame,ct);
                return single!.Next(frame,ct) is {} hit?new(hit.Dx,hit.Dy,1,0,hit.Confidence,1,0):null;
            }
            return (multi?.Points??stars?.Points??[],Measure);
        },range).ConfigureAwait(false);
    }

    internal static Task<TargetTrack> AnalyzeStars(StarField reference,Func<int,Task<StarField>> read,int count,
        TargetBox box,int anchor,GroupMotion original,bool smooth,int direction,bool replace,Action<int,int,int> progress,CancellationToken ct)
        =>Follow(count,box,anchor,original,smooth,direction,replace,progress,ct,TargetMode.Stars,()=>
        {
            var matcher=new StarMatcher(reference,box);
            return (matcher.Points,async i=>matcher.Next(await read(i).ConfigureAwait(false),ct));
        });

    static async Task<TargetTrack> Follow(int count,TargetBox box,int anchor,GroupMotion original,bool smooth,
        int direction,bool replace,Action<int,int,int> progress,CancellationToken ct,TargetMode mode,
        Func<((double X,double Y)[] Points,Func<int,Task<SimilarityHit?>> Measure)> create,(int First,int Last)? range=null)
    {
        int w=original.Width,h=original.Height;
        var excluded=new HashSet<int>();
        var (first,last)=range??Limits(original,anchor,count,direction,replace);
        if(first==last)throw new InvalidDataException("这个方向没有空帧，请换方向或选择替换已有组键");
        var start=original.At(anchor,smooth);
        // Move the group pivot about the tracked target, even for a distant mask.
        double x=start.X*w-box.Cx,y=start.Y*h-box.Cy;
        double radius=double.Hypot(Math.Abs(x)+box.Width*.5,Math.Abs(y)+box.Height*.5);
        var samples=new List<TrackObservation>{new(anchor,0,0,1)};
        var matches=new Dictionary<int,SimilarityHit>();
        (double X,double Y)[] points=[];
        int done=0,bridged=0,rejected=0;
        foreach(int step in new[]{-1,1})
        {
            int end=step<0?first:last;
            if(end==anchor)continue;
            var tracker=create();
            points=tracker.Points;
            var observations=new List<TrackObservation>{new(anchor,0,0,1)};
            int misses=0;
            for(int i=anchor+step;step<0?i>=end:i<=end;i+=step)
            {
                ct.ThrowIfCancellationRequested();
                var match=await tracker.Measure(i).ConfigureAwait(false);
                progress(++done,last-first,i);
                if(match is {} hit&&hit.Confidence>0&&box.Visible(mode,hit.Dx,hit.Dy,w,h))
                {
                    double angle=hit.Degrees*Math.PI/180,a=hit.Scale*Math.Cos(angle),b=hit.Scale*Math.Sin(angle);
                    double dx=hit.Dx+(a-1)*x-b*y,dy=hit.Dy+b*x+(a-1)*y;
                    if(start.X+dx/w is >=0 and <=1&&start.Y+dy/h is >=0 and <=1&&start.Scale*hit.Scale is >=.1 and <=8)
                    {
                        observations.Add(new(i,dx,dy,hit.Confidence,hit.Scale,hit.Degrees));
                        matches[i]=hit;
                        misses=0;
                        continue;
                    }
                }
                observations.Add(new(i,0,0,0));
                if(++misses>StablePath.MaxGap)break;
            }
            if(mode==TargetMode.Translation)
            {
                var stable=StablePath.Build(observations,ct,excluded);
                samples.AddRange(stable.Keys.Skip(1));
                bridged+=stable.Bridged;rejected+=stable.Rejected;
            }
            else
            {
                var stable=SimilarityPath.Build(observations,radius,ct,mode==TargetMode.Stars,excluded);
                samples.AddRange(stable.Keys.Skip(1));
                bridged+=stable.Bridged;rejected+=stable.Rejected;
            }
        }
        ct.ThrowIfCancellationRequested();
        if(samples.Count<2)throw new InvalidDataException("目标未能可靠匹配，请重新框选或改用邻近帧");
        return new(anchor,box,w,h,original,smooth,samples.OrderBy(p=>p.Frame).ToArray(),bridged,rejected,first,last)
            {Mode=mode,Points=points,Matches=matches,Excluded=excluded};
    }

    internal (double X,double Y,double Scale,double Degrees) Project(GroupPose pose)
    {
        var start=Original.At(Anchor,Smooth);
        double angle=Math.IEEERemainder(pose.Degrees-start.Degrees,360),scale=pose.Scale/start.Scale;
        double a=scale*Math.Cos(angle*Math.PI/180),b=scale*Math.Sin(angle*Math.PI/180);
        if(Mode==TargetMode.Wide)
        {
            var p=FrameWarp(pose).Project(Box.Cx/Width,Box.Cy/Height);
            return (p.X*Width,p.Y*Height,scale,angle);
        }
        double x=Box.Cx-start.X*Width,y=Box.Cy-start.Y*Height;
        return (pose.X*Width+a*x-b*y,pose.Y*Height+b*x+a*y,scale,angle);
    }

    internal GroupMotion? Refined {get;init;}

    internal GroupMotion Automatic()
    {
        if(Refined!=null)return Refined;
        var poses=Original.Keys;
        var curves=Original.Eases??new();
        foreach(int f in Original.Frames)
        {
            if(f>=First&&f<=Last)poses.Remove(f);
            if(f>=First&&f<Last)curves.Remove(f);
        }
        var start=Original.At(Anchor,Smooth);
        foreach(var sample in Samples)
        {
            int f=sample.Frame;
            var pose=WideKeys?.At(f,false)??start with{
                X=start.X+sample.Dx/Width,Y=start.Y+sample.Dy/Height,
                Scale=start.Scale*sample.Scale,Degrees=Math.IEEERemainder(start.Degrees+sample.Degrees,360)};
            ValidatePose(f,pose);
            poses[f]=pose;
            if(f<Last)curves[f]=MotionEase.Linear;
        }
        return Original with{Keys=poses,Eases=curves};
    }
}
