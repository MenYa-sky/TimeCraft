using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TimeCraft;

public sealed partial class MainWindow
{
    MeteorTrail[] candidates=[];
    bool[] selectedTrails=[];
    bool[] continuing=[];
    int trailIndex;
    bool trailUpdating;
    CancellationTokenSource trailRead=new();
    StackInput[] TrailInputs=>batchMode?batchInputs:stackFiles;
    MeteorTrail[] ChosenTrails()=>SkyN==0?[]:candidates.Where((_,i)=>selectedTrails[i]).ToArray();

    async void ScanTrails(object sender,RoutedEventArgs e)=>await ScanStackTrails();
    async Task ScanStackTrails()
    {
        if(StackLocked||beforeStack==null||SkyN==0||TrailInputs.Length<3)return;
        var ct=Renew(ref stackJob);
        stackBusy=true;StackPen.IsChecked=false;StackControls();StackMessage();
        var files=TrailInputs;
        int height=beforeStack.PixelHeight;
        var ridge=(int[])skyLine.Clone();
        var queue=DispatcherQueue;
        StackState.Text="正在读取原片预览…";
        try
        {
            var found=await Task.Run(()=>MeteorScan.Run(files,ridge,height,i=>{
                if(i%5==0||i==files.Length)queue.TryEnqueue(()=>{
                    if(!closed&&stackBusy&&!ct.IsCancellationRequested){
                        StackState.Text=$"扫描亮线  ·  {i} / {files.Length}";
                        StackBar.Value=100d*i/files.Length;
                    }
                });
            },ct),ct);
            ct.ThrowIfCancellationRequested();
            if(closed)return;
            var previous=ChosenTrails().ToHashSet();
            var existing=previous.ToLookup(t=>t.Index);
            var combined=previous.Concat(found.Where(t=>!existing[t.Index].Any(s=>MeteorScan.SameTrace(s,t))))
                .OrderBy(t=>t.Index).ToArray();
            MeteorTrail.Validate(combined,files.Length);
            if(!combined.SequenceEqual(candidates)||selectedTrails.Any(v=>!v))RememberStack("扫描流星轨迹");
            ShowTrails(combined,false,previous);
            StackState.Text=found.Length==0?"未发现明显亮线":"请复核并勾选要保护的轨迹";
        }
        catch(OperationCanceledException){if(!closed)StackState.Text="已取消扫描，保留原选择";}
        catch(Exception ex){if(!closed){StackMessage(ex.Message);StackState.Text="扫描中止，保留原选择";}}
        finally{stackBusy=false;if(!closed)StackControls();}
    }

