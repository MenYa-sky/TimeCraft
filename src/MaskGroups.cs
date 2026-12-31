using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TimeCraft;

internal static class MaskGroups
{
    internal const int MaxNameLength=40;

    internal static bool ValidName(string name)=>name.Length is >=1 and <=MaxNameLength&&
        name==name.Trim()&&!name.Any(char.IsControl);

    internal static bool Valid(IEnumerable<(string? Group,bool GroupHidden)> masks)
    {
        var groups=new Dictionary<string,bool>(StringComparer.Ordinal);
        foreach(var (group,hidden) in masks)
        {
            if(group==null)
            {
                if(hidden)return false;
            }
            else if(!ValidName(group)||!groups.TryAdd(group,hidden)&&groups[group]!=hidden)return false;
        }
        return true;
    }

    internal static string MoveLabel(string? previous,string? target,bool create)=>
        target==null?"移出组 · "+previous:(create?"新建组 · ":"加入组 · ")+target;

    internal static string ToggleLabel(string group,bool hidden)=>(hidden?"隐藏组 · ":"显示组 · ")+group;

    internal static async Task<string?> Prompt(XamlRoot root,IEnumerable<string?> groups)
    {
        var names=new HashSet<string?>(groups,StringComparer.Ordinal);
        int n=1;
        while(names.Contains($"蒙版组 {n}"))n++;
        var input=new TextBox{Text=$"蒙版组 {n}",MaxLength=MaxNameLength,Header="组名（1–40 个字符，不能重复）"};
        var dialog=new ContentDialog{XamlRoot=root,Title="新建蒙版组",Content=input,
            PrimaryButtonText="创建",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary};
        input.TextChanged+=(_,_)=>{
            string name=input.Text.Trim();
            dialog.IsPrimaryButtonEnabled=ValidName(name)&&!names.Contains(name);
        };
        input.Loaded+=(_,_)=>{input.Focus(FocusState.Programmatic);input.SelectAll();};
        return await dialog.ShowAsync()==ContentDialogResult.Primary?input.Text.Trim():null;
    }
}
