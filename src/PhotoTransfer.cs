namespace TimeCraft;

// Area and bilinear interpolation should conserve radiance, in particular
// when bright stellar pixels cover a small part of an output pixel.
internal static class PhotoTransfer
{
    static readonly Lazy<float[]>[] Tables=Enumerable.Range(0,3).Select(space=>new Lazy<float[]>(()=>
        Enumerable.Range(0,65536).Select(i=>space==0?LensExposure.Decode((ushort)i):
            (float)FromCode(i/65535d,space)).ToArray())).ToArray();

    internal static float[] Linear(int space)=>space is >=0 and <=2?Tables[space].Value:
        throw new ArgumentOutOfRangeException(nameof(space));

    static double FromCode(double x,int space)=>space switch{
        1=>Math.Pow(x,563d/256),
        2=>x<1d/32?x/16:Math.Pow(x,1.8),
        _=>x<=.04045?x/12.92:Math.Pow((x+.055)/1.055,2.4)};

    internal static ushort Encode(double value,int space)
    {
        double x=Math.Clamp(value,0,1);
        double y=space switch{
            1=>Math.Pow(x,256d/563),
            2=>x<1d/512?16*x:Math.Pow(x,1/1.8),
            _=>x<=.0031308?12.92*x:1.055*Math.Pow(x,1/2.4)-.055};
        return (ushort)(y*65535+.5);
    }
}
