using System.Runtime.InteropServices;
using System.Text;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckAssess77(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var project=await Task.Run(()=>EditProject.Load(args[1],_=>{},ct));
        var movie=Path.GetFullPath(args[2]);
        string root=Directory.CreateDirectory(args[3]).FullName;
        var night=project.Sources[0];
        check(EditTimeline.BuildOffsets(project.Cuts)[^1]==Total77&&project.Options is {Hevc:true,Fill:true}
            &&project.Cuts[0].Motion==null&&project.Music.Length==2,"复核同一剪辑，使用铺满的原始星空视角、4K 10 位和双音轨");
        await InspectVideo(movie,Total77,project.Options,log,check);
        var result=new List<string>{"成片帧从1起,时间码,代理与解码RGB平均绝对差,前后帧误差变化,候选所在原片,相对位置,预览亮线差,成片亮线差"};
        var lines=new Dictionary<(int Event,int At),(double Reference,double Decoded)>();
        var errors=new List<double>();
        void Examine(int n,Frame reference,byte[] pixels,double mae)
        {
            string detail=",,,";
            foreach(int id in Events77.Where(i=>Math.Abs(i-n)<=2))
            {
                var t=EventLine77(night,id);
                double ratio=(double)night.Clip.Height/night.Clip.Width*reference.Width/reference.Height;
                float Map(float y)=>(float)(.5+(y-.5)*ratio);
                var line=t with{Y1=Map(t.Y1),Y2=Map(t.Y2)};
                if(line.Y1<0||line.Y2<0||line.Y1>1||line.Y2>1)throw new IOException("16∶9 取景切掉了亮线");
                double a=GuardContrast(reference,line),b=GuardContrast(reference with{Bgra=pixels},line);
                detail=FormattableString.Invariant($"{night.Clip.Centers[id]},{n-id},{a:F4},{b:F4}");
                lines.Add((id,n),(a,b));
            }
            double change=errors.Count==0?0:mae-errors[^1];
            errors.Add(mae);
            result.Add(FormattableString.Invariant($"{n+1},{TimeClip.Code(n)},{mae:F5},{change:F5},{detail}"));
        }
        await CompareFilm(movie,project,log,check,ct,Examine);
        string path=Path.Combine(root,"成片逐帧复核-"+Guid.NewGuid().ToString("N")[..8]+".csv");
        await File.WriteAllLinesAsync(path,result,new UTF8Encoding(true));
        log.WriteLine(path);
        check(errors.Count==Total77&&errors[0]<1&&errors[^1]<1&&errors.Skip(123).Take(12).Max()<7,
            $"首尾黑场和 12 帧交叠正常，转场最高 {errors.Skip(123).Take(12).Max():F4}/255");
        foreach(int id in Events77)
        {
            var value=lines[(id,id)];
            double peak=lines.Where(p=>p.Key.Event==id&&p.Key.At!=id).Max(p=>p.Value.Decoded);
            check(value.Reference>1&&value.Decoded>Math.Max(1,peak),
                $"{night.Clip.Centers[id]} 亮线在预览和视频同一帧可测，{value.Reference:F2} → {value.Decoded:F2}，前后各两帧同位置最大 {peak:F2} / 255");
        }
        var start=MixTool("-f","lavfi","-i","color=s=160x90:r=30:d=12");
        if(!SoundMix.AddInputs(start,project.Music,Total77,ct))throw new IOException("未生成混音");
        foreach(var v in new[]{"-map","[mix]","-c:a","pcm_f32le","-f","f32le","pipe:1"})start.ArgumentList.Add(v);
        var expected=await MixRead(start,ct);
        var audio=await MixRead(MixTool("-i",movie,"-map","0:a:0","-c:a","pcm_f32le","-f","f32le","pipe:1"),ct);
        EvaluateScore77(expected,audio,log,check);
    }

    static void EvaluateScore77(byte[] expected,byte[] audio,StreamWriter log,Action<bool,string> check)
    {
        const int frame=SoundMix.SamplesPerFrame,n=Total77*frame;
        check(expected.Length==n*8&&audio.Length>=n*8&&audio.Length<(n+1024)*8,
            $"双声道每声道 {n} 个采样，AAC 解码补尾 {audio.Length/8-n} 个采样");
        var a=MemoryMarshal.Cast<byte,float>(expected);var b=MemoryMarshal.Cast<byte,float>(audio);
        double peak=0,power=0,delta=0;
        for(int k=0;k<a.Length;k++)
        {
            peak=Math.Max(peak,Math.Abs(b[k]));
            power+=a[k]*a[k];delta+=Math.Pow(a[k]-b[k],2);
        }
        double snr=10*Math.Log10(power/Math.Max(delta,1e-15));
        check(peak is >.02 and <1&&snr>20,$"AAC 双声道峰值 {peak:F4}，混音对照信噪比 {snr:F2} dB，未见削波");
        foreach(int at in new[]{12,60,129,189,249,321})
        {
            int offset=0;
            double best=double.MaxValue;
            for(int lag=-48;lag<=48;lag++)
            {
                double e=0;
                for(int k=at*frame*2;k<(at+4)*frame*2;k++)
                {
                    double diff=a[k]-b[k+lag*2];e+=diff*diff;
                }
                if(e<best){best=e;offset=lag;}
            }
            log.WriteLine($"琴声 {TimeClip.Code(at)}  AAC 相对混音局部误差最小时偏移 {offset} 采样");
            check(Math.Abs(offset)<24,$"第 {at+1} 帧附近偏差小于 0.5 ms");
        }
    }
}
