using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.UI.ViewManagement;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CleanApp;

public sealed partial class MainWindow : Window
{
    private readonly UISettings _uiSettings = new();
    private readonly MinimumWindowSize _minimumWindowSize;

    public MainWindow()
    {
        InitializeComponent();
        _loadingSettingsUi = false;
        ThemeBrushes.Root = Content as FrameworkElement;
        // Tab pages are created with the window. x:Load deferral cannot be used here:
        // in a WinUI Window, FindName never realizes x:Load="False" elements, so the
        // page fields stayed null and the first switch to Memory/Storage/etc. crashed.
        InitializeStorage();
        InitializeAutomationScheduler();
        InitializeInsights();
        var version = typeof(App).Assembly.GetName().Version;
        AboutVersionText.Text = version == null ? "" : $"Version {version.Major}.{version.Minor}.{version.Build}";
        _minimumWindowSize = new MinimumWindowSize(WinRT.Interop.WindowNative.GetWindowHandle(this));
        Navigation.PaneDisplayMode = AppSettingsStore.Current.ExpandSidebarOnLaunch
            ? NavigationViewPaneDisplayMode.Left
            : NavigationViewPaneDisplayMode.LeftCompact;
        ApplySavedSettingsOnStartup();
        Navigation.Loaded += (_, _) =>
        {
            if (FocusManager.GetFocusedElement(Navigation.XamlRoot) == null)
                Navigation.Focus(FocusState.Programmatic);
        };
        _uiSettings.ColorValuesChanged += OnColorsChanged;
        Closed += (_, _) =>
        {
            _uiSettings.ColorValuesChanged -= OnColorsChanged;
            _minimumWindowSize.Remove();
            _lifetime.Cancel();
        };
    }

    // Roomier margins on wide windows, tighter ones on narrow windows; content stays centred under MaxWidth.
    private void PageScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double side = w < 720 ? 16 : w < 1100 ? 32 : 48;
        // An explicit width (rather than MaxWidth alone) keeps every card inside the page on wide windows.
        PageContent.Margin = new Thickness(0, w < 720 ? 20 : 32, 0, 40);
        PageContent.Width = Math.Max(240, Math.Min(1320, w - 2 * side));
        PageContent.HorizontalAlignment = HorizontalAlignment.Center;
    }

    // When the storage header is narrow the action buttons move under the path instead of squeezing it.
    private void StorageHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 760;
        Grid.SetRow(StorageHeaderActions, narrow ? 1 : 0);
        Grid.SetColumn(StorageHeaderActions, narrow ? 0 : 2);
        Grid.SetColumnSpan(StorageHeaderActions, narrow ? 3 : 1);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppLog.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppLog.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) { AppLog.Error(ex, "Open log folder"); }
    }

    private void OnColorsChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(ApplyAccent);
    }

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string section)
        {
            PageTitle.Text = section == "Health" ? "System Health" : section;
            bool isFiles = section == "Files";
            PageScroll.Visibility = isFiles ? Visibility.Collapsed : Visibility.Visible;
            FilesPage.Visibility = isFiles ? Visibility.Visible : Visibility.Collapsed;
            Dashboard.Visibility = section == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
            MemoryPage.Visibility = section == "Memory" ? Visibility.Visible : Visibility.Collapsed;
            StoragePage.Visibility = section == "Storage" ? Visibility.Visible : Visibility.Collapsed;
            HealthPage.Visibility = section == "Health" ? Visibility.Visible : Visibility.Collapsed;
            HealthActions.Visibility = HealthPage.Visibility;
            NetworkPage.Visibility = section == "Network" ? Visibility.Visible : Visibility.Collapsed;
            NetworkActions.Visibility = NetworkPage.Visibility;
            ApplicationsPage.Visibility = section == "Applications" ? Visibility.Visible : Visibility.Collapsed;
            AppsActions.Visibility = ApplicationsPage.Visibility;
            AutomationPage.Visibility = section == "Automation" ? Visibility.Visible : Visibility.Collapsed;
            AutomationActions.Visibility = AutomationPage.Visibility;
            SettingsPage.Visibility = section == "Settings" ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility = section == "About" ? Visibility.Visible : Visibility.Collapsed;
            if (section == "Memory") ShowMemory();
            else StopMemory();
            if (section == "Storage") ShowStorage();
            else _storageScan?.Cancel();
            if (section == "Health") ShowHealth();
            else StopHealth();
            if (section == "Network") ShowNetwork();
            else StopNetwork();
            if (section == "Applications") ShowApplications();
            if (section == "Automation") ShowAutomation();
            if (section == "Settings") ShowSettings();
            if (isFiles) InitializeExplorer();
            else CloseSpotlight();
            PageScroll.ChangeView(null, 0, null, true);
            if (section != "Dashboard") _scan?.Cancel();
            sender.IsPaneOpen = false;
        }
    }

    private void OpenSection_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string section }) return;
        foreach (var entry in Navigation.MenuItems.Concat(Navigation.FooterMenuItems))
        {
            if (entry is NavigationViewItem item && item.Tag is string tag && tag == section)
            {
                bool fromKeyboard = sender is Button { FocusState: FocusState.Keyboard };
                Navigation.SelectedItem = item;
                if (fromKeyboard) DispatcherQueue.TryEnqueue(FocusSection);
                break;
            }
        }
    }

    private void OpenExternalUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url } && !string.IsNullOrWhiteSpace(url))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
        }
    }

}
