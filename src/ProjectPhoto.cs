using Microsoft.UI.Xaml.Controls;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeCraft;

public sealed partial class MainWindow
{
    internal sealed record StillState(StillPhoto? Photo=null,StillStack? Stack=null);
    internal sealed record StillPhoto(string Source,string? Reference,PhotoRecipe Recipe,int Resolution,int View,
        double Zoom,double X,double Y,double Split,int Selected,bool Overlay,int Look,int Part)
    {
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string[]? Strip {get;init;}
    }
    internal sealed record StillStack(bool Batch,string? Center,string[] Inputs,int Sky,int Ground,int Feather,
        int Format,bool Cpu,bool Adaptive,int[] Boundary,bool HandDrawn,MeteorTrail[] Trails,bool[] Selected,
        int Trail,int View,double Zoom,double X,double Y,double Split,int Cursor,string? JobFolder,bool Done=false)
    {
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string[]? Limit {get;init;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public RawStyle? Color {get;init;}
        [JsonIgnore] internal StackInput[]? BoundInputs { get; init; }
        [JsonIgnore] internal BatchResult? Completed { get; init; }
        [JsonIgnore] internal int Published { get; init; }
    }

    int stillPhotoLoads;
    string? activeBatchFolder;
    int resolvingStillInputs;
    bool StillTransient=>stillPhotoLoads!=0||stackSaving&&!handingStack||stackBusy&&stackItem==null&&activeBatchFolder==null||
        resolvingStillInputs!=0||photoPointer!=null||sliderPointer!=null||stackDrag;

    StillState CaptureStill()
    {
        var photo=source!=null&&original!=null
            ?new StillPhoto(source,referencePath,CapturePhoto(),Resolution.SelectedIndex,(int)layer,
                zoom,offsetX,offsetY,seamRatio,photoGradeSelected,PhotoGradeOverlay.IsChecked==true,photoLook,photoPart){Strip=libraryStrip}
            :null;
        string? center=beforeStack==null?null:centerInput?.Path;
        string[] inputs=center==null?[]:(batchMode?batchInputs:stackFiles).Select(f=>f.Path).ToArray();
        var stack=new StillStack(batchMode,center,inputs,SkyN,LandN,(int)Feather.Value,BatchFormat.SelectedIndex,
            StackCpu.IsChecked==true,BatchAdaptive.IsChecked==true,(int[])skyLine.Clone(),MaskType.Text=="手绘修正",
            (MeteorTrail[])candidates.Clone(),(bool[])selectedTrails.Clone(),trailIndex,(int)stackMode,
            stackZoom,stackX,stackY,stackSplit,(int)BatchCursor.Value,batchResult?.Folder??activeBatchFolder??retryFolder,
            batchResult!=null){Color=stackColor,BoundInputs=batchMode?batchInputs:stackFiles,Limit=center==null?null:stackLimit};
        return new(photo,stack);
    }

    static IEnumerable<string> StillFiles(StillState state)
    {
        if(state.Photo is {} photo)
        {
            yield return photo.Source;
            foreach(var file in photo.Strip??[])yield return file;
            if(photo.Reference!=null)yield return photo.Reference;
        }
        if(state.Stack is not {} stack)yield break;
        if(stack.Center!=null&&!stack.Inputs.Contains(stack.Center,StringComparer.OrdinalIgnoreCase))yield return stack.Center;
        foreach(string file in stack.Inputs)yield return file;
        foreach(string file in stack.Limit??[])yield return file;
        if(stack.JobFolder!=null)
        {
            yield return Path.Combine(stack.JobFolder,"plan.json");
            if(stack.Done)yield return Path.Combine(stack.JobFolder,"complete.json");
        }
    }

    static StillState PrepareStill(StillState state,Func<string,string> map,Func<string,StackInput>? verifiedInput=null,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        string FilePath(string path,Func<string,bool> accept)
        {
            ct.ThrowIfCancellationRequested();
            if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path))
                throw new InvalidDataException("照片或堆栈工程包含无效路径");
            string result=map(path);
            if(!Path.IsPathFullyQualified(result)||!accept(result)||verifiedInput==null&&!File.Exists(result))
                throw new IOException($"无法载入工程素材 {Path.GetFileName(path)}");
            return Path.GetFullPath(result);
        }