    void ClearTrails()
    {
        trailRead.Cancel();
        candidates=[];selectedTrails=[];continuing=[];trailIndex=0;
        if(closed)return;
        TrailReview.Visibility=Visibility.Collapsed;
        TrailImage.Source=null;
        TrailSummary.Text="扫描后勾选要保护的轨迹。";
    }
    void ShowTrails(MeteorTrail[] lines,bool accepted,HashSet<MeteorTrail>? previous=null)
    {
        ClearTrails();
        if(lines.Length==0)return;
        candidates=(MeteorTrail[])lines.Clone();
        continuing=MeteorTrail.Continuing(lines,beforeStack!.PixelWidth,beforeStack.PixelHeight);
        selectedTrails=lines.Select(t=>accepted||previous?.Contains(t)==true).ToArray();
        TrailReview.Visibility=Visibility.Visible;
        ReviewTrail();
    }
    void TrailStatus()
    {
        if(candidates.Length==0)return;
        TrailSummary.Text=$"候选 {candidates.Length} 条  ·  保护 {selectedTrails.Count(v=>v)} 条\n"+
            (continuing[trailIndex]?"跨帧连续移动，建议排查飞机或卫星。":"单次亮线候选，请核对轨迹。");
        var line=candidates[trailIndex];
        bool edge=batchMode&&(line.Index<Radius||line.Index>=TrailInputs.Length-Radius);
        TrailPixels.Text=$"{line.Radius*beforeStack!.PixelHeight:F0} px  ·  原图";
        bool outside=line.Index<Radius-SkyN||line.Index>=TrailInputs.Length-Radius+SkyN;
        UseTrail.Content=outside?"当前天空窗口外":edge||!batchMode&&line.Index!=Radius?"仅排除邻帧拖影":"保留中心帧并排除拖影";
    }
    async void ReviewTrail()
    {
        if(candidates.Length==0||beforeStack==null)return;
        var ct=Renew(ref trailRead);
        var t=candidates[trailIndex];
        var file=TrailInputs[t.Index];
        int width=beforeStack.PixelWidth,height=beforeStack.PixelHeight;
        trailUpdating=true;
        TrailName.Text=$"{trailIndex+1} / {candidates.Length}   {Path.GetFileNameWithoutExtension(file.Path)}";
        UseTrail.IsChecked=selectedTrails[trailIndex];
        TrailWidth.Value=t.Radius*1080;
        trailUpdating=false;
        TrailStatus();TrailImage.Source=null;
        try
        {
            var crop=await Task.Run(async ()=>{
                var (gray,w,h)=await MeteorScan.Read(file,width,height,ct);
                int pad=width==8280&&height==5512?12:0;
                double X(float u)=>(u*width-pad)*w/(width-2*pad);
                double Y(float v)=>(v*height-pad/3)*h/(height-2*pad/3);
                double x=X(t.X1),y=Y(t.Y1),dx=X(t.X2)-x,dy=Y(t.Y2)-y;
                int side=Math.Clamp((int)(Math.Max(Math.Abs(dx)/2,Math.Abs(dy))*1.15)+42,108,Math.Min(h,w/2));
                int left=Math.Clamp((int)(x+dx*.5)-side,0,w-2*side),top=Math.Clamp((int)(y+dy*.5)-side/2,0,h-side);
                var data=new byte[side*side*8];
                for(int j=0;j<side;j++)for(int i=0;i<side*2;i++){
                    byte value=(byte)Math.Clamp((gray[(top+j)*w+left+i]-10)*2,0,255);
                    int k=4*(j*2*side+i);
                    data[k]=data[k+1]=data[k+2]=value;data[k+3]=255;
                    double u=left+i+.5-x,v=top+j+.5-y;
                    double q=Math.Clamp((u*dx+v*dy)/Math.Max(1,dx*dx+dy*dy),0,1);
                    double distance=Math.Sqrt(Math.Pow(u-q*dx,2)+Math.Pow(v-q*dy,2));
                    if(Math.Abs(distance-t.Radius*h)<.65){data[k]=94;data[k+1]=191;data[k+2]=247;}
                }
                return new Frame(data,2*side,side,width,height,"轨迹检查",0);
            },ct);
            if(!closed&&!ct.IsCancellationRequested)TrailImage.Source=crop.ToImage();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed&&!ct.IsCancellationRequested)StackMessage(ex.Message);}
    }
    void PreviousTrail(object sender,RoutedEventArgs e){trailIndex=(trailIndex+candidates.Length-1)%candidates.Length;ReviewTrail();}
    void NextTrail(object sender,RoutedEventArgs e){trailIndex=(trailIndex+1)%candidates.Length;ReviewTrail();}
    void TrailEdit(MeteorTrail[] previous)
    {
        if(!previous.SequenceEqual(ChosenTrails()))InvalidateResult();
        TrailStatus();StackControls();DrawStack();
    }
    void AcceptTrail(object sender,RoutedEventArgs e)
    {
        var previous=ChosenTrails();
        if(selectedTrails[trailIndex]==(UseTrail.IsChecked==true))return;
        RememberStack("更改流星保护");selectedTrails[trailIndex]=UseTrail.IsChecked==true;TrailEdit(previous);
    }
    void SelectTrails(bool? choice)
    {
        var previous=ChosenTrails();
        var selected=continuing.Select(moving=>choice??!moving).ToArray();
        if(selected.SequenceEqual(selectedTrails))return;
        RememberStack("批量选择保护轨迹");selectedTrails=selected;
        UseTrail.IsChecked=selectedTrails[trailIndex];TrailEdit(previous);
    }
    void AcceptAllTrails(object sender,RoutedEventArgs e)=>SelectTrails(true);
    void SelectSingles(object sender,RoutedEventArgs e)=>SelectTrails(null);
    void RejectAllTrails(object sender,RoutedEventArgs e)=>SelectTrails(false);
    void TrailResize(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(trailUpdating||StackLocked||candidates.Length==0)return;
        var previous=ChosenTrails();
        RememberStack("调整流星保护宽度",slider:"trail"+trailIndex);
        candidates[trailIndex]=candidates[trailIndex] with{Radius=(float)(e.NewValue/1080)};
        TrailEdit(previous);ReviewTrail();
    }
}
