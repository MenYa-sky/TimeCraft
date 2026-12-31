namespace TimeCraft;

internal sealed record CaptionStyle(int Face,bool Bold,int Rgb,int Outline,int Backdrop,int Fade)
{
    internal static readonly CaptionStyle Plain=new(0,false,0xffffff,-1,0,0);
    internal static readonly string[] Fonts=["Microsoft YaHei","DengXian","SimSun","KaiTi"];
    internal static readonly string[] Labels=["微软雅黑","等线","宋体","楷体"];
    internal string Font=>Fonts[Face];
    internal void Validate()
    {
        if((uint)Face>=(uint)Fonts.Length||Rgb is <0 or >0xffffff||Outline is < -1 or >16||
            Backdrop is <0 or >100||Fade is <0 or >900)
            throw new InvalidDataException("字体、颜色、描边、底色或渐变无效");
    }
}
internal sealed partial record Subtitle
{
    internal CaptionStyle Look=>Style??CaptionStyle.Plain;
    internal int WeightAt(int frame)
    {
        if(frame<Start||frame>=End)return 0;
        int fade=Math.Min(Look.Fade,(End-Start-1)/2);
        return fade<=0?255:Math.Min(255,(int)Math.Round(255d*Math.Min(frame-Start,End-1-frame)/fade));
    }
}

internal sealed record FilmCard(string Text,int Length,int Shade,int Size,CaptionStyle Style)
{
    internal FilmCard Validate()
    {
        if(Length is <1 or >18000||Shade is <0 or >100||Style==null||Size is <44 or >260)
            throw new InvalidDataException("片头片尾时长、背景或字号无效");
        Style.Validate();
        var title=EditProject.NormalTitle(new(0,Length,Text,Math.Min(Size,160),1,Style));
        return this with{Text=title.Text};
    }
    internal Subtitle At(int first,int end)=>new(first,end,Text,Size,1,Style);
}
internal readonly record struct CardFrame(Subtitle Title,int Shade)
{
    internal double Light(int frame)=>1-Shade*Title.WeightAt(frame)/25500d;
}
internal sealed partial record EditProject
{
    FilmCard? opening,closing;
    public FilmCard? Opening {get=>opening;init=>opening=value?.Validate();}
    public FilmCard? Closing {get=>closing;init=>closing=value?.Validate();}
    internal bool HasCards=>Opening!=null||Closing!=null;
    internal static Subtitle NormalTitle(Subtitle item)=>ValidateCaptions([item])[0];

    // The two titles stay at their respective ends when the user retimes or
    // trims the main track. If the film shrinks, share its frames in proportion
    // to requested durations, retaining the original durations in the project.
    internal (int Intro,int Outro) CardLengths(int total)
    {
        int a=Opening?.Length??0,b=Closing?.Length??0;
        if(total<=0)return(0,0);
        if(a+b<=total)return(a,b);
        if(a==0||b==0||total==1)return a==0?(0,total):(total,0);
        int enter=Math.Clamp((int)Math.Round(total*(double)a/(a+b)),1,total-1);
        return(enter,total-enter);
    }
    internal CardFrame? CardAt(int time,int total)
    {
        if(!HasCards||time<0||time>=total)return null;
        var (a,b)=CardLengths(total);
        if(time<a&&Opening!=null)return new(Opening.At(0,a),Opening.Shade);
        if(time>=total-b&&Closing!=null)return new(Closing.At(total-b,total),Closing.Shade);
        return null;
    }
}
internal sealed partial class EditTimeline
{
    internal void SetCard(bool first,FilmCard? card)
    {
        if((first?Project.Opening:Project.Closing)==card)return;
        var next=first?Project with{Opening=card}:Project with{Closing=card};
        Commit((card==null?"移除":"编辑")+(first?"片头":"片尾"),next,Cursor);
    }
}
