using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckHistory47(string[] args,Action<bool,string> check)
    {
        var e=new RoutedEventArgs();
        string folder=Directory.CreateDirectory(Path.Combine(App.Results,"编辑历史-"+Guid.NewGuid().ToString("N"))).FullName;
        string frames=await SampleSequence(folder);
        var files=Directory.GetFiles(frames,"*.tif").Order().ToArray();
        void Drag(Action edit)
        {
            historyPointer=47;
            edit();
            FinishHistoryGesture();
        }
        async Task SettlePhoto()
        {
            EndInteraction();
            for(int i=0;i<1500&&(busy||pending||refining);i++)await Task.Delay(20);
            await photoGradeTask;
            if(busy||pending||photoGradeDirty||changed)throw new IOException("照片精算未完成");
        }
        bool Back()=>ReplayEdit(false);
        bool Forward()=>ReplayEdit(true);
        var history=new UndoHistory<int>();
        for(int i=0;i<37;i++)history.Record($"步骤 {i}",()=>i);
        int earliest=history.MoveTo(0,37);
        check(earliest==5&&history.Count==32&&history.Trimmed&&history.MoveTo(32,earliest)==37,
            "保留最近 32 步并能跨步重做");
        history.Record("拖动",()=>37,"test",true);
        history.FinishDrag(i=>i==37);
        check(history.Count==32&&history.MoveTo(0,37)==5,"无效拖动不挤掉最早一步");
        history.TrimFarthest();
        check(history.Count==31&&history.Position==0&&history.MoveTo(31,5)==36,"精简长历史时保留最近的重做步骤");
        check(Root.KeyboardAccelerators.Count(a=>a.Key==VirtualKey.Z)==2&&
            Root.KeyboardAccelerators.Count(a=>a.Key==VirtualKey.Y)==1&&
            TextEditing(LibrarySearch)&&TextEditing(new NumberBox())&&!TextEditing(UndoEdit),
            "三组统一快捷键，文字和数字输入保留原生撤销");
        SetWorkspace(Workbench.Library);
        await ImportLibrary([frames]);
        check(libraryEntries.Length==8&&Back()&&libraryEntries.Length==0&&files.All(File.Exists)&&
            Forward()&&libraryEntries.Length==8,"导入与撤回只改变库条目");
        SelectAssetRange(1,4);
        MarkLibrary(a=>a with{Stars=5});
        MarkLibrary(a=>a with{Stars=5});
        check(libraryHistory.Position==2&&Back()&&libraryEntries.All(a=>a.Stars==0)&&
            Forward()&&libraryEntries.Count(a=>a.Stars==5)==4,"批量星级仅记一步，重复相同标记不入栈");
        SelectAssetRange(4,4);SplitTake(LibraryBreak,e);
        check(libraryEntries.Count(a=>a.Cut)==1&&Back()&&libraryEntries.All(a=>!a.Cut),"手动分段和还原");
        MarkLibrary(a=>a with{Flag=1,Color=2});
        check(!Forward()&&libraryEntries.Count(a=>a.Flag==1&&a.Color==2)==1,"新标记清除重做分支");
        RemoveEntries(new HashSet<string>([files[0]],Library.Paths));
        check(libraryEntries.Length==7&&File.Exists(files[0])&&Back()&&libraryEntries.Length==8,
            "移除和恢复素材保留磁盘文件");
        int libraryAt=libraryHistory.Position;
        SetWorkspace(Workbench.Photo);
        await OpenAsync(args.Length>1?args[1]:files[0],strip:args.Length>1?[args[1]]:files);
        check(photoGradeSource!=null&&CurrentActions.Count==0&&!Back(),"空照片历史不影响素材库");
        Drag(()=>{Exposure.Value=.25;Exposure.Value=.55;Exposure.Value=.75;});
        await SettlePhoto();
        check(photoHistory.Position==1&&Back()&&CurrentRecipe==default,"连续拖动曝光一次撤销");
        Drag(()=>{Exposure.Value=.5;Exposure.Value=0;});
        check(photoHistory.Position==0&&Forward()&&Math.Abs(Exposure.Value-.75)<.001,"拖回起点保留重做");
        await SettlePhoto();
        Drag(()=>{Temperature.Value=5500;Temperature.Value=6100;});
        check(White.SelectedIndex==1&&Back()&&White.SelectedIndex==0&&Temperature.Value==5200&&
            Forward()&&CurrentRecipe.Kelvin==6100,"手动色温与白平衡模式一起恢复");
        await SettlePhoto();
        PhotoGradePanel.IsExpanded=true;
        PhotoScopeClick(PhotoSky,e);AddPhotoMask(2);
        SetPhotoGradePoint(PhotoPoint with{Ev=.4f});
        var recipe=CapturePhoto();
        ResetClick(ResetButton,e);
        check(!HasPhotoEdits&&CurrentRecipe==default&&Back()&&CurrentRecipe==recipe.Basic&&
            photoGradeItems.Count==4&&PhotoItem.Point.Ev==.4f,"照片重置同时恢复显影、天空与局部蒙版");
        await SettlePhoto();
        check(Forward()&&!HasPhotoEdits,"重做重置");await SettlePhoto();
        await ApplyPhoto(recipe);
        check(Back()&&CurrentRecipe==default&&!HasPhotoEdits&&Forward()&&CurrentRecipe==recipe.Basic,
            "粘贴配方只占一步");
        await SettlePhoto();
        int appliedAt=photoHistory.Position;
        await ApplyPhoto(recipe);
        check(photoHistory.Position==appliedAt,"重复粘贴相同配方不增加历史");
        PhotoScopeClick(PhotoGround,e);AddPhotoMask(2);
        await photoGradeTask;
        await CheckPreciseMasks("history47",check);
        await OpenAsync(files[1],strip:files);
        check(!Back()&&CurrentRecipe==default&&photoHistory.Count==0,"换片切断上一张的撤销记录");
        Drag(()=>Contrast.Value=10);await SettlePhoto();
        SetWorkspace(Workbench.Stack);
        int startSky=SkyN,startGround=LandN;
        Drag(()=>{SkyRadius.Value=1;SkyRadius.Value=3;});
        Drag(()=>GroundRadius.Value=2);
        check(Back()&&SkyN==3&&LandN==startGround&&Back()&&SkyN==startSky&&
            Forward()&&SkyN==3&&Forward()&&LandN==2,"天地区域的堆栈窗口分别撤销重做");
        ChangeStackMode(StackBatch,e);
        check(!Back(),"更换堆栈模式后旧选片历史失效");
        BatchFormat.SelectedIndex=1;
        check(Back()&&BatchScale==4&&Forward()&&BatchScale==1,"批量堆栈分辨率可恢复");
        if(args.Length>2)
        {
            SkyRadius.Value=GroundRadius.Value=1;
            await SelectBatch(args.Skip(1).ToArray());await inputTask;
            check(beforeStack!=null&&skyLine.Length>0&&stackHistory.Count==0,"真实星空序列载入，参数记录与旧选片隔离");
            var ridge=skyLine.ToArray();
            RememberStack("手绘天地分界");
            skyLine[0]=ridge[0]==0?1:ridge[0]-1;MaskType.Text="手绘修正";
            var hand=skyLine.ToArray();ResetMask(ResetLine,e);
            check(Back()&&hand.SequenceEqual(skyLine)&&Back()&&ridge.SequenceEqual(skyLine)&&
                Forward()&&hand.SequenceEqual(skyLine),"手绘边界和恢复自动分界可逆");
            ShowTrails([new(1,.3f,.3f,.4f,.4f,.005f)],false);
            SelectTrails(true);
            check(Back()&&ChosenTrails().Length==0&&Forward()&&ChosenTrails().Length==1,"流星保护选择独立回放");
            ChangeStackMode(StackSingle,e);
        }
        Drag(()=>Feather.Value=62);
        SetWorkspace(Workbench.Library);
        check(libraryHistory.Position==libraryAt&&CurrentActions.Next(true)!=null&&Contrast.Value==10,
            "切换工作台保留各自的重做分支和照片参数");
        SelectAssetRange(1,8);
        await TransferLibrary("time");await timeStripTask;await timeSeekTask;
        check(inTime&&clip?.Count==8&&timeHistory.Count==0,"新延时序列从空历史开始");
        var clean=keys;
        Drag(()=>{TimeEv.Value=.35;TimeEv.Value=.6;});
        check(timeHistory.Position==1&&Back()&&keys.Tracks[0].Count==0&&!timeDirty&&Forward()&&
            Math.Abs(keys.At(0,0).Ev-.6)<.001&&clean.Tracks[0].Count==0,"基础调色键独立快照且连续拖动合并");
        var keyed=keys;
        TimeKeyClick(TimeKey,e);
        check(keys.Tracks[0].Count==0&&Back()&&keys.Tracks[0].Count==1,"移除关键帧可恢复");
        Drag(()=>{TimeEv.Value=.2;TimeEv.Value=.6;});
        check(timeHistory.Position==1&&Forward()&&keys.Tracks[0].Count==0&&Back(),"关键帧拖回原值保留重做分支");
        TimeBlend.SelectedIndex=1;
        check(!keys.Smooth&&!Forward()&&Back()&&keys.Smooth&&Forward()&&!keys.Smooth,"插值编辑和重做分支");
        GradeTabClick(GradeColor,e);
        Drag(()=>{GradeToneChange(1,.15f);GradeToneChange(1,.26f);});
        check(ActiveGrade!=null&&Back()&&AllGrades.Length==0&&Forward()&&ActiveGrade?.ToneAt(1,0,false)==.26f,
            "首次创建分层参数轨和拖动合为一步");
        GradeTabClick(GradeLocal,e);
        GradeAdd(GradeRadial,e);
        var id=LocalGrade!.Id;
        GradeChange(LocalGrade.At(0,false) with{Ev=.4f});
        int masks=timeHistory.Position;
        var beforeLight=keys.Light;
        Drag(()=>{LightStrength.Value=77;LightStrength.Value=52;});
        check(timeHistory.Position==masks+1&&Back()&&ReferenceEquals(keys.Light,beforeLight)&&
            LocalGrade!.At(0,false).Ev==.4f,"撤销去闪强度保留蒙版和关键帧");
        check(Back()&&LocalGrade?.Id==id&&LocalGrade.At(0,false).Ev==0&&Forward()&&Forward(),
            "混合顺序恢复蒙版、局部调色和去闪");
        await timeSeekTask;
        var final=keys;
        check(JumpHistory(0)&&ReferenceEquals(keys,clean)&&JumpHistory(masks+1)&&ReferenceEquals(keys,final)&&
            keyed.Tracks[0][0].Ev==.6f,"延时历史任意跳转，基础键无原地修改");
        await timeSeekTask;
        var path=Path.Combine(folder,"关键帧.json");
        keyed.Write(path);
        ApplyTimeRecipe(TimeKeys.Read(path,clip!));
        check(CurrentActions.Position==masks+2&&AllGrades.Length==0&&!timeDirty&&
            Back()&&ReferenceEquals(keys,final)&&LocalGrade?.Id==id&&timeDirty&&
            Forward()&&AllGrades.Length==0&&!timeDirty&&Back()&&ReferenceEquals(keys,final),
            "同序列载入关键帧只占一步，撤销恢复蒙版和未保存提示");
        await timeSeekTask;
        await Snapshot("history47.png");
        await CheckHistoryDetails(check);
        EditAddClick(TimeToEdit,e);
        check(inEdit&&film.Total==8&&!timeDirty&&Back()&&film.Total==0&&timeDirty&&Forward()&&!timeDirty,
            "撤销交接重新提示未保存，重做恢复剪辑引用");
        film.Seek(4);ModifyFilm(()=>film.Change("split"));
        ModifyFilm(()=>film.SetTransition(BlendKind.Dissolve,1));
        check(film.Total==7&&Back()&&film.Total==8&&Back()&&film.Cuts.Length==1&&film.Cursor==4&&
            Forward()&&Forward()&&film.Total==7,"剪辑切分、转场、播放头按原步骤恢复");
        var audio=new FileInfo(StudioTone(460));
        var track=new MusicTrack(audio.FullName,audio.Length,audio.LastWriteTimeUtc.Ticks,0,0,7,1,false,[]);
        ModifyFilm(()=>film.SetMusic([track]));
        ModifyFilm(()=>film.SetMusic([track with{Keys=[new(3,.5)]}]));
        ModifyFilm(()=>film.SetCaptions([new(0,3,"星空",70,0)]));
        check(Back()&&film.Project.Captions.Length==0&&Back()&&film.Project.Music[0].Keys.Length==0&&
            Forward()&&Forward()&&film.Project.Music[0].Keys.Single().Gain==.5&&film.Project.Captions.Length==1,
            "音轨、音量关键帧与字幕逐项恢复");
        await editSeekTask;await editThumbTask;
        SetWorkspace(Workbench.Time);
        check(Back()&&!ReferenceEquals(keys,final)&&film.Cuts[0].Source.Keys.Light?.Strength==final.Light?.Strength&&
            timeDirty&&Forward()&&!timeDirty,"剪辑快照不受延时撤销影响");
        await timeSeekTask;
        int edits=timeHistory.Position;
        await SaveProject("历史检查",true,folder);
        var root=vault!.Folder;
        check(timeHistory.Position==edits&&Back()&&Forward(),"保存版本保留当前会话编辑历史");
        await timeSeekTask;
        await AutoSaveProject();
        check(timeHistory.Position==edits,"自动保存不增加编辑步骤");
        bool failed=false;
        bool dirtyFilm=film.Dirty;
        var kept=keys;
        // The parent is a generated TIFF, so the new project cannot be created.
        try{await CreateBlankProject(files[0]);}
        catch(IOException){failed=true;}
        check(failed&&!projectFault&&inTime&&ReferenceEquals(keys,kept)&&!timeDirty&&film.Dirty==dirtyFilm&&
            libraryHistory.Position==libraryAt&&libraryHistory.Next(true)!=null&&stackHistory.Count>0&&
            photoHistory.Position==1&&film.Actions.Position>0&&timeHistory.Position==edits&&Back()&&Forward(),
            "新建失败恢复五个工作台的撤销、重做与已交接状态");
        await timeSeekTask;
        await OpenManagedProject(root,"open");
        await timeSeekTask;
        check(clip?.Count==8&&film.Total==7&&libraryEntries.Length==8&&Contrast.Value==10&&
            photoHistory.Count+stackHistory.Count+timeHistory.Count+libraryHistory.Count+film.Actions.Count==0&&
            !Back()&&!Forward(),"重开工程只恢复编辑结果，五个工作台均开启独立新历史");
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-25000,-24000,960,820));
        await Task.Delay(240);Root.UpdateLayout();
        double Left(UIElement element)=>element.TransformToVisual(WorkbenchHeader).TransformPoint(default).X;
        check(BuildCaption.Visibility==Visibility.Collapsed&&
            Left(WorkTabs)+WorkTabs.ActualWidth<=Left(UndoEdit)&&Left(UndoEdit)<Left(RedoEdit)&&
            Left(RedoEdit)<Left(ShowEdits)&&Left(ShowEdits)+ShowEdits.ActualWidth<=Left(JobsButton)&&
            Left(JobsButton)+JobsButton.ActualWidth<=WorkbenchHeader.ActualWidth-140,
            "窄窗口顶栏的工作台、撤销重做、历史和任务按钮互不遮挡");
        ProjectBanner.Visibility=Visibility.Collapsed;
        await Snapshot("history47-compact.png");
        check(await CloseProject(),"撤销验收完成，正常关闭工程");
    }

    async Task CheckHistoryDetails(Action<bool,string> check)
    {
        var e=new RoutedEventArgs();
        int edits=timeHistory.Position;
        var recipe=keys;
        BeginTargetClick(this,e);
        var review=tracking!;
        // Known observations isolate review history from the matching algorithm.
        var box=new TargetBox(60,60,48,48);
        var track=new TargetTrack(0,box,review.Reference.Width,review.Reference.Height,review.Original,false,
            Enumerable.Range(0,8).Select(i=>new TrackObservation(i,i,0,1)).ToArray(),0,0,0,7);
        review.Box=box;review.Result=track;review.Motion=track.Compose(review.Fixes);review.Last=7;
        RefreshQuality(review);
        await ShowTarget(review,3);
        SetReviewInterval(review,2,6);
        FixTarget(review,1,-1);
        check(review.Fixes.Count==1&&ReplayEdit(false)&&review.Fixes.Count==0&&
            ReplayEdit(false)&&review.First==0&&review.Last==7&&!ReplayEdit(false)&&
            ReplayEdit(true)&&ReplayEdit(true)&&review.First==2&&review.Last==6&&review.Fixes.Count==1&&
            timeHistory.Position==edits,"跟踪复核的区间、人工锚点单独撤销和重做");
        CloseTarget();
        check(ReferenceEquals(keys,recipe)&&CurrentActions.Position==edits,"退出复核保留延时主历史");

        ProofEnter(ProofOpen,e);await proofTask;
        await RunProof();
        await BeginRepair();
        check(repairing&&proofAlpha!=null&&!ReplayEdit(false),"原片修正的空草稿不会撤销主历史");
        byte[] initial=proofAlpha!;
        await ShowRepair(new(1,12,20,[new(30.5f,20.5f)]));
        byte[] painted=proofAlpha!;
        bool undo=ReplayEdit(false);await proofTask;
        check(undo&&!initial.SequenceEqual(painted)&&initial.SequenceEqual(proofAlpha!)&&repairStrokes.Count==0,
            "原片修正逐笔撤销到初始选区");
        bool redo=ReplayEdit(true);await proofTask;
        check(redo&&repairStrokes.Count==1&&painted.SequenceEqual(proofAlpha!)&&timeHistory.Position==edits,
            "原片修正逐笔重做后覆盖图完全一致");
        await CommitRepair(false);
        undo=ReplayEdit(false);await proofTask;
        check(undo&&timeHistory.Position==edits&&!ReplayEdit(false)&&initial.SequenceEqual(proofAlpha!),
            "应用到整段后只回退本次原片检查的修正");
        redo=ReplayEdit(true);await proofTask;
        check(redo&&timeHistory.Position==edits+1&&painted.SequenceEqual(proofAlpha!),
            "重做整段修正与笔画草稿完全一致");
        CloseProof();await timeSeekTask;
        check(ReplayEdit(false)&&timeHistory.Position==edits&&LocalGrade?.Repair==null,
            "返回延时后整段修正仍可一步撤销");
        await timeSeekTask;
    }
}
