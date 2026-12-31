using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Key=Windows.System.VirtualKey;
using Mods=Windows.System.VirtualKeyModifiers;

namespace TimeCraft;

public sealed partial class MainWindow
{
    sealed record KeyChoice(string Id,string Label,string Group,DeskKey Default,Workbench? Scope,Key? Pick=null)
    {
        internal DeskKey Resolve(StudioOptions state)=>state.Commands.GetValueOrDefault(Id,Default);
    }
    readonly List<KeyChoice> keyChoices=[];
    readonly Dictionary<DeskKey,Key> pickBindings=[];
    readonly List<KeyboardAccelerator> numericBindings=[];
    readonly Dictionary<DeskKey,List<KeyChoice>> deskBindings=[];
    static DeskKey Pressed(Key key)=>new(DeskKey.Normal(key),
        (KeyHeld(Key.Control)?Mods.Control:0)|(KeyHeld(Key.Menu)?Mods.Menu:0)|(KeyHeld(Key.Shift)?Mods.Shift:0));

    void IndexShortcuts()
    {
        foreach(var item in deskActions)
        {
            if(item.Key is "photo.open" or "library.compare" or "library.search")continue;
            Workbench? group=item.Key.Split('.')[0] switch{
                "photo"=>Workbench.Photo,"library"=>Workbench.Library,"time"=>Workbench.Time,
                "stack"=>Workbench.Stack,"edit"=>Workbench.Edit,_=>(Workbench?)null};
            DeskKey current=deskShortcuts.TryGetValue(item.Key,out var shortcut)?new(shortcut.Key,shortcut.Modifiers):default;
            keyChoices.Add(new(item.Key,item.Name,item.Category,current,group));
        }
        void Pick(string id,string name,Key code,Mods modifier=Mods.None)=>
            keyChoices.Add(new("library."+id,name,"素材",new(code,modifier),Workbench.Library,code));
        Pick("search","搜索素材",Key.F,Mods.Control);
        Pick("compare","固定参考对比",Key.C);
        Pick("grid","网格视图",Key.G);Pick("view","大图视图",Key.E);
        Pick("zoom","切换 100% 放大",Key.Z);Pick("full","全屏",Key.F11);
        Pick("flag","选中",Key.P);Pick("reject","拒绝",Key.X);Pick("clear","取消旗标",Key.U);
        string[] colors=["红色","黄色","绿色","蓝色"];
        for(int i=0;i<10;i++)Pick("rating"+i,i==0?"清除星级":i<=5?$"标为 {i} 星":colors[i-6]+"标记",(Key)((int)Key.Number0+i));
        Pick("purple","紫色标记",Key.V);Pick("uncolor","清除颜色",Key.B);
    }

    void ValidateShortcuts(StudioOptions state)
    {
        state.Validate();
        if(state.Commands.Keys.Any(id=>!keyChoices.Any(x=>x.Id==id)))throw new IOException("设置包含未知指令");
        foreach(var item in keyChoices)
        {
            var keys=item.Resolve(state);
            if(keys.Empty)continue;
            if(!keys.Valid||keys.Modifiers==0&&(
                (item.Scope is null or Workbench.Photo)&&(keys.Code is Key.O or Key.H or Key.B or Key.E or Key.Space)||
                (item.Scope is null or Workbench.Time)&&(keys.Code is Key.O or Key.H)))
                throw new IOException($"{keys.Label} 已由系统、文件操作或画布工具使用");
            var conflict=keyChoices.FirstOrDefault(x=>x!=item&&x.Resolve(state)==keys&&
                (x.Scope==null||item.Scope==null||x.Scope==item.Scope));
            if(conflict!=null)throw new IOException($"{keys.Label} 同时分配给「{item.Label}」和「{conflict.Label}」。请先清除一项");
        }
    }

    bool RunShortcut(DeskKey keys)
    {
        if(!deskBindings.TryGetValue(keys,out var matches)||
           TextEditing(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject))return false;
        var current=matches.FirstOrDefault(x=>x.Scope==null||x.Scope==workspace);
        return current!=null&&RunDeskAction(deskActions.Single(x=>x.Key==current.Id));
    }

