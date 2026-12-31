using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    // Keep the live time recipe separate even if its clip is already in the bin.
    // Editing that recipe must not silently update cuts when reopening a project.
    sealed record ProjectView(Workbench Tab,int Cursor,int Frame,int LayerIndex,int GradePage,Guid[] GradeIds,int Bound);
    sealed record ProjectData(int Version,ProjectView View,StillState Still,byte[] Film,
        byte[]? Independent,TimeKeys? LinkedRecipe,ProjectMedia[] Media,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ProjectSeal? Integrity=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        LibraryState? LibraryData=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? LinkedOriginals=null);
    sealed record ProjectScene(ProjectView View,StillState Still,EditProject Film,EditSource? Time)
    {
        public long PhotoGeneration {get;init;}
        public LibraryState? LibraryData {get;init;}
        public EditProject? Standalone=>Time!=null&&View.Bound<0?new([Time],[],new(true,false)):null;
        // A time clip can have a verified RAW folder before "Update edit" is
        // clicked. Restoring this binding must not change the cut's snapshot.
        string? TimeOnlyFolder=>View.Bound>=0&&Film.Sources[View.Bound].Originals==null?Time?.Originals:null;
        IEnumerable<string> TimeOnlyFiles()
        {
            if(TimeOnlyFolder is not {} folder)yield break;
            if(Time?.Clip.Origin is not {} origin||!Path.IsPathFullyQualified(folder))throw new InvalidDataException("独立原片关联无效");
            foreach(var file in origin.Inputs)yield return Path.Combine(folder,file.Path);
        }
        public IEnumerable<string> Files()=>StillFiles(Still).Concat(Film.MediaFiles()).Concat(Standalone?.MediaFiles()??[]).Concat(TimeOnlyFiles())
            .Concat(LibraryData?.Items.Select(a=>a.FileName)??[]);
        public ProjectData Pack(ProjectMedia[] known,long knownGeneration=-1,ProjectSeal? integrity=null)
        {
            var video=Film.Pack(default);
            var extra=Standalone?.Pack(default);
            var linked=View.Bound>=0?TimeKeys.Validate(Time!.Keys,Time.Clip).ForStorage():null;
            var prior=known.ToDictionary(m=>m.FileName,StringComparer.OrdinalIgnoreCase);
            if(Still.Photo is {} photo&&knownGeneration!=PhotoGeneration)
            {
                prior.Remove(photo.Source);
                if(photo.Reference!=null)prior.Remove(photo.Reference);
            }
            var clips=Film.Sources.Select(s=>s.Clip).Append(Time?.Clip).OfType<TimeClip>().Where(c=>c.Source!=null);
            var inputs=(Still.Stack?.BoundInputs??[]).Concat(clips.SelectMany(c=>c.Files))
                .Concat(Film.Music.Select(m=>new StackInput(m.Path,m.Size,m.Modified)));
            foreach(var input in inputs)
                if(prior.TryGetValue(input.Path,out var item)&&(item.Size!=input.Size||item.Modified!=input.Modified))
                    prior.Remove(input.Path);
            if(LibraryData!=null)
                foreach(var a in LibraryData.Items)
                    if(prior.TryGetValue(a.FileName,out var old)&&(a.Modified!=old.Modified||a.Size!=old.Size))
                        prior.Remove(a.FileName);
            var registered=ProjectMedia.Capture(Files(),[..prior.Values]);
            if(LibraryData!=null)
            {
                var entries=LibraryData.Items.ToDictionary(a=>a.FileName,Library.Paths);
                foreach(var actual in registered)
                    if(entries.TryGetValue(actual.FileName,out var a)&&(actual.Size!=a.Size||actual.Modified!=a.Modified))
                        throw new IOException($"素材已变化，请核对后重新导入 {a.Name}");
            }
            var retained=integrity?.Retain(registered,known);
            return new(TimeOnlyFolder!=null?5:LibraryData?.Looks!=null?4:LibraryData!=null?3:retained==null?1:2,
                View,Still,video,extra,linked,registered,retained,LibraryData,TimeOnlyFolder);
        }
    }
    static readonly JsonSerializerOptions ProjectJson=new(){RespectRequiredConstructorParameters=true};
    static ProjectData DecodeProject(byte[] data)
    {
        var p=JsonSerializer.Deserialize<ProjectData>(data,ProjectJson);
        if(p is not {Version:1 or 2 or 3 or 4 or 5,View:{GradeIds.Length:3,GradePage:>=0 and <=2,LayerIndex:>=0 and <=4,Bound:>=-1},
            Film.Length:>0,Still:not null,Media:not null}||!Enum.IsDefined(p.View.Tab)||
            (p.View.Bound>=0)!=(p.LinkedRecipe!=null)||p.LinkedRecipe!=null&&p.Independent!=null)
            throw new InvalidDataException("不支持的工程版本或工作台状态不完整");
        if((p.Version==5)!=(p.LinkedOriginals!=null)||p.LinkedOriginals is {} raw&&
            (p.View.Bound<0||!Path.IsPathFullyQualified(raw)))
            throw new InvalidDataException("独立原片目录缺失或未绑定延时素材");
        if(p.Version<5&&((p.Version>=3)!=(p.LibraryData!=null)||(p.Version==4)!=(p.LibraryData?.Looks!=null))||
            p.View.Tab==Workbench.Library&&p.LibraryData==null)
            throw new InvalidDataException("工程的素材库数据不完整");
        if(p.Version<3&&(p.Version==2)!=(p.Integrity!=null)||p.Integrity is {} record&&
            (record.Digests==null||record.Digests.Count==0||record.Digests.Any(x=>
                !Path.IsPathFullyQualified(x.Key)||x.Value is not {Length:64}||!x.Value.All(Uri.IsHexDigit))))
            throw new InvalidDataException("工程完整校验清单无效");
        return p;
    }
    ProjectScene CaptureScene()
    {
        int bound=BoundSource is {} match?Array.FindIndex(film.Sources,s=>ReferenceEquals(s,match)):-1;
        var view=new ProjectView(workspace,film.Cursor,clip==null?0:frameIndex,activeLayer,gradeTab,[..gradeSelections],bound);
        return new(view,CaptureStill(),film.Project,clip==null?null:new(clip,keys.Snapshot(),TimeOriginals)){PhotoGeneration=photoGeneration,LibraryData=CaptureLibrary()};
    }
    static async Task<(ProjectScene Scene,ProjectMedia[] Media)> PrepareProject(ProjectData data,ProjectLinks links,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        var media=ProjectMedia.Verify(data.Media,links,ct);
        // Reuse only metadata read from the current verified file handles, never
        // metadata from the project. Export and resume validate live inputs again.
        var files=media.ToDictionary(x=>x.FileName,StringComparer.OrdinalIgnoreCase);
        StackInput Input(string path)=>files.TryGetValue(path,out var file)?new(path,file.Size,file.Modified):
            throw new InvalidDataException("工程中的原片不在素材清单内");
        ct.ThrowIfCancellationRequested();
        var still=PrepareStill(data.Still,links.Map,Input,ct);
        var movie=await EditProject.Unpack(data.Film,links.Map,_=>{},ct,Input);
        var view=data.View;
        if(view.Bound>=movie.Sources.Length||view.Cursor<0||view.Cursor>=Math.Max(1,EditTimeline.BuildOffsets(movie.Cuts)[^1]))
            throw new InvalidDataException("剪辑位置或延时引用越界");
        EditSource? time=null;
        if(view.Bound>=0)
        {
            var entry=movie.Sources[view.Bound];
            if(data.LinkedOriginals!=null&&entry.Originals!=null)throw new InvalidDataException("延时与剪辑原片目录重复");
            var raw=entry.Originals??EditProject.RestoreOriginals(data.LinkedOriginals,entry.Clip,links.Map,ct,Input);
            time=entry with{Originals=raw,Keys=EditProject.RestoreRecipe(data.LinkedRecipe!,entry.Clip,ct)};
        }
        else if(data.Independent!=null)
        {
            var solo=await EditProject.Unpack(data.Independent,links.Map,_=>{},ct,Input);
            if(solo.Sources.Length!=1||solo.Cuts.Length!=0||solo.Music.Length!=0||solo.Captions.Length!=0)
                throw new InvalidDataException("延时工作台引用无效");
            time=solo.Sources[0];
        }
        if(view.Frame<0||view.Frame>=(time?.Clip.Count??1))throw new InvalidDataException("延时位置越界");
        var scene=new ProjectScene(view,still,movie,time){LibraryData=data.LibraryData?.Remap(links,files)};
        ProjectMedia.CheckCoverage(scene.Files(),media);
        return (scene,media);
    }

    async Task ApplyScene(ProjectScene scene)
    {
        ResetSurvey();
        StopEditPlayback();editThumbs.Cancel();LeaveTime();
        SetWorkspace(Workbench.Photo);
        await RestoreStill(scene.Still);
        var view=scene.View;
        film.Reset(scene.Film);film.Seek(view.Cursor);
        editProxy=new();editFrame=null;EditImage.Source=null;
        editBound=view.Bound<0?null:film.Sources[view.Bound];
        ResetGradeSelection();
        clip=scene.Time?.Clip;timeBatchOriginals=scene.Time?.Originals;
        keys=scene.Time?.Keys.Snapshot()??TimeKeys.Create("");
        undoSky=null;lightDraft=null;timeDirty=meterGround=originalTime=overlayTime=compareLight=false;
        activeLayer=view.LayerIndex;gradeTab=view.GradePage;view.GradeIds.CopyTo(gradeSelections,0);
        frameIndex=view.Frame;timeLoaded=-1;timeBase=null;
        TimeImage.Source=TimePoster.Source=null;TimeStrip.Children.Clear();
        TimeTitle.Text=TimeSource.Text=TimeDetails.Text=TimeCenter.Text="";
        TimeMessage();EditMessage();TimeControls();
        RestoreLibrary(scene.LibraryData);
        SetWorkspace(view.Tab);
    }
}
