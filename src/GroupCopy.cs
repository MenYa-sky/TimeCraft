using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    static string UniqueGroupCopyName(string group,IEnumerable<string?> groups)
    {
        var names=new HashSet<string?>(groups,StringComparer.Ordinal);
        for(int number=1;;number++)
        {
            string suffix=$" 副本 {number}";
            int limit=MaskGroups.MaxNameLength-suffix.Length;
            int length=Math.Min(group.Length,limit);
            if(length<group.Length&&char.IsHighSurrogate(group[length-1]))length--;
            string name=group[..length]+suffix;
            if(!names.Contains(name))return name;
        }
    }

    void CopyPhotoGroup(string group)
    {
        if(!CanManagePhotoMasks||photoGradeSource is not {} source)return;
        var members=Enumerable.Range(3,photoGradeItems.Count-3).Where(i=>photoGradeItems[i].Group==group).ToArray();
        if(members.Length==0)return;
        if(photoGradeItems.Count+members.Length>PhotoMaxMasks+3)
        {
            Warn("复制组会超出 32 个局部蒙版的上限");
            return;
        }
        if(!CanFitParts(members.SelectMany(i=>photoGradeItems[i].Parts??[]).ToArray()))return;
        string name=UniqueGroupCopyName(group,photoGradeItems.Select(t=>t.Group));
        var copies=members.Select(i=>photoGradeItems[i].Copy() with{Group=name}).ToArray();
        try
        {
            PhotoPart.Pack([..photoGradeItems,..copies],source.OriginalWidth,source.OriginalHeight);
        }
        catch(InvalidDataException ex){Warn(ex.Message);return;}

        CancelPhotoGesture();
        int member=Array.IndexOf(members,photoGradeSelected);
        int part=member<0?0:photoPart;
        RememberMask("复制组 · "+name);
        photoGradeSelected=photoGradeItems.Count+Math.Max(0,member);
        photoGradeItems.AddRange(copies);
        RefreshPhotoGradeList();SetPhotoPart(part);ChangePhotoGrade();
        BeginPhotoGroup(name);
    }

    async Task CopyTimeGroup(string group)
    {
        if(closed||!inTime||timeBusy||timeMaskNaming||clip is not {} current||gradeTab!=2)return;
        var members=AllGrades.Where(t=>t.Kind!=0&&t.Group==group).ToArray();
        if(members.Length==0)return;
        if(AllGrades.Count(t=>t.Kind!=0)+members.Length>32)
        {
            TimeMessage("复制组会超出 32 个局部蒙版的上限");
            return;
        }
        CancelGradeMaskGesture();StopTimePlay();EndBrush();EndLightReference();
        var prior=keys;
        int offset=Math.Max(0,Array.FindIndex(members,t=>t.Id==SelectedGrade));
        string name=UniqueGroupCopyName(group,AllGrades.Select(t=>t.Group));
        timeBusy=true;TimeControls();TimeMessage("正在检查副本的原片蒙版与配方容量…");
        bool changed=false;
        try
        {
            var next=await Task.Run(()=>{
                var motion=members[0].Motion?.Copy();
                var copies=members.Select(t=>t.Copy() with{Id=Guid.NewGuid(),Group=name,Motion=motion}).ToArray();
                var candidate=prior.WithGrades([..prior.Grades!,..copies]);
                candidate.Edge?.CheckBudget(candidate.Grades);
                if(JsonSerializer.SerializeToUtf8Bytes(candidate.ForStorage()).Length>(candidate.Edge==null?40_000_000:TimeKeys.EdgeLimit))
                    throw new InvalidDataException("复制组会超出配方容量，请减少选区键");
                TimeKeys.Validate(candidate,current);
                return candidate;
            });
            if(closed||!inTime||clip!=current||!ReferenceEquals(keys,prior))return;
            var target=next.Grades![prior.Grades!.Length+offset];
            RememberTimeMask("复制组 · "+name);
            keys=next;
            activeLayer=target.Parent==2?3:target.Parent;
            if(activeLayer!=0)meterGround=activeLayer==3;
            SelectedGrade=target.Id;
            timeWarpGroup=name;TimeDots.IsChecked=TimeWarp.IsChecked=true;
            originalTime=compareLight=false;timeDirty=true;changed=true;
            TimeMessage("已复制整组蒙版与全部关键帧");
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
        finally
        {
            timeBusy=false;
            if(!closed){TimeControls();if(changed)SeekTime(frameIndex);}
        }
    }
}
