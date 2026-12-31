using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Photometry uses locations selected once from the control. The same
    // apertures are used for all variants. Values refer to display samples.
    static (int Selected,double Flux,double Wing,double SkyNoise,double GroundNoise,double Edge) StackStats56(
        Frame control,Frame sample,int[] line)
    {
        int w=sample.Width,h=sample.Height;
        if(w!=control.Width||h!=control.Height||line.Length!=w)throw new InvalidDataException("对照画幅不一致");
        double Pixel(Frame f,int x,int y)
        {
            int i=(y*w+x)*4;
            return .2126*f.Bgra[i+2]+.7152*f.Bgra[i+1]+.0722*f.Bgra[i];
        }
        List<double> flux=[],wing=[],sky=[],ground=[],seam=[];
        double Median(List<double> s)
        {
            if(s.Count==0)return 0;
            s.Sort();return s[s.Count/2];
        }
        for(int y=8;y<h-8;y++)
        for(int x=8;x<w-8;x++)
        {
            int d=y-line[x];
            if((x+y*3)%17==0)
            {
                double detail=Math.Abs(Pixel(sample,x,y)-.5*(Pixel(sample,x-1,y)+Pixel(sample,x+1,y)));
                if(d>18)ground.Add(detail);else if(d< -18)sky.Add(detail);else if(Math.Abs(d)<5)seam.Add(detail);
            }
            if(d>=-18)continue;
            var center=Pixel(control,x,y);
            if(center<55||center>240)continue;
            if(Pixel(control,x-1,y)>=center||Pixel(control,x+1,y)>center||
                Pixel(control,x,y-1)>=center||Pixel(control,x,y+1)>center)continue;
            double bg=0,peak=0;int n=0;
            bool isolated=true;
            for(int j=-5;j<=5&&isolated;j++)
            for(int i=-5;i<=5;i++)
            {
                int r=i*i+j*j;
                if(r==0)continue;
                var q=Pixel(control,x+i,y+j);
                if(q>=center&&r<=16){isolated=false;break;}
                if(r>=16&&r<=25){bg+=Pixel(sample,x+i,y+j);peak+=q;n++;}
            }
            if(!isolated||n==0||center-peak/n<30)continue;
            bg/=n;
            double total=0,wings=0;
            for(int j=-3;j<=3;j++)
            for(int i=-3;i<=3;i++)
            {
                int r=i*i+j*j;if(r>9)continue;
                double dn=Pixel(sample,x+i,y+j)-bg;
                total+=dn;
                if(r>=4)wings+=dn;
            }
            if(total>0){flux.Add(total);wing.Add(wings/total);}
        }
        return (flux.Count,Median(flux),Median(wing),Median(sky),Median(ground),Median(seam));
    }

    static double MatchDisplay(Frame a,Frame b)
    {
        if(a.Width!=b.Width||a.Height!=b.Height)return double.PositiveInfinity;
        long error=0;
        for(int k=0;k<a.Bgra.Length;k++)if((k&3)!=3)error+=Math.Abs(a.Bgra[k]-b.Bgra[k]);
        return error/(3d*a.Width*a.Height);
    }

    async Task CheckQuality56(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var root=Directory.CreateDirectory(Path.Combine(App.Results,"堆栈质量-"+Guid.NewGuid().ToString("N"))).FullName;
        var old=TimeClip.Open(args[1],ct);
        var journal=BatchJournal.Read(args[1]);
        var bound=await Task.Run(()=>old.Origin!.Bind(old,args[2],ct));
        var plan=bound with{Scale=4,Legacy=false,V9=true};
        check(journal.Version==8&&old.Count==3&&bound.Legacy&&old.Origin!.Legacy&&
            (plan with{Legacy=true,V9=false}).Matches(journal.Plan)&&!plan.Matches(journal.Plan),"按旧版 V8 绑定原片，拒绝跨算法续算");
        // Emulate an interrupted v8 export without touching the source directory.
        string prefix=Directory.CreateDirectory(Path.Combine(root,"旧版一帧")).FullName;
        foreach(string name in new[]{"plan.json",plan.Name(1)})
            File.Copy(Path.Combine(old.Folder,name),Path.Combine(prefix,name));
        File.WriteAllText(Path.Combine(prefix,"frames.jsonl"),journal.Lines().First()+"\n");
        SetWorkspace(Workbench.Stack);ChangeStackMode(StackBatch,new());
        BatchAdaptive.IsChecked=true;
        await ResumeBatch(prefix,args[2],true,outputRoot:root);
        check(batchResult?.Reused==1&&batchResult.Folder!=prefix&&!File.Exists(Path.Combine(prefix,"complete.json")),
            "真实 V8 断点续算复用首帧，旧任务保留 "+stackError);
        var resume=TimeClip.Open(batchResult!.Folder,ct);
        check(resume.Origin!.Legacy&&resume.Origin.Digests.SequenceEqual(old.Origin!.Digests),
            "续算整段 JPEG 与升级前逐个摘要相同");
        var gpu=await RenderGuardPlan(plan,Path.Combine(root,"新算法"),ct);
        var cpu=await RenderGuardPlan(plan,Path.Combine(root,"处理器"),ct,true);
        var current=BatchJournal.Read(gpu.Folder);
        check(current.Version==9&&plan.Matches(current.Plan)&&!gpu.Origin!.Legacy&&
            !gpu.Origin.Bind(gpu,args[2],ct).Legacy&&gpu.Origin.SkyRadii.SequenceEqual(old.Origin!.SkyRadii),
            "V9 重开保存新算法、实际窗口、流星位置和原片回算方式");
        var line=plan.Recipe.Active.First(t=>t.Index==plan.Radius+1);
        string[] records=current.Lines().ToArray();
        for(int i=0;i<gpu.Count;i++)
        {
            var a=await old.Read(i,old.W,ct);
            var b=await gpu.Read(i,gpu.W,ct);
            var c=await cpu.Read(i,cpu.W,ct);
            var baseline=StackStats56(a,a,old.Ridge);
            var next=StackStats56(a,b,gpu.Ridge);
            using var doc=JsonDocument.Parse(records[i]);
            var row=doc.RootElement;
            string backend=row.GetProperty("backend").GetString()!;
            log.WriteLine($"{old.Centers[i]}  {backend}  P95最大 {row.GetProperty("maxP95").GetDouble():F4} px  入选 {baseline.Selected} → {next.Selected} 星");
            log.WriteLine($"显示取样中位数  3px孔径净亮度 {baseline.Flux:F2} → {next.Flux:F2}  外圈占比 {baseline.Wing:P2} → {next.Wing:P2}   高频绝对偏差  天空 {baseline.SkyNoise:F2} → {next.SkyNoise:F2}  地景 {baseline.GroundNoise:F2} → {next.GroundNoise:F2}  分界 {baseline.Edge:F2} → {next.Edge:F2}");
            check(backend=="GPU"&&MatchDisplay(b,c)<.25,$"两条路径同框对照  {i+1}  RGB MAE {MatchDisplay(b,c):F5}");
            check(baseline.Selected>20&&next.Selected>20&&Math.Abs(next.Flux/baseline.Flux-1)<.2&&
                next.Wing<=baseline.Wing+.05,"相同星点孔径，无大范围失光或外翼明显增亮");
            check(next.Edge<=baseline.Edge*1.35+.12,"天地线高频偏差未形成明显噪声带");
            if(i==1)check(GuardContrast(b,line)>GuardContrast(a,line)*.85,$"中心弱线对比 {GuardContrast(a,line):F2} → {GuardContrast(b,line):F2}");
        }
        log.WriteLine("新算法 "+gpu.Folder);
    }
}
