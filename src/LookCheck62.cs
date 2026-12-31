using System.Text.Json;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckLooks62(string[] args,StreamWriter log,Action<bool,string> check)
    {
        var ct=CancellationToken.None;
        var flags=LookParts.Sky|LookParts.Color|LookParts.Curves|LookParts.Detail;
        var neutral=LookTransfer.Blank();
        var source=neutral.Copy() with{Version=9,Basic=new Recipe(.33,0,10,new RawStyle("auto",Balance:"auto",Highlights:true))};
        var sky=source.Items[1];
        float[] tones=new float[22];tones[1]=.23f;tones[17]=-.04f;tones[20]=.55f;
        sky=sky with{Stellar=true,Tones=tones,Point=sky.Point with{Ev=.36f,Warmth=.09f,Saturation=.2f}};
        sky.Point.Curves[2]=.6f;sky.Point.Hsl[2]=-.3f;
        source.Items[1]=sky;
        source=source with{Items=[..source.Items,new(1,2,GradePoint.Neutral with{Ev=.4f},Name:"银河")]};
        var selected=LookTransfer.Merge(neutral,source,flags);
        check(selected.Basic==default&&selected.Items.Length==3&&selected.Items[1].Stellar&&
            selected.Items[1].Tones![1]==0&&selected.Items[1].Tones![17]==-.04f&&
            selected.Items[1].Point.Ev==0&&selected.Items[1].Point.Hsl[2]==-.3f&&selected.Items[1].Point.Curves[2]==.6f,
            "选择性粘贴 · 天空的颜色、曲线、细节彼此独立");
        var full=LookTransfer.Merge(neutral,source,LookParts.All);
        full.Items[1].Point.Hsl[2]=.02f;full.Items[1].Tones![20]=0;
        check(full.Items[3].Name=="银河"&&full.Basic==source.Basic&&sky.Point.Hsl[2]==-.3f&&sky.Tones![20]==.55f,"完整局部组和数组深复制");
        string group="测试"+Guid.NewGuid().ToString("N")[..8];
        var created=LookPreset.New("微光",group,source,flags).Save();
        check(RejectProfile(()=>LookPreset.New("微光",group,source,flags).Save())&&
            RejectProfile(()=>LookPreset.New(" ",group,source,flags))&&RejectProfile(()=>LookTransfer.Validate(LookParts.Sky)),
            "同组同名、空白名称与无参数方案拒绝");
        var updated=(created with{Favorite=true,Revision=2,Folder=group+"2",Name="夜空"}).Save();
        check(RejectProfile(()=>(created with{Revision=2}).Save()),"旧版本不能覆盖其他窗口改动");
        _=(updated with{Revision=3,Archived=true}).Save();
        var stored=LookPreset.ReadAll(out int bad).Single(x=>x.Id==created.Id);
        check(stored.Archived&&stored.Favorite&&stored.Name=="夜空"&&stored.Parts==flags&&stored.Recipe.Items.Length==3,
            "分组、收藏、重命名和归档不丢参数");
        _=(stored with{Revision=4,Archived=false}).Save();
        var edit=new LookPanel(flags,false,true,LookParts.Grading);
        check(edit.Selection==flags&&!edit.Selection.Has(LookParts.Local|LookParts.Raw),"延时参数面板只提供兼容图层");
        var mask=GradeTrack.Create(1,2,0,GradePoint.Neutral with{Ev=.42f},0);
        var baseSky=new GradeTrack(Guid.NewGuid(),1,0,new()).SetTone(20,0,.22f).SetTone(20,8,.6f);
        var movie=TimeKeys.Create("look").WithGrades([baseSky,mask]);
        var graded=LookTransfer.Stamp(movie,3,source,flags);
        var track=graded.Grades![0];
        check(track.Frames(20).SequenceEqual(new[]{0,3,8})&&track.ToneAt(20,3,true)==.55f&&
            track.Stellar&&ReferenceEquals(graded.Grades[1],mask)&&track.At(3,true).Ev==0&&track.At(3,true).Curves[2]==.6f&&
            baseSky.Frames(20).Count==2&&LookTransfer.FromTime(graded,3).Items[1].Stellar&&
            ReferenceEquals(graded,LookTransfer.Stamp(graded,3,source,flags)),"延时写入当前帧，保留局部轨和前后键，无变化不写历史");

        SetWorkspace(Workbench.Library);
        string[] raw=Enumerable.Range(9812,4).Select(i=>Path.Combine(args[1],$"DSC_{i}.NEF")).ToArray();
        await ImportLibrary(raw);SelectAssetRange(1,3);await viewerTask;
        var selectedFiles=PickedAssets().Select(p=>p.FileName).ToArray();
        check(selectedFiles.Length==3&&CaptureLibrary()!.Looks==null,"实拍素材选区未绑定配方");
        var oldData=libraryEntries;
        await SyncLibraryLooks(selectedFiles,source,LookParts.Typical);
        check(libraryEntries.Count(a=>a.Look!=null)==3&&CaptureLibrary()!.Looks is [{Indices.Length:3}]&&
            oldData.All(t=>t.Look==null),"一次非破坏性同步三张，工程仅保留一份配方");
        check(ReplayEdit(false)&&libraryEntries.All(t=>t.Look==null)&&ReplayEdit(true)&&
            libraryEntries.Count(a=>a.Look!=null)==3,"素材库同步和批量撤回各一步");
        var before=libraryEntries;
        var stale=before.Select(a=>a.FileName==selectedFiles[1]?a with{Size=a.Size+1}:a).ToArray();
        check(RejectProfile(()=>MergeLooks(stale,selectedFiles,source,flags,ct))&&
            ReferenceEquals(before,libraryEntries),"文件属性变化时不提交部分批次");
        var mixed=await Task.Run(()=>Library.Read([raw[0],args[2]],[],false,ct));
        check(RejectProfile(()=>MergeLooks(mixed.Added,[raw[0],args[2]],source,LookParts.Raw,ct))&&mixed.Added.All(a=>a.Look==null),
            "RAW 专属选项不能误写进 TIFF");
        await SaveProject("同步三张",true,App.Results);
        var bytes=vault!.Latest().Data;
        var data=DecodeProject(bytes);
        var reopened=await PrepareProject(data,new ProjectLinks());
        check(data.Version==4&&reopened.Scene.LibraryData!.Items.Count(t=>t.Look!=null)==3&&
            reopened.Scene.LibraryData.Looks!.Length==1,"写盘重开后素材库配方完整");
        var badGroup=data.LibraryData!.Looks![0] with{Indices=[0,0]};
        bool rejected=false;
        try{await PrepareProject(data with{LibraryData=data.LibraryData with{Looks=[badGroup]}},new());}
        catch(InvalidDataException){rejected=true;}
        check(rejected,"工程拒绝重复指向的配方");
        SelectAssetRange(1,4);
        await Snapshot("synced62.png");
        SetWorkspace(Workbench.Photo);
        await OpenLibraryPhoto62(selectedFiles[0],raw);await photoGradeTask;
        check(!changed&&!photoGradeDirty&&CurrentRecipe.Exposure==.33&&CapturePhoto().Items[1].Stellar&&
              CapturePhoto().Items[1].Point.Curves[2]==.6f,"从素材库进入单张工作台自动套用");
        await OpenLibraryPhoto62(raw.Except(selectedFiles,Library.Paths).Single(),raw);await photoGradeTask;
        check(!HasPhotoEdits&&CurrentRecipe==default,"切到未同步照片不串用调色");
        log.WriteLine("工程 "+vault.Folder);
    }
}
