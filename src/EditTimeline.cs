namespace TimeCraft;

// Ranges are zero-based and exclude End. The incoming clip owns the playhead
// during a transition, while the outgoing clip still contributes to the image.
internal readonly record struct EditPositionInfo(int Index,int Local,int Frame);
internal sealed partial class EditTimeline
{
    sealed record State(EditProject Project,int Cursor);
    readonly UndoHistory<State> history=new();
    public IEditHistory Actions=>history;
    static EditProject Empty()=>new([],[],new(true,false));
    public EditProject Project {get;private set;}=Empty();
    EditProject? saved;
    public bool Dirty=>!ReferenceEquals(saved,Project);
    public bool CanUndo=>history.Position>0;
    public bool CanRedo=>history.After.Count>0;
    public int Cursor {get;private set;}
    public long Session {get;private set;}
    public int[] Offsets {get;private set;}=[0];
    public int Total=>Offsets[^1];
    public EditCut[] Cuts=>Project.Cuts;
    public EditSource[] Sources=>Project.Sources;
    public EditPositionInfo Position=>Locate(Cursor);
    public int Index=>Position.Index;
    public EditCut? Selected=>Total==0?null:Cuts[Index];

    public EditTimeline(){MarkSaved();}
    public void MarkSaved()=>saved=Project;
    internal Action HistoryCheckpoint()
    {
        var restore=history.Checkpoint();
        var clean=saved;
        return ()=>{restore();saved=clean;};
    }
    public EditPositionInfo Locate(int frame)
    {
        if(Total==0)return new(-1,0,0);
        int target=Math.Clamp(frame,0,Total-1);
        int i=Array.BinarySearch(Offsets,target);
        if(i<0)i=~i-1;
        int local=target-Offsets[i];
        return new(i,local,Cuts[i].SourceAt(local));
    }
    public void Seek(int frame)=>Cursor=Math.Clamp(frame,0,Math.Max(0,Total-1));
    public void Reset(EditProject? project=null)
    {
        Assign(project??Empty(),0);
        history.Clear();MarkSaved();Session++;
    }
    public static int[] BuildOffsets(EditCut[] cuts)
    {
        var offsets=new int[cuts.Length+1];
        int end=0,previous=0;
        for(int i=0;i<cuts.Length;i++)
        {
            var cut=cuts[i];
            if(cut.Start<0||cut.End<=cut.Start||cut.End>cut.Source.Clip.Count)
                throw new InvalidDataException("请检查入点和出点，至少保留一帧");
            if(cut.Fade?.Valid(cut.Count)==false||!ValidTransition(cut.Blend,cut.Overlap,TransitionLimit(previous,cut.Count)))
                throw new InvalidDataException($"片段 {i+1} 的入场转场无效");
            offsets[i]=end-cut.Overlap;
            end=checked(offsets[i]+cut.Count);
            previous=cut.Count-cut.Overlap;
        }
        offsets[^1]=end;
        return offsets;
    }
    internal static int TransitionLimit(int left,int right)=>Math.Clamp(Math.Min(left,right)-1,0,30);
    internal static bool ValidTransition(BlendKind kind,int frames,int max)=>kind switch
    {
        BlendKind.Cut=>frames==0,
        BlendKind.Dissolve or BlendKind.Black or BlendKind.Wipe or BlendKind.PushLeft or BlendKind.WipeSoft=>frames>=1&&frames<=max,
        _=>false
    };
    void Assign(EditProject project,int cursor,(int Index,int Local)? focus=null)
    {
        if(project.Sources.Length>256||project.Cuts.Length>100_000)throw new InvalidOperationException("素材或片段数量超出工程范围");
        var offsets=ReferenceEquals(project.Cuts,Cuts)?Offsets:BuildOffsets(project.Cuts);
        if(focus is {} position&&position.Index>=0)
        {
            int i=position.Index;
            int last=offsets[i+1]-offsets[i]-1;
            cursor=offsets[i]+Math.Clamp(position.Local,0,last);
        }
        Project=project;Offsets=offsets;Seek(cursor);
    }
    void Commit(string title,EditProject project,int cursor,(int Index,int Local)? focus=null)
    {
        var old=new State(Project,Cursor);
        Assign(project,cursor,focus);
        history.Record(title,()=>old);
    }
    void CommitCuts(string title,EditCut[] cuts,int index,int local)
    {
        // Keep each incoming overlap as long as the previous clip still has
        // an exclusive frame after accounting for its own incoming overlap.
        int previous=0;
        for(int i=0;i<cuts.Length;i++)
        {
            var cut=cuts[i];
            int overlap=Math.Min(cut.Overlap,TransitionLimit(previous,cut.Count));
            if(overlap!=cut.Overlap)
                cuts[i]=cut with{Blend=overlap==0?BlendKind.Cut:cut.Blend,Overlap=overlap};
            previous=cut.Count-overlap;
        }
        Commit(title,Project with{Cuts=cuts},0,(index,local));
    }
    public void History(bool back)=>GoTo(history.Position+(back?-1:1));
    public void GoTo(int index)
    {
        if(index<0||index>history.Count||index==history.Position)return;
        var state=history.MoveTo(index,new(Project,Cursor));
        Assign(state.Project,state.Cursor);
    }
    public void SetOptions(VideoSettings options)
    {
        options.Validate();
        if(Project.Options!=options)Commit("更改输出设置",Project with{Options=options},Cursor);
    }
    public void SetTransition(BlendKind kind,int frames)
    {
        if(Selected is not {} cut)throw new InvalidOperationException("请先选择片段");
        int i=Index;
        int left=i==0?0:Cuts[i-1].Count-Cuts[i-1].Overlap;
        int right=cut.Count-(i+1<Cuts.Length?Cuts[i+1].Overlap:0);
        int max=TransitionLimit(left,right);
        if(!ValidTransition(kind,frames,max))
            throw new InvalidOperationException(max==0?"该片段没有可用于入场转场的帧":$"硬切须为零帧，入场转场可用 1–{max} 帧");
        if(cut.Blend==kind&&cut.Overlap==frames)return;
        var clips=Cuts.ToArray();
        clips[i]=cut with{Blend=kind,Overlap=frames};
        Commit("修改转场",Project with{Cuts=clips},0,(i,Position.Local));
    }
    public void SetMusic(MusicTrack[] tracks)
    {
        var next=Project with{Music=tracks};
        if(next.Music.Length==Project.Music.Length&&next.Music.Zip(Project.Music).All(pair=>
            (pair.First with{Keys=pair.Second.Keys})==pair.Second&&pair.First.Keys.SequenceEqual(pair.Second.Keys)))return;
        string name=tracks.Length>Project.Music.Length?"添加配乐":tracks.Length<Project.Music.Length?"移除配乐":
            tracks.Zip(Project.Music).Any(t=>t.First.Marks!=t.Second.Marks)?"编辑节拍标记":
            tracks.Zip(Project.Music).Any(t=>!t.First.Keys.SequenceEqual(t.Second.Keys))?"编辑音量关键帧":"调整配乐";
        Commit(name,next,Cursor);
    }
    public void SetCaptions(Subtitle[] items)
    {
        var next=Project with{Captions=items};
        if(!next.Captions.SequenceEqual(Project.Captions))Commit("编辑字幕",next,Cursor);
    }
    public bool Contains(EditSource source)=>Sources.Any(s=>ReferenceEquals(s,source));
    public void Append(EditSource source,int start=0)
    {
        var pool=Contains(source)?Sources:[..Sources,source];
        Commit("加入时间线",Project with{Sources=pool,Cuts=[..Cuts,new(source,0,source.Clip.Count)]},checked(Total+start));
    }
    internal void AppendSurvey(EditSource source,SurveySpan[] spans,int offset)
    {
        if(spans.Length==0)throw new InvalidOperationException("处理清单没有保留帧");
        var added=spans.Select(s=>new EditCut(source,s.First-offset,s.End-offset)).ToArray();
        var pool=Contains(source)?Sources:[..Sources,source];
        Commit("加入巡检处理结果",Project with{Sources=pool,Cuts=[..Cuts,..added]},Total);
    }
    public void Forget(EditSource source)
    {
        if(Project.Uses(source)>0)throw new InvalidOperationException("时间线仍在使用此素材，请先移除对应片段");
        Commit("移除剪辑素材",Project with{Sources=Sources.Where(s=>!ReferenceEquals(s,source)).ToArray()},Cursor);
    }
    public void Replace(EditSource previous,EditSource source)
    {
        if(!Contains(previous)||!ReferenceEquals(source.Clip,previous.Clip))throw new InvalidOperationException("源序列已改变");
        Commit("更新剪辑素材",Project with{
            Sources=Sources.Select(s=>ReferenceEquals(s,previous)?source:s).ToArray(),
            Cuts=Cuts.Select(c=>ReferenceEquals(c.Source,previous)?c with{Source=source}:c).ToArray(),
            Overlays=Project.Overlays.Select(o=>ReferenceEquals(o.Shot.Source,previous)?o with{Shot=o.Shot with{Source=source}}:o).ToArray()
        },Cursor);
    }
    public void Trim(int start,int end,bool reset=false)
    {
        if(Selected is not {} cut||!reset&&cut.Low==start&&cut.High==end)return;
        if(start<0||end<=start||end>cut.Source.Clip.Count)throw new InvalidOperationException("入点与出点应在源序列内，入点不能晚于出点");
        var pose=cut.Editable.Camera;
        var selected=cut with{Start=start,End=end,Motion=pose==EditCut.Normal?null:pose};
        CommitTiming(selected with{Fade=cut.Fade?.Resize(selected.Count,cut.Count)},"修剪源范围");
    }
    public void Move(int from,int to)
    {
        if(from==to||from<0||to<0||from>=Cuts.Length||to>=Cuts.Length)return;
        var clips=Cuts.ToList();
        var cut=clips[from];clips.RemoveAt(from);clips.Insert(to,cut);
        CommitCuts("移动片段",clips.ToArray(),to,Index==from?Position.Local:0);
    }
    public void Change(string action)
    {
        if(action is "undo" or "redo"){History(action=="undo");return;}
        if(Selected is not {} cut)return;
        var clips=Cuts.ToList();
        var (index,local,frame)=Position;
        switch(action)
        {
            case "split":
                if(!CanSplit)return;
                clips[index]=cut.Window(0,local);
                clips.Insert(index+1,cut.Window(local,cut.Count) with{Blend=BlendKind.Cut,Overlap=0});
                CommitCuts("分割片段",clips.ToArray(),index+1,0);
                break;
            case "copy":
                clips.Insert(index+1,cut);
                CommitCuts("复制片段",clips.ToArray(),index+1,0);
                break;
            case "remove":
                clips.RemoveAt(index);
                CommitCuts("移除片段",clips.ToArray(),Math.Min(index,clips.Count-1),index<clips.Count?0:int.MaxValue);
                break;
            case "left":case "right":Move(index,index+(action=="left"?-1:1));break;
        }
    }
}

internal sealed partial record EditProject
{
    internal (MasterRender Render,string? Originals)[] MainRenders()=>Cuts.Select(c=>(
        new MasterRender(c.Source.Clip,c.Source.Keys,c.Start,c.End),c.Source.Originals)).ToArray();
}
