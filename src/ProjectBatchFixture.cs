namespace TimeCraft;

public sealed partial class MainWindow
{
    internal static StillState WithCompletedBatch41(StillState state,string folder,string rawRoot)
    {
        folder=Path.GetFullPath(folder);
        rawRoot=Path.GetFullPath(rawRoot);
        var journal=BatchJournal.Read(folder);
        var plan=journal.Plan;
        if(!File.Exists(Path.Combine(folder,"complete.json")))
            throw new InvalidDataException("请选择用于验证的已完成堆栈目录");
        string[] files=plan.Inputs.Select(f=>Path.Combine(rawRoot,f.Path)).ToArray();
        var trails=plan.Recipe.Active;
        var stack=new StillStack(true,files[plan.Radius],files,plan.Recipe.Sky,plan.Recipe.Ground,plan.Recipe.Feather,
            plan.Scale==1?1:0,false,journal.Adaptive,plan.Recipe.Boundary,false,trails,trails.Select(_=>true).ToArray(),
            0,(int)StackViewMode.After,0,0,0,.5,(plan.Count+1)/2,folder,true);
        return state with{Stack=stack};
    }
}
