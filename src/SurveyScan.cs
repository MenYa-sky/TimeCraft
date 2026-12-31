namespace TimeCraft;

internal sealed record SurveyRecord(int Index,StackInput Input,SurveySample Sample);

internal static class SurveyScan
{
    internal static Task<SurveyRecord[]> Run(StackInput[] files,int[] indices,int upper,int lower,
        Action<int,SurveyRecord> progress,CancellationToken ct)=>Task.Run(()=>
    {
        if(upper<0||lower>100||lower-upper<18)throw new ArgumentException("请分开设置两条天空取样带");
        var results=new SurveyRecord[indices.Length];
        object gate=new();
        int count=0;
        Parallel.For<SurveyReader>(0,indices.Length,new ParallelOptions{CancellationToken=ct,MaxDegreeOfParallelism=3},
            ()=>new SurveyReader(),(i,_,reader)=>
        {
            ct.ThrowIfCancellationRequested();
            int frame=indices[i];
            var file=files[frame];
            SurveySample sample;
            try{sample=reader.Read(file,upper,lower,ct);}
            catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException)
            {
                sample=SurveySample.Failed(ex.Message);
            }
            ct.ThrowIfCancellationRequested();
            var record=results[i]=new SurveyRecord(frame,file,sample);
            lock(gate)progress(++count,record);
            return reader;
        },_=>{});
        return results;
    },ct);
}
