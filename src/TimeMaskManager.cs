using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly MaskShelf timeShelf=new();
    bool timeMaskNaming;

    static string GradeName(GradeTrack track,int number)=>track.Name??$"{GradeKindName(track.Kind)} {number:00}";
    string TrackTitle(GradeTrack track)=>GradeName(track,1+AllGrades.TakeWhile(t=>t.Id!=track.Id)
        .Count(t=>t.Kind!=0&&t.Parent==track.Parent));

    void InitializeTimeManager()
    {
        InitializeTimeHistory();
        TimeShelfHost.Content=timeShelf;
        timeShelf.Selected+=SelectMaskRow;
        timeShelf.Toggled+=ToggleMaskRow;
        timeShelf.NewGroup+=CreateTimeMaskGroup;
        timeShelf.MovedToGroup+=(index,group)=>MoveTimeMaskToGroup(index,group);
        timeShelf.GroupToggled+=ToggleTimeMaskGroup;
    }

    void SyncMaskShelf()
    {
        var rows=new List<MaskRow>();
        int selected=-1;
        int[] numbers=new int[3];
        var tracks=AllGrades;
        for(int i=0;i<tracks.Length;i++)
        {
            var t=tracks[i];
            if(t.Kind==0)continue;
            string parent=t.Parent switch{1=>"天空",2=>"地景",_=>"全局"};
            string detail=t.Masks!=null?$"  ·  {t.Masks.Count} 个选区键":"";
            if(t.Motion?.Review!=null)detail+="  ·  已跟踪";
            rows.Add(new(i,GradeName(t,++numbers[t.Parent]),$"{parent}  ·  {GradeKindName(t.Kind)}{detail}",t.Hidden,t.Group,t.GroupHidden));
            if(t.Id==SelectedGrade)selected=i;
        }
        timeShelf.Sync(rows.ToArray(),selected);
        MaskCountLabel.Text=$"蒙版   {rows.Count} / 32";
        MaskRename.IsEnabled=selected>=0;
        MaskDuplicate.IsEnabled=selected>=0&&rows.Count<32;
        SyncTimeHistory();
    }

    GradeTrack? FindMaskRow(int index)=>!timeBusy&&!timeMaskNaming&&clip!=null&&gradeTab==2&&
        index>=0&&index<AllGrades.Length&&AllGrades[index].Kind!=0?AllGrades[index]:null;

    void SelectMaskRow(int index)
    {
        if(FindMaskRow(index) is not {} target)return;
        if(timeWarpGroup!=null){timeWarpGroup=null;TimeWarp.IsChecked=false;}
        CancelGradeMaskGesture();StopTimePlay();EndBrush();EndLightReference();
        activeLayer=target.Parent==2?3:target.Parent;
        if(activeLayer!=0)meterGround=activeLayer==3;
        SelectedGrade=target.Id;timeHistory.EndGroup();
        originalTime=compareLight=false;
        TimeControls();SeekTime(frameIndex);
    }

    void ToggleMaskRow(int index)
    {
        if(FindMaskRow(index) is not {} track)return;
        CancelGradeMaskGesture();StopTimePlay();
        string title=(track.Hidden?"启用":"隐藏")+" · "+TrackTitle(track);
        RememberTimeMask(title);
        keys=keys.WithGrades(AllGrades.Select(t=>t.Id==track.Id?t with{Hidden=!t.Hidden}:t).ToArray());
        overlayTime=compareLight=false;
        TimeEdited();TimeMessage(title);
    }

    async void CreateTimeMaskGroup(int index)
    {
        if(FindMaskRow(index) is not {} track)return;
        string? group=null;
        StopTimePlay();
        timeMaskNaming=true;
        try{group=await MaskGroups.Prompt(Root.XamlRoot,AllGrades.Select(t=>t.Group));}
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
        finally{timeMaskNaming=false;}
        if(group!=null&&!closed&&ReferenceEquals(FindMaskRow(index),track))
            MoveTimeMaskToGroup(index,group,create:true);
    }

    void MoveTimeMaskToGroup(int index,string? group,bool create=false)
    {
        if(FindMaskRow(index) is not {} track||track.Group==group)return;
        var member=group==null?null:AllGrades.FirstOrDefault(t=>t.Group==group);
        if(group!=null&&(!MaskGroups.ValidName(group)||(create?member!=null:member==null)))return;
        CancelGradeMaskGesture();StopTimePlay();
        string title=MaskGroups.MoveLabel(track.Group,group,create);
        RememberTimeMask(title);
        var grades=AllGrades.ToArray();
        grades[index]=track with{Group=group,GroupHidden=member?.GroupHidden??false,Motion=member?.Motion};
        keys=keys.WithGrades(grades);
        compareLight=false;
        TimeEdited();TimeMessage(title);
    }

    void ToggleTimeMaskGroup(string group)
    {
        if(timeBusy||timeMaskNaming||clip==null||gradeTab!=2||
            AllGrades.FirstOrDefault(t=>t.Group==group) is not {} member)return;
        CancelGradeMaskGesture();StopTimePlay();
        bool hidden=!member.GroupHidden;
        string title=MaskGroups.ToggleLabel(group,hidden);
        RememberTimeMask(title);
        keys=keys.WithGrades(AllGrades.Select(t=>t.Group==group?t with{GroupHidden=hidden}:t).ToArray());
        compareLight=false;
        TimeEdited();TimeMessage(title);
    }

    async void RenameTimeMaskClick(object sender,RoutedEventArgs e)
    {
        if(timeBusy||timeMaskNaming||LocalGrade is not {} track)return;
        CancelGradeMaskGesture();StopTimePlay();
        var input=new TextBox{Text=TrackTitle(track),MaxLength=40,PlaceholderText="输入蒙版名称"};
        var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="重命名蒙版",Content=input,
            PrimaryButtonText="确定",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary};
        input.TextChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=!string.IsNullOrWhiteSpace(input.Text);
        input.Loaded+=(_,_)=>{input.Focus(FocusState.Programmatic);input.SelectAll();};
        timeMaskNaming=true;
        try
        {
            if(await dialog.ShowAsync()==ContentDialogResult.Primary&&!closed&&ReferenceEquals(track,LocalGrade))
                RenameTimeMask(input.Text);
        }
        catch(Exception ex){if(!closed)TimeMessage(ex.Message);}
        finally{timeMaskNaming=false;}
    }

    void RenameTimeMask(string text)
    {
        if(timeBusy||LocalGrade is not {} target)return;
        string name=GradeTrack.NormalizeName(text);
        if(name==TrackTitle(target))return;
        RememberTimeMask("重命名 · "+name);
        keys=keys.WithGrades(AllGrades.Select(t=>t.Id==target.Id?t with{Name=name}:t).ToArray());
        TimeEdited();
    }

    async void DuplicateTimeMask(object sender,RoutedEventArgs e)
    {
        if(timeWarpGroup is {} group)await CopyTimeGroup(group);
        else await CopyTimeMask();
    }
    async Task CopyTimeMask()
    {
        if(timeBusy||timeMaskNaming||clip is not {} current||LocalGrade is not {} track||
            AllGrades.Count(t=>t.Kind!=0)>=32)return;
        CancelGradeMaskGesture();StopTimePlay();EndBrush();EndLightReference();
        string prefix=TrackTitle(track);
        if(prefix.Length>32)prefix=prefix[..(char.IsHighSurrogate(prefix[31])?31:32)];
        string name;
        int number=1;
        do{name=$"{prefix} 副本 {number++}";}while(AllGrades.Any(t=>t.Name==name));
        var original=keys;
        timeBusy=true;TimeControls();TimeMessage("正在检查副本的原片蒙版与配方容量…");
        bool changed=false;
        try
        {
            var candidate=await Task.Run(()=>{
                var copy=track.Duplicate(name);
                var next=original.WithGrades([..original.Grades!,copy]);
                next.Edge?.CheckBudget(next.Grades);
                if(JsonSerializer.SerializeToUtf8Bytes(next.ForStorage()).Length>(next.Edge==null?40_000_000:TimeKeys.EdgeLimit))
                    throw new InvalidDataException("复制会超出配方容量，请减少选区键");
                TimeKeys.Validate(next,current);
                return next;
            });
            if(closed||!inTime||clip!=current||!ReferenceEquals(keys,original))return;
            RememberTimeMask("复制 · "+name);
            keys=candidate;SelectedGrade=candidate.Grades![^1].Id;
            originalTime=compareLight=false;timeDirty=true;changed=true;
            TimeMessage("已复制选区、调色和全部关键帧。副本可独立编辑。");
        }
        catch(Exception ex){if(!closed)TimeMessage("未复制，原蒙版不变。"+ex.Message);}
        finally
        {
            timeBusy=false;
            if(!closed){TimeControls();if(changed)SeekTime(frameIndex);}
        }
    }
}
