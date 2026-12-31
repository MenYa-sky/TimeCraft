using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckReview68(string[] args,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Time);await OpenTime(args[1]);await timeSeekTask;await timeStripTask;
        check(clip?.Count==11&&previewIn==0&&previewOut==10&&!previewLoop&&!previewBack&&previewRate==1,
            "11 帧实片默认完整顺播");
        SelectTimeLayer(1);await timeSeekTask;
        async Task Put(int f,float ev)
        {
            SeekTime(f);await timeSeekTask;SetTimeKey(new(ev,.5f,.6f),"曲线验收");await timeSeekTask;
        }
        await Put(0,-.55f);await Put(5,1.25f);await Put(10,.25f);
        ToggleExposureCurve(TimeCurveButton,new());
        Root.UpdateLayout();await Task.Delay(240);
        check(CurvePlot.ActualHeight>80&&CurveHit(new Point(TimeX(5),ReviewY(1.25)))==5&&ReviewFrame(TimeX(7))==7,
            $"曝光曲线点命中  ·  {CurvePlot.ActualWidth:F0} × {CurvePlot.ActualHeight:F0}");
        check(ReviewEv(ReviewY(-1.28))==-1.28f&&ReviewEv(-10)==3&&ReviewEv(CurvePlot.ActualHeight+8)==-3,"EV 上下限和反向映射");
        ExposureDrag Key(int from,bool copy=false,bool only=false)
        {
            var current=keys.Tracks[activeLayer][from];
            return new(3,keys,activeLayer,from,current,new(0,0),copy,only,from,current);
        }
        var old=keys;
        var drag=PlaceKey(Key(5),7,.65f);
        check(PreviewCurve(drag).Tracks[1][7].Ev==.65f&&ReferenceEquals(keys,old)&&!keys.Tracks[1].ContainsKey(7),
            "悬停预演不改原配方");
        check(!CommitCurve(PlaceKey(Key(5),10,1))&&ReferenceEquals(keys,old),"冲突禁止覆盖");
        check(CommitCurve(drag)&&frameIndex==7&&keys.Tracks[1][7].Ev==.65f&&!keys.Tracks[1].ContainsKey(5),
            "单次移动位置和 EV");await timeSeekTask;
        check(!CommitCurve(drag),"旧拖动不能落入新配方");
        check(ReplayEdit(false)&&keys.Tracks[1][5].Ev==1.25f&&!keys.Tracks[1].ContainsKey(7)&&ReplayEdit(true)&&keys.Tracks[1][7].Ev==.65f,
            "曲线拖动整步撤销和重做");await timeSeekTask;
        check(CommitCurve(PlaceKey(Key(7,true,true),4,-2))&&keys.Tracks[1][4]==keys.Tracks[1][7]&&keys.Tracks[1].Count==4,
            "Ctrl+Shift 拖动保留同值复制");await timeSeekTask;
        var snapshot=keys;
        void Bound(int n,bool first){SeekTime(n);ReviewBound(first);}
        Bound(2,true);Bound(7,false);await timeSeekTask;
        ReviewCommand(SpeedButtons.Children[1],new());
        check(previewIn==2&&previewOut==7&&TimeBand.Visibility==Visibility.Visible&&previewRate==.5,"入出点含两端及速度");
        check(Math.Abs(Canvas.GetLeft(curveFocus)+7-TimeX(frameIndex))<1&&curveFocus.Opacity==1,"选中标记与播放头联动");
        await Snapshot("review68-curve.png");
        await PlayTime();
        check(frameIndex==7&&timeLoaded==7&&reviewTick==6&&!timePlaying,"顺播六帧无跳帧");
        ReviewCommand(ReversePreview,new());await PlayTime();
        check(frameIndex==2&&timeLoaded==2&&reviewTick==6,"倒放六帧");
        ReviewCommand(LoopPreview,new());timePlayTask=PlayTime();
        for(int i=0;i<600&&reviewTick<9&&!timePlayTask.IsCompleted;i++)await Task.Delay(20);
        StopTimePlay();int stopped=timeLoaded;await timePlayTask;
        check(reviewPass>=1&&reviewTick>=9&&frameIndex==stopped&&stopped is >=2 and <=7&&!timePlaying,
            $"循环后暂停保留已显示帧，读取 {reviewTick} 帧");
        Bound(6,true);Bound(6,false);await timeSeekTask;await PlayTime();
        check(frameIndex==6&&reviewTick==1&&!timePlaying,"单帧区间不空转");
        Bound(9,true);check(previewIn==9&&previewOut==10,"交叉设入点后恢复有效范围");
        Bound(4,false);check(previewIn==0&&previewOut==4,"交叉设出点后恢复有效范围");
        ReviewCommand(ClearPreview,new());await timeSeekTask;
        check(ReferenceEquals(keys,snapshot)&&previewIn==0&&previewOut==10&&TimeBand.Visibility==Visibility.Collapsed,
            "回放选项不污染时间线配方");
        GradeTabClick(GradeColor,new());await timeSeekTask;
        check(!curveEdit&&CurvePlot.Visibility==Visibility.Collapsed&&TimePaths.IsHitTestVisible,"进入高级调色恢复完整轨道");
        ReviewCommand(LoopPreview,new());ReviewCommand(ReversePreview,new());
        timePlayTask=PlayTime();SetWorkspace(Workbench.Stack);await timePlayTask;
        check(!timePlaying,"离开工作台立即暂停");
    }
}
