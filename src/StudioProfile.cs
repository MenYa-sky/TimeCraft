using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.System;
using Key=Windows.System.VirtualKey;
using Mods=Windows.System.VirtualKeyModifiers;

namespace TimeCraft;

internal readonly record struct DeskKey(Key Code,Mods Modifiers=Mods.None)
{
    internal bool Empty=>Code==Key.None;
    internal static Key Normal(Key code)=>code is >=Key.NumberPad0 and <=Key.NumberPad9
        ?(Key)((int)code-(int)Key.NumberPad0+(int)Key.Number0):code;
    internal string Label=>Empty?"":(Modifiers.HasFlag(Mods.Control)?"Ctrl+":"")+
        (Modifiers.HasFlag(Mods.Menu)?"Alt+":"")+(Modifiers.HasFlag(Mods.Shift)?"Shift+":"")+
        (Code switch {Key.Space=>"空格",>=Key.Number0 and <=Key.Number9=>((int)Code-(int)Key.Number0).ToString(),_=>Code.ToString()});
    internal bool Valid
    {
        get
        {
            if(Empty)return Modifiers==0;
            if(Code is not (>=Key.A and <=Key.Z or >=Key.F1 and <=Key.F12 or >=Key.Number0 and <=Key.Number9 or Key.Space))return false;
            if((Modifiers&~(Mods.Control|Mods.Menu|Mods.Shift))!=0)return false;
            if(Modifiers.HasFlag(Mods.Menu)&&(Code is Key.F4 or Key.Space||Modifiers.HasFlag(Mods.Control)))return false;
            if(Modifiers.HasFlag(Mods.Control)&&Code is Key.A or Key.C or Key.X or Key.V or Key.Z or Key.Y or Key.S or Key.O or Key.Number0 or Key.Number1)return false;
            return Code!=Key.F10;
        }
    }
}

internal readonly record struct DeskLayout(int Left=0,int Right=0,int Bottom=0)
{
    internal bool Valid=>(Left==0||Left is >=160 and <=420)&&(Right==0||Right is >=210 and <=520)
        &&(Bottom==0||Bottom is >=168 and <=600);
}
internal sealed record StudioOptions(int Version,Dictionary<string,DeskLayout> Layouts,Dictionary<string,DeskKey> Commands,int Width=0,int Height=0)
{
    internal static StudioOptions Default=>new(1,new(),new());
    internal void Validate()
    {
        if(Version!=1||Layouts==null||Commands==null||Layouts.Count>5||Commands.Count>256||
            (Width,Height) is not ((0,0) or (>=500 and <=16384,>=300 and <=16384))||
            Layouts.Any(x=>x.Key is not ("Library" or "Photo" or "Stack" or "Time" or "Edit")||!x.Value.Valid||
                x.Value.Bottom!=0&&x.Key is not ("Time" or "Edit"))||
            Commands.Any(x=>x.Key.Length is 0 or >64||!x.Value.Valid))
            throw new InvalidDataException("工作区设置无效或版本不受支持");
    }
}

// User-wide preferences stay outside all projects and the disposable media
// cache. Fail closed when two windows try to modify the same saved revision.
internal sealed class StudioStore(string directory)
{
    readonly string home=Path.GetFullPath(directory);
    internal string FileName=>Path.Combine(home,"workspace.json");
    byte[]? known;
    bool loaded;
    static readonly JsonSerializerOptions Json=new(){MaxDepth=8,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    internal StudioOptions Read(Action<StudioOptions>? validate=null)
    {
        loaded=false;
        using var path=new CacheFiles(home,true);
        using var guard=CacheFiles.Exclusive(Path.Combine(home,"workspace.lock"));
        known=File.Exists(FileName)?CacheFiles.ReadSmall(FileName):null;
        var value=known==null?StudioOptions.Default:
            JsonSerializer.Deserialize<StudioOptions>(known,Json)??throw new InvalidDataException("无法读取工作区设置");
        value.Validate();validate?.Invoke(value);loaded=true;
        return value;
    }
    internal void Save(StudioOptions value)
    {
        value.Validate();
        if(!loaded)throw new IOException("上次读取失败，原设置已保留。请检查 "+FileName);
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(value,Json);
        if(bytes.Length>64_000)throw new IOException("工作区设置过大");
        using var path=new CacheFiles(home,true);
        using var guard=CacheFiles.Exclusive(Path.Combine(home,"workspace.lock"));
        if(File.Exists(FileName)?known==null||!CacheFiles.ReadSmall(FileName).AsSpan().SequenceEqual(known):known!=null)
            throw new IOException("另一窗口修改了工作区设置，请重新载入后再试");
        string temp=FileName+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool pending=false;
        try
        {
            using(var writer=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                pending=true;
                writer.Write(bytes);writer.Flush(true);
            }
            File.Move(temp,FileName,true);
            pending=false;
            known=bytes;
        }
        finally
        {
            if(pending)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}
