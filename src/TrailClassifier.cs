namespace TimeCraft;

internal static class TrailClassifier
{
    // Work in preview pixels. Orient each segment towards the next centre,
    // since the line detector supplies an axis, not a direction of flight.
    readonly record struct V(double X,double Y)
    {
        public static V operator -(V a,V b)=>new(a.X-b.X,a.Y-b.Y);
        public static V operator +(V a,V b)=>new(a.X+b.X,a.Y+b.Y);
        public static V operator *(V a,double s)=>new(a.X*s,a.Y*s);
        internal double Dot(V b)=>X*b.X+Y*b.Y;
        internal double Length=>Math.Sqrt(Dot(this));
    }
    static bool Join(MeteorTrail a,MeteorTrail b,SurveyTrace? one,SurveyTrace? two,ref V previous)
    {
        if(b.Index!=a.Index+1||one==null||two==null||one.PreviewWidth!=two.PreviewWidth||
            one.PreviewHeight!=two.PreviewHeight)return false;
        V Project(float x,float y)=>new(x*one.PreviewWidth,y*one.PreviewHeight);
        var p=Project(a.X1,a.Y1);var q=Project(a.X2,a.Y2);
        var r=Project(b.X1,b.Y1);var s=Project(b.X2,b.Y2);
        var motion=(r+s-p-q)*.5;
        if(motion.Length<12||previous.Dot(motion)<0)return false;
        if((q-p).Dot(motion)<0)(p,q)=(q,p);
        if((s-r).Dot(motion)<0)(r,s)=(s,r);
        var u=q-p;var v=s-r;
        if(u.Length<12||v.Length<12)return false;
        u*=1/u.Length;v*=1/v.Length;
        if(u.Dot(v)<Math.Cos(12*Math.PI/180))return false;
        var axis=(u+v)*(1/(u+v).Length);
        var gap=r-q;
        if(Math.Abs(gap.Dot(axis))>12||Math.Abs(axis.X*gap.Y-axis.Y*gap.X)>5)return false;
        previous=motion;return true;
    }

    sealed class Chain
    {
        internal V Motion;
        internal List<SurveyEvent> Items=[];
    }

    // There are at most eight traces in either frame. Find the maximum
    // number of legal links first, then minimise the sum of seam errors.
    // A first-come nearest neighbour can steal the only match of a faint line.
    static int[] Match(List<Chain> previous,List<SurveyEvent> pieces)
    {
        int n=previous.Count,m=pieces.Count;
        var links=Enumerable.Repeat(-1,m).ToArray();
        if(n==0)return links;
        var gap=new double[m,n];
        for(int i=0;i<m;i++)
        for(int j=0;j<n;j++)
        {
            var s=pieces[i];var old=previous[j].Items[^1];var motion=previous[j].Motion;
            var a=old.Trail!;var b=s.Trail!;
            if(!Join(a,b,old.Trace,s.Trace,ref motion)){gap[i,j]=double.PositiveInfinity;continue;}
            double Gap(float x,float y,float u,float v)=>Math.Pow((x-u)*s.Trace!.PreviewWidth,2)+Math.Pow((y-v)*s.Trace.PreviewHeight,2);
            gap[i,j]=Math.Min(Math.Min(Gap(a.X1,a.Y1,b.X1,b.Y1),Gap(a.X1,a.Y1,b.X2,b.Y2)),
                Math.Min(Gap(a.X2,a.Y2,b.X1,b.Y1),Gap(a.X2,a.Y2,b.X2,b.Y2)));
        }
        var states=new (int Count,double Cost,int Choice)[m+1,1<<n];
        for(int i=m-1;i>=0;i--)
        for(int mask=0;mask<1<<n;mask++)
        {
            var skip=states[i+1,mask];
            var best=(Count:skip.Count,Cost:skip.Cost,Choice:-1);
            for(int j=0;j<n;j++)
            {
                if((mask&(1<<j))!=0||!double.IsFinite(gap[i,j]))continue;
                var next=states[i+1,mask|(1<<j)];
                double cost=next.Cost+gap[i,j];
                if(next.Count+1>best.Count||next.Count+1==best.Count&&cost<best.Cost)
                    best=(next.Count+1,cost,j);
            }
            states[i,mask]=best;
        }
        for(int i=0,mask=0;i<m;i++)
        {
            links[i]=states[i,mask].Choice;
            if(links[i]>=0)mask|=1<<links[i];
        }
        return links;
    }

