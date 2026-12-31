namespace TimeCraft;

internal static class ProofRender
{
    const int LumaNoiseChannel=20;
    const int ColorNoiseChannel=21;

    internal static async Task<(MasterImage Current,MasterImage? Before)> Run(TimeClip clip,TimeKeys keys,int index,
        string? originals,int mode,Action<string> report,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(index<0||index>=clip.Count)throw new ArgumentOutOfRangeException(nameof(index));
        var before=Comparison(keys,index,mode);
        var result=await new MasterRender(clip,keys,index,index+1).RenderProof(originals,before,report,ct);
        return Pair(result.Current,result.Before,mode);
    }

    internal static async Task<(MasterImage Current,MasterImage? Before,ProofSource Source)> Capture(
        TimeClip clip,TimeKeys keys,int index,string? originals,int mode,Action<string> report,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(index<0||index>=clip.Count)throw new ArgumentOutOfRangeException(nameof(index));
        var before=Comparison(keys,index,mode);
        var result=await new MasterRender(clip,keys,index,index+1).RenderProof(originals,before,report,ct,capture:true);
        var pair=Pair(result.Current,result.Before,mode);
        return (pair.Current,pair.Before,result.Source??throw new IOException("原片检查未取得像素缓冲区"));
    }

    internal static TimeKeys? Comparison(TimeKeys keys,int index,int mode)=>mode switch
    {
        0=>null,
        1=>WithoutNoise(keys,index),
        2=>WithoutLocalGrade(keys,index),
        _=>throw new ArgumentOutOfRangeException(nameof(mode))
    };

    internal static (MasterImage Current,MasterImage? Before) Pair(MasterImage current,MasterImage? before,int mode)=>
        (current,mode==0?null:before??current);

    static TimeKeys? WithoutNoise(TimeKeys keys,int index)
    {
        if(keys.Grades is not {} grades)return null;
        GradeTrack[]? edited=null;
        for(int i=0;i<grades.Length;i++)
        {
            var track=grades[i];
            if(track.ToneAt(LumaNoiseChannel,index,keys.Smooth)!=0)
                track=track.SetTone(LumaNoiseChannel,index,0);
            if(track.ToneAt(ColorNoiseChannel,index,keys.Smooth)!=0)
                track=track.SetTone(ColorNoiseChannel,index,0);
            if(ReferenceEquals(track,grades[i]))continue;
            edited??=(GradeTrack[])grades.Clone();
            edited[i]=track;
        }
        return edited==null?null:keys with{Grades=edited};
    }

    static TimeKeys? WithoutLocalGrade(TimeKeys keys,int index)
    {
        var grades=keys.Grades;
        bool local=grades?.Any(t=>t.Kind!=0)==true;
        bool legacy=keys.At(2,index).Ev!=0||keys.At(4,index).Ev!=0;
        var edge=keys.Edge;
        bool correction=edge is {Upper:not null} or {Lower:not null};
        if(!local&&!legacy&&!correction)return null;
        if(local)keys=keys.WithGrades(grades!.Where(t=>t.Kind==0).ToArray());
        if(correction)keys=keys with{Edge=edge! with{Upper=null,Lower=null},Version=10};
        if(!legacy)return keys;

        // The old recipe has separate sky and ground gradient tracks.
        var tracks=(SortedList<int,TimeGrade>[])keys.Tracks.Clone();
        tracks[2]=new();
        tracks[4]=new();
        return keys with{Tracks=tracks};
    }
}
