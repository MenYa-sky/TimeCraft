using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Windows.Foundation;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    MaskSurface photoSurface=null!,timeSurface=null!;
    int photoLook,timeLook;
    CancellationTokenSource? warpJob;
    sealed record Center(Point Position);
    readonly ConditionalWeakTable<TimeSelection,Center> selectionCenters=new();

    void InitializeMaskCanvas()
    {
        foreach(var button in new[]{PhotoDots,PhotoWarp,TimeDots,TimeWarp})
        {
            button.Resources["ToggleButtonBackgroundChecked"]=Brush(76,58,39);
            button.Resources["ToggleButtonForegroundChecked"]=Gold;
            button.Resources["ToggleButtonBackgroundCheckedPointerOver"]=Brush(92,70,45);
            button.Resources["ToggleButtonForegroundCheckedPointerOver"]=Gold;
        }
        photoSurface=new(PhotoSurface,SelectPhotoMask,TransformPhoto,SamplePhoto);
        timeSurface=new(TimeSurface,SelectMaskRow,TransformTime,SampleTime);
        photoShelf.TransformGroup+=BeginPhotoGroup;
        timeShelf.TransformGroup+=BeginTimeGroup;
        photoShelf.DuplicateGroup+=CopyPhotoGroup;
        timeShelf.DuplicateGroup+=async name=>await CopyTimeGroup(name);
        photoShelf.Hovered+=key=>{if(PhotoEditing||key<0)photoSurface.Hover(key);};
        timeShelf.Hovered+=key=>{if(CanEditGradeMask||key<0)timeSurface.Hover(key);};
        void Key(VirtualKey key,Action action)
        {
            var shortcut=new KeyboardAccelerator{Key=key};
            shortcut.Invoked+=(_,e)=>{
                if(!inTime||gradeTab!=2||timeMaskNaming||proofRecipe!=null||
                    FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox)return;
                if(key==VirtualKey.Escape&&tracking!=null){CloseTarget();e.Handled=true;return;}
                if(gradePointer!=null||timeBusy&&!(key==VirtualKey.Escape&&warpJob!=null))return;
                if(key==VirtualKey.Escape&&TimeWarp.IsChecked!=true)return;
                action();e.Handled=true;
            };
            TimeWorkspace.KeyboardAccelerators.Add(shortcut);
        }
        Key(VirtualKey.Escape,()=>{if(!CancelMotionDrag())ExitWarp(false);});
        Key(VirtualKey.H,()=>TogglePins(false));
        Key(VirtualKey.O,()=>{if(TimeMask.IsEnabled)TimeCompare(TimeMask,new());});
    }

    void TogglePins(bool photo)
    {
        var toggle=photo?PhotoDots:TimeDots;
        toggle.IsChecked=toggle.IsChecked!=true;
        CanvasToolClick(toggle,new());
    }
    void ExitWarp(bool photo)
    {
        if(photo)photoWarpGroup=null;else{timeWarpGroup=null;warpJob?.Cancel();}
        (photo?photoSurface:timeSurface).Cancel();
        (photo?PhotoWarp:TimeWarp).IsChecked=false;
        if(photo)Draw();else{DrawGradeGuide();DrawGradeLane();}
    }
    void CanvasToolClick(object sender,RoutedEventArgs e)
    {
        bool photo=ReferenceEquals(sender,PhotoWarp)||ReferenceEquals(sender,PhotoDots);
        var toggle=photo?PhotoWarp:TimeWarp;
        var pins=photo?PhotoDots:TimeDots;
        if(ReferenceEquals(sender,pins)&&pins.IsChecked!=true)toggle.IsChecked=false;
        if(toggle.IsChecked==true)pins.IsChecked=true;
        if(toggle.IsChecked==true||ReferenceEquals(sender,pins)&&pins.IsChecked==true)
        {
            if(photo)UsePhotoSource();else UseTimeSource();
        }
        if(photo)
        {
            if(toggle.IsChecked==true){SetPhotoTool(0);ShowPhotoGrade();}
            hidePhotoPins=pins.IsChecked!=true;
            Draw();
        }
        else
        {
            CancelGradeMaskGesture();EndGradeDrag();EndBrush();StopTimePlay();
            if(toggle.IsChecked==true){originalTime=compareLight=false;SeekTime(frameIndex);}
            DrawGradeGuide();DrawGradeLane();
        }
    }
    void MaskLookChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||sender is not ComboBox box||box.SelectedIndex<0)return;
        if(box==PhotoLook)
        {
            photoLook=box.SelectedIndex;
            if(photoGradeSelected<=0||photoGradeSource==null)return;
            if(PhotoGradeOverlay.IsChecked==true)QueuePhotoGradeOverlay();
            else PhotoGradeOverlay.IsChecked=true;
        }
        else
        {
            timeLook=box.SelectedIndex;
            if(clip==null||timeBusy||!TimeMask.IsEnabled)return;
            StopTimePlay();overlayTime=true;originalTime=compareLight=false;
            TimeControls();SeekTime(frameIndex);
        }
    }

    static Frame InspectTime(TimeClip clip,Frame raw,TimeKeys recipe,int index,int overlay,CancellationToken ct=default)
    {
        // The legacy basic-grade entry point only accepts layer tints.
        if(overlay>=100&&recipe.Grades==null&&recipe.Edge==null)
            recipe=recipe.WithGrades([GradeTrack.Create(0,0,0,GradePoint.Neutral,0)]);
        return clip.Apply(raw,recipe,index,overlay,ct);
    }

    static Point PhotoCenter(PhotoAdjustment item)
    {
        if(item.Kind is 1 or 2)return new(item.Point.X,item.Point.Y);
        var parts=item.Parts??[];
        foreach(var part in parts)
        {
            if(part.Kind is 1 or 2)return new(part.Shape.X,part.Shape.Y);
            if(part.Path.Length>=2)
            {
                double l=1,r=0,t=1,b=0;
                for(int i=0;i<part.Path.Length;i+=2)
                {
                    l=Math.Min(l,part.Path[i]);r=Math.Max(r,part.Path[i]);
                    t=Math.Min(t,part.Path[i+1]);b=Math.Max(b,part.Path[i+1]);
                }
                return new((l+r)/2,(t+b)/2);
            }
        }
        if(parts.FirstOrDefault()?.Mapping is {} map)return new(Math.Clamp(map.X,0,1),Math.Clamp(map.Y,0,1));
        return new(.5,.5);
    }

    void DrawPhotoSurface(Rect rect,double seam)
    {
        bool active=PhotoLocal&&PhotoEditing&&photoTool==0&&!photoPicking;
        PhotoWarp.IsEnabled=PhotoLocal&&!photoSaving;
        if(!PhotoLocal)PhotoWarp.IsChecked=false;
        bool warp=active&&PhotoWarp.IsChecked==true;
        if(PhotoWarp.IsChecked!=true||PhotoItem.Group!=photoWarpGroup)photoWarpGroup=null;
        photoShelf.MarkGroup(photoWarpGroup);
        PhotoDuplicate.Content=photoWarpGroup==null?"复制":"复制组";
        PhotoWarpNote.Text=(photoWarpGroup==null?"全部组件":$"整组「{photoWarpGroup}」含隐藏成员")+" · "+WarpHint;
        PhotoWarpNote.Visibility=warp?Visibility.Visible:Visibility.Collapsed;
        if(!PhotoEditing||photoPicking||photoTool!=0||photoGradeSource==null||rect.Width<=0||rect.Height<=0)
        {photoSurface.Clear();return;}
        double l=Math.Max(seam,rect.Left),t=Math.Max(0,rect.Top);
        var visible=new Rect(l,t,Math.Max(0,Math.Min(View.ActualWidth,rect.Right)-l),
            Math.Max(0,Math.Min(View.ActualHeight,rect.Bottom)-t));
        List<CanvasPin> pins=[];
        int[] numbers=[0,0,0];
        if(!hidePhotoPins)
            for(int i=3;i<photoGradeItems.Count;i++)
            {
                var item=photoGradeItems[i];
                var name=PhotoLabel(item,++numbers[item.Parent]);
                pins.Add(new(i,name,PhotoCenter(item),item.IsHidden));
            }
        int selected=warp&&photoWarpGroup is {} group?AddGroupPin(pins,group,i=>photoGradeItems[i].Group,rect,visible):photoGradeSelected;
        photoSurface.Sync(rect,visible,pins.ToArray(),selected,warp,PhotoItem);
    }

    // Only proxy selections are used to position pins. Compute each key once
    // on the seek worker, never decompressing a master mask on the UI thread.
    void PrimePins(TimeKeys recipe,int frame,CancellationToken ct)
    {
        foreach(var track in recipe.Grades??[])
        {
            if(track.Masks==null)continue;
            var (a,b,_)=track.MaskPair(frame,recipe.Smooth);
            foreach(var selection in new[]{a,b})
            {
                ct.ThrowIfCancellationRequested();
                selectionCenters.GetValue(selection,m=>{
                    var pixels=new byte[m.Width*m.Height];m.Read(pixels);
                    long sum=0,sx=0,sy=0;
                    for(int y=0;y<m.Height;y+=2)
                    for(int x=0;x<m.Width;x+=2)
                    {
                        int weight=pixels[y*m.Width+x];
                        sum+=weight;sx+=weight*x;sy+=weight*y;
                    }
                    return new(sum==0?new Point(.5,.5):new Point((sx/(double)sum+.5)/m.Width,(sy/(double)sum+.5)/m.Height));
                });
            }
        }
    }
    Point TimeCenterOf(GradeTrack track)
    {
        var point=BaseCenterOf(track);
        if(track.Motion is not {} motion)return point;
        var map=motion.Map(frameIndex,keys.Smooth);
        var p=map.Project(point.X,point.Y);
        return double.IsFinite(p.X+p.Y)?new(p.X,p.Y):new(-2,-2);
    }
    Point BaseCenterOf(GradeTrack track)
    {
        if(track.Masks==null)
        {
            var p=track.At(frameIndex,keys.Smooth);
            return new(p.X,p.Y);
        }
        var (a,b,mix)=track.MaskPair(frameIndex,keys.Smooth);
        if(!selectionCenters.TryGetValue(a,out var l)||!selectionCenters.TryGetValue(b,out var r))return new(.5,.5);
        return new(l.Position.X+(r.Position.X-l.Position.X)*mix,l.Position.Y+(r.Position.Y-l.Position.Y)*mix);
    }
    void DrawTimeSurface()
    {
        if(!ready)return;
        var target=LocalGrade;
        MotionPathLayer.Children.Clear();
        if(target==null||timeWarpGroup!=null&&target.Group!=timeWarpGroup)TimeWarp.IsChecked=false;
        TimeWarp.IsEnabled=target!=null&&!timeBusy;
        TimeLook.IsEnabled=TimeDots.IsEnabled=!timeBusy;
        bool warp=TimeWarp.IsChecked==true;
        if(!warp||target?.Group!=timeWarpGroup)timeWarpGroup=null;
        timeShelf.MarkGroup(timeWarpGroup);
        MaskDuplicate.Content=timeWarpGroup==null?"复制":"复制组";
        TrackTargetButton.IsEnabled=target!=null&&CanEditGradeMask&&!timeMaskNaming;
        bool archived=target?.Motion?.Review!=null;
        ResumeTracking.Visibility=archived?Visibility.Visible:Visibility.Collapsed;
        ResumeTracking.IsEnabled=TrackTargetButton.IsEnabled&&archived;
        TrackTargetButton.Content=archived?"新建跟踪 · 整组":target?.Group==null?"跟踪目标":"跟踪目标 · 整组";
        SyncMotionTools();SyncMotionEase();
        TimeWarpNote.Text=timeWarpGroup==null?"整轨所有键 · "+WarpHint:target?.Motion==null?
            $"「{timeWarpGroup}」整组 · 拖动修改全段，先打组键可开启动画。":
            $"「{timeWarpGroup}」组动画 · 拖动自动写键，Shift 吸附，Esc 退出。";
        TimeWarpNote.Visibility=warp?Visibility.Visible:Visibility.Collapsed;
        if(!TimeSourceSpace||timeRenderedCrop!=null||gradeTab!=2||!CanEditGradeMask||gradePicking||gradePointer!=null)
        {timeSurface.Clear();return;}
        var area=GradeArea();
        if(area.Width<=0||area.Height<=0){timeSurface.Clear();return;}
        var tracks=AllGrades;
        var pins=new List<CanvasPin>();
        if(TimeDots.IsChecked==true)
            for(int i=0;i<tracks.Length;i++)
            {
                var t=tracks[i];
                if(t.Kind!=0)pins.Add(new(i,TrackTitle(t),TimeCenterOf(t),t.IsHidden));
            }
        int selected=warp&&timeWarpGroup is {} group?AddGroupPin(pins,group,i=>tracks[i].Group,area,area,target?.Motion?.At(frameIndex,keys.Smooth)):
            target==null?-1:Array.IndexOf(tracks,target);
        timeSurface.Sync(area,area,pins.ToArray(),selected,warp,keys);
        if(MotionLane)DrawMotionPath(area);
    }

    static Frame ToHighlight(Frame frame,CancellationToken ct)
    {
        // WinUI bitmap data uses premultiplied BGRA.
        var data=frame.Bgra;
        for(int i=0;i<data.Length;i+=4)
        {
            if(i%65536==0)ct.ThrowIfCancellationRequested();
            int alpha=data[i]*3/5;
            data[i]=(byte)(alpha/4);data[i+1]=(byte)(alpha/6);
            data[i+2]=data[i+3]=(byte)alpha;
        }
        return frame;
    }
    Task<Frame> SamplePhoto(int key,CancellationToken ct)
    {
        var items=photoGradeItems.ToArray();
        var indices=TintMembers(key,photoWarpGroup,items.Select(t=>t.Group));
        if(indices.Length==0||indices.Any(i=>i<3||i>=items.Length)||photoGradeSource is not {} source||photoMatte is not {} mask)
            throw new OperationCanceledException(ct);
        var guide=photoGuide;
        bool refine=RefinesPhotoBoundary;
        return Task.Run(()=>{
            double scale=Math.Min(1,1024d/Math.Max(source.Width,source.Height));
            int w=Math.Max(1,(int)Math.Round(scale*source.Width)),h=Math.Max(1,(int)Math.Round(scale*source.Height));
            var blank=new Frame(new byte[w*h*4],w,h,w,h,"",0);
            var reference=guide==null?null:new PhotoReference(guide.Fit(w,h),refine);
            return GroupHighlight(indices,i=>PhotoPixels.Overlay(blank,items,mask,i,ct,reference,2),ct);
        },ct);
    }
    Task<Frame> SampleTime(int key,CancellationToken ct)
    {
        var indices=TintMembers(key,timeWarpGroup,AllGrades.Select(t=>t.Group));
        if(clip is not {} current||timeBase is not {} raw||indices.Length==0||indices.Any(i=>i<0||i>=AllGrades.Length))
            throw new OperationCanceledException(ct);
        var recipe=keys;int index=frameIndex;
        return Task.Run(()=>GroupHighlight(indices,i=>InspectTime(current,raw,recipe,index,205+i,ct),ct),ct);
    }
    Task TransformPhoto(MaskTransform change)
    {
        if(!CanManagePhotoMasks||!PhotoLocal||photoGradeSource is not {} image)return Task.CompletedTask;
        try
        {
            var group=photoWarpGroup;
            var proposed=photoGradeItems.ToArray();
            for(int i=3;i<proposed.Length;i++)
                if(group==null?i==photoGradeSelected:proposed[i].Group==group)
                    proposed[i]=change.Photo(proposed[i],image.Width,image.Height);
            if(ReferenceEquals(proposed[photoGradeSelected],PhotoItem))return Task.CompletedTask;
            PhotoPart.Pack(proposed,image.OriginalWidth,image.OriginalHeight);
            RememberMask(group==null?"整体变换 · "+CurrentMaskName:"整组变换 · "+group);
            for(int i=3;i<proposed.Length;i++)photoGradeItems[i]=proposed[i];
            SyncPhotoInspector();ChangePhotoGrade();
        }
        catch(Exception ex){Warn(ex.Message);}
        return Task.CompletedTask;
    }
    async Task TransformTime(MaskTransform change)
    {
        if(!CanEditGradeMask||LocalGrade is not {} track||clip is not {} current||timeBase is not {} image)return;
        var prior=keys;
        var group=timeWarpGroup;
        if(change is {Dx:0,Dy:0,Scale:1}&&change.Degrees%360==0)return;
        if(group!=null&&track.Motion is {} motion)
        {
            try{SetMotion(group,motion.Set(frameIndex,motion.Change(frameIndex,keys.Smooth,change)),"调整组关键帧");}
            catch(InvalidDataException ex){TimeMessage(ex.Message);}
            return;
        }
        if(track.Motion!=null)
        {
            try{change=MotionMember.LocalChange(track.Motion,frameIndex,keys.Smooth,change);}
            catch(InvalidDataException ex){TimeMessage(ex.Message);return;}
        }
        using var job=new CancellationTokenSource();
        warpJob=job;
        var ct=job.Token;
        StopTimePlay();timeBusy=true;TimeControls();TimeMessage("正在变换全部蒙版关键帧…  Esc 取消");
        try
        {
            var next=await Task.Run(()=>{
                var candidate=prior.WithGrades(prior.Grades!.Select(t=>
                    (group==null?t.Id==track.Id:t.Group==group)?change.Time(t,prior,image.Width,image.Height,ct):t).ToArray());
                candidate.Edge?.CheckBudget(candidate.Grades);
                ct.ThrowIfCancellationRequested();
                if(JsonSerializer.SerializeToUtf8Bytes(candidate.ForStorage()).Length>(candidate.Edge==null?40_000_000:TimeKeys.EdgeLimit))
                    throw new InvalidDataException("超出关键帧配方容量，请缩小选区");
                TimeKeys.Validate(candidate,current);
                return candidate;
            },ct);
            ct.ThrowIfCancellationRequested();
            if(closed||!inTime||clip!=current||!ReferenceEquals(keys,prior))return;
            RememberTimeMask(group==null?"整轨变换 · "+TrackTitle(track):"整组变换 · "+group);
            keys=next;timeDirty=true;originalTime=compareLight=false;
            TimeMessage(group==null?"已变换整轨，保留所有关键帧":$"已变换「{group}」全部成员和关键帧");
        }
        catch(Exception ex){if(!closed)TimeMessage(ct.IsCancellationRequested?"已取消变换，保留原蒙版":ex.Message);}
        finally
        {
            timeBusy=false;warpJob=null;
            if(!closed){TimeControls();SeekTime(frameIndex);}
        }
    }
}
