namespace TimeCraft;

internal readonly record struct ReviewSection(int First,int End,int PlayFirst,int PlayEnd)
{
    internal bool Contains(int index)=>index>=First&&index<End;
    internal bool Includes(int index)=>index>=PlayFirst&&index<PlayEnd;
    internal static ReviewSection[] Build(SurveyReview review)
    {
        var points=review.Points;
        bool Trigger(SurveyPoint p)=>p.Flags!=0||review.Event(p.Index).Risk!=0||
            review.Decision(p.Index) is SurveyDecision.Keep or SurveyDecision.Defect or SurveyDecision.Skip or SurveyDecision.Replace||
            review.Human(p.Index) is not (TrailKind.None or TrailKind.Other);
        // Padding is context only. Neither it nor a sparse sampling hole may
        // join separate events. Every playback frame has real measurements.
        List<ReviewSection> result=[];
        for(int k=0;k<points.Length;)
        {
            if(!Trigger(points[k])){k++;continue;}
            int first=points[k].Index,left=k;
            while(++k<points.Length&&points[k].Index==points[k-1].Index+1&&Trigger(points[k])){}
            int end=points[k-1].Index+1,right=k-1;
            while(left>0&&points[left-1].Index>=first-2&&points[left-1].Index+1==points[left].Index)left--;
            while(right+1<points.Length&&points[right+1].Index<end+2&&points[right+1].Index==points[right].Index+1)right++;
            result.Add(new(first,end,points[left].Index,points[right].Index+1));
        }
        return result.ToArray();
    }
}
