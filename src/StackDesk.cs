using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record CenterKey(StackInput Raw,RawStyle? Style,int Scale,StackInput Anchor,int Offset);
    CenterKey? checkCenter;
    WriteableBitmap? matchedCenter,matchedSmall;
    CancellationTokenSource compareRead=new();
    readonly SemaphoreSlim compareGate=new(1);
    Task stackCompareTask=Task.CompletedTask;
    bool CurrentBatchOutput=>!batchMode||batchResult==null||batchLoaded==(int)BatchCursor.Value;
    bool StackPairReady=>stackMode==StackViewMode.Compare&&afterStack!=null&&matchedCenter!=null&&CurrentBatchOutput;

    void InitializeStackDesk()
    {
        RegisterAction(new("stack.compare","查看同一中心帧堆栈前后","堆栈","\uE8A1","C",()=>StackLayer(StackCompare,new()),
            ()=>stacking&&StackCompare.IsEnabled),VirtualKey.C,VirtualKeyModifiers.None);
        RegisterAction(new("stack.boundary","检查分界处细节","堆栈","\uE71E","R",()=>InspectStack(RidgeSpot,new()),
            ()=>stacking&&RidgeSpot.IsEnabled),VirtualKey.R,VirtualKeyModifiers.None);
    }

    void StackDeskControls()
    {
        ShortStack.IsEnabled=MixedStack.IsEnabled=LongStack.IsEnabled=!StackLocked;
        int n=Math.Clamp((int)BatchCursor.Value,1,Math.Max(1,BatchCount))-1;
        int count=batchMode&&batchResult!=null&&n<batchResult.SkyRadii.Length?batchResult.ActualGround(n,LandN):singleKept;
        if(count>0&&count<2*LandN+1)GroundTotal.Text=$"计划 {2*LandN+1} · 实际 {count} 张";
        Highlight(ShortStack,SkyN==2&&LandN==2);
        Highlight(MixedStack,SkyN==5&&LandN==2);
        Highlight(LongStack,SkyN==5&&LandN==5);
        StackToPhoto.Visibility=!batchMode&&stackRgb!=null?Visibility.Visible:Visibility.Collapsed;
        StackToPhoto.IsEnabled=ExportStack.IsEnabled&&!photoSaving&&stillPhotoLoads==0&&!projectCommand;
        SkySpot.IsEnabled=RidgeSpot.IsEnabled=LandSpot.IsEnabled=beforeStack!=null&&skyLine.Length>0;
        ToolTipService.SetToolTip(StackCompare,WithHint("stack.compare",batchMode?"左侧按滑动窗口中心重新显影，右侧为相应堆栈结果":"同一中心帧的显影和堆栈成片"));
    }
    void SetStackPreset(object sender,RoutedEventArgs args)
    {
        if(StackLocked||restoringStack||!ready)return;
        int sky=ReferenceEquals(sender,ShortStack)?2:5,land=ReferenceEquals(sender,LongStack)?5:2;
        if(SkyN==sky&&LandN==land)return;
        RememberStack("天地堆栈张数");
        restoringStack=true;
        try{SkyRadius.Value=sky;GroundRadius.Value=land;}
        finally{restoringStack=false;}
        InvalidateResult();
        if(!batchMode&&centerInput!=null)inputTask=RefreshInputs();
        else RefreshTracks();
        StackControls();DrawStack();
    }

    void InspectStack(object sender,RoutedEventArgs args)
    {
        if(beforeStack==null||skyLine.Length==0||!stacking)return;
        int x=skyLine.Length/2;
        double y=Math.Clamp((double)skyLine[x]/beforeStack.PixelHeight,0,1);
        if(ReferenceEquals(sender,SkySpot))y*=.5;
        else if(ReferenceEquals(sender,LandSpot))y=(1+y)*.5;
        stackZoom=1;stackX=0;stackY=(.5-y)*StackDisplayHeight/StackDpi;
        stackSplit=.5;
        DrawStack();BatchDetail();
    }

    void ReleaseCompare()
    {
        if(checkCenter!=null)compareRead.Cancel();
        checkCenter=null;matchedCenter=matchedSmall=null;
        StackReadNote.Visibility=Visibility.Collapsed;
    }
    void PrepareCompare()
    {
        bool waiting=!CurrentBatchOutput&&stackMode is StackViewMode.Compare or StackViewMode.After;
        if(waiting||stackMode!=StackViewMode.Compare||afterStack==null||beforeStack==null||centerInput==null||
           batchMode&&(batchResult==null||batchLoaded<1||batchLoaded>BatchCount))
        {
            ReleaseCompare();
            if(waiting){StackReadNote.Text=$"读取第 {(int)BatchCursor.Value} 帧…";StackReadNote.Visibility=Visibility.Visible;}
            return;
        }
        var raw=batchMode?batchInputs[batchLoaded-1+Radius]:centerInput;
        var key=new CenterKey(raw,stackColor,batchMode?BatchScale:1,
            batchMode?batchInputs[Radius]:raw,batchMode?batchLoaded-1:0);
        if(checkCenter==key)return;
        ReleaseCompare();
        checkCenter=key;
        string name=Path.GetFileName(raw.Path);
        StackBeforeTag.Text="单帧  ·  "+name;
        StackAfterTag.Text=batchMode?$"堆栈  ·  第 {batchLoaded} 帧"+(BatchScale==4?"  ·  1/4":""):"堆栈成片";
        if(!batchMode&&key.Raw==centerInput&&key.Style==null)
        {
            matchedCenter=beforeStack;matchedSmall=smallBefore;
            stackCompareTask=Task.CompletedTask;
            return;
        }
        StackReadNote.Text="匹配中心帧  ·  "+name;
        StackReadNote.Visibility=Visibility.Visible;
        stackCompareTask=LoadComparison(key,StackCpu.IsChecked==true,Renew(ref compareRead));
    }

    async Task LoadComparison(CenterKey key,bool cpu,CancellationToken token)
    {
        try
        {
            await Task.Delay(150,token);
            await compareGate.WaitAsync(token);
            StackedFrame result;
            try
            {
                result=await Task.Run(async()=>
                {
                    void Validate()
                    {
                        if(StackInput.Read(key.Raw.Path)!=key.Raw||StackInput.Read(key.Anchor.Path)!=key.Anchor)
                            throw new IOException("原片已改变，不能与本次成片对比");
                    }
                    Validate();
                    await using var worker=new Develop(key.Anchor.Path,key.Style);
                    var decoded=await worker.StackAsync(null,cpu,_=>{},token,key.Offset,key.Scale);
                    Validate();
                    return decoded;
                },token);
            }
            finally{compareGate.Release();}
            if(closed||token.IsCancellationRequested||checkCenter!=key)return;
            if(beforeStack==null||(beforeStack.PixelWidth+key.Scale-1)/key.Scale!=result.Frame.Width||
                (beforeStack.PixelHeight+key.Scale-1)/key.Scale!=result.Frame.Height||
                afterStack==null||afterStack.PixelWidth!=result.Frame.Width||afterStack.PixelHeight!=result.Frame.Height)
                throw new IOException("中心帧尺寸与本次堆栈不一致");
            matchedCenter=result.Frame.ToImage();matchedSmall=result.Small?.ToImage();
            StackReadNote.Visibility=Visibility.Collapsed;
            DrawStack();
        }
        catch(Exception ex)
        {
            if(closed||token.IsCancellationRequested||checkCenter!=key)return;
            ReleaseCompare();stackMode=StackViewMode.After;
            StackMessage("单帧对比未载入  ·  "+ex.Message);StackControls();DrawStack();
        }
    }

    async Task<string> PublishStack(string directory)
    {
        if(batchMode||stackRgb==null||afterStack==null||centerInput==null)throw new IOException("堆栈成片尚未生成");
        StackTiff.CheckDirectory(centerInput.Path,directory);
        string name=$"{Path.GetFileNameWithoutExtension(centerInput.Path)}_Stack_{SkyN*2+1}-{LandN*2+1}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.tif";
        string target=Path.Combine(directory,name);
        var (w,h,data)=(afterStack.PixelWidth,afterStack.PixelHeight,stackRgb);
        StackState.Text="正在写入 16 位 TIFF…";
        await Task.Run(()=>StackTiff.Save(target,w,h,data));
        if(!closed){StackState.Text="导出完成";StackMessage($"已保存  {target}");}
        return target;
    }

    bool handingStack;
    async Task DeliverPhoto(string target)
    {
        var generation=photoGeneration;
        var result=stackRgb;
        bool Ready()=>!closed&&!jobsClosing&&!closePrompt&&stacking&&!photoSaving&&!projectCommand&&
            stillPhotoLoads==0&&photoGeneration==generation&&result==stackRgb;
        if(!Ready())return;
        target=Path.GetFullPath(target);
        // A readable TIFF header alone cannot guarantee that the processing
        // engine can decode the image. Prepare both before changing sessions.
        using var file=File.OpenRead(target);
        var stamp=StackInput.Read(target);
        var worker=new Develop(target);
        var previous=StackState.Text;
        StackState.Text="正在检查成片…";
        try
        {
            var prepared=await Task.Run(async()=>
            {
                var preview=Reader.Preview(target,2560,default);
                var render=await worker.RunAsync(default,2560,true,default).ConfigureAwait(false);
                return new PhotoPrefetch(stamp,preview,worker,render);
            });
            if(!Ready())return;
            if(source!=null&&(CurrentRecipe!=default||HasPhotoEdits||referencePath!=null))
            {
                var dialog=new ContentDialog{XamlRoot=Root.XamlRoot,Title="打开刚保存的堆栈照片？",
                    Content=$"新成片已经保存。将先把 {Path.GetFileName(source)} 的调整和参考图保存到工程历史，再打开成片。",
                    PrimaryButtonText="保存工程并打开",CloseButtonText="保留当前照片",DefaultButton=ContentDialogButton.Close};
                if(await dialog.ShowAsync()!=ContentDialogResult.Primary||!Ready())return;
                handingStack=true;
                try{await SaveProject("打开堆栈成片前保存",true);}
                finally{handingStack=false;}
                if(!Ready())return;
            }
            if(StackInput.Read(target)!=stamp)throw new IOException("成片已改变，请重新打开");
            SetWorkspace(Workbench.Photo);
            await OpenAsync(target,strip:[target],prepared:prepared);
            await photoGradeTask;
            if(!closed&&source==target&&(original==null||developed==null))
            {
                SetWorkspace(Workbench.Stack);
                throw new IOException("未能载入显影预览");
            }
        }
        finally
        {
            if(!closed)StackState.Text=previous;
            if(engine!=worker)await worker.DisposeAsync();
        }
    }
}
