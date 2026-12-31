namespace TimeCraft;

public sealed partial class MainWindow
{
    // Verification-only input for replaying a detection run. Check every ordinal
    // and its source identity before accepting subpixel catalogue coordinates.
    static StarField LoadField37(string folder,int i,StackInput input)
    {
        using var b=new BinaryReader(File.OpenRead(BatchJournal.Local(folder,$"{i:D4}.bin",32+2400*12)));
        if(b.ReadInt32()!=i||b.ReadInt64()!=input.Size||b.ReadInt64()!=input.Modified||
            b.ReadInt32()!=1620||b.ReadInt32()!=1080)throw new InvalidDataException("星点记录与原片不符");
        int n=b.ReadInt32();
        if(n is <0 or >2400||b.BaseStream.Length!=32+n*12)throw new InvalidDataException("星点数量无效");
        var stars=new Star[n];
        for(int j=0;j<n;j++)
        {
            var p=new Star(b.ReadSingle(),b.ReadSingle(),b.ReadSingle());
            if(!(p.X is >=0 and <1620&&p.Y is >=0 and <1080&&p.Flux is >0 and <6400))
                throw new InvalidDataException("星点坐标无效");
            stars[j]=p;
        }
        return new(1620,1080,stars);
    }

    static async Task CheckRaw37(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var plan=BatchJournal.Read(args[1]).Plan;
        const int count=1200,anchor=600;
        var inputs=plan.Inputs.Select(p=>p with{Path=Path.Combine(args[2],p.Path)}).ToArray();
        check(inputs.Length==count&&inputs.Select((p,i)=>Path.GetFileName(p.Path)==$"DSC_{6301+i}.NEF"&&
            StackInput.Read(p.Path)==p).All(x=>x),"1200 张 NEF 与原始清单的名称、长度和修改时间一致");
        var samples=new[]{0,300,600,900,1199};
        var fields=new StarField[count];
        for(int i=0;i<count;i++)
        {
            if(args.Length>3)fields[i]=LoadField37(args[3],i,inputs[i]);
            if(args.Length==3||samples.Contains(i)||args[0]=="--audit39")
            {
                var frame=await MeteorScan.Preview(inputs[i],plan.Width,plan.Height,default);
                var actual=StarField.Detect(frame.Bgra,frame.Width,frame.Height,default);
                if(args.Length>3)
                    check(actual.Stars.Select(p=>new Star((float)p.X,(float)p.Y,(float)p.Flux)).SequenceEqual(fields[i].Stars),
                        $"第 {i+1} 帧重新读取 NEF 后星点与实测记录相同");
                else fields[i]=actual;
            }
        }
        if(args[0]=="--audit39")return;
        if(args[0]=="--raw40"){await CheckRaw40(fields,log,check);return;}
        if(args[0]=="--raw39"){await CheckQualityRaw(fields,log,check);return;}
        if(args[0]=="--raw38"){await CheckWideRaw(fields,inputs,log,check);return;}
        var box=new TargetBox(730,285,160,160);
        var original=new GroupMotion(.5,365d/1080,1620,1080,new());
        var reference=fields[anchor];
        async Task<TargetTrack> Run(StarField seed)=>await TargetTrack.AnalyzeStars(seed,i=>Task.FromResult(fields[i]),
            count,box,anchor,original,true,0,false,(_,_,_)=>{},default);
        var track=await Run(reference);
        var motion=track.Compose(new Dictionary<int,(double,double)>());
        check(!track.Partial,$"双向覆盖第 {track.First+1} 至 {track.Last+1} 帧，插补 {track.Bridged}，异常 {track.Rejected}");
        ReviewTrack37(track,motion,log,check);
        // Partition the same reference by brightness rank. No anchor star in
        // the second track can contribute a correspondence to the first one.
        var catalogue=track.Points.Select(p=>reference.Stars.First(s=>s.X==p.X&&s.Y==p.Y)).ToArray();
        var left=await Run(reference with{Stars=catalogue.Where((_,i)=>i%2==0).ToArray()});
        var right=await Run(reference with{Stars=catalogue.Where((_,i)=>i%2!=0).ToArray()});
        check(!left.Partial&&!right.Partial,$"独立参考星 {left.Points.Length}+{right.Points.Length} 颗，分别跟踪完整 1200 帧");
        var m1=left.Compose(new Dictionary<int,(double,double)>());
        var m2=right.Compose(new Dictionary<int,(double,double)>());
        var errors=new List<double>();
        var edges=new List<double>();
        foreach(int i in Enumerable.Range(0,count))
        {
            var p=left.Project(m1.At(i,true));var q=right.Project(m2.At(i,true));
            double d=double.Hypot(p.X-q.X,p.Y-q.Y);
            errors.Add(d);
            edges.Add(d+80*double.Hypot(p.Scale-q.Scale,2*Math.Sqrt(p.Scale*q.Scale)*Math.Sin((p.Degrees-q.Degrees)*Math.PI/360)));
        }
        errors.Sort();edges.Sort();
        check(errors[^1]<1&&edges[^1]<2,$"分组差异 中心中位 {errors[count/2]:F3}，P95 {errors[1139]:F3}，最大 {errors[^1]:F3} px；半径 80 处最大 {edges[^1]:F3} px");
        using var worker=new Develop(inputs[0].Path);
        foreach(int i in samples)
        {
            var image=(await worker.LandscapeAsync(inputs[i],default)).Image;
            var field=StarField.Detect(image.Bgra,image.Width,image.Height,default);
            var pose=track.Project(motion.At(i,true));
            double a=pose.Scale*Math.Cos(pose.Degrees*Math.PI/180),b=pose.Scale*Math.Sin(pose.Degrees*Math.PI/180);
            var distance=new List<double>();
            var used=new HashSet<Star>();
            foreach(var p in catalogue.Take(30))
            {
                double x=(pose.X+a*(p.X-box.Cx)-b*(p.Y-box.Cy))*image.Width/1620;
                double y=(pose.Y+b*(p.X-box.Cx)+a*(p.Y-box.Cy))*image.Height/1080;
                double D(Star s)=>double.Hypot(s.X-x,s.Y-y);
                var near=field.Stars.MinBy(D);
                if(D(near)<=5&&used.Add(near))distance.Add(D(near));
            }
            distance.Sort();
            check(distance.Count>=12&&distance[distance.Count/2]<3,
                $"{Path.GetFileName(inputs[i].Path)} 显影 {image.Width}×{image.Height}，5 px 内唯一近邻 {distance.Count}/30，中位距离 {distance.ElementAtOrDefault(distance.Count/2):F3} px");
        }
    }
}
