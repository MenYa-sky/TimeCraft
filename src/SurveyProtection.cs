namespace TimeCraft;

// This is an explicit handoff. It never changes a survey prediction, replaces
// a source path, or makes an assistant label into a human confirmation.
internal readonly record struct GuardChoices(bool Candidates,bool Assistant,bool Pulses);
internal sealed record SurveyProtection(MeteorTrail[] Lines,int[] Sky,int[] Pulses,int Match,int Unlocated,int Manual)
{
    internal static SurveyProtection Map(SurveyReview review,StackInput[] inputs,GuardChoices choices)
    {
        var byPath=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        for(int k=0;k<inputs.Length;k++)
            if(!byPath.TryAdd(Path.GetFullPath(inputs[k].Path),k))
                throw new InvalidDataException("目标原片重复，不能安全定位保护帧");
        int matched=0,unlocated=0,manual=0;
        List<MeteorTrail> lines=[];
        List<int> sky=[],flashes=[];
        foreach(var point in review.Points)
        {
            var input=point.Record.Input;
            if(!byPath.TryGetValue(Path.GetFullPath(input.Path),out int at))continue;
            var file=inputs[at];
            if(input.Size!=file.Size||input.Modified!=file.Modified)
                throw new InvalidDataException("匹配的原片时间或大小已变化，请重新巡检");
            matched++;
            int i=point.Index;
            var entry=review.Event(i);
            var own=review.SampleAt(i);
            var assisted=choices.Assistant?review.SampleAt(i,BlindOrigin.Assistant):null;
            var explicitKind=review.Human(i);
            var kind=explicitKind!=TrailKind.None?explicitKind:own?.Kind??TrailKind.None;
            if(choices.Pulses&&(kind==TrailKind.Light||entry.Risk.HasFlag(SurveyRisk.Pulse)||
                point.Has(SurveyFlag.Background)||kind==TrailKind.None&&assisted?.Kind==TrailKind.Light))flashes.Add(at);
            // A negative or inconclusive human review cannot add an automatic
            // stack mask. Existing stack selections are never implicitly removed.
            if(kind is not (TrailKind.Meteor or TrailKind.None))continue;
            var marked=kind==TrailKind.Meteor||kind==TrailKind.None&&assisted?.Kind==TrailKind.Meteor;
            var source=own??(marked?assisted:null);
            var strokes=source?.Strokes.Where(s=>s.Kind==TrailKind.Meteor).ToArray()??[];
            if(strokes.Length!=0)
            {
                foreach(var stroke in strokes)lines.Add(stroke.Line with{Index=at});
                manual+=strokes.Length;sky.Add(at);continue;
            }
            if(!marked&&!choices.Candidates)continue;
            bool Rejected(MeteorTrail line)=>source?.Strokes.Any(s=>s.Kind!=TrailKind.Meteor&&
                (MeteorScan.SameTrace(s.Line,line)||MeteorScan.SameTrace(line,s.Line)))==true;
            var candidates=entry.Lines().Where(t=>!Rejected(t)&&review.GuessLine(t).Kind==TrailKind.Meteor).ToArray();
            // A satellite elsewhere in a positive frame is not evidence for
            // the unlocated meteor. Do not protect the wrong geometry.
            if(marked&&candidates.Length==0&&entry.Trail is {} only&&!Rejected(only)&&entry.Additional==null&&
               review.GuessLine(only) is {Count:1,Kind:TrailKind.Unsure}&&entry.Trace is {Extension:<40,Clipped:false})
                candidates=[only];
            if(candidates.Length==0)
            {
                if(marked){sky.Add(at);unlocated++;}
                continue;
            }
            sky.Add(at);
            foreach(var t in candidates)
            {
                var line=Extend(t,review.Measurement(i,t));
                lines.Add(line with{Index=at});
            }
        }
        if(matched==0)throw new InvalidDataException("当前选片与巡检原片没有交集");
        var result=lines.OrderBy(t=>t.Index).ToArray();
        MeteorTrail.Validate(result,inputs.Length);
        return new(result,sky.Order().ToArray(),flashes.Order().ToArray(),matched,unlocated,manual);
    }

    static MeteorTrail Extend(MeteorTrail t,SurveyTrace? profile)
    {
        if(profile==null)return t;
        // Protect faint tails beyond the luminous core. Use extra support
        // for long, slightly curved tracks without broadening short ones.
        double fraction=Math.Min(.20,Math.Clamp(profile.Length*.08,4,18)/(profile.Length+9));
        float dx=(float)((t.X2-t.X1)*fraction),dy=(float)((t.Y2-t.Y1)*fraction);
        float radius=(float)Math.Clamp((4.5+.018*Math.Max(0,profile.Length-80))/profile.PreviewHeight,.0045,.012);
        return t with{X1=Math.Clamp(t.X1-dx,0,1),Y1=Math.Clamp(t.Y1-dy,0,1),
            X2=Math.Clamp(t.X2+dx,0,1),Y2=Math.Clamp(t.Y2+dy,0,1),Radius=Math.Max(radius,t.Radius)};
    }

    internal (MeteorTrail[] All,HashSet<MeteorTrail> Selected) Merge(MeteorTrail[] existing,bool[] selected,int count)
    {
        if(existing.Length!=selected.Length)throw new InvalidDataException("保护选择数量不一致");
        var active=existing.Where((_,i)=>selected[i]).ToHashSet();
        var groups=existing.GroupBy(t=>t.Index).ToDictionary(g=>g.Key,g=>g.ToList());
        foreach(var t in Lines)
        {
            if(!groups.TryGetValue(t.Index,out var group))groups.Add(t.Index,group=[]);
            var duplicate=group.FirstOrDefault(s=>MeteorScan.SameTrace(s,t)||MeteorScan.SameTrace(t,s));
            if(duplicate!=null)
            {
                active.Add(duplicate);
                continue;
            }
            active.Add(t);group.Add(t);
        }
        var sorted=groups.OrderBy(k=>k.Key).SelectMany(p=>p.Value).ToArray();
        MeteorTrail.Validate(sorted,count);
        return (sorted,active);
    }

    // A global curve stays global. Suppress only the requested outputs and
    // migrate the flags to editable per-layer pins upon explicit analysis.
    internal LightCurve ApplyGlobal(LightCurve original)
    {
        var flags=original.GlobalPins?.ToArray()??new byte[original.Count];
        foreach(int i in Sky)flags[i]|=1;
        foreach(int i in Pulses)flags[i]|=3;
        return original.GlobalPins?.SequenceEqual(flags)==true?original:original with{GlobalPins=flags};
    }

    // Store pins in the editable per-layer manual channels so reanalysis,
    // history, project saves and full-resolution export all retain them.
    internal LayerLight Apply(LayerLight pair)
    {
        var sky=(byte[])pair.Sky.Manual.Clone();
        var land=(byte[])pair.Ground.Manual.Clone();
        foreach(int i in Sky)sky[i]=1;
        foreach(int i in Pulses)sky[i]=land[i]=1;
        if(sky.SequenceEqual(pair.Sky.Manual)&&land.SequenceEqual(pair.Ground.Manual)&&pair.Split)return pair;
        return pair with{Split=true,Sky=(pair.Sky with{Manual=sky}).Fit(),Ground=(pair.Ground with{Manual=land}).Fit()};
    }
}
