using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Diagnostics;

namespace TimeCraft;

// Keys belong to immutable source revisions, not timeline offsets. A new
// grade has its own cache entries; reordering and trimming reuse old frames.
internal sealed class EditProxy
{
    readonly SemaphoreSlim workers=new(Math.Clamp(Environment.ProcessorCount/2,1,4));
    readonly SemaphoreSlim sourceRead=new(1);
    readonly Dictionary<(EditSource,int),Frame> frames=[];
    readonly Queue<(EditSource,int)> order=new();
    internal long ResidentBytes {get{lock(frames)return frames.Values.Sum(f=>f.Bgra.LongLength);}}
    internal void Clear(){lock(frames){frames.Clear();order.Clear();}}
    public async Task<Frame> Read(EditSource source,int frame,CancellationToken ct)
    {
        var key=(source,frame);
        await workers.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            lock(frames)if(frames.TryGetValue(key,out var existing))return existing;
            Frame raw;
            // JPEG stack proxies are independent. Keep cache misses on the
            // RAW/TIFF path serialized so several large rebuilds never overlap.
            var clip=source.Clip;
            if(clip.Source==null&&clip.Scale==4)
                raw=await clip.Read(frame,1280,ct).ConfigureAwait(false);
            else
            {
                await sourceRead.WaitAsync(ct).ConfigureAwait(false);
                try{raw=await clip.Read(frame,1280,ct).ConfigureAwait(false);}
                finally{sourceRead.Release();}
            }
            ct.ThrowIfCancellationRequested();
            var result=clip.Output(raw,source.Keys,frame,ct);
            ct.ThrowIfCancellationRequested();
            lock(frames)
            {
                if(frames.TryGetValue(key,out var ready))return ready;
                if(order.Count>=20)frames.Remove(order.Dequeue());
                frames.Add(key,result);order.Enqueue(key);
            }
            return result;
        }
        finally{workers.Release();}
    }

    public static Frame Small(Frame frame)
    {
        int w=160,h=Math.Max(1,(int)Math.Round(160.0*frame.Height/frame.Width));
        if(h>160){w=Math.Max(1,(int)Math.Round(160.0*frame.Width/frame.Height));h=160;}
        var bgra=new byte[w*h*4];
        var src=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,int>(frame.Bgra);
        var dst=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,int>(bgra);
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
            dst[y*w+x]=src[(int)((y+.5)*frame.Height/h)*frame.Width+(int)((x+.5)*frame.Width/w)];
        return frame with{Width=w,Height=h,Bgra=bgra};
    }
}

internal static class EditComposition
{
    // Use constant preview headroom across the whole film. A changing scale
    // would flatten fades when several tracks play together.
    public static MusicTrack[] Monitor(MusicTrack[] music,int total)
    {
        var tracks=music.Where(t=>!t.Muted&&t.Start<total).ToArray();
        var edges=tracks.SelectMany(t=>t.Keys.Select(k=>t.Start+k.Frame)
            .Append(t.Start).Append(t.Start+t.Length-1)).Where(i=>i<total).Append(total-1);
        double peak=edges.Max(i=>tracks.Sum(t=>i>=t.Start&&i-t.Start<t.Length?SoundMix.Level(t,i-t.Start):0));
        if(peak<=1)return tracks;
        return tracks.Select(t=>t with{Gain=t.Gain/peak,Keys=t.Keys.Select(k=>k with{Gain=k.Gain/peak}).ToArray()}).ToArray();
    }
    public static double Progress(EditCut cut,int local)=>Math.Clamp((local+1d)/(cut.Overlap+1),0,1);
    public static async Task<Frame> Read(EditProxy cache,EditProject project,int index,int local,int position,CancellationToken ct,int total=-1)
    {
        var cut=project.Cuts[index];
        async Task<Frame> ReadShot(EditCut item,int at)
        {
            var raw=await cache.Read(item.Source,item.SourceAt(at),ct).ConfigureAwait(false);
            if(item.Motion is not {} motion)return raw;
            return await Task.Run(()=>motion.Apply(raw,at,item.Count,ct),ct).ConfigureAwait(false);
        }
        var current=await ReadShot(cut,local).ConfigureAwait(false);
        Frame? previous=null;
        double opacity=cut.OpacityAt(local),priorOpacity=1;
        if(local<cut.Overlap)
        {
            var left=project.Cuts[index-1];
            int at=left.Count-cut.Overlap+local;
            priorOpacity=left.OpacityAt(at);
            previous=await ReadShot(left,at).ConfigureAwait(false);
        }
        var titles=project.Captions;
        int lo=0,hi=titles.Length;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(titles[mid].End<=position)lo=mid+1;else hi=mid;
        }
        var caption=lo<titles.Length&&titles[lo].Start<=position?titles[lo]:null;
        ct.ThrowIfCancellationRequested();
        var card=project.HasCards?project.CardAt(position,total<0?EditTimeline.BuildOffsets(project.Cuts)[^1]:total):null;
        if(previous==null&&caption==null&&card==null&&cut.Fade==null&&project.Overlays.Length==0)return current;
        var result=EditPixels.Preview(current,previous,cut.Blend,Progress(cut,local),null,project.Options.Fill,opacity,priorOpacity,ct,video:true);
        foreach(var layer in project.At(position))
        {
            var place=layer.Location(position);
            if(place.Opacity==0)continue;
            var top=await ReadShot(layer.Shot,position-layer.Start).ConfigureAwait(false);
            var fitted=EditPixels.Preview(top,null,BlendKind.Cut,1,null,project.Options.Fill,ct:ct,video:true);
            VideoMixer.Preview(result.Bgra,fitted.Bgra,place,ct);
        }
        if(card is {} title)
        {
            VideoMixer.FadePreview(result.Bgra,title.Light(position),ct);
            EditPixels.PreviewTitle(result,title.Title,position);
        }
        if(caption!=null)EditPixels.PreviewTitle(result,caption,position);
        FilmTransfer.ToScreen(result.Bgra,ct);
        ct.ThrowIfCancellationRequested();
        return result;
    }
}

