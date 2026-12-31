using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    enum LaneKind { Main,Title,Audio,Inset }
    enum GripSide { Move,Start,End }
    sealed record LaneGrip(EditProject Owner,LaneKind Kind,int Index,int Start,int End,GripSide Side,
        int[] Anchors,Point Origin,double PerFrame);
    sealed record LaneChange(LaneGrip Grab,int Delta,int Row,int? Snap);
    LaneGrip? editGrab;
    LaneChange? editDrop;
    bool editSnap=true,zoomFollow;
    double? zoomHere;
    int zoomGeneration;
    readonly Border dragTile=new(){Background=Brush(84,83,64),Opacity=.8,CornerRadius=new CornerRadius(3),
        BorderBrush=Gold,BorderThickness=new Thickness(1),IsHitTestVisible=false};
    readonly TextBlock dragText=new(){Foreground=Gold,FontSize=12,IsHitTestVisible=false};
    void InitializeEditGestures()
    {
        RegisterAction(new("edit.snap","时间线吸附","剪辑","\uE8F1","N",()=>SnapClick(EditMagnet,new()),
            ()=>inEdit&&!editBusy),VirtualKey.N,VirtualKeyModifiers.None);
        RegisterAction(new("edit.fit","时间线适合窗口","剪辑","\uE9A6","Shift+Z",()=>EditFitClick(EditFit,new()),
            ()=>inEdit&&!editBusy),VirtualKey.Z,VirtualKeyModifiers.Shift);
        Highlight(EditMagnet,true);
        EditLane.PointerCanceled+=(_,_)=>CancelLaneDrag();
        EditLane.PointerWheelChanged+=EditLaneWheel;
        Root.PreviewKeyDown+=(_,e)=>{
            if(e.Key!=VirtualKey.Escape||!inEdit||editPointer==null)return;
            CancelLaneDrag();e.Handled=true;
        };
    }
    void SnapClick(object sender,RoutedEventArgs args)
    {
        editSnap=!editSnap;Highlight(EditMagnet,editSnap);
    }
    void EditFitClick(object sender,RoutedEventArgs args)
    {
        if(editBusy||editPointer!=null)return;
        EditZoom.Value=1;EditScroll.ChangeView(0,null,null,true);
    }
    void EditLaneWheel(object sender,PointerRoutedEventArgs e)
    {
        if(!inEdit||film.Total==0||editBusy||editPointer!=null)return;
        var p=e.GetCurrentPoint(EditScroll);
        var delta=p.Properties.MouseWheelDelta;
        if(KeyHeld(VirtualKey.Control))
        {
            zoomHere=p.Position.X;
            try{EditZoom.Value=Math.Clamp(EditZoom.Value+Math.Sign(delta)*Math.Max(.5,Math.Round(EditZoom.Value*.5)*.5),1,EditZoom.Maximum);}
            finally{zoomHere=null;}
            e.Handled=true;
        }
        else if(KeyHeld(VirtualKey.Shift))
        {
            EditScroll.ChangeView(Math.Clamp(EditScroll.HorizontalOffset-delta,0,EditScroll.ScrollableWidth),null,null,true);
            e.Handled=true;
        }
    }
    void UpdateLaneZoom()
    {
        if(!ready||!inEdit||closed)return;
        if(editPointer!=null)CancelLaneDrag();
        int generation=++zoomGeneration;
        double oldW=EditLane.Width,offset=EditScroll.HorizontalOffset,view=EditScroll.ViewportWidth;
        double pointer=film.Total>0?EditX(film.Cursor)-offset:0;
        double anchor=Math.Clamp(zoomHere??(pointer>=0&&pointer<=view?pointer:view*.5),0,Math.Max(0,view));
        double fraction=double.IsFinite(oldW)&&oldW>0?(offset+anchor)/oldW:0;
        zoomFollow=true;
        try
        {
            DrawEditLane();
            EditScroll.UpdateLayout();
            EditScroll.ChangeView(Math.Clamp(fraction*EditLane.Width-anchor,0,EditScroll.ScrollableWidth),null,null,true);
        }
        finally{if(generation==zoomGeneration)zoomFollow=false;}
    }

    static GripSide EdgeAt(double x,double start,double end)
    {
        if(end-start<20)return GripSide.Move;
        double margin=Math.Min(8,(end-start)*.20);
        return x-start<margin?GripSide.Start:end-x<margin?GripSide.End:GripSide.Move;
    }
    IEnumerable<int> SnapPoints(LaneKind kind,int index)
    {
        yield return 0;yield return film.Total;yield return film.Cursor;
        if(film.Project.HasCards)
        {
            var (a,b)=film.Project.CardLengths(film.Total);
            yield return a;yield return film.Total-b;
        }
        for(int i=0;i<film.Offsets.Length-1;i++)
        {
            if(kind==LaneKind.Main&&i==index)continue;
            yield return film.Offsets[i];
            yield return film.Offsets[i]+film.Cuts[i].Count;
        }
        for(int i=0;i<film.Project.Overlays.Length;i++)
        {
            if(kind==LaneKind.Inset&&i==index)continue;
            var item=film.Project.Overlays[i];yield return item.Start;yield return item.End;
        }
        for(int i=0;i<film.Project.Music.Length;i++)
        {
            var t=film.Project.Music[i];
            if(kind==LaneKind.Audio&&i==index)continue;
            yield return t.Start;yield return t.Start+t.Length;
            foreach(var volume in t.Keys)yield return t.Start+volume.Frame;
            if(audioSnapping&&ReferenceEquals(audioTracks,film.Project.Music)&&Wave(i) is {} view)
                foreach(var beat in view.Beats)yield return beat.TimelineFrame;
        }
        for(int i=0;i<film.Project.Captions.Length;i++)
        {
            if(kind==LaneKind.Title&&i==index)continue;
            var t=film.Project.Captions[i];yield return t.Start;yield return t.End;
        }
    }
    LaneGrip GrabBlock(LaneKind kind,int index,int start,int end,Point origin)
    {
        var side=EdgeAt(origin.X,EditX(start),EditX(end));
        if(end>film.Total&&side==GripSide.End)side=GripSide.Move;
        var points=SnapPoints(kind,index).Where(f=>f>=0&&f<=film.Total).Distinct().Order().ToArray();
        return new(film.Project,kind,index,start,end,side,points,origin,EditX(1));
    }
    static LaneChange DragBlock(LaneGrip g,double x,int row,int total,bool snap)
    {
        int len=g.End-g.Start;
        if(len<1||!(g.PerFrame>0)||!double.IsFinite(g.PerFrame)||total<=0)throw new InvalidOperationException("时间线范围不正确");
        int min,max;
        if(g.Kind==LaneKind.Main)
        {
            var cut=g.Owner.Cuts[g.Index];
            int overlap=cut.Overlap+(g.Index+1<g.Owner.Cuts.Length?g.Owner.Cuts[g.Index+1].Overlap:0);
            int available=Math.Max(0,cut.Count-overlap-1);
            min=g.Side==GripSide.Start?-cut.LeftRoom:-available;
            max=g.Side==GripSide.Start?available:cut.RightRoom;
        }
        else if(g.Side==GripSide.Move)
        {
            min=-g.Start;
            // Preserve the complete source, even if a pre-existing tail is outside the film.
            max=Math.Min(Math.Max(0,total-g.End),int.MaxValue-g.End);
        }
        else if(g.Kind==LaneKind.Inset)
        {
            var shot=g.Owner.Overlays[g.Index].Shot;
            min=g.Side==GripSide.Start?-Math.Min(shot.LeftRoom,g.Start):1-len;
            max=g.Side==GripSide.Start?Math.Min(len-1,total-1-g.Start):Math.Min(shot.RightRoom,int.MaxValue-g.End);
        }
        else if(g.Side==GripSide.Start)
        {
            min=g.Kind==LaneKind.Audio?-Math.Min(g.Start,g.Owner.Music[g.Index].Offset):-g.Start;
            max=Math.Min(len-1,total-1-g.Start);
        }
        else{min=1-len;max=Math.Max(0,total-g.End);}
        int raw=(int)Math.Clamp(Math.Round((x-g.Origin.X)/g.PerFrame,MidpointRounding.AwayFromZero),min,max);
        int delta=raw;
        int? snapped=null;
        double best=8.001;
        if(snap)
        {
            void Check(int frame)
            {
                int i=Array.BinarySearch(g.Anchors,frame+raw);
                int pos=i<0?~i:i;
                for(int j=Math.Max(0,pos-1);j<=Math.Min(pos,g.Anchors.Length-1);j++)
                {
                    int target=g.Anchors[j],adjust=target-frame;
                    double distance=Math.Abs((adjust-(double)raw)*g.PerFrame);
                    if(distance>=best||adjust<min||adjust>max)continue;
                    best=distance;snapped=target;delta=adjust;
                }
            }
            if(g.Side!=GripSide.End)Check(g.Start);
            if(g.Side!=GripSide.Start)Check(g.End);
        }
        int destination=g.Kind==LaneKind.Audio&&g.Side==GripSide.Move?Math.Clamp(row,0,g.Owner.Music.Length-1):g.Index;
        return new(g,delta,destination,snapped);
    }
    static (int Start,int End) Shifted(LaneChange c)=>
        (c.Grab.Start+(c.Grab.Side==GripSide.End?0:c.Delta),c.Grab.End+(c.Grab.Side==GripSide.Start?0:c.Delta));

    static MusicTrack[] AudioChange(LaneChange c)
    {
        var g=c.Grab;
        var tracks=g.Owner.Music.ToList();
        var before=tracks[g.Index];
        var (start,end)=Shifted(c);
        int skip=g.Side==GripSide.Start?c.Delta:0;
        var keys=before.Keys.Select(k=>k with{Frame=checked(k.Frame-skip)}).ToArray();
        if(keys.Any(k=>k.Frame<0||k.Frame>=end-start))
            throw new InvalidOperationException("修剪会越过音量关键帧，请先移动或移除该键");
        var next=before with{Start=start,Length=end-start,Offset=checked(before.Offset+skip),Keys=keys};
        tracks.RemoveAt(g.Index);tracks.Insert(c.Row,next);
        return tracks.ToArray();
    }

    void ApplyLane(LaneChange c)
    {
        var g=c.Grab;
        if(c.Delta==0&&g.Index==c.Row)return;
        if(!ReferenceEquals(g.Owner,film.Project))throw new InvalidOperationException("时间线已变化，请重新选择片段");
        var (start,end)=Shifted(c);
        if(g.Kind==LaneKind.Audio)
        {
            film.SetMusic(AudioChange(c));trackIndex=c.Row;film.Seek(start);
        }
        else if(g.Kind==LaneKind.Inset)
        {
            var item=g.Owner.Overlays[g.Index];
            var revised=g.Side==GripSide.Move?item.Shot:item.Shot.Window(start-g.Start,item.Shot.Count+end-g.End);
            film.EditLayer(item,item with{Start=start,Shot=revised});
            layerId=item.Id;film.Seek(start);
        }
        else if(g.Kind==LaneKind.Title)
        {
            var titles=g.Owner.Captions.ToArray();
            titles[g.Index]=titles[g.Index] with{Start=start,End=end};
            film.SetCaptions(titles);
            titleIndex=Array.FindIndex(film.Project.Captions,t=>t.Start==start);film.Seek(start);
        }
        else
        {
            var cut=g.Owner.Cuts[g.Index];
            if(g.Index!=film.Index)film.Seek(film.Offsets[g.Index]);
            film.TrimLocal(start-g.Start,cut.Count+end-g.End);
        }
    }

    void StartLaneGesture(object sender,PointerRoutedEventArgs e)
    {
        var p=e.GetCurrentPoint(EditLane);
        if(editBusy||film.Total==0||!p.Properties.IsLeftButtonPressed||editPointer!=null||!(EditLane.Width>0))return;
        int f=FrameAt(p.Position.X);
        double y=p.Position.Y;
        LaneGrip? grip=null;
        int from=-1;
        if(y>=videoBottom)
        {
            if(y<captionTop)ShowStudio(2);
            else if(y<captionTop+32)
            {
                int title=Array.FindIndex(film.Project.Captions,c=>c.Start<=f&&c.End>f);
                ShowStudio(2);SelectTitle(title);
                if(title>=0)
                {
                    var item=film.Project.Captions[title];grip=GrabBlock(LaneKind.Title,title,item.Start,item.End,p.Position);
                }
            }
            else
            {
                int row=(int)((y-captionTop-32)/34);
                ShowStudio(1);
                if(row<film.Project.Music.Length)
                {
                    trackIndex=row;fillingStudio=true;TrackList.SelectedIndex=row;fillingStudio=false;
                    FillMusic();DrawEditLane();
                    var item=film.Project.Music[row];
                    if(f>=item.Start&&f<item.Start+item.Length)
                        grip=GrabBlock(LaneKind.Audio,row,item.Start,item.Start+item.Length,p.Position);
                }
                else if(film.Project.Music.Length==0){SeekEdit(f);AddMusicClick(sender,new());e.Handled=true;return;}
            }
        }
        else if(y>=24&&y<videoTop)
        {
            ShowStudio(0);
            int row=1+(int)Math.Ceiling((videoTop-y)/32);
            int index=Array.FindIndex(film.Project.Overlays,o=>o.Track==row&&o.Start<=f&&f<o.End);
            if(index>=0)
            {
                var hit=film.Project.Overlays[index];
                layerId=hit.Id;FillLayerList();DrawEditLane();
                grip=GrabBlock(LaneKind.Inset,index,hit.Start,hit.End,p.Position);
            }
        }
        else if(y>=videoTop)
        {
            if(studioPage!=0)ShowStudio(0);
            from=film.Locate(f).Index;
            var hit=GrabBlock(LaneKind.Main,from,film.Offsets[from],film.Offsets[from+1],p.Position);
            if(hit.Side!=GripSide.Move)grip=hit;
        }
        if(!EditLane.CapturePointer(e.Pointer))return;
        editPointer=e.Pointer.PointerId;editDownX=p.Position.X;
        editFrom=editTo=from;editGrab=grip;editDrop=null;
        SeekEdit(f);e.Handled=true;
    }
    void MoveLaneGesture(object sender,PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId!=editPointer||editBusy||film.Total==0)return;
        var p=e.GetCurrentPoint(EditLane).Position;
        double x=p.X;
        if(editGrab is {} g)
        {
            if(!ReferenceEquals(g.Owner,film.Project)){CancelLaneDrag();return;}
            if(editDrop==null&&Math.Abs(x-g.Origin.X)<4&&(g.Kind!=LaneKind.Audio||Math.Abs(p.Y-g.Origin.Y)<18))return;
            int row=(int)Math.Floor((p.Y-captionTop-32)/34);
            editDrop=DragBlock(g,x,row,film.Total,editSnap&&!KeyHeld(VirtualKey.Menu));
            DrawLaneDrop(editDrop);
        }
        else if(editFrom<0){SeekEdit(FrameAt(x));return;}
        else
        {
            if(Math.Abs(x-editDownX)<5&&editFrom==editTo)return;
            editTo=film.Locate(FrameAt(x)).Index;
            dropHead.Visibility=editTo==editFrom?Visibility.Collapsed:Visibility.Visible;
            Canvas.SetLeft(dropHead,EditX(film.Offsets[editTo+(editTo>editFrom?1:0)]));
        }
        double here=e.GetCurrentPoint(EditScroll).Position.X;
        double motion=here<22?-28:here>EditScroll.ViewportWidth-22?28:0;
        if(motion!=0)EditScroll.ChangeView(Math.Clamp(EditScroll.HorizontalOffset+motion,0,EditScroll.ScrollableWidth),null,null,true);
        e.Handled=true;
    }
    void DrawLaneDrop(LaneChange c)
    {
        var (start,end)=Shifted(c);
        double top=c.Grab.Kind switch{LaneKind.Title=>captionTop+3,LaneKind.Audio=>captionTop+35+c.Row*34,
            LaneKind.Inset=>LayerTop(c.Grab.Owner.Overlays[c.Grab.Index].Track),_=>videoTop};
        if(!EditLane.Children.Contains(dragTile))EditLane.Children.Add(dragTile);
        if(!EditLane.Children.Contains(dragText))EditLane.Children.Add(dragText);
        double left=EditX(Math.Max(0,start)),right=EditX(Math.Min(film.Total,end));
        dragTile.Width=Math.Max(1,right-left);dragTile.Height=c.Grab.Kind==LaneKind.Main?videoBottom-videoTop:29;
        Canvas.SetLeft(dragTile,left);Canvas.SetTop(dragTile,top);
        if(c.Grab.Kind==LaneKind.Main)
        {
            var cut=c.Grab.Owner.Cuts[c.Grab.Index];
            var proposed=cut.Window(start-c.Grab.Start,cut.Count+end-c.Grab.End);
            start=proposed.First;end=proposed.Last+1;
        }
        dragText.Text=(c.Snap!=null?"吸附 · ":"")+(c.Grab.Kind==LaneKind.Audio?$"A{c.Row+1}  ":c.Grab.Kind==LaneKind.Main?"源  ":"")+
            $"{start+1} – {end} 帧   {(c.Delta==0?"":$"{c.Delta:+#;-#} 帧")}";
        Canvas.SetLeft(dragText,Math.Max(0,Math.Min(left+5,EditLane.Width-175)));
        Canvas.SetTop(dragText,top+5);
        dropHead.Visibility=c.Snap==null?Visibility.Collapsed:Visibility.Visible;
        Canvas.SetLeft(dropHead,EditX(c.Snap??0));
    }
    async void EndLaneGesture(object sender,PointerRoutedEventArgs e)
    {
        if(e.Pointer.PointerId!=editPointer)return;
        int from=editFrom,to=editTo;
        var c=editDrop;
        CancelLaneDrag();e.Handled=true;
        if(editBusy||closed||!inEdit)return;
        if(c==null)
        {
            if(from>=0&&from!=to)ModifyFilm(()=>film.Move(from,to));
            return;
        }
        var g=c.Grab;
        if(c.Snap is int hit&&audioSnapping&&ReferenceEquals(audioTracks,g.Owner.Music))
        {
            var checks=g.Owner.Music.Select((track,i)=>(track,view:Wave(i)))
                .Where(pair=>pair.view?.Beats.Any(b=>b.TimelineFrame==hit)==true).ToArray();
            if(checks.Length>0)
            {
                bool valid=await Task.Run(()=>checks.All(t=>t.view!.Result!.IsCurrent(t.track)));
                if(closed||!inEdit||editBusy||!ReferenceEquals(g.Owner,film.Project))return;
                if(!valid){QueueBeats(true);EditMessage("配乐内容已变化，已停止这次吸附");return;}
            }
        }
        if(g.Kind==LaneKind.Audio&&g.Side==GripSide.End&&c.Delta>0)
        {
            var original=g.Owner.Music[g.Index];
            await RunEditJob("正在核对音轨尾部…",async(ct,_)=>{
                int length=await Task.Run(()=>SoundMix.Duration(original.Path,ct),ct);
                ct.ThrowIfCancellationRequested();
                if((long)original.Offset+original.Length+c.Delta>length)
                    throw new IOException("已超过音轨素材末尾");
                ApplyLane(c);return "已调整音轨尾部";
            });
        }
        else ModifyFilm(()=>ApplyLane(c));
    }
    void CancelLaneDrag()
    {
        editPointer=null;editGrab=null;editDrop=null;editFrom=editTo=-1;
        EditLane.ReleasePointerCaptures();
        dropHead.Visibility=Visibility.Collapsed;
        EditLane.Children.Remove(dragTile);EditLane.Children.Remove(dragText);
    }
}
