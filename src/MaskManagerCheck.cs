using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckMasks31(string[] args,StreamWriter log,Action<bool,string> check)
    {
        MaskEngineCheck.Check(check);
        var e=new RoutedEventArgs();
        SetWorkspace(Workbench.Edit);
        await OpenEditProject(args[1]);await editSeekTask;await editThumbTask;
        var cut=film.Cuts.Single();
        int mid=cut.Start+cut.Count/2;
        await ReturnToTime(cut.Source,mid);await timeStripTask;await timeSeekTask;
        var current=clip!;
        var ct=CancellationToken.None;
        var raw=await current.Read(mid,1280,ct);
        var initial=keys;
        var rendered=current.Apply(raw,keys,mid);
        GradeTabClick(GradeLocal,e);
        int n=Array.FindIndex(AllGrades,t=>t.Kind>=3&&t.Parent==1);
        SelectMaskRow(n);await timeSeekTask;
        check(n>=0&&LocalGrade==AllGrades[n]&&GradeLayer==1&&earlierMasks.Count==0,"choose sky mask from list");
        var first=LocalGrade!;
        RenameTimeMask("  楼顶亮度  ");
        check(LocalGrade!.Name=="楼顶亮度"&&rendered.Bgra.SequenceEqual(current.Apply(raw,keys,mid).Bgra),"rename without image changes");
        ToggleMaskRow(n);await timeSeekTask;
        var reduced=keys.WithGrades(AllGrades.Where(t=>t.Id!=first.Id).ToArray());
        check(LocalGrade!.Hidden&&current.Apply(raw,keys,mid).Bgra.SequenceEqual(current.Apply(raw,reduced,mid).Bgra),
            "hidden mask equivalent to removing just that grade");
        await CopyTimeMask();await timeSeekTask;
        var copy=LocalGrade!;
        check(copy.Hidden&&copy.Id!=first.Id&&copy.Name=="楼顶亮度 副本 1"&&copy.Masks!.Keys.SequenceEqual(first.Masks!.Keys)&&
            copy.Keys.Keys.SequenceEqual(first.Keys.Keys),"independent hidden duplicate "+TimeNotice.Text);
        ToggleMaskRow(AllGrades.Length-1);await timeSeekTask;
        check(!LocalGrade!.Hidden&&AllGrades[n].Hidden&&earlierMasks.Count==4,"independent visibility");
        var at=copy.At(mid,keys.Smooth);
        foreach(float ev in new[]{.35f,.45f})
            ReplaceGrade(LocalGrade!.Set(mid,at with{Ev=ev}),"曝光","Ev");
        await timeSeekTask;
        check(earlierMasks.Count==5&&AllGrades[n].At(mid,keys.Smooth).Ev==at.Ev,"coalesced editing on duplicate");
        GradeMasks.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=0});
        await Task.Delay(420);await Snapshot("masks31-list.png");
        var final=keys;
        var proxy=current.Apply(raw,final,mid);
        GradeRemoveClick(GradeRemove,e);
        check(!AllGrades.Any(t=>t.Id==copy.Id),"remove duplicate");
        TimeMaskUndoClick(MaskUndoButton,e);
        check(LocalGrade?.Id==copy.Id&&MaskRedoButton.IsEnabled,"undo removal restores selection");
        JumpToMask(0);await timeSeekTask;
        check(AllGrades.SequenceEqual(initial.Grades!)&&keys.Edge==initial.Edge&&rendered.Bgra.SequenceEqual(current.Apply(raw,keys,mid).Bgra),
            "jump to initial masks with original edge planes");
        JumpToMask(5);await timeSeekTask;
        check(AllGrades.SequenceEqual(final.Grades!)&&proxy.Bgra.SequenceEqual(current.Apply(raw,keys,mid).Bgra),"redo five steps exactly");
        RenameTimeMask("幕墙反光");
        check(!MaskRedoButton.IsEnabled&&laterMasks.Count==0,"editing discards undone branch");
        if(args.Length>2)
        {
            var source=cut.Source with{Keys=keys.Snapshot()};
            var path=await Task.Run(()=>new EditProject([source],[new(source,cut.Start,cut.End)],new(true,false)).Save(args[2],ct));
            log.WriteLine(path);
            var read=(await Task.Run(()=>EditProject.Load(path,_=>{},ct))).Sources.Single();
            var editor=new EditProxy();
            check(read.Keys.Grades![n].Hidden&&read.Keys.Grades[^1].Name=="幕墙反光"&&
                proxy.Bgra.SequenceEqual((await editor.Read(read,mid,ct)).Bgra),"editor reopens saved mask names, visibility and proxy");
        }
        for(int i=0;i<36;i++)ToggleMaskRow(n);
        check(earlierMasks.Count==32&&maskHistoryTrimmed,"32-step history limit");
        ResetGradeSelection();
        check(earlierMasks.Count+laterMasks.Count==0,"reset clears history");
    }
}
