namespace TimeCraft;

// Coordinates are relative to the actual, unletterboxed proxy image.
internal sealed record LightReference(double Left,double Top,double Right,double Bottom)
{
    internal bool Valid=>Left is >=0 and <=1&&Top is >=0 and <=1&&Right is >=0 and <=1&&Bottom is >=0 and <=1&&
        Right-Left>=.01&&Bottom-Top>=.01;
}

internal sealed record LightAnalysisOptions(LightReference? Sky=null,LightReference? Ground=null,int SkyRounds=1,int GroundRounds=1,bool DayNight=false)
{
    internal bool Valid=>Sky?.Valid!=false&&Ground?.Valid!=false&&SkyRounds is >=1 and <=3&&GroundRounds is >=1 and <=3;
    internal int FramePasses=>1+Math.Max(SkyRounds,GroundRounds);
}

internal sealed class LightReferenceMeter
{
    const int Columns=12,Rows=8;
    readonly record struct Run(int Start,int End);
    sealed record Cell(Run[] Runs,int Count);
    static readonly float[] Linear=Enumerable.Range(0,256).Select(i=>{
        float s=i/255f;
        return s<=.04045f?s/12.92f:MathF.Pow((s+.055f)/1.055f,2.4f);
    }).ToArray();
    readonly Cell[] cells;

    internal LightReferenceMeter(LightReference box,int width,int height,byte[] mask,bool sky)
    {
        int left=(int)Math.Ceiling(box.Left*width-.5),right=(int)Math.Ceiling(box.Right*width-.5);
        int top=(int)Math.Ceiling(box.Top*height-.5),bottom=(int)Math.Ceiling(box.Bottom*height-.5);
        byte side=sky?(byte)255:(byte)0;
        var sample=new List<Cell>();
        for(int row=0;row<Rows;row++)for(int col=0;col<Columns;col++)
        {
            int x0=left+col*(right-left)/Columns,x1=left+(col+1)*(right-left)/Columns;
            int y0=top+row*(bottom-top)/Rows,y1=top+(row+1)*(bottom-top)/Rows;
            var runs=new List<Run>();
            int count=0;
            for(int y=y0;y<y1;y++)
            {
                int i=y*width+x0,end=y*width+x1;
                while(i<end)
                {
                    if(mask[i]!=side){i++;continue;}
                    int start=i;
                    do{i++;}while(i<end&&mask[i]==side);
                    runs.Add(new(start*4,i*4));
                    count+=i-start;
                }
            }
            if(count>0&&count*3>=(y1-y0)*(x1-x0))sample.Add(new(runs.ToArray(),count));
        }
        if(sample.Count<4||sample.Sum(c=>c.Count)<64)
            throw new IOException((sky?"天空":"地景")+"参考框与本层相交区域太小，请扩大或移动参考框");
        cells=sample.ToArray();
    }

    internal float Measure(Frame frame)
    {
        var data=frame.Bgra;
        Span<float> values=stackalloc float[Columns*Rows];
        for(int index=0;index<cells.Length;index++)
        {
            var cell=cells[index];
            double sum=0;
            foreach(var run in cell.Runs)
                for(int p=run.Start;p<run.End;p+=4)
                {
                    float value=.2126f*Linear[data[p+2]]+.7152f*Linear[data[p+1]]+.0722f*Linear[data[p]];
                    sum+=Math.Max(value,1f/65536);
                }
            values[index]=(float)Math.Log2(sum/cell.Count);
        }
        return LayerLight.TrimmedMean(values[..cells.Length]);
    }
}
