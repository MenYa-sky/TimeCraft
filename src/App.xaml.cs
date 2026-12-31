using Microsoft.UI.Xaml;
using System.Diagnostics;

namespace TimeCraft;

public partial class App : Application
{
    private MainWindow? _window;
    internal static readonly string DevelopmentRoot=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..",".cache"));
    internal static readonly string LegacyWork=Path.Combine(DevelopmentRoot,"work");
    internal static readonly string Results=Path.Combine(LegacyWork,GpuPreview.Disabled?"validation-078-cpu":"validation-078");
    internal static bool Verifying {get;private set;}
    internal static string Work=>Verifying?LegacyWork:Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TimeCraft");
    internal static CacheProfile Cache {get;private set;}=null!;
    internal static void EnsureWork()
    {
        using var hold=new CacheFiles(Work,true);
    }
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Diagnostic(e.Exception);
    }

    internal static void Diagnostic(Exception error)
    {
        try
        {
            EnsureWork();
            File.WriteAllText(Path.Combine(Work, "last-error.log"), error.ToString());
        }
        catch { Debug.WriteLine(error); }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var launch = Environment.GetCommandLineArgs().Skip(1).ToArray();
        bool test = Verifying = launch.Length > 0 && launch[0] == "--verify";
        try
        {
            EnsureWork();
            Cache=new CacheProfile(test?Path.Combine(Results,"profile"):Work,DevelopmentRoot,test?Results:null);
            _window = new MainWindow();
            _window.InitializeProjects();
            if (test)
            {
                Directory.CreateDirectory(Results);
                await _window.VerifyAsync(launch.Skip(1).ToArray());
                _window.Close();
                Exit();
                return;
            }
            _window.Activate();
            await _window.StartProjects(launch.FirstOrDefault());
        }
        catch (Exception ex)
        {
            Diagnostic(ex);
            if (test) Environment.Exit(1);
            throw;
        }
    }
}
