using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TimeCraft;

// Levels and automatic event flags come from ungraded images. Replacing a
// curve never mutates the snapshot held by an export or an edit source.
internal sealed record LightBand(float[] Levels,byte[] Events,byte[] Manual,bool Available,
    bool Enabled,bool Protect,int Radius,int Strength,float[] Correction,
    LightReference? Reference=null,int Rounds=1,float[][]? Rendered=null)
{
    // Null keeps the previous algorithm. Otherwise a hint describes the net
    // camera gain since the preceding frame (Twilight.Gain).
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? ExposureHints {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float[]? FullLayer {get;init;}
    internal bool DayNight=>ExposureHints!=null;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LightBand,bool[]> marks=new();
    internal bool[] Steps=>marks.GetValue(this,b=>b.Available&&b.DayNight?
        Twilight.ExposureSteps(b.Levels,b.ExposureHints,Enumerable.Range(0,b.Levels.Length).Select(b.Locked).ToArray(),b.FullLayer):[]);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LightBand,bool[]> changes=new();
    internal bool[] ExposureMarkers=>changes.GetValue(this,b=>{
        if(!b.DayNight)return [];
        var jumps=b.Steps;
        return b.ExposureHints!.Select((v,i)=>v>1||jumps.Length>i&&jumps[i]).ToArray();
    });
    public const byte Pulse=1,Line=2;
    public bool Locked(int i)=>Manual[i]!=0||Protect&&Events[i]!=0;
    public float Ev(int i)=>Enabled&&Available&&!Locked(i)?Correction[i]:0;
    internal bool Extended=>DayNight||Reference!=null||Rounds!=1||Rendered!=null;
    internal float Visual(int i)=>Rendered is {} passes?passes[^1][i]:Levels[i]+Ev(i);
    static bool ValidLevels(float[]? values,int n)=>values?.Length==n&&values.All(v=>v is >=-16 and <=2);
    public bool Valid(int n)
    {
        if(!ValidLevels(Levels,n)||Events?.Length!=n||Manual?.Length!=n||Correction?.Length!=n||
           Radius is <2 or >30||Strength is <0 or >100||Rounds is <1 or >3||Reference?.Valid==false||
           Events.Any(v=>v>3)||Manual.Any(v=>v>1)||
           (ExposureHints is {} h&&(h.Length!=n||h.Length==0||h[0]!=0||h.Any(v=>v>253)))||
           ((DayNight&&Reference!=null)!=(FullLayer!=null))||(FullLayer!=null&&!ValidLevels(FullLayer,n))||
           (Rendered!=null&&(Rendered.Length!=Rounds||Rendered.Any(pass=>!ValidLevels(pass,n)))))return false;
        var initial=Fit();
        var expected=(Rendered==null?initial:initial.WithRendered(Rendered)).Correction;
        for(int i=0;i<n;i++)
            if(!(Math.Abs(Correction[i]-expected[i])<.00001f)||Math.Abs(Correction[i])>.5f||Locked(i)&&Correction[i]!=0)return false;
        return true;
    }
    public LightBand Fit()
    {
        if(Available&&DayNight)
            return this with{Correction=Twilight.Fit(Levels,Enumerable.Range(0,Levels.Length).Select(Locked).ToArray(),Radius,Strength,ExposureHints,FullLayer),Rendered=null};
        var result=new float[Levels.Length];
        if(Available&&Strength>0)
        {
            // Split the regression domain at every protected span. Neither
            // its intensity nor its duration pulls adjacent frames towards it.
            for(int a=0,b;a<Levels.Length;a=b)
            {
                if(Locked(a)){b=a+1;continue;}
                b=a+1;
                while(b<Levels.Length&&!Locked(b))b++;
                if(b-a<3)continue;
                var range=new float[b-a];
                if(LightCurve.tc_compensation_v9(Levels[a..b],(nuint)range.Length,(nuint)Radius,Strength/100f,range)!=1)
                    throw new InvalidDataException("分层去闪计算失败");
                range.CopyTo(result,a);
            }
        }
        return this with{Correction=result,Rendered=null};
    }
    // Keep the first pass target fixed so additional rounds leave the
    // selected strength and the slow brightness trend in place.
    internal LightBand WithRendered(float[][] passes,bool prepareNext=false)
    {
        var result=(float[])Correction.Clone();
        if(Enabled&&Available&&Strength>0)
        {
            for(int pass=0;pass<passes.Length-(prepareNext?0:1);pass++)
            {
                var level=passes[pass];
                for(int i=0;i<result.Length;i++)
                {
                    if(Locked(i)||Correction[i]==0)continue;
                    float error=Levels[i]+Correction[i]-level[i];
                    // Bound the update when a proxy's highlights are clipped.
                    result[i]=Math.Clamp(result[i]+Math.Clamp(error,-.1f,.1f),-.5f,.5f);
                }
            }
        }
        return this with{Correction=result,Rendered=passes};
    }
    public LightBand Pin(int i)
    {
        var marks=(byte[])Manual.Clone();
        marks[i]^=1;
        return (this with{Manual=marks}).Fit();
    }
}

internal sealed record LayerLight(string MaskId,bool Split,LightBand Sky,LightBand Ground,bool Stale=false)
{
    public bool Valid(int count)=>Sky?.Valid(count)==true&&Ground?.Valid(count)==true&&Sky.DayNight==Ground.DayNight&&
        (!Sky.DayNight||Sky.ExposureHints!.AsSpan().SequenceEqual(Ground.ExposureHints));
    internal bool Extended=>Sky.Extended||Ground.Extended;
    internal LightAnalysisOptions Options=>new(Sky.Reference,Ground.Reference,Sky.Rounds,Ground.Rounds,Sky.DayNight);
    public bool MatchesMask(TimeClip clip,SkyMask? mask)=>
        MaskId is {Length:64}&&(!Stale||clip.Source!=null)&&Stale==(MaskId!=Identity(clip,mask));
    public static string Identity(TimeClip clip,SkyMask? mask)=>mask==null?clip.Id:
        Convert.ToHexString(SHA256.HashData(mask.Weights));

    internal static byte[] Matte(TimeClip clip,SkyMask? mask,int w,int h)
    {
        if(mask!=null)
        {
            if(mask.Width!=w||mask.Height!=h)throw new IOException("亮度分析画幅与蒙版不匹配");
            return mask.Weights;
        }
        var edge=clip.PreviewRidge(w,h);
        var matte=new byte[w*h];
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
            matte[y*w+x]=y+.5f<edge[x]?(byte)255:(byte)0;
        return matte;
    }

    const int Cells=24*16;
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_meter_layers_v18([In]byte[] pixels,nuint size,[In]byte[]? previous,nuint previousSize,
        nuint width,nuint height,[In]byte[] mask,nuint length,[Out]float[] tiles,nuint count);
    internal static float[] Measure(Frame frame,Frame? previous,byte[] mask)
    {
        var row=new float[Cells*2+2];
        if(tc_meter_layers_v18(frame.Bgra,(nuint)frame.Bgra.Length,previous?.Bgra,(nuint)(previous?.Bgra.Length??0),
            (nuint)frame.Width,(nuint)frame.Height,mask,(nuint)mask.Length,row,(nuint)row.Length)!=1)
            throw new IOException("天地分层测光失败");
        return row;
    }

    internal static float TrimmedMean(Span<float> values)
    {
        values.Sort();
        int trim=values.Length/8;
        double sum=0;
        for(int i=trim;i<values.Length-trim;i++)sum+=values[i];
        return (float)(sum/(values.Length-2*trim));
    }

    static float MeasureBand(float[] row,int side)
    {
        Span<float> values=stackalloc float[Cells];
        int n=0;
        for(int j=side*Cells;j<(side+1)*Cells;j++)
            if(row[j]>=-16)values[n++]=row[j];
        return n>=4?TrimmedMean(values[..n]):0;
    }

    internal sealed class Meter(int count,int side)
    {
        public readonly float[] Levels=new float[count];
        readonly float[] rise=new float[count],fall=new float[count];
        readonly bool[] enter=new bool[count],leave=new bool[count];
        bool available;
        public void Add(int i,float[] row,float[]? previous)
        {
            var values=new float[Cells];
            var changes=new float[Cells];
            int n=0;
            for(int j=side*Cells;j<(side+1)*Cells;j++)
            {
                if(row[j]<-16)continue;
                values[n]=row[j];
                if(previous!=null)changes[n]=row[j]-previous[j];
                n++;
            }
            // A sliver of one layer must not drive compensation on the other.
            if(n<4)return;
            available=true;
            Levels[i]=TrimmedMean(values.AsSpan(0,n));
            if(previous==null)return;
            Array.Sort(changes,0,n);
            float mid=changes[n/2];
            // Strong changes in just one tile matter for a small illuminated
            // patch, but require more contrast than a multi-tile event.
            rise[i]=Math.Max(changes[n-2]-mid,(changes[n-1]-mid)*.5f);
            fall[i]=Math.Max(mid-changes[1],(mid-changes[0])*.5f);
            enter[i]=side==0&&row[^2]>0;
            leave[i]=side==0&&row[^1]>0;
        }

        public LightBand Finish(int span,Func<int,bool>? isolated=null,byte[]? hints=null)
        {
            var events=new byte[count];
            var steps=hints!=null?Twilight.ExposureSteps(Levels,hints):null;
            // With only 3–5 frames a single flash occupies half or all
            // differences. Do not let it raise its own detection threshold.
            // Four or five frames still have one quiet interval around
            // a single pulse. A persistent alternating exposure has none.
            float Noise(float[] v)=>count==3?0:v.Skip(1).Order().ElementAt(count<=5?0:(count-1)/2);
            var step=new float[count];
            for(int i=1;i<count;i++)step[i]=Math.Abs(Levels[i]-Levels[i-1]);
            // Require an outlier relative to normal inter-frame variation.
            // Repeated alternating exposures are flicker, not individual events.
            float limit=Math.Max(.025f,Noise(step)*6);
            float local=Math.Max(.09f,Math.Max(Noise(rise),Noise(fall))*5);
            void Mark(int start,int end,byte flag)
            {
                for(int j=Math.Max(0,start);j<Math.Min(count,end);j++)events[j]|=flag;
            }
            for(int i=1;i<count;i++)
            {
                // A confirmed center has been removed from neighboring
                // stacks. Do not expand that line across a second window.
                if(enter[i])Mark(i,i+(isolated?.Invoke(i)==true?1:span),LightBand.Line);
                if(leave[i])Mark(i-(isolated?.Invoke(i-1)==true?1:span),i,LightBand.Line);
                if((step[i]>limit&&steps?[i]!=true)||rise[i]>local||fall[i]>local)
                {
                    // One RAW affects an entire rolling window. Protect the
                    // bright side on entry/exit and both sides of an abrupt cut.
                    if(Levels[i]>Levels[i-1]||rise[i]>local)Mark(i-1,i+span,LightBand.Pulse);
                    if(Levels[i]<Levels[i-1]||fall[i]>local)Mark(i-span,i+1,LightBand.Pulse);
                }
            }
            return new LightBand(Levels,events,new byte[count],available,true,true,6,90,[]){ExposureHints=hints}.Fit();
        }
    }

    // Only the standalone JPEGs of a stacked sequence are independent reads.
    // A small batch bounds decoder memory. Join all readers on faults/cancel,
    // and apply results in source order before advancing to the next pass.
    static async Task MeasurePass<T>(TimeClip clip,Func<int,Task<T>> read,Action<int,T> accept,CancellationToken ct)
    {
        int width=clip is {Source:null,Scale:4}&&Environment.GetEnvironmentVariable("TIMECRAFT_SERIAL_METER")!="1"
            ?Math.Clamp(Environment.ProcessorCount/2,1,4):1;
        for(int start=0;start<clip.Count;start+=width)
        {
            ct.ThrowIfCancellationRequested();
            int count=Math.Min(clip.Count-start,width);
            if(count==1)
            {
                var value=await read(start);
                ct.ThrowIfCancellationRequested();
                accept(start,value);
                continue;
            }
            var values=await Task.WhenAll(Enumerable.Range(start,count).Select(i=>Task.Run(()=>read(i),ct)));
            for(int j=0;j<count;j++)
            {
                ct.ThrowIfCancellationRequested();
                accept(start+j,values[j]);
            }
        }
    }

    public static async Task<LightCurve> Analyze(TimeClip clip,TimeKeys keys,IProgress<int> progress,CancellationToken ct,
        LightAnalysisOptions? options=null,SurveyProtection? guards=null)
    {
        if(clip.Count<3)throw new IOException("去闪至少需要 3 帧");
        var prior=keys.Light?.Layers;
        options??=prior?.Options??new();
        if(!options.Valid)throw new InvalidDataException("参考框或去闪轮数无效");
        var samples=keys.Light?.Samples??new float[clip.Count][];
        var hints=options.DayNight?new byte[clip.Count]:null;
        double? previousGain=null;
        var sky=new Meter(clip.Count,0);
        var ground=new Meter(clip.Count,1);
        byte[]? mask=null;
        var skyReference=options.Sky==null?null:new float[clip.Count];
        var groundReference=options.Ground==null?null:new float[clip.Count];
        LightReferenceMeter? skyMeter=null,groundMeter=null;
        Frame? last=null;
        float[]? previous=null;
        await MeasurePass<Frame>(clip,i=>
        {
            if(hints!=null&&clip.Source?.Raw==true)
            {
                double? current=CameraTags.ExposureIndex(clip.Files[i].Path);
                if(current is double next&&previousGain is double previousIndex)
                    hints[i]=Twilight.Gain(next-previousIndex);
                previousGain=current;
            }
            return clip.Read(i,1280,ct);
        },(i,frame)=>
        {
            if(mask==null)
            {
                mask=Matte(clip,keys.Mask,frame.Width,frame.Height);
                if(options.Sky is {} skyBox)skyMeter=new(skyBox,frame.Width,frame.Height,mask,true);
                if(options.Ground is {} groundBox)groundMeter=new(groundBox,frame.Width,frame.Height,mask,false);
            }
            if(keys.Light==null)samples[i]=LightCurve.Measure(frame);
            // Event detection keeps the full, original layer and includes
            // activity outside both reference boxes.
            var row=Measure(frame,last,mask);
            sky.Add(i,row,previous);ground.Add(i,row,previous);
            if(skyReference!=null)skyReference[i]=skyMeter!.Measure(frame);
            if(groundReference!=null)groundReference[i]=groundMeter!.Measure(frame);
            previous=row;last=frame;
            progress.Report(i+1);
        },ct);
        LightBand Prepare(LightBand band,LightBand? old,LightReference? box,int rounds,float[]? reference)
        {
            if(old!=null)band=band with{Enabled=old.Enabled,Protect=old.Protect,Radius=old.Radius,
                Strength=old.Strength,Manual=old.Manual};
            return (band with{Reference=box,Rounds=rounds,Levels=reference??band.Levels,
                FullLayer=band.DayNight&&box!=null?band.Levels:null,
                Available=reference!=null||band.Available}).Fit();
        }
        var skyBand=sky.Finish(clip.Origin==null?1:clip.Sky,clip.MeteorProtected,hints);
        ct.ThrowIfCancellationRequested();
        for(int i=0;i<clip.Count;i++)
            if(clip.MeteorProtected(i))skyBand.Events[i]|=LightBand.Line;
        var pair=new LayerLight(Identity(clip,keys.Mask),true,
            Prepare(skyBand,prior?.Sky,options.Sky,options.SkyRounds,skyReference),
            Prepare(ground.Finish(clip.Origin==null?1:clip.Land,hints:hints),prior?.Ground,options.Ground,options.GroundRounds,groundReference));
        if(!pair.Sky.Available&&!pair.Ground.Available)throw new IOException("蒙版有效区域过小，无法分层测光");
        if(keys.Light?.GlobalPins!=null)pair=keys.Light.TransferPins(pair);
        if(guards!=null)pair=guards.Apply(pair);
        pair=await Remeasure(clip,keys.Mask,pair,skyMeter,groundMeter,mask!,progress,ct);
        clip.ValidateFiles(ct);
        return (keys.Light??LightCurve.Create(samples)) with{Layers=pair,GlobalPins=null};
    }

    static async Task<LayerLight> Remeasure(TimeClip clip,SkyMask? mask,LayerLight initial,
        LightReferenceMeter? skyMeter,LightReferenceMeter? groundMeter,byte[] matte,IProgress<int> progress,CancellationToken ct)
    {
        var pair=initial;
        var sky=new List<float[]>();
        var ground=new List<float[]>();
        int frames=clip.Count;
        TimeGrade[] neutral=[TimeGrade.Neutral,TimeGrade.Neutral,TimeGrade.Neutral,TimeGrade.Neutral,TimeGrade.Neutral];
        int rounds=Math.Max(initial.Sky.Rounds,initial.Ground.Rounds);
        for(int pass=1;pass<=rounds;pass++)
        {
            var skyLevels=new float[frames];
            var groundLevels=new float[frames];
            await MeasurePass<(float Sky,float Ground)>(clip,async i=>
            {
                var frame=await clip.Read(i,1280,ct);
                // Each pass starts from the original proxy and uses the
                // preview renderer without the user's separate grades.
                var rendered=clip.Grade(frame,neutral,compensation:pair.Sky.Ev(i),mask:mask,groundEv:pair.Ground.Ev(i));
                var row=skyMeter==null||groundMeter==null?Measure(rendered,null,matte):null;
                return (skyMeter?.Measure(rendered)??MeasureBand(row!,0),
                    groundMeter?.Measure(rendered)??MeasureBand(row!,1));
            },(i,levels)=>
            {
                skyLevels[i]=levels.Sky;
                groundLevels[i]=levels.Ground;
                progress.Report(checked(pass*frames+i+1));
            },ct);
            LightBand Update(LightBand first,List<float[]> history,float[] levels)
            {
                // Once this layer reaches its limit, only refresh its final
                // rendered measurement as its neighboring layer changes.
                if(pass<=first.Rounds)history.Add(levels);
                else history[^1]=levels;
                return first.WithRendered(history.ToArray(),prepareNext:pass<first.Rounds);
            }
            pair=pair with{Sky=Update(initial.Sky,sky,skyLevels),Ground=Update(initial.Ground,ground,groundLevels)};
        }
        return pair;
    }
}
