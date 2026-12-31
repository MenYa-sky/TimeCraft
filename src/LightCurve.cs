using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace TimeCraft;

// Metered, pre-keyframe EV and the applied compensation travel together.
// All UI edits replace this snapshot rather than mutating an export.
internal sealed record LightCurve(float[][] Samples,int Region,int Radius,int Strength,bool Enabled,float[] Correction,LayerLight? Layers=null)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? GlobalPins {get;init;}
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int tc_meter_v9([In]byte[] pixels,nuint size,nuint width,nuint height,[Out]float[] values);
    [DllImport("timecraft_timeline.dll",CallingConvention=CallingConvention.Cdecl)]
    internal static extern int tc_compensation_v9([In]float[] levels,nuint count,nuint radius,float strength,[Out]float[] correction);

    public static float[] Measure(Frame frame)
    {
        var values=new float[4];
        if(tc_meter_v9(frame.Bgra,(nuint)frame.Bgra.Length,(nuint)frame.Width,(nuint)frame.Height,values)!=1)
            throw new IOException("亮度采样失败");
        return values;
    }
    public static LightCurve Create(float[][] samples)=>new LightCurve(samples,0,6,90,true,[]).Update(0,6,90,true);
    public LightCurve Update(int region,int radius,int strength,bool enabled)
    {
        if(region is <0 or >3||radius is <2 or >30||strength is <0 or >100||Samples.Length<3||
            Samples.Any(row=>row==null||row.Length!=4||row.Any(v=>!(v is >=-16 and <=2))))
            throw new InvalidDataException("去闪参数或亮度采样无效");
        float[] original=Samples.Select(row=>row[region]).ToArray();
        var result=new float[Samples.Length];
        if(tc_compensation_v9(original,(nuint)Samples.Length,(nuint)radius,strength/100f,result)!=1)
            throw new InvalidDataException("无法计算去闪曲线");
        return this with{Region=region,Radius=radius,Strength=strength,Enabled=enabled,Correction=result};
    }
    public bool Matches(int count)
    {
        if(Samples?.Length!=count||Correction?.Length!=count||Layers?.Valid(count)==false)return false;
        if(GlobalPins is {} flags&&(flags.Length!=count||Layers?.Split==true||flags.Any(v=>v is not (0 or 1 or 3))))return false;
        var expected=Update(Region,Radius,Strength,Enabled);
        return expected.Correction.Zip(Correction).All(pair=>Math.Abs(pair.First-pair.Second)<0.00001f&&Math.Abs(pair.Second)<=.5f);
    }
    public float Ev(int index)=>Enabled&&Layers?.Split!=true&&GlobalPins?[index]!=3?Correction[index]:0;
    internal LayerLight TransferPins(LayerLight pair)
    {
        if(GlobalPins is not {} flags)return pair;
        LightBand Include(LightBand band,int bit)
        {
            var manual=band.Manual.ToArray();
            for(int i=0;i<manual.Length;i++)if((flags[i]&bit)!=0)manual[i]=1;
            return (band with{Manual=manual}).Fit();
        }
        return pair with{Sky=Include(pair.Sky,1),Ground=Include(pair.Ground,2)};
    }
    public float LayerEv(int index,bool sky)
    {
        if(!Enabled)return 0;
        if(Layers is not {Split:true} pair)
            return ((GlobalPins?[index]??0)&(sky?1:2))!=0?0:Correction[index];
        return pair.Stale?0:(sky?pair.Sky:pair.Ground).Ev(index);
    }
    public float Original(int index)=>Samples[index][Region];
    public float Target(int index)=>Original(index)+Correction[index];
    [JsonIgnore] public int Count=>Samples.Length;
}