        var photo=state.Photo;
        if(photo!=null)
        {
            if(photo.Recipe==null||photo.Resolution is <0 or >1||!Enum.IsDefined((Layer)photo.View)||
                !StillViewport(photo.Zoom,photo.X,photo.Y,photo.Split)||photo.Look is <0 or >3)
                throw new InvalidDataException("单张工作台显示参数无效");
            var recipe=photo.Recipe.Validate().Copy();
            if(photo.Selected<0||photo.Selected>=recipe.Items.Length||photo.Part< -1||
                photo.Part>=(recipe.Items[photo.Selected].Parts?.Length??0))
                throw new InvalidDataException("单张工作台选中的蒙版无效");
            var sourceFile=FilePath(photo.Source,Reader.Supports);
            ValidateInput58(recipe.Basic.Color,sourceFile);
            using var profile=recipe.Basic.Color?.Hold();
            var referenceFile=photo.Reference==null?null:FilePath(photo.Reference,p=>Reader.Supports(p)&&!Reader.IsRaw(p));
            if(photo.View==(int)Layer.Reference&&referenceFile==null)
                throw new InvalidDataException("工程缺少单张参考 TIFF");
            var strip=photo.Strip?.Select(p=>FilePath(p,Reader.Supports)).ToArray();
            if(strip!=null&&(strip.Length>Library.MaxItems||!strip.Contains(sourceFile,Library.Paths)||strip.Distinct(Library.Paths).Count()!=strip.Length))
                throw new InvalidDataException("素材库胶片栏与当前照片不匹配");
            photo=photo with{Source=sourceFile,Reference=referenceFile,Recipe=recipe,Strip=strip};
        }

