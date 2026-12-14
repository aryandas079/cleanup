using System;
using Microsoft.UI.Xaml;

namespace CrispHaze;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        AppLog.Install(this);
        InitializeComponent();
    }

    // The page must be on screen before Storage can be opened: it has no XamlRoot until then, and
    // opening it earlier crashed the app (the restart-as-administrator path).
    private static void OpenWhenShown(MainWindow window, string target)
    {
        if (window.Content is not FrameworkElement root || root.IsLoaded)
        {
            window.OpenCleanupTarget(target);
            return;
        }
        void Loaded(object sender, RoutedEventArgs args)
        {
            root.Loaded -= Loaded;
            window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => window.OpenCleanupTarget(target));
        }
        root.Loaded += Loaded;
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
                OpenWhenShown(_window, argv[i + 1]);
                break;
            }
        }
    }
}
