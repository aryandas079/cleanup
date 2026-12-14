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
        InitializeAutomationScheduler();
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

    private void OnColorsChanged(UISettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(ApplyAccent);
    }

    private void EnsureSectionLoaded(string section)
    {
        switch (section)
        {
            case "Memory": PageBackground.FindName(nameof(MemoryPage)); break;
            case "Storage":
                bool needWire = StoragePage == null;
                PageBackground.FindName(nameof(StoragePage));
                if (needWire) InitializeStorage();
                break;
            case "Health":
                PageBackground.FindName(nameof(HealthPage));
                PageBackground.FindName(nameof(HealthActions));
                break;
            case "Network":
                PageBackground.FindName(nameof(NetworkPage));
                PageBackground.FindName(nameof(NetworkActions));
                break;
            case "Applications":
                PageBackground.FindName(nameof(ApplicationsPage));
                PageBackground.FindName(nameof(AppsActions));
                break;
            case "Automation":
                PageBackground.FindName(nameof(AutomationPage));
                PageBackground.FindName(nameof(AutomationActions));
                break;
            case "Settings": PageBackground.FindName(nameof(SettingsPage)); break;
            case "About": PageBackground.FindName(nameof(AboutPage)); break;
            case "Files": PageBackground.FindName(nameof(FilesPage)); break;
        }
    }

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string section)
        {
            EnsureSectionLoaded(section);
            PageTitle.Text = section == "Health" ? "System Health" : section;
            bool isFiles = section == "Files";
            PageScroll.Visibility = isFiles ? Visibility.Collapsed : Visibility.Visible;
            if (FilesPage != null) FilesPage.Visibility = isFiles ? Visibility.Visible : Visibility.Collapsed;
            Dashboard.Visibility = section == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
            if (MemoryPage != null) MemoryPage.Visibility = section == "Memory" ? Visibility.Visible : Visibility.Collapsed;
            if (StoragePage != null) StoragePage.Visibility = section == "Storage" ? Visibility.Visible : Visibility.Collapsed;
            if (HealthPage != null) HealthPage.Visibility = section == "Health" ? Visibility.Visible : Visibility.Collapsed;
            if (HealthActions != null) HealthActions.Visibility = HealthPage?.Visibility ?? Visibility.Collapsed;
            if (NetworkPage != null) NetworkPage.Visibility = section == "Network" ? Visibility.Visible : Visibility.Collapsed;
            if (NetworkActions != null) NetworkActions.Visibility = NetworkPage?.Visibility ?? Visibility.Collapsed;
            if (ApplicationsPage != null) ApplicationsPage.Visibility = section == "Applications" ? Visibility.Visible : Visibility.Collapsed;
            if (AppsActions != null) AppsActions.Visibility = ApplicationsPage?.Visibility ?? Visibility.Collapsed;
            if (AutomationPage != null) AutomationPage.Visibility = section == "Automation" ? Visibility.Visible : Visibility.Collapsed;
            if (AutomationActions != null) AutomationActions.Visibility = AutomationPage?.Visibility ?? Visibility.Collapsed;
            if (SettingsPage != null) SettingsPage.Visibility = section == "Settings" ? Visibility.Visible : Visibility.Collapsed;
            if (AboutPage != null) AboutPage.Visibility = section == "About" ? Visibility.Visible : Visibility.Collapsed;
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
