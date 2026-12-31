namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckAnchor69(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var outputs=await Task.Run(async()=>
        {
            var files=BatchPlan.Select(Enumerable.Range(6778,6).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")),default);
            var style=new RawStyle("auto",Balance:"auto",Shadows:72);
            async Task<StackedFrame> Single(RawStyle color)
            {
                await using var worker=new Develop(files[1].Path,color);
                return await worker.StackAsync(null,true,_=>{},default,3,4);
            }
            var before=await Single(style);
            var neutral=await Single(style with{Shadows=0});
            // Only the ground is stacked. The upper sky must be byte-identical
            // to the corresponding single shot before lossy proxy encoding.
            async Task<(int[] Ridge,int Width,int Height)> Boundary()
            {
                await using var worker=new Develop(files[1].Path,style);
                var measured=await worker.StackAsync(null,true,_=>{},default);
                return (measured.Ridge!,measured.Frame.Width,measured.Frame.Height);
            }
            var shape=await Boundary();
            if(shape.Ridge.Min()<shape.Height/3+16)throw new IOException("测试区域超出实际天空");
            var recipe=new StackRequest(0,1,0,shape.Ridge,false);
            var plan=new BatchPlan(files,recipe,shape.Width,shape.Height,4,Color:style);
            await using var batch=new Develop(files[1].Path,style);
            Frame? last=null;
            var folder=Path.Combine(App.Results,"anchor69-"+Guid.NewGuid().ToString("N")[..8]);
            await batch.BatchAsync(plan,folder,true,p=>
            {
                if(p.Saved==4&&p.Preview!=null)last=p.Preview;
                return Task.CompletedTask;
            },default,false,null);
            return (before,neutral,last);
        });
        var unstacked=outputs.before.Frame;
        log.WriteLine(outputs.before.Log);
        var n=unstacked.Width*(unstacked.Height/3)*4;
        check(unstacked.Width==2070&&unstacked.Height==1378&&outputs.last!=null,"1/4 分辨率，批量第 4 个中心 DSC_6782");
        check(!unstacked.Bgra.AsSpan(0,n).SequenceEqual(outputs.neutral.Frame.Bgra.AsSpan(0,n)),"暗部 72 与关闭提升的对照可区分");
        long changed=0,delta=0;
        for(int i=0;i<n;i++)
        {
            int d=Math.Abs(unstacked.Bgra[i]-outputs.last!.Bgra[i]);
            if(d!=0)changed++;
            delta+=d;
        }
        check(changed==0,$"固定首帧自动白平衡和暗部提升，天空 {n/4:N0} 像素差异通道 {changed:N0}，绝对差和 {delta:N0}");
    }
}
