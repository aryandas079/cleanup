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
        InitializeStorage();
        InitializeAutomationScheduler();
        _minimumWindowSize = new MinimumWindowSize(WinRT.Interop.WindowNative.GetWindowHandle(this));
        Navigation.SelectedItem = Navigation.MenuItems[0];
        Navigation.Loaded += (_, _) =>
        {
            if (FocusManager.GetFocusedElement(Navigation.XamlRoot) == null)
                Navigation.Focus(FocusState.Programmatic);
        };
        ApplyAccent();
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

    private void ApplyAccent()
    {
        var accent = _uiSettings.GetColorValue(UIColorType.Accent);
        var background = _uiSettings.GetColorValue(UIColorType.Background);
        Color Tint(double strength) => Color.FromArgb(255,
            (byte)(background.R + (accent.R - background.R) * strength),
            (byte)(background.G + (accent.G - background.G) * strength),
            (byte)(background.B + (accent.B - background.B) * strength));
        var chrome = Tint(0.10);
        var foreground = (chrome.R * 299 + chrome.G * 587 + chrome.B * 114) / 1000 >= 150
            ? Colors.Black : Colors.White;
        Navigation.Background = new SolidColorBrush(chrome);
        PageBackground.Background = new SolidColorBrush(Tint(0.04));
        var titleBar = AppWindow.TitleBar;
        titleBar.BackgroundColor = chrome;
        titleBar.ForegroundColor = foreground;
        titleBar.ButtonBackgroundColor = chrome;
        titleBar.ButtonForegroundColor = foreground;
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
