namespace TimeCraft;

[Flags]
internal enum SurveyFlag { None=0,Focus=1,Trail=2,Noise=4,Few=8,Failed=16,NoReference=32,Background=64 }

internal sealed class SurveyPoint(SurveyRecord record)
{
    internal SurveyRecord Record=>record;
    internal int Index=>record.Index;
    internal SurveySample Sample=>record.Sample;
    internal SurveyFlag Flags;
    internal const SurveyFlag Alerts=SurveyFlag.Focus|SurveyFlag.Trail|SurveyFlag.Noise;
    internal bool Has(SurveyFlag f)=>(Flags&f)!=0;
    internal double Minor,Major,Stretch,Noise,Sky;
    internal double UsualMinor,UsualStretch,UsualNoise,UsualSky;
    internal int Wider,Longer,Noisier,Brighter;
    internal SurveyZone? Target;
    internal string Name=>Path.GetFileName(record.Input.Path);
    internal string Status=>Flags==0?"未见突变":string.Join(" · ",new[]{
        Has(SurveyFlag.Focus)?"疑似失焦":null,Has(SurveyFlag.Trail)?"疑似拖线":null,
        Has(SurveyFlag.Noise)?"噪声升高":null,Has(SurveyFlag.Background)?"背景变化":null,
        Has(SurveyFlag.Few)?"星点不足":null,
        Has(SurveyFlag.Failed)?"读取失败":null,Has(SurveyFlag.NoReference)?"参考不足":null}.Where(s=>s!=null));
}

internal static class SurveyAnalysis
{
    internal static int[] Indices(int first,int last,int step,IEnumerable<int> keys)
    {
        if(first<0||last<first||step<=0)throw new ArgumentOutOfRangeException(nameof(first));
        var frames=new SortedSet<int>(keys.Where(i=>i>=first&&i<=last)){last};
        for(int i=first;i<=last;i+=step)frames.Add(i);
        return frames.ToArray();
    }

