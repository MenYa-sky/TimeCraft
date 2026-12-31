using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeCraft;

// Share a single immutable preset snapshot across all photos given the
// same settings. Persist the indices inside this LibraryState, never OS paths.
internal sealed record LibraryLook(int[] Indices,PhotoRecipe Recipe);

internal sealed partial record LibraryState
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LibraryLook[]? Looks {get;init;}

    internal static LibraryState Capture(Asset[] items,int focus)
    {
        var references=new Dictionary<PhotoRecipe,List<int>>(ReferenceEqualityComparer.Instance);
        for(int i=0;i<items.Length;i++)
        {
            if(items[i].Look is not {} value)continue;
            if(!references.TryGetValue(value,out var positions))references[value]=positions=[];
            positions.Add(i);
        }
        return new(items,focus){Looks=references.Count==0?null:references.Select(p=>new LibraryLook(p.Value.ToArray(),p.Key)).ToArray()};
    }
    void BindLooks(Asset[] mapped)
    {
        if(Looks==null)return;
        if(Looks.Length==0||Looks.Length>mapped.Length)throw new InvalidDataException("素材配方数量异常");
        var used=new HashSet<int>();
        foreach(var group in Looks)
        {
            if(group?.Recipe==null||group.Recipe.Boundary!=null||group.Indices is not {Length:>0}||
                group.Indices.Length>mapped.Length)throw new InvalidDataException("素材配方引用不完整");
            var value=group.Recipe.Validate().Copy();
            using var hold=value.Basic.Color?.Hold();
            foreach(int i in group.Indices)
            {
                if(i<0||i>=mapped.Length||!used.Add(i)||!Reader.Supports(mapped[i].FileName)||
                    !Reader.IsRaw(mapped[i].FileName)&&value.Basic.Color?.NeedsRaw==true)
                    throw new InvalidDataException("素材配方引用重复或类型不匹配");
                mapped[i]=mapped[i] with{Look=value};
            }
        }
    }
}

public sealed partial class MainWindow
{
    static Asset[] MergeLooks(Asset[] items,string[] paths,PhotoRecipe? recipe,LookParts flags,CancellationToken ct)
    {
        var selected=new HashSet<string>(paths,Library.Paths);
        if(selected.Count==0||selected.Count!=paths.Length)throw new InvalidDataException("请先选择不同的照片");
        var next=items.ToArray();
        var original=LookTransfer.Blank();
        var seen=new Dictionary<PhotoRecipe,PhotoRecipe?>(ReferenceEqualityComparer.Instance);
        int changed=0;
        long size=0;
        for(int i=0;i<next.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry=next[i];
            if(!selected.Remove(entry.FileName))continue;
            if(!Reader.Supports(entry.FileName))throw new InvalidDataException("批量调色仅支持 NEF 和 TIFF，请检查选区");
            var actual=StackInput.Read(entry.FileName);
            if(actual.Size!=entry.Size||actual.Modified!=entry.Modified)throw new IOException("素材已变化，请检查 "+entry.Name);
            PhotoRecipe? updated=null;
            if(recipe!=null)
            {
                var prior=entry.Look??original;
                if(!seen.TryGetValue(prior,out updated))
                {
                    updated=LookTransfer.Merge(prior,recipe,flags);
                    using var color=updated.Basic.Color?.Hold();
                    var bytes=JsonSerializer.SerializeToUtf8Bytes(updated);
                    size+=bytes.Length;
                    if(size>64_000_000)throw new InvalidDataException("本次包含过多不同的局部蒙版组合，请按分组同步");
                    if(bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(prior)))updated=entry.Look;
                    seen.Add(prior,updated);
                }
                ValidateInput58(updated?.Basic.Color,entry.FileName);
            }
            if(!ReferenceEquals(updated,entry.Look))
            {
                next[i]=entry with{Look=updated};
                changed++;
            }
        }
        if(selected.Count!=0)throw new InvalidDataException("选择中有照片不在本工程");
        return changed>0?next:items;
    }

    async Task SyncLibraryLooks(string[] paths,PhotoRecipe? value,LookParts parts)
    {
        if(!inLibrary||projectCommand||librarySending||libraryScan!=null||closed||closePrompt)return;
        var before=libraryEntries;
        librarySending=true;LibrarySend.IsHitTestVisible=false;
        var selection=PickedAssets().Select(t=>t.FileName).ToArray();
        LibraryMessage("正在核对素材与配方…");
        try
        {
            var next=await Task.Run(()=>MergeLooks(before,paths,value,parts,CancellationToken.None));
            if(closed||!inLibrary||closePrompt||projectCommand||!ReferenceEquals(before,libraryEntries)||
                !PickedAssets().Select(t=>t.FileName).SequenceEqual(selection,Library.Paths))
                throw new IOException("素材库或选区已变化，未写入批次");
            if(ReferenceEquals(before,next)){LibraryMessage("所选照片的配方未改变");return;}
            int count=before.Zip(next).Count(p=>!ReferenceEquals(p.First,p.Second));
            string action=value==null?"清除素材配方":"同步调色";
            RememberLibrary(action+" · "+count+" 张");
            libraryEntries=next;
            RebuildLibrary(selection);
            LibraryMessage($"已{action} {count:N0} 张 · 可一次撤销。重新发送到照片处理时生效，未改动原片。");
        }
        finally
        {
            librarySending=false;
            if(!closed&&inLibrary)UpdateSelection();
        }
    }

    async Task OpenLibraryPhoto62(string path,string[]? strip)
    {
        var entry=strip==null?null:libraryEntries.FirstOrDefault(a=>Library.Paths.Equals(a.FileName,path));
        if(entry?.Look is not {} recipe){await OpenAsync(path,strip:strip);return;}
        try
        {
            var file=new FileInfo(path);
            if(!file.Exists||file.Length!=entry.Size||file.LastWriteTimeUtc.Ticks!=entry.Modified)
                throw new IOException("素材已变化，请先在素材库核对");
            using var guard=recipe.Basic.Color?.Hold();
            await OpenAsync(path,recipe.Basic,strip:strip);
            if(closed||source!=path||!ReferenceEquals(strip,libraryStrip)||photoGradeSource==null||changed||
                CurrentRecipe!=recipe.Basic)return;
            var ct=load.Token;
            await photoGradeTask;
            ct.ThrowIfCancellationRequested();
            if(!HasPhotoEdits&&CurrentRecipe==recipe.Basic)await ApplyPhoto(recipe,remember:false);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed)Warn(ex.Message);if(verifying)throw;}
    }
}