    void UseShortcuts(StudioOptions state)
    {
        ValidateShortcuts(state);
        foreach(var previous in deskShortcuts.Values.Distinct())Root.KeyboardAccelerators.Remove(previous);
        foreach(var alias in numericBindings)Root.KeyboardAccelerators.Remove(alias);
        numericBindings.Clear();
        deskShortcuts.Clear();pickBindings.Clear();deskBindings.Clear();
        var unique=new Dictionary<DeskKey,KeyboardAccelerator>();
        foreach(var entry in keyChoices)
        {
            var key=entry.Resolve(state);
            int i=deskActions.FindIndex(x=>x.Key==entry.Id);
            if(i>=0)deskActions[i]=deskActions[i] with{Hint=key.Label};
            if(key.Empty)continue;
            if(entry.Pick is Key pick){pickBindings.Add(key,pick);continue;}
            if(!unique.TryGetValue(key,out var binding))
            {
                binding=new KeyboardAccelerator{Key=key.Code,Modifiers=key.Modifiers};
                binding.Invoked+=(_,e)=>e.Handled=RunShortcut(key);
                unique.Add(key,binding);deskBindings[key]=[];
                Root.KeyboardAccelerators.Add(binding);
                if(key.Code is >=Key.Number0 and <=Key.Number9)
                {
                    var pad=(Key)((int)key.Code-(int)Key.Number0+(int)Key.NumberPad0);
                    var alias=new KeyboardAccelerator{Key=pad,Modifiers=key.Modifiers};
                    alias.Invoked+=(_,e)=>e.Handled=RunShortcut(key);
                    Root.KeyboardAccelerators.Add(alias);numericBindings.Add(alias);
                }
            }
            deskBindings[key].Add(entry);
            deskShortcuts.Add(entry.Id,binding);
        }
        LabelShortcuts(state);
    }

    string WithHint(string id,string description)
    {
        var hint=deskActions.FirstOrDefault(x=>x.Key==id)?.Hint;
        return string.IsNullOrEmpty(hint)?description:description+"  ·  "+hint;
    }
    void LabelShortcuts(StudioOptions state)
    {
        string Hint(string id)=>keyChoices.First(x=>x.Id==id).Resolve(state).Label;
        string Pick(string id)=>Hint("library."+id) is {Length:>0} text?text:"—";
        void Tip(DependencyObject target,string id,string label)=>ToolTipService.SetToolTip(target,
            Hint(id) is {Length:>0} text?label+"  ·  "+text:label);
        foreach(var (button,area,name,_) in Workbenches)Tip(button,"desk."+area,name);
        QuietCommand.KeyboardAcceleratorTextOverride=Hint("tools.focus");
        Tip(FindAction,"actions","查找指令");ActionMenu.KeyboardAcceleratorTextOverride=Hint("actions");
        Tip(ClipToggle,"photo.clip","端点警告。红色表示任一通道为 255，蓝色表示三通道均不高于 1。分屏检查右图");
        Tip(RidgeSpot,"stack.boundary","100% 检查天地分界");
        Tip(EditFit,"edit.fit","缩放到整个剪辑");Tip(EditMagnet,"edit.snap","对齐播放头、片段、字幕和配乐。按住 Alt 暂停吸附");
        Tip(PreviewPlay,"time.play","区间播放或暂停");Tip(TimeCurveButton,"time.curve","编辑当前图层的曝光曲线");
        Tip(SetPreviewIn,"time.in","当前帧作为开始");Tip(SetPreviewOut,"time.out","当前帧作为结束");
        Tip(LoopPreview,"time.loop","区间循环");LoopPreview.Content=WithHint("time.loop","循环");
        Tip(TimeKey,"time.key","切换关键帧");Tip(GradeKey,"time.key","切换关键帧");
        Tip(LibraryGridButton,"library.grid","网格");Tip(LibraryViewer,"library.view","大图或双击查看");
        Tip(LibraryFull,"library.full","全屏");Tip(LibraryCompare,"library.compare","固定左图，左右键切换右图");
        Tip(PairZoom,"library.zoom","同步缩放，两张对齐浏览");Tip(LibrarySearch,"library.search","搜索素材");
        FlagHints.Text=$"{Pick("flag")} 选中　{Pick("reject")} 拒绝　{Pick("clear")} 取消旗标";
        StarHints.Text=string.Join("  ",Enumerable.Range(1,5).Select(i=>$"{Pick("rating"+i)} {i}星"))+"  "+Pick("rating0")+" 清除";
        ColorHints.Text=$"{Pick("rating6")} 红　{Pick("rating7")} 黄　{Pick("rating8")} 绿　{Pick("rating9")} 蓝　{Pick("purple")} 紫　{Pick("uncolor")} 清色";
        ModeHints.Text=$"{Pick("grid")} 网格　{Pick("view")} 大图　{Pick("compare")} 对比　{Pick("zoom")} 100%";
        ViewHints.Text=$"← → 切图　{Pick("full")} 全屏　{Pick("search")} 搜索";
        StackDeskControls();
    }
}