    // Each segment participates in at most one track. A meteor coexisting
    // with a satellite must not inherit its neighbour's classification.
    internal static Dictionary<int,TrailGuess> Analyze(SurveyPoint[] points,SurveyEvent[] events,
        Dictionary<MeteorTrail,TrailGuess> perLine)
    {
        perLine.Clear();
        Dictionary<int,TrailGuess> result=new(points.Length);
        List<Chain> chains=[],previous=[];
        for(int k=0;k<events.Length;k++)
        {
            var e=events[k];
            var sample=points[k].Sample;
            List<Chain> current=[];
            if(e.Trail==null)
            {
                var (kind,reason)=Identify(points,events,k,k+1);
                result.Add(e.Index,new(kind,e.Index,e.Index+1,reason));
            }
            else
            {
                if(k>0&&(points[k-1].Sample.Width!=sample.Width||points[k-1].Sample.Height!=sample.Height||
                    points[k-1].Sample.Source!=sample.Source))previous.Clear();
                var pieces=new List<SurveyEvent>{e with{Additional=null}};
                foreach(var s in e.Additional??[])pieces.Add(e with{Trail=s.Line,Trace=s.Trace,Additional=null});
                pieces=pieces.OrderBy(p=>p.Trail!.X1).ThenBy(p=>p.Trail!.Y1)
                    .ThenBy(p=>p.Trail!.X2).ThenBy(p=>p.Trail!.Y2).ToList();
                var map=Match(previous,pieces);
                for(int i=0;i<pieces.Count;i++)
                {
                    var s=pieces[i];
                    Chain chain;
                    if(map[i]<0){chain=new();chains.Add(chain);}
                    else
                    {
                        chain=previous[map[i]];
                        var old=chain.Items[^1];
                        Join(old.Trail!,s.Trail!,old.Trace,s.Trace,ref chain.Motion);
                    }
                    chain.Items.Add(s);current.Add(chain);
                }
            }
            previous=current;
        }
        var index=events.Select((e,k)=>(e.Index,k)).ToDictionary(x=>x.Index,x=>x.k);
        foreach(var chain in chains)
        {
            var a=chain.Items;
            int first=index[a[0].Index],end=first+a.Count;
            // Include the genuine temporal neighbours for singleton checks.
            int lo=Math.Max(0,first-1),hi=Math.Min(events.Length,end+1);
            var window=events[lo..hi];
            a.CopyTo(window,first-lo);
            var (kind,reason)=Identify(points[lo..hi],window,first-lo,end-lo);
            var guess=new TrailGuess(kind,a[0].Index,a[^1].Index+1,reason);
            foreach(var s in a)perLine.Add(s.Trail!,guess);
        }
        foreach(var e in events.Where(e=>e.Trail!=null))
        {
            var all=e.Lines().Select(t=>perLine[t]).ToArray();
            var g=all.FirstOrDefault(t=>t.Kind==TrailKind.Meteor)??all[0];
            result[e.Index]=all.Length==1?g:g with{Reason=$"同帧 {all.Length} 条 · "+g.Reason};
        }
        return result;
    }

    static (TrailKind,string) Identify(SurveyPoint[] points,SurveyEvent[] events,int start,int end)
    {
        var e=events[start];
        var p=points[start];
        bool pulse=e.Risk.HasFlag(SurveyRisk.Pulse)||p.Has(SurveyFlag.Background);
        if(e.Trail is not {} line)
        {
            if(pulse)return (TrailKind.Light,"分区亮度短时升高");
            if(e.Risk.HasFlag(SurveyRisk.Line))return (TrailKind.Unsure,"已有亮线保护，缺少轨迹坐标");
            if(e.Risk!=0||p.Has(SurveyFlag.Failed))return (TrailKind.Unsure,"事件检测不完整");
            return (TrailKind.None,"");
        }
        int count=end-start;
        if(count>1)
        {
            int blink=0,stable=0,dim=255,bright=0;
            for(int k=start;k<end;k++)
            {
                if(events[k].Risk.HasFlag(SurveyRisk.Pulse)||points[k].Has(SurveyFlag.Background))
                    return (TrailKind.Unsure,$"{count} 帧移动轨迹伴随增亮，需对照");
                if(events[k].Trace is not {} trace)continue;
                if(trace.Red>=10&&trace.Flashes>0||trace.Flashes>=3&&trace.Flat<45)blink++;
                if(trace.Flat>=48&&trace.Edge>=48&&trace.Red<10&&trace.Extension>=55)stable++;
                dim=Math.Min(dim,trace.Peak);bright=Math.Max(bright,trace.Peak);
            }
            if(blink>=2)return (TrailKind.Aircraft,$"{count} 帧同向移动，多帧有闪点或红灯特征");
            if(stable*3>=count*2&&bright<dim*2.6&&blink==0)
                return (TrailKind.Satellite,$"{count} 帧首尾衔接，亮度较均匀");
            return (TrailKind.Unsure,$"{count} 帧同向移动，光型不足以区分");
        }
        if(e.Trace is not {} t)return (TrailKind.Unsure,"旧记录无亮度剖面，重新巡检可补齐");
        if(pulse||t.Red>65&&t.Width10>=22&&Math.Min(line.Y1,line.Y2)>.72)
            return (TrailKind.Light,pulse?"伴随区域增亮，核对光源":"画面下方宽红光带");
        if(t.Clipped||start==0||end==events.Length||events[start-1].Index!=e.Index-1||events[end].Index!=e.Index+1||
            events[start-1].Risk.HasFlag(SurveyRisk.Unknown)||events[end].Risk.HasFlag(SurveyRisk.Unknown))
            return (TrailKind.Unsure,"边界或邻帧证据不足");
        if(t.Extension>=55)return (TrailKind.Unsure,"邻帧有同轴延伸，核对前后轨迹");
        // A single exposure or point-like flashes alone cannot establish
        // identity. Require a narrow transient with a tapered light profile.
        if(t.Peak>=32&&t.Length>=32&&t.Coverage>=70&&t.Width10<=22&&t.Edge<=60&&t.StrongerEnd<=82&&
            t.Flat<=62&&t.Extension<40&&t.Red<25)
            return (TrailKind.Meteor,"孤立细线，亮度集中且两端减弱");
        // At low signal the fraction of samples over the bright threshold
        // drops rapidly. Use length, taper, support and lack of continuation
        // together instead of relaxing the bright classifier for all lines.
        if(t.Length>=27&&t.Peak>=17&&t.Coverage>=18&&t.Width10 is >=1 and <=20&&t.Red<15&&
            t.Flashes<=1&&t.Extension<32&&t.Edge<=70&&t.StrongerEnd<=86&&t.Flat<=72&&
            (t.Length>=44||t.Peak>=23&&t.Edge<=60))
            return (TrailKind.Meteor,"孤立的细弱或短轨迹，端点渐弱，建议放大核对");
        return (TrailKind.Unsure,"亮度、长度或形状不足以区分");
    }
}
