namespace TimeCraft;

// WinUI displays sRGB. The encoder composites limited-range Y'CbCr with
// BT.709 transfer. In the preview we mix full-range R'G'B' with that same
// transfer, then convert once for display. Matrix conversion commutes with
// opacity; 4:2:0 subsampling and 8/10-bit quantization still differ.
internal static class FilmTransfer
{
    static readonly byte[] encoding=Map(static value=>
    {
        double linear=value<=.04045?value/12.92:Math.Pow((value+.055)/1.055,2.4);
        return linear<.018?4.5*linear:1.099*Math.Pow(linear,.45)-.099;
    });
    static readonly byte[] display=Map(static value=>
    {
        double linear=value<.081?value/4.5:Math.Pow((value+.099)/1.099,1/.45);
        return linear<=.0031308?12.92*linear:1.055*Math.Pow(linear,1/2.4)-.055;
    });
    static byte[] Map(Func<double,double> curve)=>Enumerable.Range(0,256)
        .Select(i=>(byte)Math.Clamp((int)Math.Round(curve(i/255d)*255),0,255)).ToArray();
    static void Convert(Span<byte> pixels,byte[] lut,CancellationToken ct)
    {
        for(int i=0;i<pixels.Length;i+=4)
        {
            if((i&65535)==0)ct.ThrowIfCancellationRequested();
            pixels[i]=lut[pixels[i]];pixels[i+1]=lut[pixels[i+1]];pixels[i+2]=lut[pixels[i+2]];
        }
    }
    internal static void ToVideo(Span<byte> pixels,CancellationToken ct=default)=>Convert(pixels,encoding,ct);
    internal static void ToScreen(Span<byte> pixels,CancellationToken ct=default)=>Convert(pixels,display,ct);
    internal static byte VideoCode(byte code)=>encoding[code];
}
