using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeCraft;

[Flags] internal enum LookParts
{
    Raw=1,Exposure=2,Global=4,Sky=8,Ground=16,Tone=32,Color=64,Curves=128,Detail=256,Local=512,Crop=1024,
    Layers=Global|Sky|Ground,Adjustments=Tone|Color|Curves|Detail,Grading=Layers|Adjustments,
    Typical=Exposure|Grading,All=Raw|Typical|Local|Crop
}

internal static class LookTransfer
{
    internal static bool Has(this LookParts parts,LookParts flag)=>(parts&flag)!=0;
    internal static bool Layer(this LookParts parts,int layer)=>parts.Has(layer switch{
        0=>LookParts.Global,1=>LookParts.Sky,2=>LookParts.Ground,_=>throw new ArgumentOutOfRangeException(nameof(layer))});
    internal static bool Tone(this LookParts parts,int channel)=>parts.Has(channel switch{
        <7=>LookParts.Tone,<18=>LookParts.Color,_=>LookParts.Detail});
    internal static void Validate(LookParts flags)
    {
        if((flags&~LookParts.All)!=0||!flags.Has(LookParts.Exposure|LookParts.Raw|LookParts.Local|LookParts.Crop)&&
            !(flags.Has(LookParts.Adjustments)&&flags.Has(LookParts.Layers)))
            throw new InvalidDataException("请勾选要应用的参数和相应图层");
    }

    internal static PhotoRecipe Blank()=>new(3,default,[new(0,0,GradePoint.Neutral),new(1,0,GradePoint.Neutral),new(2,0,GradePoint.Neutral)]);
    internal static int Version(Recipe raw,PhotoAdjustment[] items,Framing? crop)=>
        items.Any(t=>t.Stellar)?PhotoRecipe.StellarVersion:raw.Color!=null?PhotoRecipe.ColorVersion:
        crop?.Optics!=null?PhotoRecipe.LensVersion:crop!=null?PhotoRecipe.FramingVersion:
        items.Any(t=>t.NeedsVersion5)?PhotoRecipe.GroupVersion:
        items.Any(t=>t.Hidden)?PhotoRecipe.VisibilityVersion:3;

    internal static GradePoint MergePoint(GradePoint current,GradePoint saved,LookParts flags)=>
        current with{
            Ev=flags.Has(LookParts.Tone)?saved.Ev:current.Ev,
            Warmth=flags.Has(LookParts.Color)?saved.Warmth:current.Warmth,
            Saturation=flags.Has(LookParts.Color)?saved.Saturation:current.Saturation,
            Hsl=(flags.Has(LookParts.Color)?saved.Hsl:current.Hsl).ToArray(),
            Curves=(flags.Has(LookParts.Curves)?saved.Curves:current.Curves).ToArray()
        };

    // Always use the destination's automatically detected sky and its manual
    // boundary edits. A portable preset never carries a source plate's pixels.
    internal static PhotoRecipe Merge(PhotoRecipe current,PhotoRecipe saved,LookParts flags)
    {
        Validate(flags);current.Validate();saved.Validate();
        var basic=current.Basic;
        if(flags.Has(LookParts.Raw))basic=basic with{Color=saved.Basic.Color,Kelvin=saved.Basic.Kelvin};
        if(flags.Has(LookParts.Exposure))basic=basic with{Exposure=saved.Basic.Exposure,Contrast=saved.Basic.Contrast};
        var crop=flags.Has(LookParts.Crop)?saved.Crop:current.Crop;
        var items=new List<PhotoAdjustment>();
        for(int i=0;i<3;i++)
        {
            var target=current.Items[i].Copy();var from=saved.Items[i];
            if(flags.Layer(i))
            {
                var tones=new float[ToneCurves.Count];
                for(int k=0;k<tones.Length;k++)tones[k]=(flags.Tone(k)?from:target).Tones?[k]??0;
                target=target with{
                    Point=MergePoint(target.Point,from.Point,flags),
                    Tones=tones.Any(v=>v!=0)?tones:null,Stellar=flags.Has(LookParts.Detail)?from.Stellar:target.Stellar};
            }
            items.Add(target);
        }
        // Local masks form groups that may span more than one parent. Move
        // the set as a unit and only when the user explicitly selects it.
        items.AddRange((flags.Has(LookParts.Local)?saved:current).Items.Skip(3).Select(t=>t.Copy()));
        var applied=items.ToArray();
        return new PhotoRecipe(Version(basic,applied,crop),basic,applied,current.Boundary,current.Refine){Crop=crop}.Validate();
    }

