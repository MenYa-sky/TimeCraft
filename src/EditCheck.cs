using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.UI.Xaml;

namespace TimeCraft;

public sealed partial class MainWindow
{
    async Task CheckEditPlay(string folder,StreamWriter log,Action<bool,string> check)
    {
        SetWorkspace(Workbench.Time);
        await OpenTime(folder,0);await timeStripTask;await timeSeekTask;
        check(clip?.Count==120&&clip.Scale==4,"120 stacked proxies");
        await AnalyzeTime();await timeSeekTask;
        check(keys.Light?.Enabled==true,"deflicker enabled");
        keys.Tracks[1][0]=new(.3f,.45f,.5f);
        keys.Tracks[1][119]=new(.6f,.4f,.7f);
        keys.Tracks[2][60]=new(-.25f,.3f,.4f);
        timeDirty=true;
        EditAddClick(TimeToEdit,new RoutedEventArgs());
        await editSeekTask;await editThumbTask;
        film.Seek(60);film.Change("split");film.Move(1,0);
        RefreshEdit();await editSeekTask;await editThumbTask;
        check(film.Total==120&&film.Position.Frame==60,"second half first");
        var seen=new List<(int Frame,long Ms)>();
        var watch=new Stopwatch();
        void Track(object sender,Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
            =>seen.Add((film.Position.Frame,watch.ElapsedMilliseconds));
        EditScrub.ValueChanged+=Track;
        try
        {
            watch.Start();EditPlayClick(this,new RoutedEventArgs());await editSeekTask;watch.Stop();
        }
        finally{EditScrub.ValueChanged-=Track;}
        check(!editPlaying&&film.Cursor==119&&seen.Select(p=>p.Frame).SequenceEqual(
            Enumerable.Range(1,119).Select(i=>(i+60)%120)),"all 119 playhead advances in source order across splice");
        var intervals=seen.Select((p,i)=>p.Ms-(i==0?0:seen[i-1].Ms)).Order().ToArray();
        log.WriteLine($"120 frames in {watch.ElapsedMilliseconds} ms   p95 {intervals[113]} ms   max {intervals[^1]} ms   cut {seen[59].Ms-seen[58].Ms} ms");
    }
    async Task CheckEdit(string[] args,StreamWriter log,Action<bool,string> check)
    {
        string task=args[0],originals=args[1];
        var photos=args.Skip(2).Where(Reader.Supports).ToArray();
        check(photos.Length==6,"two three-frame takes");
        SetWorkspace(Workbench.Edit);
        check(inEdit&&film.Total==0&&!EditExport.IsEnabled,"empty edit workspace");
        async Task Add(string[]? paths,float ev)
        {
            SetWorkspace(Workbench.Time);
            await OpenTime(paths==null?task:"",0,paths);await timeStripTask;
            if(paths==null)await AnalyzeTime();
            await timeSeekTask;
            check(clip?.Count==3&&keys.Light?.Enabled==true&&TimeToEdit.IsEnabled,"graded source ready "+TimeNotice.Text);
            keys.Tracks[1][0]=new(ev,.4f,.7f);
            keys.Tracks[1][2]=new(ev+.3f,.4f,.7f);
            keys.Tracks[2][1]=new(-.24f,.8f,1.4f);
            keys.Tracks[3][0]=new(.4f,.5f,.6f);
            keys.Tracks[4][2]=new(.15f,.7f,1.2f);
            timeDirty=true;
            EditAddClick(TimeToEdit,new RoutedEventArgs());
            await editSeekTask;await editThumbTask;
            check(inEdit&&editDirty&&film.Selected?.Source.Clip==clip&&editFrame!=null,"hand off "+EditNotice.Text);
            if(film.Sources.Length==1)
            {
                film.History(true);
                check(timeDirty&&!editDirty,"undoing transfer restores unsaved grade warning");
                film.History(false);
                check(!timeDirty&&editDirty,"redo transfers save responsibility");
            }
            keys.Tracks[1].Clear();
            check(film.Selected!.Source.Keys.Tracks[1].Count==2,"grade snapshot isolated");
        }
        await Add(photos[..3],.1f);
        await Add(photos[3..],-.35f);
        await Add(null,.5f);
        check(film.Total==9&&film.Cuts.Length==3&&film.Sources.Length==3,"three independent takes");
        SeekEdit(7);await editSeekTask;
        EditAction(EditSplit,new RoutedEventArgs());
        check(film.Cuts.Length==4&&film.Selected!.Start==1&&film.Cursor==7&&film.Total==9,"split at playhead");
        EditAction(EditCopy,new RoutedEventArgs());
        check(film.Total==11&&film.Cursor==9,"copy subrange");
        EditAction(EditRemove,new RoutedEventArgs());
        EditAction(EditUndo,new RoutedEventArgs());
        check(film.Total==11,"undo");
        EditAction(EditRedo,new RoutedEventArgs());
        check(film.Total==9&&film.Cuts.Length==4,"redo");
        film.History(true);film.History(true);film.History(true);
        check(film.Cuts.Length==3&&film.Total==9,"restore before split");
        film.Move(2,1);
        film.Trim(1,3);
        film.Seek(0);film.Trim(0,2);
        film.Seek(4);film.Trim(1,3);
        film.SetOptions(new(true,true));
        RefreshEdit();await editSeekTask;
        check(film.Total==6&&film.Cuts[1].Source.Clip.Scale==4&&film.Cuts[2].Source.Clip.Source?.Raw==false,"move and trim");
        var ranges=film.Cuts.Select(c=>(c.Start,c.End)).ToArray();
        SeekEdit(1);await editSeekTask;
        await ReturnToTime(film.Selected!.Source,film.Position.Frame);
        check(inTime&&frameIndex==1&&TimeUpdateEdit.IsEnabled,"source edit round trip");
        keys.Tracks[0][1]=new(.25f,.5f,.6f,.08f,.1f);
        EditAddClick(TimeUpdateEdit,new RoutedEventArgs());
        await editSeekTask;
        check(inEdit&&film.Cuts[0].Source.Keys.At(0,1).Ev==.25f&&film.Cuts.Select(c=>(c.Start,c.End)).SequenceEqual(ranges),
            "grade refresh keeps edit points");
        var stack=film.Cuts[1].Source;
        var filesBefore=Directory.GetFiles(App.Results);
        bool missing=false;
        try{await Task.Run(()=>VideoExport.ExportTimeline(film.Project,App.Results,_=>{},CancellationToken.None));}
        catch(IOException){missing=true;}
        check(missing&&Directory.GetFiles(App.Results).Length==filesBefore.Length,"missing originals stop before encoder");
        await Task.Run(()=>stack.Clip.Origin!.Bind(stack.Clip,originals,CancellationToken.None));
        film.Replace(stack,stack with{Originals=originals});
        RefreshEdit();
        string Digest(Frame frame)=>Convert.ToHexString(SHA256.HashData(frame.Bgra));
        var hashes=new List<string>();
        foreach(int i in Enumerable.Range(0,6))
        {
            SeekEdit(i);await editSeekTask;
            int k=i/2,f=k==0?i:i%2+1;
            var s=film.Cuts[k].Source;
            var direct=await Task.Run(async()=>s.Clip.Apply(await s.Clip.Read(f,1280,CancellationToken.None),s.Keys,f));
            hashes.Add(Digest(direct));
            check(film.Index==k&&film.Position.Frame==f&&editFrame!=null&&Digest(editFrame)==hashes[^1],
                $"frame {i} matches graded proxy {k} / {s.Clip.Centers[f]}");
        }
        SeekEdit(3);SeekEdit(1);SeekEdit(2);await editSeekTask;
        check(film.Cursor==2&&Digest(editFrame!)==hashes[2],"last seek wins");
        EditPlayClick(this,new RoutedEventArgs());await editSeekTask;
        check(film.Cursor==5&&!editPlaying&&Digest(editFrame!)==hashes[5],"play through splice");
        check(await SaveEdit(App.Results)&&!editDirty,"save "+EditNotice.Text);
        string project=Directory.GetFiles(App.Results,"*.tcedit").Except(filesBefore).Single();
        log.WriteLine(project);
        var old=film.Project;
        film.Reset();RefreshEdit();await OpenEditProject(project);await editSeekTask;await editThumbTask;
        check(!editDirty&&film.Total==6&&film.Project.Options==old.Options&&film.Cuts[1].Source.Originals==originals,
            "load recipe and bindings "+EditNotice.Text);
        for(int i=0;i<6;i++)
        {
            SeekEdit(i);await editSeekTask;
            check(Digest(editFrame!)==hashes[i],"reloaded proxy "+i);
        }
        SeekEdit(2);await editSeekTask;await editThumbTask;
        await Snapshot("edit.png");
        if(!args.Contains("--export"))return;
        var before=Directory.GetFiles(App.Results);
        var sw=Stopwatch.StartNew();
        var movie=await ExportEdit(App.Results);
        check(movie!=null&&Directory.GetFiles(App.Results).Except(before).SequenceEqual(new[]{movie}),
            "one movie from original sources "+EditNotice.Text);
        log.WriteLine($"render {sw.ElapsedMilliseconds} ms");
        await InspectVideo(movie!,film.Total,film.Project.Options,log,check);
    }
}
