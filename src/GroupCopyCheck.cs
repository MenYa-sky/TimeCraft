using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckPhotoGroupCopy(Action<bool,string> check)
    {
        var before=photoGradeItems.ToArray();
        int selected=photoGradeSelected,part=photoPart,step=maskUndo.Count;
        string group=PhotoItem.Group??throw new InvalidDataException("Photo group copy fixture needs a selected group member");
        var members=before.Where(t=>t.Group==group).ToArray();
        int offset=Array.IndexOf(members,PhotoItem);
        CopyPhotoGroup(group);
        await photoGradeTask;
        var copies=photoGradeItems.Skip(before.Length).ToArray();
        check(members.Length>=2&&copies.Length==members.Length&&maskUndo.Count==step+1&&
            before.SequenceEqual(photoGradeItems.Take(before.Length))&&photoGradeSelected==before.Length+offset&&photoPart==part,
            "photo group copy keeps original order and selects the matching copy in one edit");
        string name=copies[0].Group!;
        check(MaskGroups.ValidName(name)&&before.All(t=>t.Group!=name)&&copies.All(t=>t.Group==name)&&
            copies.Zip(members,(copy,member)=>!ReferenceEquals(copy.Point.Curves,member.Point.Curves)&&
                SameCopyData(copy with{Group=group},member)).All(ok=>ok),
            "photo group copy preserves members, components and visibility under a unique group name");
        var prefix=new string('a',34)+"🌌"+new string('b',4);
        var first=UniqueGroupCopyName(prefix,[prefix]);
        var second=UniqueGroupCopyName(prefix,[prefix,first]);
        check(first!=second&&MaskGroups.ValidName(first)&&MaskGroups.ValidName(second)&&
            !first.Any(char.IsSurrogate)&&!second.Any(char.IsSurrogate),
            "group copy names stay unique and within the limit without splitting a surrogate pair");
        MaskHistory(false);
        check(before.SequenceEqual(photoGradeItems)&&photoGradeSelected==selected&&photoPart==part,
            "photo group copy undo restores the original members and selection");
        MaskHistory(true);
        check(copies.SequenceEqual(photoGradeItems.Skip(before.Length))&&photoGradeSelected==before.Length+offset&&photoPart==part,
            "photo group copy redo restores the same copies and selection");
        MaskHistory(false);
        await photoGradeTask;
    }

    async Task CheckTimeGroupCopy(Action<bool,string> check)
    {
        var before=AllGrades;
        var selected=LocalGrade??throw new InvalidDataException("Time group copy fixture needs a selected group member");
        string group=selected.Group??throw new InvalidDataException("Time group copy fixture needs a selected group");
        int step=earlierMasks.Count,index=frameIndex;
        bool overlay=overlayTime;
        var members=before.Where(t=>t.Group==group).ToArray();
        int offset=Array.IndexOf(members,selected);
        await CopyTimeGroup(group);
        await timeSeekTask;
        var copies=AllGrades[before.Length..];
        check(members.Length>=2&&copies.Length==members.Length&&earlierMasks.Count==step+1&&
            before.SequenceEqual(AllGrades.Take(before.Length))&&LocalGrade?.Id==copies[offset].Id&&frameIndex==index,
            "time group copy keeps original order, playhead and matching selection in one edit");
        string name=copies[0].Group!;
        check(MaskGroups.ValidName(name)&&before.All(t=>t.Group!=name)&&copies.All(t=>t.Group==name)&&
            AllGrades.Select(t=>t.Id).Distinct().Count()==AllGrades.Length&&
            copies.Zip(members,(copy,member)=>!ReferenceEquals(copy.Keys,member.Keys)&&
                SameCopyData(copy with{Id=member.Id,Group=group},member)).All(ok=>ok),
            "time group copy uses new IDs and preserves every original key, correction and visibility setting");
        JumpToMask(step);
        check(before.SequenceEqual(AllGrades)&&LocalGrade?.Id==selected.Id&&frameIndex==index,
            "time group copy undo restores the original tracks and selection");
        JumpToMask(step+1);
        check(copies.SequenceEqual(AllGrades.Skip(before.Length))&&LocalGrade?.Id==copies[offset].Id&&frameIndex==index,
            "time group copy redo restores the same IDs, tracks and selection");
        JumpToMask(step);
        if(overlay!=overlayTime){overlayTime=overlay;TimeControls();SeekTime(frameIndex);}
        await timeSeekTask;
    }

    static bool SameCopyData<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).AsSpan()
        .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
}
