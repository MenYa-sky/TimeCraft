using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TimeCraft;

public sealed partial class MainWindow
{
    readonly JobQueue jobs=new();
    readonly DispatcherTimer jobsTimer=new(){Interval=TimeSpan.FromMilliseconds(350)};
    TextBlock? runningText,runningCount;
    ProgressBar? runningBar;
    bool jobsClosing=>jobs.Closing;

    void InitializeJobs()
    {
        jobs.Changed+=RefreshJobs;
        jobsTimer.Tick+=(_,_)=>ShowJobProgress();
        Closed+=(_,_)=>{jobsTimer.Stop();cacheScan.Cancel();};
        RefreshJobs();
    }

    void ToggleJobs(object sender,RoutedEventArgs e)
    {
        CloseCache(sender,e);
        JobsPanel.Visibility=JobsPanel.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
        RefreshJobs();
    }
    void PauseJobs(object sender,RoutedEventArgs e)=>jobs.Pause(!jobs.Paused);
    void ClearJobs(object sender,RoutedEventArgs e)=>jobs.Clear();

    static string JobTime(WorkItem item)
    {
        var t=item.Clock.Elapsed;
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }
    void ShowJobProgress()
    {
        if(jobs.Running is not {} current||closed)return;
        double ratio=(double)current.Count/Math.Max(1,current.Total);
        JobsBar.Value=ratio;
        if(runningBar!=null)runningBar.Value=ratio;
        if(runningCount!=null)runningCount.Text=(current.Total>0?$"{current.Count:N0} / {current.Total:N0}   ·   {ratio:P0}     ":"")+JobTime(current);
        if(runningText!=null)runningText.Text=current.State==JobState.Stopping?"正在停止并等待收尾…":
            current.Detail==""?"正在准备…":current.Detail;
    }
    void RefreshJobs()
    {
        if(closed)return;
        runningText=runningCount=null;runningBar=null;
        JobsList.Children.Clear();
        if(CachePanel.Visibility==Visibility.Visible)UpdateCacheForecast();
        int n=jobs.ActiveCount;
        bool failed=jobs.History.Any(j=>j.State==JobState.Failed);
        JobsLabel.Text=jobs.Paused?$"暂停 {n}":n>0?$"任务 {n}":failed?"任务 !":"任务";
        JobsBar.Visibility=jobs.Running!=null?Visibility.Visible:Visibility.Collapsed;
        ToolTipService.SetToolTip(JobsButton,jobs.Running is {} current?$"{current.Name}  ·  {current.Subject}":
            jobs.History.FirstOrDefault() is {} last?$"{last.Name}  ·  {last.Detail}":"查看后台任务");
        if(jobs.Running!=null)jobsTimer.Start();else jobsTimer.Stop();
        if(JobsPanel.Visibility==Visibility.Visible)
        {
            JobsPause.Content=jobs.Paused?"继续队列":"暂停队列";
            JobsClear.IsEnabled=jobs.History.Count!=0;
            JobsSummary.Text=$"{(jobs.Running==null?0:1)} 运行中    {jobs.Waiting.Count} 等待    {jobs.History.Count(j=>j.State==JobState.Failed)} 失败";
            JobsHint.Text=jobs.Paused?"已暂停调度，当前任务会继续完成。":"按顺序执行，可切换工作台继续选片和编辑。";
            if(jobs.Running is {} active)JobCard(active,"正在运行",Gold);
            int i=0;
            foreach(var pending in jobs.Waiting)JobCard(pending,$"等待  {++i}",Muted);
            if(jobs.History.Count!=0)
                JobsList.Children.Add(new TextBlock{Text="最近记录",Foreground=Muted,FontSize=13,Margin=new Thickness(0,10,0,2)});
            foreach(var past in jobs.History)
            {
                var (status,color)=past.State switch{
                    JobState.Done=>("已完成",Brush(115,206,161)),JobState.Failed=>("未完成",Brush(255,139,122)),_=>("已取消",Muted)};
                JobCard(past,status,color);
            }
            if(n==0&&jobs.History.Count==0)
                JobsList.Children.Add(new TextBlock{Text="暂无任务\n\n堆栈、生成代理、完整校验和导出任务会显示在这里。",
                    TextWrapping=TextWrapping.Wrap,Foreground=Muted,Margin=new Thickness(10,45,10,0),TextAlignment=TextAlignment.Center});
        }
        ShowJobProgress();
    }

    void JobCard(WorkItem item,string status,SolidColorBrush color)
    {
        var box=new StackPanel{Spacing=7};
        var title=new Grid();
        title.Children.Add(new TextBlock{Text=$"#{item.Number}   {item.Name}",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        title.Children.Add(new TextBlock{Text=item.State==JobState.Stopping?"正在取消":status,Foreground=color,HorizontalAlignment=HorizontalAlignment.Right,FontSize=13});
        box.Children.Add(title);
        TextBlock Line(string message,int lines=2)
        {
            var t=new TextBlock{Text=message,TextWrapping=TextWrapping.Wrap,TextTrimming=TextTrimming.CharacterEllipsis,
                MaxLines=lines,FontSize=13,Foreground=Muted};
            if(message.Length!=0)ToolTipService.SetToolTip(t,message);
            box.Children.Add(t);
            return t;
        }
        Line(item.Subject);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,HorizontalAlignment=HorizontalAlignment.Right};
        void Command(string label,Action action)
        {
            var button=new Button{Content=label,FontSize=12,Padding=new Thickness(12,4,12,4),MinHeight=28};
            button.Click+=(_,_)=>{
                if(jobsClosing||projectCommand||closePrompt||closed)return;
                try{action();}catch(Exception ex){ProjectStatus(ex.Message,true);}
            };
            buttons.Children.Add(button);
        }
        if(item==jobs.Running)
        {
            box.Children.Add(runningBar=new ProgressBar{Maximum=1,Height=5});
            runningCount=Line("");runningText=Line("");
        }
        if(item.Active)
        {
            if(item.State==JobState.Waiting&&item!=jobs.Waiting.FirstOrDefault())Command("移到队首",()=>jobs.First(item));
            if(item.State!=JobState.Stopping)Command("取消",()=>jobs.Cancel(item));
        }
        else
        {
            if(item.Detail!="")Line(item.Detail,item.State==JobState.Failed?6:2);
            if(item.Clock.ElapsedTicks>0)Line((item.Total>0?$"{item.Count:N0} / {item.Total:N0}    ·    ":"")+JobTime(item));
            if(item.Output!=null)
            {
                Line(item.Output,1);
                Command("打开目录",()=>OpenJobFolder(item.Output));
            }
            if(item.Retry is {} retry)Command("重试",retry);
        }
        if(buttons.Children.Count!=0)box.Children.Add(buttons);
        JobsList.Children.Add(new Border{Background=Brush(35,39,45),BorderBrush=item==jobs.Running?Brush(125,96,61):Brush(55,60,68),
            BorderThickness=new Thickness(1),Padding=new Thickness(13,11,13,11),CornerRadius=new CornerRadius(6),Child=box});
    }
    async void OpenJobFolder(string path)
    {
        try
        {
            var folder=await Task.Run(()=>Directory.Exists(path)?path:Path.GetDirectoryName(path)!);
            if(!await Windows.System.Launcher.LaunchFolderAsync(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(folder)))
                ProjectStatus(folder,true);
        }
        catch(Exception ex){ProjectStatus(ex.Message,true);}
    }
}
