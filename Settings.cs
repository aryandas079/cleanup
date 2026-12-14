using System;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace CrispHaze;

public sealed partial class MainWindow
{
    // True while the window's XAML is being created: the Settings controls raise their changed events
    // as their initial values are applied, which must not save settings or restyle a half-built window.
    private bool _loadingSettingsUi = true;

    private void ApplySavedSettingsOnStartup()
    {
        var s = AppSettingsStore.Current;
        ApplyThemeAndBackdrop();

        NavigationViewItem? target = null;
        if (!string.Equals(s.DefaultTab, "Dashboard", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var entry in Navigation.MenuItems.Concat(Navigation.FooterMenuItems))
            {
                if (entry is NavigationViewItem item && item.Tag is string tag &&
                    (tag.Equals(s.DefaultTab, StringComparison.OrdinalIgnoreCase) ||
                     item.Content?.ToString()?.Equals(s.DefaultTab, StringComparison.OrdinalIgnoreCase) == true))
                {
                    target = item;
                    break;
                }
            }
        }
        Navigation.SelectedItem = target ?? Navigation.MenuItems[0];
    }

    private void ApplyThemeAndBackdrop()
    {
        var s = AppSettingsStore.Current;

        ElementTheme requestedTheme = s.Theme switch
        {
            AppThemeChoice.Light => ElementTheme.Light,
            AppThemeChoice.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        if (Content is FrameworkElement root)
            root.RequestedTheme = requestedTheme;

        SystemBackdrop = s.Backdrop switch
        {
            AppBackdropChoice.Mica when MicaController.IsSupported() => new MicaBackdrop { Kind = MicaKind.Base },
            AppBackdropChoice.MicaAlt when MicaController.IsSupported() => new MicaBackdrop { Kind = MicaKind.BaseAlt },
            AppBackdropChoice.Acrylic when DesktopAcrylicController.IsSupported() => new DesktopAcrylicBackdrop(),
            _ => null
        };

        ApplyAccent();
    }

    private void ApplyAccent()
    {
        var s = AppSettingsStore.Current;
        var accent = _uiSettings.GetColorValue(UIColorType.Accent);
        var sysBg = _uiSettings.GetColorValue(UIColorType.Background);
        bool isDark = s.Theme == AppThemeChoice.Dark || (s.Theme == AppThemeChoice.System && sysBg.R < 128);
        Color baseBg = isDark ? Color.FromArgb(255, 24, 24, 24) : Color.FromArgb(255, 249, 249, 249);

        Color Tint(double strength) => Color.FromArgb(255,
            (byte)(baseBg.R + (accent.R - baseBg.R) * strength),
            (byte)(baseBg.G + (accent.G - baseBg.G) * strength),
            (byte)(baseBg.B + (accent.B - baseBg.B) * strength));

        bool hasMaterial = SystemBackdrop != null;
        var chrome = s.UseAccentTint ? Tint(0.10) : baseBg;
        var page = s.UseAccentTint ? Tint(0.04) : baseBg;
        var foreground = (chrome.R * 299 + chrome.G * 587 + chrome.B * 114) / 1000 >= 150
            ? Colors.Black : Colors.White;

        Navigation.Background = hasMaterial
            ? new SolidColorBrush(Colors.Transparent)
            : new SolidColorBrush(chrome);
        PageBackground.Background = hasMaterial
            ? new SolidColorBrush(Colors.Transparent)
            : new SolidColorBrush(page);

        var titleBar = AppWindow.TitleBar;
        if (ThemeBrushes.HighContrast)
        {
            // Keep the colors the person chose in Windows: no tint, no custom title bar.
            SystemBackdrop = null;
            Navigation.ClearValue(Control.BackgroundProperty);
            PageBackground.ClearValue(Panel.BackgroundProperty);
            titleBar.BackgroundColor = titleBar.ForegroundColor = titleBar.ButtonBackgroundColor = titleBar.ButtonForegroundColor = null;
            return;
        }
        titleBar.BackgroundColor = chrome;
        titleBar.ForegroundColor = foreground;
        titleBar.ButtonBackgroundColor = chrome;
        titleBar.ButtonForegroundColor = foreground;
    }

    private void ShowSettings()
    {
        if (SettingsThemeBox == null) return;
        _loadingSettingsUi = true;
        try
        {
            var s = AppSettingsStore.Current;
            SettingsThemeBox.SelectedIndex = (int)s.Theme;
            SettingsBackdropBox.SelectedIndex = (int)s.Backdrop;
            SettingsAccentTintToggle.IsOn = s.UseAccentTint;
            SettingsSidebarToggle.IsOn = s.ExpandSidebarOnLaunch;
            _ = ShowStartupStateAsync();
            SettingsAdminRow.Visibility = AppEnvironment.CanRestartElevated ? Visibility.Visible : Visibility.Collapsed;
            SettingsRefreshRateBox.SelectedIndex = s.LiveRefreshMs switch { <= 1000 => 0, >= 4000 => 2, _ => 1 };
            SettingsShowHiddenToggle.IsOn = s.ShowHiddenFiles;
            SettingsAutomationToggle.IsOn = s.EnableBackgroundAutomation;
            SettingsAlertBannersToggle.IsOn = s.ShowAutomationAlerts;

            for (int i = 0; i < SettingsDefaultTabBox.Items.Count; i++)
            {
                if (SettingsDefaultTabBox.Items[i] is string label &&
                    (label.Equals(s.DefaultTab, StringComparison.OrdinalIgnoreCase) ||
                     s.DefaultTab == "Health" && label == "System Health"))
                {
                    SettingsDefaultTabBox.SelectedIndex = i;
                    break;
                }
            }

            SettingsDataPathText.Text = $"{AppSettingsStore.DataDirectory}  ·  {AutomationService.ReportsDirectory}";
        }
        finally
        {
            _loadingSettingsUi = false;
        }
    }

    private void SettingsTheme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || SettingsThemeBox.SelectedIndex < 0) return;
        AppSettingsStore.Current.Theme = (AppThemeChoice)SettingsThemeBox.SelectedIndex;
        AppSettingsStore.Save();
        ApplyThemeAndBackdrop();
    }

    private void SettingsBackdrop_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || SettingsBackdropBox.SelectedIndex < 0) return;
        AppSettingsStore.Current.Backdrop = (AppBackdropChoice)SettingsBackdropBox.SelectedIndex;
        AppSettingsStore.Save();
        ApplyThemeAndBackdrop();
    }

    private void SettingsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || SettingsAccentTintToggle == null) return;
        var s = AppSettingsStore.Current;
        s.UseAccentTint = SettingsAccentTintToggle.IsOn;
        s.ExpandSidebarOnLaunch = SettingsSidebarToggle.IsOn;
        s.ShowHiddenFiles = SettingsShowHiddenToggle.IsOn;
        s.EnableBackgroundAutomation = SettingsAutomationToggle.IsOn;
        s.ShowAutomationAlerts = SettingsAlertBannersToggle.IsOn;
        AppSettingsStore.Save();

        ApplyAccent();
        Navigation.PaneDisplayMode = s.ExpandSidebarOnLaunch
            ? NavigationViewPaneDisplayMode.Left
            : NavigationViewPaneDisplayMode.LeftCompact;
    }

    private bool _syncingStartup;

    private async Task ShowStartupStateAsync()
    {
        bool enabled = await AppSettingsStore.IsLaunchAtStartupEnabledAsync();
        _syncingStartup = true;
        SettingsStartupToggle.IsOn = enabled;
        _syncingStartup = false;
    }

    private async void SettingsStartup_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi || _syncingStartup) return;
        bool wanted = SettingsStartupToggle.IsOn;
        var problem = await AppSettingsStore.SetLaunchAtStartupAsync(wanted);
        SettingsActionStatusText.Text = problem
            ?? (wanted ? "CrispHaze added to Windows startup." : "CrispHaze removed from Windows startup.");
        if (problem != null) await ShowStartupStateAsync();
    }

    private void RestartElevated_Click(object sender, RoutedEventArgs e) => AppEnvironment.RestartElevated();

    private void SettingsDefaultTab_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || SettingsDefaultTabBox.SelectedItem is not string label) return;
        AppSettingsStore.Current.DefaultTab = label == "System Health" ? "Health" : label;
        AppSettingsStore.Save();
    }

    private void SettingsRefreshRate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || SettingsRefreshRateBox.SelectedIndex < 0) return;
        AppSettingsStore.Current.LiveRefreshMs = SettingsRefreshRateBox.SelectedIndex switch { 0 => 1000, 2 => 5000, _ => 2000 };
        AppSettingsStore.Save();
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppSettingsStore.DataDirectory);
        OpenPathInShell(AppSettingsStore.DataDirectory);
    }

    private void OpenReportsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AutomationService.ReportsDirectory);
        OpenPathInShell(AutomationService.ReportsDirectory);
    }

    private void ClearAppIconCache_Click(object sender, RoutedEventArgs e)
    {
        AppIconCache.Clear();
        SettingsActionStatusText.Text = "Application icon cache cleared.";
    }

    private async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        var confirm = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            Title = "Reset settings to defaults?",
            Content = "Theme, backdrop, refresh interval, and preference toggles will return to their default values.",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            XamlRoot = SettingsPage.XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        AppSettingsStore.ResetToDefaults();
        Navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
        ApplyThemeAndBackdrop();
        ShowSettings();
        SettingsActionStatusText.Text = "Settings restored to defaults.";
    }
}
