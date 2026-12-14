using System;
using Microsoft.UI.Xaml;

namespace CleanApp;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        AppLog.Install(this);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();

        var argv = Environment.GetCommandLineArgs();
        for (int i = 1; i < argv.Length - 1; i++)
        {
            if (argv[i].Equals("--cleanup", StringComparison.OrdinalIgnoreCase))
            {
                _window.OpenCleanupTarget(argv[i + 1]);
                break;
            }
        }
    }
}
