namespace TimeCraft;

[Flags]
internal enum SurveyRisk { None=0,Line=1,Pulse=2,Unknown=4,Crowded=8 }

internal sealed record SurveyLine(MeteorTrail Line,SurveyTrace Trace);
internal sealed record SurveyEvent(int Index,SurveyRisk Risk,MeteorTrail? Trail=null,SurveyTrace? Trace=null,SurveyLine[]? Additional=null)
{
    internal IEnumerable<MeteorTrail> Lines()
    {
        if(Trail!=null)yield return Trail;
        foreach(var extra in Additional??[])yield return extra.Line;
    }
    internal SurveyEvent Shift(int delta)=>this with{Index=Index+delta,
        Trail=Trail is {} t?t with{Index=Index+delta}:null,
        Additional=Additional?.Select(s=>s with{Line=s.Line with{Index=Index+delta}}).ToArray()};
}

internal static class SurveyEvents
{
    // Observe the original chronological neighbours, including for sparse
    // audits. Never compare non-adjacent exposures as a meteor triplet.
    sealed record View(byte[] Gray,int W,int H,double[] Levels,byte[] Bgra);
    const int Columns=6,Rows=4;

    static async Task<View?> Read(StackInput file,bool nikon,CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var hold=Landscape.Lock(file);
            var f=nikon?await MeteorScan.Preview(file,8280,5512,ct):Reader.Preview(file.Path,1620,ct);
            if(f.Width<120||f.Height<96)return null;
            byte[] gray=new byte[checked(f.Width*f.Height)];
            double[] levels=new double[Rows*Columns];
            int[] counts=new int[Rows*Columns];
            for(int y=0;y<f.Height;y++)
            {
                if((y&63)==0)ct.ThrowIfCancellationRequested();
                for(int x=0;x<f.Width;x++)
                {
                    int i=y*f.Width+x,p=4*i;
                    gray[i]=(byte)((29*f.Bgra[p]+150*f.Bgra[p+1]+77*f.Bgra[p+2]+128)>>8);
                    if((x&3)!=0||(y&3)!=0)continue;
                    int tile=y*Rows/f.Height*Columns+x*Columns/f.Width;
                    levels[tile]+=gray[i];counts[tile]++;
                }
            }
            for(int j=0;j<levels.Length;j++)levels[j]/=counts[j];
            return new(gray,f.Width,f.Height,levels,f.Bgra);
        }
        catch(Exception ex)when(ex is not OperationCanceledException and not OutOfMemoryException){return null;}
    }

    static bool Brighter(double[] values,List<double[]> neighbours)
    {
        int high=0;
        for(int j=0;j<values.Length;j++)
        {
            double[] a=neighbours.Select(v=>v[j]).ToArray();
            double typical=StarQuality.Median(a);
            for(int k=0;k<a.Length;k++)a[k]=Math.Abs(a[k]-typical);
            double delta=values[j]-typical,spread=StarQuality.Median(a);
            if(delta<=Math.Max(3,Math.Max(.18*typical,6*spread)))continue;
            if(++high>=2||delta>Math.Max(8,.4*typical))return true;
        }
        return false;
    }

    internal static Task<SurveyEvent[]> Inspect(StackInput[] files,SurveyRecord[] records,Action<int,int> report,
        CancellationToken ct)=>Task.Run(async ()=>
    {
        var wanted=records.ToDictionary(r=>r.Index);
        var required=new SortedSet<int>();
        foreach(var r in records)
        {
            if(files.Length<3)continue;
            int first=Math.Clamp(r.Index-1,0,files.Length-3);
            required.Add(first);required.Add(first+1);required.Add(first+2);
        }
        var levels=new Dictionary<int,double[]>();
        Dictionary<int,SurveyEvent> output=[];
        var frames=required.ToArray();
        bool nikon=records.All(r=>r.Sample.Source=="NEF 14 位");
        View? a=null,b=null;
        void Compare(int i,View? before,View? here,View? after)
        {
            if(!wanted.TryGetValue(i,out var r)||here==null||before==null||after==null||r.Sample.Error!=null||
                before.W!=here.W||after.W!=here.W||before.H!=here.H||after.H!=here.H)return;
            int w=nikon?8280:here.W,h=nikon?5512:here.H;
            // Keep bright trails even below an uncertain skyline. Candidates,
            // including planes and satellites, stay protected until reviewed.
            var lines=MeteorScan.FindAll(i,before.Gray,here.Gray,after.Gray,here.W,here.H,
                Enumerable.Repeat(h,w).ToArray(),h,out bool crowded);
            SurveyTrace Profile(MeteorTrail line)=>SurveyTrace.Measure(line,before.Gray,here.Gray,after.Gray,
                before.Bgra,here.Bgra,after.Bgra,here.W,here.H,nikon);
            var risk=(crowded?SurveyRisk.Crowded:SurveyRisk.None)|(lines.Length>0?SurveyRisk.Line:SurveyRisk.None);
            output[i]=new(i,risk,lines.FirstOrDefault(),lines.Length==0?null:Profile(lines[0]),
                lines.Length>1?lines.Skip(1).Select(t=>new SurveyLine(t,Profile(t))).ToArray():null);
        }
        for(int start=0;start<frames.Length;start+=4)
        {
            ct.ThrowIfCancellationRequested();
            var batch=await Task.WhenAll(frames.Skip(start).Take(4).Select(i=>Read(files[i],nikon,ct)));
            for(int j=0;j<batch.Length;j++)
            {
                ct.ThrowIfCancellationRequested();
                int k=start+j,i=frames[k];
                var c=batch[j];
                if(c!=null)levels[i]=c.Levels;
                if(k>=2&&frames[k-2]==i-2)
                {
                    if(i==2)Compare(0,b,a,c);
                    Compare(i-1,a,b,c);
                    if(i==files.Length-1)Compare(i,a,c,b);
                }
                a=b;b=c;report(k+1,frames.Length);
            }
        }
        foreach(int i in output.Keys.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            List<double[]> near=[];
            for(int j=Math.Max(0,i-12);j<=i+12;j++)
                if(i!=j&&levels.TryGetValue(j,out var v))near.Add(v);
            if(near.Count>=2&&Brighter(levels[i],near))output[i]=output[i] with{Risk=output[i].Risk|SurveyRisk.Pulse};
        }
        return records.Select(r=>output.GetValueOrDefault(r.Index)??new SurveyEvent(r.Index,SurveyRisk.Unknown)).ToArray();
    },ct);
}
