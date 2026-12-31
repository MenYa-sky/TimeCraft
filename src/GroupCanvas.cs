using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    const int GroupPin=int.MaxValue;
    string? photoWarpGroup,timeWarpGroup;
    const string WarpHint="拖中心移动，方点缩放，圆点旋转。Shift 限制方向或吸附 15°，Esc 退出。";

    void BeginPhotoGroup(string name)
    {
        if(!CanManagePhotoMasks)return;
        int index=photoGradeItems.FindIndex(m=>m.Group==name);
        if(index<3)return;
        if(PhotoItem.Group!=name)SelectPhotoMask(index);
        photoWarpGroup=name;
        PhotoWarp.IsChecked=true;
        CanvasToolClick(PhotoWarp,new());
    }

    void BeginTimeGroup(string name)
    {
        int index=Array.FindIndex(AllGrades,m=>m.Group==name);
        if(FindMaskRow(index)==null)return;
        SelectMaskRow(LocalGrade?.Group==name?Array.IndexOf(AllGrades,LocalGrade):index);
        timeWarpGroup=name;
        TimeWarp.IsChecked=true;
        CanvasToolClick(TimeWarp,new());
        DrawGradeLane();
    }

    // All members, including independently hidden members, share one pivot.
    // Keep the member pins selectable to return to single-mask editing.
    static int AddGroupPin(List<CanvasPin> pins,string name,Func<int,string?> group,Rect area,Rect visible,GroupPose? pose=null)
    {
        var members=pins.Where(pin=>group(pin.Key)==name).ToArray();
        if(members.Length==0)return -1;
        // The centroid follows rotations and uniform scaling even in asymmetric groups.
        double x=pose?.X??members.Average(m=>m.Position.X);
        double y=pose?.Y??members.Average(m=>m.Position.Y);
        if(!visible.Contains(new Point(area.X+area.Width*x,area.Y+area.Height*y))&&visible.Width>0&&visible.Height>0)
        {
            x=(visible.X+visible.Width*.5-area.X)/area.Width;
            y=(visible.Y+visible.Height*.5-area.Y)/area.Height;
        }
        for(int i=0;i<pins.Count;i++)
            if(group(pins[i].Key)==name)pins[i]=pins[i] with{Member=true};
        pins.Add(new(GroupPin,$"整组 · {name}（{members.Length}）",new(x,y),false));
        return GroupPin;
    }

    static int[] TintMembers(int pin,string? name,IEnumerable<string?> groups)
    {
        if(pin!=GroupPin)return [pin];
        if(name==null)return [];
        return groups.Select((group,i)=>group==name?i:-1).Where(i=>i>=0).ToArray();
    }

    // Merge black-and-white inspection planes after each parent clip.
    static Frame GroupHighlight(int[] indices,Func<int,Frame> inspect,CancellationToken ct)
    {
        Frame? union=null;
        foreach(int index in indices)
        {
            ct.ThrowIfCancellationRequested();
            var frame=inspect(index);
            if(union==null)union=frame;
            else for(int i=0;i<frame.Bgra.Length;i+=4)
                union.Bgra[i]=Math.Max(union.Bgra[i],frame.Bgra[i]);
        }
        return ToHighlight(union??throw new OperationCanceledException(ct),ct);
    }
}