// Limit audio drift when a frame stalls. The media player
// seeks on resume. A new origin prevents a burst of catch-up frames.
internal sealed class EditPlaybackClock
{
    static readonly TimeSpan Slack=TimeSpan.FromMilliseconds(45);
    readonly Stopwatch watch=new();
    int origin;
    internal async Task<T> Next<T>(Task<T> frame,int position,Action pause,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var due=TimeSpan.FromSeconds((position-origin)/30.0);
        void Stall()
        {
            ct.ThrowIfCancellationRequested();
            if(watch.IsRunning){watch.Reset();pause();}
        }
        if(watch.IsRunning&&!frame.IsCompleted)
        {
            var wait=due+Slack-watch.Elapsed;
            if(wait<=TimeSpan.Zero||await Task.WhenAny(frame,Task.Delay(wait,ct))!=frame)Stall();
        }
        var image=await frame.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if(watch.IsRunning)
        {
            var left=due-watch.Elapsed;
            if(left>TimeSpan.Zero)await Task.Delay(left,ct);
            if(watch.Elapsed>due+Slack)Stall();
        }
        if(!watch.IsRunning){origin=position;watch.Start();}
        return image;
    }
}

public sealed partial class MainWindow
{
    EditProxy editProxy=new();
    Frame? editFrame;
    SoundMix? previewAudio;
    void StopEditPlayback()
    {
        previewAudio?.Dispose();previewAudio=null;
        editRead.Cancel();editPlaying=false;
        EditPlayIcon.Glyph="\uE768";
    }
    void EditStep(object sender,RoutedEventArgs e)
    {
        SeekEdit(((Button)sender).Tag switch{"first"=>0,"last"=>film.Total-1,"prev"=>film.Cursor-1,_=>film.Cursor+1});
    }
    void EditSeek(object sender,RangeBaseValueChangedEventArgs e)
    {
        if(ready&&!editUpdating)SeekEdit((int)e.NewValue);
    }
    void SeekEdit(int position)
    {
        if(!inEdit||editBusy||film.Total==0)return;
        StopEditPlayback();
        EditMessage();
        int old=film.Index;
        film.Seek(position);SyncEdit(old!=film.Index);
        editSeekTask=PreviewEdit(false);
    }
    void EditPlayClick(object sender,RoutedEventArgs e)
    {
        if(editPlaying){StopEditPlayback();return;}
        if(!editBusy&&film.Total>0)editSeekTask=PreviewEdit(true);
    }
    async Task PreviewEdit(bool play)
    {
        var ct=Renew(ref editRead);
        var source=film.Project;
        var cache=editProxy;
        int start=play&&film.Cursor==film.Total-1?0:film.Cursor;
        int end=play?film.Total:start+1;
        var offsets=film.Offsets;
        int index=film.Locate(start).Index;
        if(play){editPlaying=true;EditPlayIcon.Glyph="\uE769";EditMessage();}
        else EditImage.Opacity=.65;
        // Prepare a small window across cuts in parallel. Always present in
        // timeline order, even when a later frame is already cached.
        using var work=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token=work.Token;
        var queue=new Queue<Task<Frame>>();
        int next=start;
        try
        {
            if(play&&!verifying&&source.Music.Length>0)
            {
                previewAudio=new SoundMix{Error=message=>DispatcherQueue.TryEnqueue(()=>{
                    if(!closed&&!ct.IsCancellationRequested)EditMessage(message);
                })};
                previewAudio.Prepare(EditComposition.Monitor(source.Music,film.Total),start);
            }
            var clock=new EditPlaybackClock();
            void PauseAudio()=>previewAudio?.Pause();
            for(int position=start;position<end;position++)
            {
                token.ThrowIfCancellationRequested();
                while(next<end&&queue.Count<10)
                {
                    if(next>=offsets[index+1])index++;
                    int part=index,frame=next,local=next-offsets[index];
                    queue.Enqueue(Task.Run(()=>EditComposition.Read(cache,source,part,local,frame,token,offsets[^1]),token));
                    next++;
                }
                // Allow one short preroll for playback. Single-frame scrubbing
                // never waits for neighbouring frames or a slow proxy rebuild.
                if(position==start&&queue.Count>4)
                {
                    var delayLimit=Task.Delay(150,ct);
                    foreach(var pending in queue.Take(5))
                        if(!pending.IsCompleted&&await Task.WhenAny(pending,delayLimit)==delayLimit)break;
                }
                var image=await clock.Next(queue.Peek(),position,PauseAudio,ct);
                _=queue.Dequeue(); // The head just completed via clock.Next.
                ct.ThrowIfCancellationRequested();
                if(closed||!inEdit||source!=film.Project)return;
                int old=film.Index;
                previewAudio?.Sync(position);
                film.Seek(position);editFrame=image;
                EditImage.Source=image.ToImage();EditImage.Opacity=1;
                SyncEdit(old!=film.Index);
            }
            if(play&&previewAudio!=null)await Task.Delay(33,ct);
        }
        catch(Exception ex)
        {
            if(!ct.IsCancellationRequested&&!closed)
            {
                EditImage.Source=null;editFrame=null;
                EditMessage("代理预览中断   ·   "+ex.Message);
            }
        }
        finally
        {
            work.Cancel();
            if(!ct.IsCancellationRequested&&!closed)StopEditPlayback();
            // Observe any discarded lookahead failures after seek or stop.
            Task pending=Task.WhenAll(queue);
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
