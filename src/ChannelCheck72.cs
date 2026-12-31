using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckChannels72(string[] args,StreamWriter log,Action<bool,string> check)
    {
        static bool Near(float a,float b)=>Math.Abs(a-b)<.000002f;
        var frames=Enumerable.Range(0,11).ToArray();
        var hold=new SegmentEase(true);
        var linear=new SegmentEase(false,MotionEase.Linear);
        var custom=new SegmentEase(false,new(.18,.33,.43,.92));
        var legacy=TimeKeys.Create("day") with{Mask=new(2,2,[255,255,0,0],false,false,false)};
        legacy.Tracks[1][0]=TimeGrade.Neutral;legacy.Tracks[1][10]=TimeGrade.Neutral with{Ev=1,Warmth=1,Saturation=-.5f};
        var changed=legacy.ChangeBasic(1,0,5,-2);
        var dragged=changed.ChangeBasic(1,0,6,-1,5);
        check(Near(changed.At(1,2).Warmth,.104f)&&frames.All(f=>{
            var q=legacy.At(1,f);
            return q.Warmth==dragged.At(1,f).Warmth&&q.Saturation==dragged.At(1,f).Saturation;
        })&&dragged.BasicKeys(1,1).SequenceEqual(new[]{0,10})&&dragged.BasicKeys(1,0).SequenceEqual(new[]{0,6,10}),
            "基础曝光插入与拖动不改冷暖或饱和度的逐帧值");
        var split=dragged.EaseBasic(1,1,0,hold).EaseBasic(1,0,0,linear);
        check(split.At(1,9).Warmth==0&&split.At(1,10).Warmth==1&&Near(split.At(1,3).Ev,-.5f)&&
            Near(split.At(1,2).Saturation,-.052f)&&Near(split.At(1,8).Ev,0),"三个参数在同一时段独立保持、线性和平滑");
        var reset=split.ChangeBasic(1,1,10,null).ChangeBasic(1,1,0,null);
        check(!reset.BasicKeys(1,1).Any()&&frames.All(f=>reset.At(1,f).Warmth==0)&&
            !reset.Parameters!.Easing.ContainsKey(TimeKeys.Lane(1,1))&&legacy.At(1,10).Warmth==1,
            "删到最后一个独立键不会复活旧轨迹，也不改变源对象");
        var first=GradePoint.Neutral with{X=.22f,Angle=170};
        var last=first.Copy() with{X=.82f,Angle=-170,Ev=1,Opacity=.6f};
        last.Curves[2]=.79f;last.Hsl[0]=36;last.Hsl[1]=-.4f;
        var layer=GradeTrack.Create(1,0,0,GradePoint.Neutral,0).Set(10,last);
        var path=GradeTrack.Create(1,2,0,first,0).Set(10,last).SetTone(7,0,350).SetTone(7,10,10);
        var old=legacy.WithGrades([layer,path]);
        var look=LookTransfer.Blank();
        look.Items[1].Point.Curves[2]=.32f;
        var pasted=LookTransfer.Stamp(old,5,look,LookParts.Curves|LookParts.Sky);
        var current=pasted.Grades![0];
        check(frames.All(f=>current.At(f,true).Ev==layer.At(f,true).Ev&&current.At(f,true).Hsl.SequenceEqual(layer.At(f,true).Hsl))&&
            Near(current.At(2,true).Ev,.104f)&&current.At(5,true).Curves[2]==.32f&&
            current.ParameterFrames(GradeTrack.Curve+2).SequenceEqual(new[]{0,5,10})&&
            current.Parameters!.Values.Count==1&&ReferenceEquals(pasted.Grades[1],path),
            "在旧配方只贴一个曲线控制点，未选曝光仍为 0.104 EV，HSL 和局部蒙版不变");
        var shifted=path.EditPoint(GradeTrack.Geometry,4,first with{X=.04f}).EaseField(GradeTrack.Geometry,4,hold);
        var hsl=shifted.EaseField(GradeTrack.Color,0,linear).EaseField(GradeTrack.Tone+7,0,new(false,MotionEase.SlowEnd));
        check(frames.All(f=>path.At(f,true).Opacity==shifted.OpacityAt(f,true)&&path.At(f,true).Ev==shifted.At(f,true).Ev)&&
            shifted.At(9,true).X==.04f&&Math.Abs(path.At(5,true).Angle)==180&&Near(hsl.At(2,true).Hsl[0],7.2f)&&
            hsl.At(2,true).Hsl[1]==path.At(2,true).Hsl[1]&&hsl.ToneAt(7,5,true)<10,
            "渐变形状与透明度分离，色相走短弧，单个色段的带符号 HSL 分量独立");
        var clone=hsl.Duplicate("副本");
        check(clone.Id!=hsl.Id&&KeyChannels.Same(clone.Parameters,hsl.Parameters)&&
            !ReferenceEquals(clone.Parameters!.Values[3],hsl.Parameters!.Values[3]),"复制蒙版时独立复制参数和每段插值");
        var selection=GradeTrack.Create(2,3,0,first,0) with{Masks=new(){{0,new(8,8,new())},{10,new(8,8,new(),true)}}};
        var mask=selection.EaseField(GradeTrack.Selection,0,hold);
        check(mask.MaskPair(9,true).Amount==0&&mask.MaskInvertedAt(10,true)&&Near(selection.MaskPair(2,true).Amount,.104f)&&
            mask.SetMask(10,null).Parameters==null,"选区支持独立插值，删除区间同步清除过期设置");

        var stops=split.ChangeBasic(1,1,5,0);
        var spline=legacy.EaseBasic(1,0,0,custom);
        var divided=spline.ChangeBasic(1,0,5,spline.At(1,5).Ev);
        divided=divided.ChangeBasic(1,0,3,divided.At(1,3).Ev);
        check(stops.At(1,9).Warmth==0&&frames.All(f=>Near(divided.At(1,f).Ev,spline.At(1,f).Ev)),
            "保持段插键和自定义贝塞尔连续两次按当前值插键，保留原曲线");
        var corrupt=hsl.Copy();
        corrupt.Parameters!.Values.Remove(GradeTrack.Exposure);
        check(!GradeTrack.Valid([corrupt],11),"拒绝几何缓动错误接管曝光的损坏配方");
        var fg=new byte[64];fg[0]=48;
        var edge=new EdgeSet(8,8,1,0,EdgePlane.Encode(new byte[64],null));
        var right=new TimeSelection(8,8,new(),true){Packed=TimeSelection.Compress(fg)};
        var detail=edge.Project(right,ct:default);detail[0]=225;
        right=right with{Detail=EdgePlane.Encode(detail,edge.Project(right,default),true)};
        var root=selection.SetMask(10,null).SetMask(0,right with{Inverted=false}).SetMask(500,right)
            .EaseField(GradeTrack.Selection,0,new(false,new(1d/3,1,2d/3,1)));
        var inherited=edge.Retain(root,499,true,root.MaskAt(499,true));
        var plane=new byte[64];
        edge.Read(inherited,plane,true,0);
        check(root.MaskInvertedAt(499,true)&&plane[0]==30&&inherited.Inverted&&inherited.Detail!=null,
            "500 帧反选过渡舍入至右端时，插入原片细化键保持正确极性");
        SetWorkspace(Workbench.Time);await OpenTime(args[1]);await timeSeekTask;await timeStripTask;
        var data=clip!;
        check(data.Count==11&&timeLoaded==0&&TimeKeys.ValidateStored(keys.ForStorage(),data).Parameters==null,"门涯 11 帧旧配方不强制升级");
        async Task Go(int index){SeekTime(index);await timeSeekTask;}
        var e=new RoutedEventArgs();
        SelectTimeLayer(2);await timeSeekTask;
        SelectBasic(3);TimeKeyClick(TimeKey,e);await timeSeekTask;await Go(10);
        TimeMid.Value=80;await timeSeekTask;await Go(4);
        check(CurrentBasic==3&&TimeEase.IsEnabled&&keys.BasicKeys(2,3).Count==2&&keys.Tracks[2].Count==0&&
            Near(keys.At(2,4).Center,.6056f),"渐变位置滑杆单独写入，未加入曝光键");
        SetSegment(true,custom);await timeSeekTask;
        float intermediate=keys.At(2,4).Center;
        check(intermediate>.62f&&ReplayEdit(false)&&Near(keys.At(2,4).Center,.6056f)&&ReplayEdit(true)&&
            intermediate==keys.At(2,4).Center,"自定义贝塞尔区间可撤销、重做");
        await timeSeekTask;
        var dialog=SegmentDialog("渐变位置",0,10,custom,out var value);
        var op=dialog.ShowAsync();await Task.Delay(440);Root.UpdateLayout();
        try
        {
            check(dialog.IsPrimaryButtonEnabled&&value()==custom,"区间插值窗口保留控制点");
            await Snapshot("segments72.png",(FrameworkElement)dialog.Content);
        }
        finally{dialog.Hide();await op;}
        TimeJump(TimeNextKey,e);await timeSeekTask;
        check(frameIndex==10,"基础轨道跳转按所选参数定位");
        SelectTimeLayer(1);await Go(0);GradeTabClick(GradeColor,e);await timeSeekTask;
        timeGradeEditor.SelectCurvePoint(2);
        GradeKeyClick(GradeKey,e);await Go(10);
        timeGradeEditor.SetCurvePoint(.77f);await Go(5);
        check(GradeFrames.SequenceEqual(new[]{0,10})&&GradeEase.IsEnabled&&Near(ActiveGrade!.At(5,true).Curves[2],.635f)&&
            ActiveGrade.Keys.Count==0&&GradeStatus.Text.Contains("50%"),"曲线控制点独立导航和求值");
        timeGradeEditor.SelectCurvePoint(7);
        check(GradeFrames.Count==0&&!GradeEase.IsEnabled&&CurrentParameter==GradeTrack.Curve+7,"切换颜色和控制点后独立显示关键帧");
        timeGradeEditor.SelectCurvePoint(2);SetSegment(false,hold);await timeSeekTask;
        check(ActiveGrade!.At(9,true).Curves[2]==.5f&&ActiveGrade.At(10,true).Curves[2]==.77f&&
            GradeEase.Content?.ToString()=="保持","单个控制点区间保持到下一键");
        await Go(0);GradeTabClick(GradeLocal,e);GradeAdd(GradeRadial,e);await timeSeekTask;
        var radial=LocalGrade!;var p=radial.At(0,true);
        timeGradeEditor.SelectLocalField(GradeTrack.Exposure);
        AdjustGrade(p,p with{Ev=1.2f});await Go(10);
        var here=LocalGrade!.At(10,true);
        AdjustGrade(here,here with{Ev=-.3f});await timeSeekTask;
        timeGradeEditor.SelectLocalField(GradeTrack.Geometry);
        here=LocalGrade!.At(10,true);
        AdjustGrade(here,here with{X=.77f});await Go(6);GradeFadeClick(GradeFade,e);await timeSeekTask;
        check(CurrentParameter==GradeTrack.Opacity&&GradeFrames.SequenceEqual(new[]{0,6})&&
            LocalGrade!.Keys.Keys.SequenceEqual(new[]{0,10})&&Near(LocalGrade.At(3,true).Opacity,.5f)&&
            Near(LocalGrade.At(5,true).X,.635f),"局部蒙版淡出只改不透明度，完整保留形状");
        check(GradeEase.IsEnabled,"在区间末键仍可设置上一段的插值");
        SetSegment(false,linear);await timeSeekTask;
        check(Near(LocalGrade!.At(2,true).Opacity,2f/3),"片段末键编辑仅作用前一段");
        await Go(3);
        var oldMask=LocalGrade!;
        var area=GradeArea();
        var geometry=oldMask.At(3,true);
        DragGradeHandle(oldMask,area,geometry,PhotoHandles.Center,new(350,300),new(386,309),false);
        await timeSeekTask;
        var moved=LocalGrade!;
        check(moved.Keys.ContainsKey(3)&&moved.At(3,true).X>geometry.X&&CurrentParameter==GradeTrack.Geometry&&
            frames.All(i=>moved.OpacityAt(i,true)==oldMask.OpacityAt(i,true)&&moved.At(i,true).Feather==oldMask.At(i,true).Feather&&
                moved.At(i,true).Ev==oldMask.At(i,true).Ev),"真实画布中心拖动写形状键，曝光、羽化和淡出逐帧不变");
        DragGradeHandle(moved,area,moved.At(3,true),PhotoHandles.Feather,new(350,300),new(386,310),false);
        await timeSeekTask;
        check(CurrentParameter==GradeTrack.Feather&&LocalGrade!.ParameterFrames(GradeTrack.Feather).Contains(3)&&
            frames.All(f=>!GradeTrack.ShapeChanged(LocalGrade.At(f,true),moved.At(f,true))),"羽化手柄只添加独立羽化键");
        await Snapshot("channels72.png");
        var saved=keys.ForStorage();
        var replay=TimeKeys.ValidateStored(JsonSerializer.Deserialize<TimeKeys>(JsonSerializer.SerializeToUtf8Bytes(saved)),data);
        check(saved.Version==23&&frames.All(i=>GradeRender.Pack(keys,i).SequenceEqual(GradeRender.Pack(replay,i))&&
            keys.At(2,i)==replay.At(2,i)),"配方重开后，全部 11 帧基础调整、蒙版、C# 到 Rust 的调色参数逐项一致");
        bool Reject(TimeKeys attempted)
        {
            try{TimeKeys.ValidateStored(attempted,data);return false;}catch(InvalidDataException){return true;}
        }
        var bad=saved.Snapshot();bad.Parameters!.Values[13][11]=1;
        var stale=saved.Snapshot();stale.Grades![1].Parameters!.Easing[1][6]=hold;
        var invalid=saved.Snapshot();invalid.Grades![0].Parameters!.Values[8][0]=1.001f;
        check(Reject(bad)&&Reject(stale)&&Reject(invalid)&&Reject(saved with{Version=saved.SceneVersion!.Value,SceneVersion=null})&&
            Reject(saved with{Parameters=null,Grades=null}),"拒绝越界、悬空区间、无效曲线值、伪旧版和空壳升级");
        var token=CancellationToken.None;
        var src=new EditSource(data,replay,null);
        var project=new EditProject([src],[new(src,0,data.Count)],new(true,false));
        var path72=project.Save(App.Results,token);
        var opened=(await EditProject.Load(path72,_=>{},token)).Sources[0];
        var image=await data.Read(4,1280,token);
        var expected=data.Apply(image,keys,4);
        var actual=opened.Clip.Apply(image,opened.Keys,4);
        check(!expected.Bgra.SequenceEqual(image.Bgra),"像素对照帧有可见调色，排除空白调整");
        check(expected.Bgra.SequenceEqual(actual.Bgra),
            "剪辑工程携带参数键和自定义过渡，重开代理画面逐字节一致");
        log.WriteLine(path72);
    }
}