    static double Median(IEnumerable<double> values)
    {
        var a=values.Where(v=>v>0&&double.IsFinite(v)).ToArray();
        return a.Length==0?0:StarQuality.Median(a);
    }
    readonly record struct Baseline(double Level,double Spread,int Count)
    {
        internal static Baseline Of(IEnumerable<double> values)
        {
            var a=values.Where(x=>x>0&&double.IsFinite(x)).ToArray();
            if(a.Length==0)return default;
            double mid=StarQuality.Median(a);
            for(int i=0;i<a.Length;i++)a[i]=Math.Abs(a[i]-mid);
            return new(mid,StarQuality.Median(a),a.Length);
        }
        internal bool High(double value,double ratio,double minimum,double deviations=6)=>
            Count>=2&&value-Level>Math.Max(Math.Max(minimum,Level*ratio),deviations*Spread);
    }
    internal static SurveyPoint[] Analyze(SurveyRecord[] input,CancellationToken ct=default)
    {
        var points=input.OrderBy(r=>r.Index).Select(r=>new SurveyPoint(r)).ToArray();
        foreach(var p in points)
        {
            if(p.Sample.Error!=null){p.Flags=SurveyFlag.Failed;continue;}
            var zones=p.Sample.Zones;
            p.Noise=Median(zones.Select(z=>z.Noise));
            p.Sky=Median(zones.Select(z=>z.Sky));
            var stars=zones.Where(z=>z.Count>=2).ToArray();
            p.Target=zones.MaxBy(z=>z.Count);
            if(stars.Length<3||stars.Sum(z=>z.Count)<12){p.Flags=SurveyFlag.Few;continue;}
            p.Minor=Median(stars.Select(z=>z.Minor));
            p.Major=Median(stars.Select(z=>z.Major));
            p.Stretch=Median(stars.Select(z=>z.Stretch));
        }
        // Compare only like encodings and scales. A blank frame never supplies
        // synthetic star widths. Keep the noise track even if no stars are seen.
        foreach(var group in points.Where(p=>p.Flags!=SurveyFlag.Failed)
            .GroupBy(p=>(p.Sample.Source,p.Sample.Width,p.Sample.Height)))
        {
            var all=group.ToArray();
            var widths=Baseline.Of(all.Select(p=>p.Minor));
            var lengths=Baseline.Of(all.Select(p=>p.Major));
            var stretches=Baseline.Of(all.Select(p=>p.Stretch));
            var fixedZones=Enumerable.Range(0,all[0].Sample.Zones.Length).Select(j=>
            {
                var known=all.Select(q=>q.Sample.Zones[j]).Where(z=>z.Count>=2).ToArray();
                return (Minor:Median(known.Select(z=>z.Minor)),Major:Median(known.Select(z=>z.Major)),
                    Stretch:Median(known.Select(z=>z.Stretch)));
            }).ToArray();
            for(int i=0;i<all.Length;i++)
            {
                ct.ThrowIfCancellationRequested();
                var p=all[i];
                var near=all[Math.Max(0,i-18)..Math.Min(all.Length,i+19)].Where(q=>q!=p).ToArray();
                var width=Baseline.Of(near.Select(q=>q.Minor));
                var length=Baseline.Of(near.Select(q=>q.Major));
                var ratio=Baseline.Of(near.Select(q=>q.Stretch));
                // A changed sky level (e.g. headlights or exposure steps) is
                // poor evidence of noise. Require comparable background levels.
                bool raw=p.Sample.Source=="NEF 14 位";
                var similar=near.Where(q=>p.Sky>0&&q.Sky>0&&
                    Math.Abs(p.Sky-q.Sky)<=Math.Max(raw?12:3,Math.Min(p.Sky,q.Sky)*(raw?.055:.15))).ToArray();
                var noise=Baseline.Of(similar.Select(q=>q.Noise));
                var light=Baseline.Of(near.Select(q=>q.Sky));
                p.UsualSky=light.Level;
                p.UsualMinor=width.Level;p.UsualStretch=ratio.Level;p.UsualNoise=noise.Level;
                if(near.Length<2||p.Minor>0&&width.Count<2||p.Noise==0||noise.Count<2)p.Flags|=SurveyFlag.NoReference;
                bool sustained=widths.Count>=12&&widths.High(p.Minor,.23,.15)&&lengths.High(p.Major,.15,.12);
                bool focus=width.High(p.Minor,.15,.10)&&length.High(p.Major,.10,.09)||sustained;
                bool drifting=stretches.Count>=12&&stretches.High(p.Stretch,.21,.22)&&lengths.High(p.Major,.2,.18);
                bool trail=p.Stretch>=1.36&&(ratio.High(p.Stretch,.12,.14)&&length.High(p.Major,.12,.12)||drifting);
                bool noisy=noise.High(p.Noise,.14,p.Sample.Source=="NEF 14 位"?1:.35);
                // Correlated brightening and high-frequency change deserve
                // review, but do not by themselves identify a noise defect.
                bool shifted=light.High(p.Sky,.02,raw?8:3)&&noise.High(p.Noise,.05,raw?1:.35);
                if(!focus&&!trail&&!noisy&&!shifted)continue;
                double largestShift=0;
                double c=0,s=0,weight=0;
                var zones=p.Sample.Zones;
                for(int j=0;j<zones.Length;j++)
                {
                    var z=zones[j];
                    double Reference(Func<SurveyZone,double> metric,bool stars=true)=>
                        Median((stars?near:similar).Select(q=>q.Sample.Zones[j]).Where(a=>!stars||a.Count>=2).Select(metric));
                    double bg=Reference(a=>a.Noise,false);
                    if(shifted&&bg>0&&z.Noise>bg*1.03)
                    {
                        double level=Reference(a=>a.Sky,false);
                        if(level>0&&z.Sky>level*1.01)
                        {
                            p.Brighter++;
                            if(z.Sky-level>largestShift){largestShift=z.Sky-level;p.Target=z;}
                        }
                    }
                    if(noisy&&bg>0&&z.Noise>bg*1.10)
                    {
                        p.Noisier++;if(p.Noisier==1)p.Target=z;
                    }
                    if(z.Count<2)continue;
                    double minor=sustained?fixedZones[j].Minor:Reference(a=>a.Minor);
                    double major=sustained?fixedZones[j].Major:Reference(a=>a.Major);
                    double stretch=drifting?fixedZones[j].Stretch:Reference(a=>a.Stretch);
                    if(focus&&minor>0&&major>0&&z.Minor>minor*1.10&&z.Major>major*1.07)
                    {
                        p.Wider++;if(p.Wider==1)p.Target=z;
                    }
                    if(trail&&stretch>0&&z.Stretch>stretch*1.10&&z.Cos*z.Cos+z.Sin*z.Sin>.16)
                    {
                        p.Longer++;c+=z.Cos;s+=z.Sin;weight+=Math.Sqrt(z.Cos*z.Cos+z.Sin*z.Sin);
                        if(p.Longer==1)p.Target=z;
                    }
                }
                // Directional blur can increase the minor axis too when the
                // underlying optical point spread is not round.
                if(p.Longer>=3&&Math.Sqrt(c*c+s*s)>.68*weight)p.Flags|=SurveyFlag.Trail;
                else if(p.Wider>=3)p.Flags|=SurveyFlag.Focus;
                if(p.Brighter>=3)p.Flags|=SurveyFlag.Background;
                else if(p.Noisier>=3)p.Flags|=SurveyFlag.Noise;
            }
        }
        return points;
    }
}
