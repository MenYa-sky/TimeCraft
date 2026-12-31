namespace TimeCraft;

// ABI order is shared with the WinUI inspector and grade21.rs / grade22.rs.
// Each parameter owns a sparse key list. Editing tone never inserts a geometry key.
internal static class ToneCurves
{
    internal const int ToneCountV7=16;
    internal const int Count=22;
    internal static readonly string[] Labels=[
        "高光","阴影","白色色阶","黑色色阶","自然饱和度","清晰度","去朦胧",
        "阴影色相","阴影饱和度","阴影明度","中间调色相","中间调饱和度","中间调明度",
        "高光色相","高光饱和度","高光明度",
        "色温","色调","纹理","锐化","明度降噪","颜色降噪"];

    internal static bool IsHue(int channel)=>channel is 7 or 10 or 13;
    internal static bool IsUnsigned(int channel)=>channel is 8 or 11 or 14 or 19 or 20 or 21;
    internal static bool Valid(int channel,float value)=>channel is >=0 and <Count&&
        (IsHue(channel)?value is >=0 and <=360:IsUnsigned(channel)?value is >=0 and <=1:value is >=-1 and <=1);
    internal static bool Valid(Dictionary<int,SortedList<int,float>>? curves,int count)=>
        curves==null||curves.Count is >0 and <=Count&&curves.All(item=>
            item.Value is {Count:>0}&&item.Value.All(k=>k.Key>=0&&k.Key<count&&Valid(item.Key,k.Value)));

    internal static string Format(int channel,float value)=>IsHue(channel)?$"{value:0.#}°":$"{100*value:+0.#;-0.#;0}";
    internal static float At(int channel,SortedList<int,float> curve,int frame,bool smooth)
    {
        int lo=0,hi=curve.Count;
        while(lo<hi)
        {
            int m=(lo+hi)/2;
            if(curve.Keys[m]<frame)lo=m+1;
            else hi=m;
        }
        if(lo==curve.Count)return curve.Values[^1];
        if(lo==0||curve.Keys[lo]==frame)return curve.Values[lo];
        float t=(float)(frame-curve.Keys[lo-1])/(curve.Keys[lo]-curve.Keys[lo-1]);
        if(smooth)t=t*t*(3-2*t);
        float a=curve.Values[lo-1],b=curve.Values[lo],delta=b-a;
        if(!IsHue(channel))return Math.Clamp(a+delta*t,Math.Min(a,b),Math.Max(a,b));
        float hue=a+(delta>180?delta-360:delta< -180?delta+360:delta)*t;
        return hue>360?hue-360:hue<0?hue+360:hue;
    }
}
