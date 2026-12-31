using System.Text;

namespace TimeCraft;

internal static class TrailReportFile
{
    static string Cell(string? text)
    {
        if(string.IsNullOrEmpty(text))return "";
        if("=+-@".Contains(text.TrimStart().FirstOrDefault()))text="'"+text;
        return "\""+text.Replace("\"","\"\"")+"\"";
    }
    internal static string Save(string folder,SurveyReview review,CancellationToken ct)
    {
        string path=Path.Combine(folder,$"TimeCraft-亮线复核-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.csv");
        string temp=path+".part";
        var points=review.Points;
        var next=new string?[points.Length];
        string? after=null,before=null;
        for(int k=points.Length-1;k>=0;k--)
        {
            next[k]=after;
            if(review.Normal(points[k]))after=points[k].Name;
        }
        bool own=false;
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                own=true;
                using var file=new StreamWriter(stream,new UTF8Encoding(true),8192,true);
                file.WriteLine("区间帧号,目录帧号,文件名,亮线候选,短时增亮,背景变化,保护,前正常帧,后正常帧,状态,自动分类,人工分类,流星复核,轨迹起帧,轨迹末帧,依据,线长像素,峰值,覆盖百分比,端部平均亮度百分比,闪点,红色百分比,邻帧延伸百分比,较亮端百分比,检测宽,检测高,分类版本,同帧线数,逐线类别,人工盲审,助手看图,人工与预测流星分歧,助手与预测流星分歧");
                for(int k=0;k<points.Length;k++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p=points[k];int i=p.Index;
                    var e=review.Event(i);var chosen=review.Primary(i);
                    var t=review.Measurement(i,chosen);
                    var byLine=string.Join(" / ",e.Lines().Select(l=>SurveyReview.KindName(review.GuessLine(l).Kind)));
                    var vote=review.SampleAt(i);var assistant=review.SampleAt(i,BlindOrigin.Assistant);
                    var g=review.Guess(i);var h=review.Human(i);
                    string result=h==TrailKind.None?"未标注":h==TrailKind.Unsure?"存疑":
                        review.FalseAlarm(i)?"误报":review.Missed(i)?"补记流星":h==TrailKind.Meteor?"吻合":"非流星";
                    string span=e.Trail!=null?$"{g.First+1},{g.End}":",";
                    file.WriteLine($"{i-points[0].Index+1},{i+1},{Cell(p.Name)},{e.Risk.HasFlag(SurveyRisk.Line)},"+
                        $"{e.Risk.HasFlag(SurveyRisk.Pulse)},{p.Has(SurveyFlag.Background)},{review.Locked(i)},"+
                        $"{Cell(before)},{Cell(next[k])},{Cell(review.Describe(p))},{Cell(review.Prediction(i))},"+
                        $"{Cell(SurveyReview.KindName(h))},{result},{span},{Cell(g.Reason)},"+
                        $"{t?.Length},{t?.Peak},{t?.Coverage},{t?.Edge},{t?.Flashes},{t?.Red},{t?.Extension},"+
                        $"{t?.StrongerEnd},{t?.PreviewWidth},{t?.PreviewHeight},0.0.55,{e.Lines().Count()},{Cell(byLine)},"+
                        $"{Cell(vote==null?null:SurveyReview.KindName(vote.Kind))},{Cell(assistant==null?null:SurveyReview.KindName(assistant.Kind))},"+
                        $"{review.BlindMismatch(i,BlindOrigin.Reviewer)},{review.BlindMismatch(i,BlindOrigin.Assistant)}");
                    if(review.Normal(p))before=p.Name;
                }
                file.Flush();stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp,path,false);own=false;return path;
        }
        finally
        {
            if(own)
            {
                try{File.Delete(temp);}
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){App.Diagnostic(ex);}
            }
        }
    }
}
