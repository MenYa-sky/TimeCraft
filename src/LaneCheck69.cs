using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckLane69(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var movie=await Task.Run(()=>TimeClip.Open(args[1],default));
        var unit=new EditSource(movie,TimeKeys.Create(movie.Id),args[2]);
        MusicTrack Music(int hz,int start,int length,VolumeKey[] keys)
        {
            var file=new FileInfo(StudioTone(hz));
            return new(file.FullName,file.Length,file.LastWriteTimeUtc.Ticks,start,5,length,.85,false,keys);
        }
        var main=Music(320,10,50,[new(20,.2),new(40,.7)]);
        var music=Music(640,28,42,[new(8,.6)]);
        var title=new Subtitle(5,12,"门涯 · 星河",75,0);
        var demo=new EditProject([unit],Enumerable.Repeat(new EditCut(unit,0,11),10).ToArray(),new(true,true))
            {Music=[main,music],Captions=[title,new(41,51,"短暂的光",88,1)]};
        film.Reset(demo);film.Seek(45);SetWorkspace(Workbench.Edit);
        await editSeekTask;await editThumbTask;
        check(film.Total==110&&editSnap&&TrackLabels.Children.Count==4&&EditZoom.IsEnabled&&EditImage.Source!=null,
            "V1 + T1 + A1 + A2 实际轨道与画面");
        double old=EditX(film.Cursor)-EditScroll.HorizontalOffset;
        EditZoom.Value=3;await Task.Delay(220);
        double now=EditX(film.Cursor)-EditScroll.HorizontalOffset;
        check(Math.Abs(old-now)<2&&EditScroll.ScrollableWidth>0,$"中心缩放保持播放头像素 {old:F1}/{now:F1}");
        double anchor=EditScroll.ViewportWidth*.62,ratio=(EditScroll.HorizontalOffset+anchor)/EditLane.Width;
        zoomHere=anchor;EditZoom.Value=5;zoomHere=null;await Task.Delay(230);
        check(Math.Abs(EditScroll.HorizontalOffset+anchor-ratio*EditLane.Width)<3,"按指针缩放不漂移");
        EditFitClick(EditFit,new());await Task.Delay(190);
        check(EditZoom.Value==1&&EditScroll.HorizontalOffset==0,"适合全段");
        check(EdgeAt(3,0,150)==GripSide.Start&&EdgeAt(100,0,150)==GripSide.Move&&EdgeAt(149,0,150)==GripSide.End&&
            EdgeAt(4,0,10)==GripSide.Move,"主体、修剪手柄和窄片段判定");
        var a=GrabBlock(LaneKind.Title,0,5,12,new(EditX(8),videoBottom+15));
        a=a with{PerFrame=2,Anchors=[0,11,41,51,87,110]};
        var aligned=DragBlock(a,a.Origin.X+14,0,film.Total,true);
        var free=DragBlock(a,a.Origin.X+14,0,film.Total,false);
        check(aligned.Snap==11&&aligned.Delta==6&&free.Snap==null&&free.Delta==7,"八像素阈值内吸附起点，关闭保留原帧");
        var tail=DragBlock(a,a.Origin.X+56,0,film.Total,true);
        check(tail.Snap==41&&Shifted(tail).End==41,"移动时尾端也可吸附");
        DrawLaneDrop(aligned);
        check(dropHead.Visibility==Visibility.Visible&&Canvas.GetLeft(dropHead)==EditX(11)&&EditLane.Children.Contains(dragTile),"吸附辅助线和临时块");
        CancelLaneDrag();
        check(ReferenceEquals(film.Project,demo)&&!EditLane.Children.Contains(dragTile),"取消拖动不改工程");
        ApplyLane(aligned);
        check(film.Project.Captions[0].Start==11&&film.Project.Captions[0].End==18&&film.Cursor==11,"字幕整体移位");
        bool stale=false;
        try{ApplyLane(free);}catch(InvalidOperationException){stale=true;}
        check(stale,"不接受旧时间线的拖动");
        var first=GrabBlock(LaneKind.Title,0,11,18,new(EditX(18)-1,0));
        ApplyLane(DragBlock(first,first.Origin.X+EditX(3),0,film.Total,false));
        check(film.Project.Captions[0].End==21,"字幕右侧修剪");
        bool overlap=false;
        var baseline=film.Project;
        try{ApplyLane(new(first with{Owner=film.Project,End=21},22,0,null));}
        catch(InvalidDataException){overlap=true;}
        check(overlap&&ReferenceEquals(baseline,film.Project),"字幕相交时恢复原片段");
        var m=GrabBlock(LaneKind.Audio,0,10,60,new(EditX(10)+1,0));
        ApplyLane(DragBlock(m,m.Origin.X+EditX(8),0,film.Total,false));
        var track=film.Project.Music[0];
        check(track.Start==18&&track.Offset==13&&track.Length==42&&track.Start+track.Keys[0].Frame==30&&
            track.Start+track.Keys[1].Frame==50,"修剪音轨保留素材偏移及音量键绝对位置");
        baseline=film.Project;
        bool blocked=false;
        try{ApplyLane(new(m with{Owner=baseline,Start=18},13,0,null));}
        catch(InvalidOperationException){blocked=true;}
        check(blocked&&ReferenceEquals(baseline,film.Project),"拒绝越过音量关键帧的修剪");
        var body=GrabBlock(LaneKind.Audio,0,18,60,new(EditX(32),0));
        ApplyLane(DragBlock(body,body.Origin.X+EditX(4),1,film.Total,false));
        check(film.Project.Music[1].Start==22&&film.Project.Music[1].Path==main.Path&&film.Project.Music[0].Path==music.Path&&
            trackIndex==1,"配乐跨轨换序和水平位移");
        film.History(true);check(film.Project.Music[0].Start==18,"跨轨移动整步撤销");film.History(false);
        var mainTrim=GrabBlock(LaneKind.Main,0,0,11,new(EditX(11)-1,0));
        ApplyLane(DragBlock(mainTrim,mainTrim.Origin.X-EditX(3),0,film.Total,false));
        check(film.Total==107&&film.Cuts[0].End==8&&film.Offsets[1]==8&&film.Project.Music[1].Start==22,
            "主视频拖边修剪，独立音轨仍保留绝对时间");
        film.Move(0,2);film.Seek(22);RefreshEdit();await editSeekTask;await editThumbTask;
        check(film.Cuts[2].End==8&&film.Project.Captions[0].End==21,"主视频换序后字幕仍对齐时间轴");
        await Snapshot("lane69.png");
        var file=await Task.Run(()=>film.Project.Save(App.Results,default));
        log.WriteLine("剪辑工程 "+file);
        var saved=film.Project;film.MarkSaved();
        await OpenEditProject(file);await editSeekTask;
        check(!ReferenceEquals(saved,film.Project)&&!film.Dirty,"确实使用磁盘版本 "+EditNotice.Text);
        check(film.Total==107&&film.Project.Music[1].Keys[0].Frame==12&&film.Project.Captions[0].Start==11,
            "剪辑工程重开保留所有轨道和音量键");
    }
}