        if(state.Stack is not {} stack)return new(photo);
        if(stack.Sky is <0 or >15||stack.Ground is <0 or >15||stack.Feather is <0 or >200||stack.Format is <0 or >1||
            !Enum.IsDefined((StackViewMode)stack.View)||!StillViewport(stack.Zoom,stack.X,stack.Y,stack.Split)||
            stack.Inputs is not {Length:<=100000}||stack.Boundary is not {Length:<=16384}||
            stack.Trails==null||stack.Selected==null||stack.Selected.Length!=stack.Trails.Length||
            stack.Trail<0||stack.Trail>=Math.Max(1,stack.Trails.Length)||stack.Done&&stack.JobFolder==null)
            throw new InvalidDataException("堆栈工作台参数无效");
        stack.Color?.Validate(true);
        using var stackProfile=stack.Color?.Hold();
        int radius=Math.Max(stack.Sky,stack.Ground);
        if(stack.Cursor<1||stack.Batch&&stack.Cursor>Math.Max(1,stack.Inputs.Length-2*radius)||
            stack.Center==null&&(stack.Inputs.Length!=0||stack.Boundary.Length!=0)||
            stack.Center!=null&&(stack.Boundary.Length<128||stack.Boundary.Any(y=>y is <0 or >16384))||
            stack.Batch&&stack.Center!=null&&stack.Inputs.Length<3||
            !stack.Batch&&stack.Inputs.Length!=0&&stack.Inputs.Length!=2*radius+1)
            throw new InvalidDataException("堆栈原片范围或分界线无效");
        MeteorTrail.Validate(stack.Trails,stack.Inputs.Length);
        var centerPath=stack.Center==null?null:FilePath(stack.Center,Reader.IsRaw);
        var files=stack.Inputs.Select(p=>FilePath(p,Reader.IsRaw)).ToArray();
        var limit=stack.Limit?.Select(p=>FilePath(p,Reader.IsRaw)).ToArray();
        if(limit!=null&&(stack.Batch||limit.Length is <3 or >31||!limit.Contains(centerPath!,Library.Paths)||
            !BatchPlan.Select(limit,ct,verifiedInput).Select(a=>a.Path).SequenceEqual(limit,Library.Paths)||
            files.Except(limit,Library.Paths).Any()))
            throw new InvalidDataException("单张堆栈的选片边界无效");
        StackInput[] inputs;
        if(stack.Batch&&files.Length!=0)
        {
            inputs=BatchPlan.Select(files,ct,verifiedInput);
            if(!inputs.Select(f=>f.Path).SequenceEqual(files,StringComparer.OrdinalIgnoreCase)||
                !files.Contains(centerPath!,StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("重链后堆栈序列的顺序或分界参考已变化");
        }
        else if(!stack.Batch&&files.Length!=0)
        {
            inputs=StackInput.Window(centerPath!,radius);
            if(!inputs.Select(f=>f.Path).SequenceEqual(files,StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("重链后的堆栈原片与中心帧窗口不匹配");
        }
        else inputs=[];

        string? folder=null;
        BatchResult? completed=null;
        int published=0;
        if(stack.JobFolder!=null)
        {
            if(!stack.Batch||centerPath==null||radius==0||files.Length<=2*radius)
                throw new InvalidDataException("批量任务缺少堆栈参数或输入");
            var planFile=FilePath(Path.Combine(stack.JobFolder,"plan.json"),
                p=>string.Equals(Path.GetFileName(p),"plan.json",StringComparison.OrdinalIgnoreCase));
            folder=Path.GetDirectoryName(planFile)!;
            string doneFile=Path.Combine(folder,"complete.json");
            if(stack.Done)
            {
                var linkedDone=FilePath(Path.Combine(stack.JobFolder,"complete.json"),
                    p=>string.Equals(Path.GetFileName(p),"complete.json",StringComparison.OrdinalIgnoreCase));
                if(!string.Equals(linkedDone,doneFile,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("批量计划与完成记录须在同一任务目录");
            }
            var journal=BatchJournal.Read(folder);
            var plan=journal.Plan;
            IEnumerable<MeteorTrail> chosen=stack.Sky==0?[]:stack.Trails.Where((_,i)=>stack.Selected[i]);
            if(plan.Color!=stack.Color||plan.Recipe.Sky!=stack.Sky||plan.Recipe.Ground!=stack.Ground||plan.Recipe.Feather!=stack.Feather||
                plan.Scale!=(stack.Format==1?1:4)||!plan.Recipe.Boundary.SequenceEqual(stack.Boundary)||
                !plan.Recipe.Active.SequenceEqual(chosen)||plan.Inputs.Length!=inputs.Length||
                !plan.Inputs.Zip(inputs).All(pair=>pair.First.Size==pair.Second.Size&&pair.First.Modified==pair.Second.Modified&&
                    string.Equals(pair.First.Path,Path.GetFileName(pair.Second.Path),StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("批量任务与工程中的参数或原片不一致");
            if(File.Exists(doneFile))
            {
                var clip=TimeClip.Open(folder,ct);
                using var summary=JsonDocument.Parse(File.ReadAllBytes(BatchJournal.Local(folder,"complete.json",32768)));
                var done=summary.RootElement;
                completed=new(folder,done.GetProperty("decodes").GetInt32(),done.GetProperty("backend").GetString()??"已完成",
                    done.GetProperty("weakFrames").GetInt32(),"",0,clip.Origin!.SkyRadii,
                    done.TryGetProperty("reused",out var reused)?reused.GetInt32():0,clip.Origin.GroundMasks);
                published=plan.Count;
            }
            else
            {
                var log=new FileInfo(Path.Combine(folder,"frames.jsonl"));
                if(log.Exists&&log.Length>0)
                {
                    long previous=0;
                    using var logFile=new FileStream(BatchJournal.Local(folder,"frames.jsonl",100_000_000),
                        FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var rows=new StreamReader(logFile);
                    // A writer can append a row before publishing its image.
                    while(true)
                    {
                        ct.ThrowIfCancellationRequested();
                        if(rows.ReadLine() is not string row)break;
                        if(published>=plan.Count||!File.Exists(Path.Combine(folder,plan.Name(published+1))))break;
                        if(row.Length>16384)throw new InvalidDataException("堆栈任务帧表超限");
                        using var record=JsonDocument.Parse(row);
                        (_,previous)=journal.ValidateRow(record.RootElement,published,previous);
                        published++;
                    }
                }
            }
        }
        return new(photo,stack with{Center=centerPath,Inputs=files,BoundInputs=inputs,JobFolder=folder,Limit=limit,
            Completed=completed,Published=published});
    }

    static bool StillViewport(double zoom,double x,double y,double split)=>double.IsFinite(zoom)&&zoom is >=0 and <=64&&
        double.IsFinite(x)&&double.IsFinite(y)&&double.IsFinite(split)&&split is >=0 and <=1;

    async Task RestoreStill(StillState state)
    {
        if(state.Photo is {} photo)
        {
            await OpenAsync(photo.Source,photo.Recipe.Basic,photo.Resolution,photo.Strip);
            if(!string.Equals(source,photo.Source,StringComparison.OrdinalIgnoreCase)||original==null||photoGradeSource==null||changed)
                throw new IOException($"无法恢复单张照片 {Path.GetFileName(photo.Source)}");
            await ApplyPhoto(photo.Recipe,remember:false);
            if(changed||photoGradeDirty)throw new IOException("无法恢复单张调色");
            if(photo.Reference!=null)
            {
                await ReferenceAsync(photo.Reference);
                if(reference==null)throw new IOException($"无法恢复参考 {Path.GetFileName(photo.Reference)}");
            }
            photoGradeSelected=photo.Selected;
            RefreshPhotoGradeList();
            SetPhotoPart(photo.Part);
            PhotoLook.SelectedIndex=photo.Look;
            PhotoGradeOverlay.IsChecked=photo.Overlay;
            if(photo.Overlay)
            {
                await photoGradeTask;
                if(photoGradeDirty)throw new IOException("无法恢复单张蒙版检查画面");
            }
            Switch((Layer)photo.View);
            (zoom,offsetX,offsetY,seamRatio)=(photo.Zoom,photo.X,photo.Y,photo.Split);
            DisplayView();
        }
        else ClearStillPhoto();

        var stack=state.Stack??new(false,null,[],5,5,45,0,false,true,[],false,[],[],0,
            (int)StackViewMode.Mask,0,0,0,.5,1,null);
        ResetStillStack(stack);
        if(stack.Center!=null)
        {
            batchInputs=stack.Batch?stack.BoundInputs!:[];
            await SelectCenter(stack.Center,stack.Batch?null:stack.BoundInputs,stack.Limit);
            if(beforeStack==null||skyLine.Length!=stack.Boundary.Length||stack.Boundary.Any(y=>y>beforeStack.PixelHeight))
                throw new IOException($"无法恢复堆栈中心帧或分界 {Path.GetFileName(stack.Center)}");
            skyLine=(int[])stack.Boundary.Clone();
            if(stack.Batch)
            {
                CenterLabel.Text="分界  ·  "+Path.GetFileName(stack.Center);
                stackEngine?.Dispose();
                stackEngine=null;
            }
            MaskType.Text=stack.HandDrawn?"手绘修正":skyLine.SequenceEqual(autoLine)?"自动估计":"工程分界";
            if(stack.Trails.Length!=0)
            {
                candidates=(MeteorTrail[])stack.Trails.Clone();
                selectedTrails=(bool[])stack.Selected.Clone();
                continuing=MeteorTrail.Continuing(candidates,beforeStack.PixelWidth,beforeStack.PixelHeight);
                trailIndex=stack.Trail;
                ReviewTrail();
            }
        }

        (stackZoom,stackX,stackY,stackSplit)=(stack.Zoom,stack.X,stack.Y,stack.Split);
        stackMode=(StackViewMode)stack.View;
        batchFolder=stack.JobFolder;
        batchResult=stack.Completed;
        if(!stack.Batch&&(stackMode is StackViewMode.After or StackViewMode.Compare))
            StackMessage("已恢复原片和堆栈参数，可手动重新生成成片。");
        if((stackMode is StackViewMode.Compare or StackViewMode.After)&&batchResult==null)
            stackMode=StackViewMode.Mask;
        if(batchResult!=null)
        {
            batchRadii=batchResult.SkyRadii;
            reducedFrames=Enumerable.Range(1,batchRadii.Length).Where(i=>batchRadii[i-1]<stack.Sky||
                batchResult.ActualGround(i-1,stack.Ground)<2*stack.Ground+1).ToArray();
            StackState.Text=$"已完成  ·  {batchRadii.Length} 帧";
            StackBar.Value=100;
        }
        else if(batchFolder!=null)
        {
            retryFolder=batchFolder;
            StackState.Text=$"任务未完成  ·  已写入 {stack.Published} 帧";
            BatchRetry.Content=$"重试并续算  ·  已写入 {stack.Published} 帧";
            StackBar.Value=100.0*stack.Published/Math.Max(1,BatchCount);
        }
        StackControls();
        movingCursor=true;
        BatchCursor.Value=Math.Clamp(stack.Cursor,1,Math.Max(1,BatchCount));
        movingCursor=false;
        if(batchResult!=null)
        {
            // Keep the saved view while making the selected completed frame available.
            await ReadBatchFrame((int)BatchCursor.Value,stackViewRevision-1);
            if(afterStack==null)throw new IOException("无法恢复批量堆栈输出画面");
        }
        RefreshTracks();
        DrawStack();
    }

    void ClearStillPhoto()
    {
        load.Cancel();refLoad.Cancel();thumbnails.Cancel();detail.Cancel();rendering.Cancel();
        ReleaseEngine();
        report=default;
        busy=developedNative=changed=false;
        committedEdge=-1;
        viewRevision++;
        source=referencePath=null;
        original=developed=reference=null;
        sequence=[];libraryStrip=null;
        index=-1;
        Strip.Children.Clear();
        Previous.IsEnabled=Next.IsEnabled=false;
        Count.Text="—";
        Navigator.Source=null;
        NameLabel.Text="未选择照片";
        SourceText.Text="NEF  /  TIFF";
        ToolTipService.SetToolTip(NameLabel,null);
        Title="TimeCraft";
        ClearRefUi();
        PickReference.IsEnabled=false;
        PreviewMs.Text=RenderMs.Text=Peak.Text=FirstMs.Text="—";
        timings="";
        ToolTipService.SetToolTip(RenderMs,null);
        layer=Layer.Original;
        updating=true;
        Resolution.SelectedIndex=0;
        updating=false;
        ResetControls();
        ResetPhotoGrade(true);
        PhotoLook.SelectedIndex=0;
        seamRatio=.5;
        FitView();
        Warn();
        Status("等待载入照片");
    }

    void ResetStillStack(StillStack stack)
    {
        CloseStack();
        stackHistory.Clear();
        stackBusy=true;
        try
        {
            SetStackColor(stack.Color);
            batchMode=stack.Batch;stackLimit=null;
            stackMode=StackViewMode.Mask;
            batchInputs=[];stackFiles=[];
            batchLoaded=0;
            batchFolder=activeBatchFolder=null;
            centerInput=null;
            beforeStack=smallBefore=null;
            StackA.Source=null;
            stackError=stackLog="";
            stackX=stackY=stackZoom=0;
            stackSplit=.5;
            StackBar.IsIndeterminate=false;
            StackPen.IsChecked=false;
            autoLine=skyLine=[];
            SkyRadius.Value=stack.Sky;
            GroundRadius.Value=stack.Ground;
            Feather.Value=stack.Feather;
            BatchFormat.SelectedIndex=stack.Format;
            StackCpu.IsChecked=stack.Cpu;
            BatchAdaptive.IsChecked=stack.Adaptive;
            movingCursor=true;
            BatchCursor.Value=1;
            movingCursor=false;
            InvalidateResult();
            inputChecks.Clear();
            StackFiles.Children.Clear();
            CenterLabel.Text=batchMode?"分界参考":"中心帧";
            CenterInfo.Text="固定机位  ·  NEF";
            StackCount.Text=batchMode?"请选择连续编号的原片":"按连续编号取帧";
            StackState.Text=batchMode?"等待导入序列":"等待中心帧";
            MaskType.Text="自动估计";
            StackMessage();
        }
        finally{stackBusy=false;}
        StackControls();
        RefreshTracks();
        DrawStack();
    }
}