    // One compound undo step. Never replace local tracks, cut keys, shadows
    // on other layers, the original processing profile, or motion metadata.
    internal static TimeKeys Stamp(TimeKeys source,int frame,PhotoRecipe saved,LookParts flags)
    {
        flags&=LookParts.Grading;Validate(flags);saved.Validate();
        var existing=source.Grades??[];
        var result=existing.Where(t=>t.Kind==0).ToList();
        for(int i=0;i<3;i++)
        {
            if(!flags.Layer(i))continue;
            int n=result.FindIndex(t=>t.Parent==i);
            var track=n>=0?result[n]:new GradeTrack(Guid.NewGuid(),i,0,new());
            var from=saved.Items[i];
            var old=track.At(frame,source.Smooth);
            var next=MergePoint(old,from.Point,flags);
            if(!old.SameValues(next))track=track.EditPoint(frame,old,next);
            for(int k=0;k<ToneCurves.Count;k++)
            {
                float value=from.Tones?[k]??0;
                if(flags.Tone(k)&&value!=track.ToneAt(k,frame,source.Smooth))track=track.SetTone(k,frame,value);
            }
            if(flags.Has(LookParts.Detail)&&track.Stellar!=from.Stellar)track=track with{Stellar=from.Stellar};
            if(n>=0)result[n]=track;else result.Add(track);
        }
        var updated=result.Where(t=>t.InUse).Concat(existing.Where(t=>t.Kind!=0)).ToArray();
        return updated.SequenceEqual(existing)?source:source.WithGrades(updated);
    }
    internal static PhotoRecipe FromTime(TimeKeys keys,int frame)
    {
        var recipe=Blank();
        foreach(var track in keys.Grades??[])
        {
            if(track.Kind!=0)continue;
            var values=track.ToneValues(frame,keys.Smooth);
            recipe.Items[track.Parent]=new(track.Parent,0,MergePoint(GradePoint.Neutral,track.At(frame,keys.Smooth),LookParts.Grading),
                values.Any(v=>v!=0)?values:null){Stellar=track.Stellar};
        }
        return (recipe with{Version=Version(recipe.Basic,recipe.Items,null)}).Validate();
    }
}

internal sealed record LookPreset(Guid Id,int Revision,string Name,string Folder,bool Favorite,bool Archived,LookParts Parts,PhotoRecipe Recipe)
{
    static readonly JsonSerializerOptions json=new(){RespectRequiredConstructorParameters=true,MaxDepth=24,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    static string Root=>Path.Combine(App.Verifying?App.Results:App.Work,"Presets");
    static bool Label(string? s)=>s is {Length:>0 and <=48}&&s.Trim()==s&&!s.Any(char.IsControl);
    internal LookPreset Validate()
    {
        if(Id==Guid.Empty||Revision<1||!Label(Name)||!Label(Folder)||Recipe==null||Recipe.Boundary!=null)
            throw new InvalidDataException("预设名称与分组需为 1–48 个字符，且不得包含控制字符或专属天地线");
        Recipe.Validate();
        LookTransfer.Validate(Parts);
        return this;
    }
    internal static LookPreset New(string name,string group,PhotoRecipe recipe,LookParts flags)
    {
        var portable=LookTransfer.Merge(LookTransfer.Blank(),recipe,flags);
        return new LookPreset(Guid.NewGuid(),1,name.Trim(),group.Trim(),false,false,flags,portable).Validate();
    }
    internal static LookPreset[] ReadAll(out int skipped)
    {
        skipped=0;
        if(!Directory.Exists(Root))return [];
        using var guard=new CacheFiles(Root,false);
        var list=new List<LookPreset>();
        foreach(var file in Directory.EnumerateFiles(Root,"*.tcpreset"))
        {
            try{list.Add(Read(file));}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or OverflowException)
            {skipped++;}
        }
        return list.OrderBy(t=>t.Archived).ThenByDescending(t=>t.Favorite).ThenBy(t=>t.Folder).ThenBy(t=>t.Name).ToArray();
    }
    static LookPreset Read(string path)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("链接预设不可用");
        using var input=File.OpenRead(path);
        if(input.Length is <1 or >4_194_304)throw new InvalidDataException("预设超过 4 MB");
        var preset=JsonSerializer.Deserialize<LookPreset>(input,json);
        if(preset==null||preset.Id.ToString("N")!=Path.GetFileNameWithoutExtension(path))
            throw new InvalidDataException("预设标识与内容不匹配");
        return preset.Validate();
    }
    internal LookPreset Save()
    {
        Validate();
        using var guard=new CacheFiles(Root,true);
        using var writer=guard.Writer();
        string path=Path.Combine(Root,Id.ToString("N")+".tcpreset");
        if(Revision>1&&Read(path).Revision!=Revision-1)throw new IOException("预设已在其他窗口更新，请刷新后重试");
        var all=ReadAll(out _);
        if(!Archived&&all.Any(t=>!t.Archived&&t.Id!=Id&&Library.Paths.Equals(t.Name,Name)&&Library.Paths.Equals(t.Folder,Folder)))
            throw new IOException("这个分组已有同名预设");
        var data=JsonSerializer.SerializeToUtf8Bytes(this,json);
        if(data.Length>4_194_304)throw new IOException("预设超过 4 MB，请减少局部蒙版");
        string tmp=Path.Combine(Root,Guid.NewGuid().ToString("N")+".part");
        bool owned=false;
        try
        {
            using(var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {owned=true;output.Write(data);output.Flush(true);}
            File.Move(tmp,path,Revision>1);owned=false;
        }
        finally
        {
            if(owned)
            {
                try{File.Delete(tmp);}
                catch(IOException){}
                catch(UnauthorizedAccessException){}
            }
        }
        return this;
    }
}
