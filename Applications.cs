using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using static CrispHaze.SystemData;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _appsWorkCts;
    private bool _appsLoaded;
    private bool _appsCompact;

    private List<InstalledAppInfo> _installedApps = [];
    private List<StartupAppEntry> _startupApps = [];
    private List<PortableAppEntry> _portableApps = [];
    private List<AppUpdateEntry> _appUpdates = [];
    private List<AppCacheEntry> _appCaches = [];
    private List<LeftoverEntry> _appLeftovers = [];

    private static readonly Dictionary<string, ImageSource?> AppIconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim AppIconSlots = new(4);

    private void ApplicationsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 800;
        if (compact == _appsCompact) return;
        _appsCompact = compact;
        AppsRightColumn.Width = compact ? new GridLength(0) : new GridLength(0.92, GridUnitType.Star);
        Grid.SetColumn(AppsRightColumnPanel, compact ? 0 : 1);
        Grid.SetRow(AppsRightColumnPanel, compact ? 1 : 0);
    }

    private void ShowApplications()
    {
        if (!_appsLoaded)
        {
            _appsLoaded = true;
            _ = ReloadApplicationsAsync();
        }
    }

    private async void RefreshApps_Click(object sender, RoutedEventArgs e) => await ReloadApplicationsAsync();

    private async Task ReloadApplicationsAsync()
    {
        _appsWorkCts?.Cancel();
        _appsWorkCts?.Dispose();
        _appsWorkCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _appsWorkCts.Token;

        AppsHeroSubtitle.Text = "Scanning registry, Store apps, startup, and caches…";
        try
        {
            var result = await Task.Run(() =>
            {
                var installed = ApplicationsService.ReadInstalledApps();
                var startup = ApplicationsService.ReadStartupApps();
                var portable = ApplicationsService.ScanPortableApps(installed);
                var caches = ApplicationsService.ScanAppCaches();
                var leftovers = ApplicationsService.ScanLeftovers(installed);
                return (installed, startup, portable, caches, leftovers);
            }, token);

            if (token.IsCancellationRequested || _lifetime.IsCancellationRequested) return;

            _installedApps = result.installed;
            _startupApps = result.startup;
            _portableApps = result.portable;
            _appCaches = result.caches;
            _appLeftovers = result.leftovers;

            UpdateApplicationsHero();
            RenderActiveAppsTab();
        }
        catch (OperationCanceledException) { }
        catch { AppsHeroSubtitle.Text = "Unable to load application inventory."; }
    }

    private void UpdateApplicationsHero()
    {
        long totalDisk = _installedApps.Sum(a => a.DisplayBytes);
        int unused30 = _installedApps.Count(a => a.DaysSinceUse >= 30);
        int startupEnabled = _startupApps.Count(s => s.IsEnabled);

        AppsHeroDiskTotal.Text = Size(totalDisk);
        AppsHeroSubtitle.Text = $"{_installedApps.Count} installed  ·  {unused30} unused 30+ days  ·  {startupEnabled} startup enabled";
        AppsCountStat.Text = _installedApps.Count.ToString();
        AppsStartupStat.Text = $"{startupEnabled}/{_startupApps.Count}";
        AppsPortableStat.Text = _portableApps.Count.ToString();

        long cacheBytes = _appCaches.Sum(c => c.CacheBytes);
        long leftoverBytes = _appLeftovers.Sum(l => l.SizeBytes);
        AppsCleanupTotalText.Text = Size(cacheBytes + leftoverBytes);
        AppsCleanupSubtitle.Text = $"{_appCaches.Count} app caches ({Size(cacheBytes)})  ·  {_appLeftovers.Count} leftovers ({Size(leftoverBytes)})";
    }

    private void AppsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (AppsInstalledPanel == null) return;
        AppsInstalledPanel.Visibility = sender.SelectedItem == AppsInstalledTab ? Visibility.Visible : Visibility.Collapsed;
        AppsStartupPanel.Visibility = sender.SelectedItem == AppsStartupTab ? Visibility.Visible : Visibility.Collapsed;
        AppsUpdatesPanel.Visibility = sender.SelectedItem == AppsUpdatesTab ? Visibility.Visible : Visibility.Collapsed;
        AppsPortablePanel.Visibility = sender.SelectedItem == AppsPortableTab ? Visibility.Visible : Visibility.Collapsed;
        AppsLeftoversPanel.Visibility = sender.SelectedItem == AppsLeftoversTab ? Visibility.Visible : Visibility.Collapsed;
        RenderActiveAppsTab();
    }

    private void RenderActiveAppsTab()
    {
        if (AppsTabs.SelectedItem == AppsInstalledTab) RenderInstalledApps();
        else if (AppsTabs.SelectedItem == AppsStartupTab) RenderStartupApps();
        else if (AppsTabs.SelectedItem == AppsUpdatesTab) RenderUpdatesList();
        else if (AppsTabs.SelectedItem == AppsPortableTab) RenderPortableApps();
        else if (AppsTabs.SelectedItem == AppsLeftoversTab) RenderLeftoversOrCaches();
    }

    private void AppsFilter_Changed(object sender, RoutedEventArgs e) => RenderInstalledApps();

    private void RenderInstalledApps()
    {
        if (AppsInstalledRows == null) return;
        AppsInstalledRows.Children.Clear();

        string filter = AppsSearchBox.Text?.Trim() ?? "";
        IEnumerable<InstalledAppInfo> query = _installedApps;

        if (!string.IsNullOrEmpty(filter))
            query = query.Where(a => a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                     a.Publisher.Contains(filter, StringComparison.OrdinalIgnoreCase));

        int sortMode = AppsSortBox.SelectedIndex;
        if (sortMode == 3)
            query = query.Where(a => a.SupportsRepair);

        query = sortMode switch
        {
            1 => query.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            2 => query.OrderByDescending(a => a.DaysSinceUse ?? -1).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderByDescending(a => a.DisplayBytes).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
        };

        var visible = query.Take(80).ToList();
        if (visible.Count == 0)
        {
            AppsInstalledRows.Children.Add(Text(_installedApps.Count == 0 ? "Loading applications…" : "No matching applications found.", secondary: true));
            return;
        }

        foreach (var app in visible)
        {
            var row = Columns(38, -1, 100, 88);
            row.ColumnSpacing = 14;

            var iconBadge = CreateAppIconBadge(string.IsNullOrEmpty(app.IconPath) ? app.ExecutablePath : app.IconPath);

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var nameText = Text(app.Name, size: 13.5);
            nameText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            left.Children.Add(nameText);

            string meta = string.Join("  ·  ", new[]
            {
                string.IsNullOrEmpty(app.Publisher) ? null : app.Publisher,
                string.IsNullOrEmpty(app.Version) ? null : $"v{app.Version}"
            }.Where(s => s != null));
            if (!string.IsNullOrEmpty(meta))
                left.Children.Add(Text(meta, secondary: true, size: 11.5));

            var used = Text(app.LastUsedText, secondary: true, size: 12);
            used.VerticalAlignment = VerticalAlignment.Center;
            used.HorizontalAlignment = HorizontalAlignment.Right;

            var sizeText = Text(app.DisplayBytes > 0 ? Size(app.DisplayBytes) : "—", size: 13);
            sizeText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            sizeText.VerticalAlignment = VerticalAlignment.Center;
            sizeText.HorizontalAlignment = HorizontalAlignment.Right;

            Place(row, iconBadge, left, used, sizeText);

            var btn = CreateSpacedCardButton(row);
            btn.Click += async (_, _) => await ShowInstalledAppDialogAsync(app);
            AppsInstalledRows.Children.Add(btn);
        }
    }

    private Button CreateSpacedCardButton(FrameworkElement content) => new()
    {
        Content = content,
        Background = Brush("SubtleFillColorSecondaryBrush"),
        BorderBrush = Brush("CardStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14, 10, 14, 10),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };

    private Border CreateSpacedCardBorder(FrameworkElement content) => new()
    {
        Background = Brush("SubtleFillColorSecondaryBrush"),
        BorderBrush = Brush("CardStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14, 10, 14, 10),
        Child = content
    };

    private Border CreateAppIconBadge(string iconPath, string fallbackGlyph = "\uE71D")
    {
        var fallback = Icon(fallbackGlyph, 18);
        fallback.HorizontalAlignment = HorizontalAlignment.Center;
        fallback.VerticalAlignment = VerticalAlignment.Center;

        var img = new Image
        {
            Width = 28,
            Height = 28,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var host = new Grid { Children = { fallback, img } };
        var box = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(8),
            Background = Brush("SubtleFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = host
        };

        if (!string.IsNullOrEmpty(iconPath))
            _ = LoadAppIconAsync(iconPath, img, fallback);

        return box;
    }

    private static async Task LoadAppIconAsync(string path, Image target, FontIcon fallback)
    {
        if (AppIconCache.TryGetValue(path, out var cached))
        {
            if (cached != null)
            {
                target.Source = cached;
                fallback.Visibility = Visibility.Collapsed;
            }
            return;
        }

        await AppIconSlots.WaitAsync();
        try
        {
            if (AppIconCache.TryGetValue(path, out cached))
            {
                if (cached != null)
                {
                    target.Source = cached;
                    fallback.Visibility = Visibility.Collapsed;
                }
                return;
            }

            // The file check and the shell thumbnail are fetched on the thread pool; only the
            // BitmapImage (which must live on the UI thread) is created here.
            var (exists, image, thumbData) = await Task.Run(async () =>
            {
                if (!File.Exists(path)) return (false, false, (Windows.Storage.Streams.InMemoryRandomAccessStream?)null);
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                    return (true, true, null);
                var file = await StorageFile.GetFileFromPathAsync(path);
                using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 64);
                if (thumb == null) return (true, false, null);
                var copy = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await Windows.Storage.Streams.RandomAccessStream.CopyAsync(thumb, copy);
                copy.Seek(0);
                return (true, false, copy);
            });

            ImageSource? loaded = null;
            if (exists && image)
            {
                loaded = new BitmapImage(new Uri(path)) { DecodePixelWidth = 64 };
            }
            else if (thumbData != null)
            {
                using (thumbData)
                {
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(thumbData);
                    loaded = bmp;
                }
            }

            AppIconCache[path] = loaded;
            if (loaded != null)
            {
                target.Source = loaded;
                fallback.Visibility = Visibility.Collapsed;
            }
        }
        catch { AppIconCache[path] = null; }
        finally { AppIconSlots.Release(); }
    }

    private async void MeasureAppSizes_Click(object sender, RoutedEventArgs e)
    {
        if (_installedApps.Count == 0) return;
        AppsMeasureSizesButton.IsEnabled = false;
        AppsSizeMeasureStatus.Text = "Measuring actual folder sizes on disk…";
        var progress = new Progress<int>(done => AppsSizeMeasureStatus.Text = $"Measured {done} install directories…");

        try
        {
            await ApplicationsService.MeasureInstalledSizesAsync(_installedApps, progress, _lifetime.Token);
            AppsSizeMeasureStatus.Text = "Actual disk usage updated";
            UpdateApplicationsHero();
            if (AppsTabs.SelectedItem == AppsInstalledTab) RenderInstalledApps();
        }
        catch (OperationCanceledException) { }
        finally { AppsMeasureSizesButton.IsEnabled = true; }
    }

    private async Task ShowInstalledAppDialogAsync(InstalledAppInfo app)
    {
        if (!app.ActualDiskBytes.HasValue && !string.IsNullOrEmpty(app.InstallLocation) && Directory.Exists(app.InstallLocation))
        {
            app.ActualDiskBytes = await Task.Run(() => ApplicationsService.MeasureDirectoryBytes(app.InstallLocation));
            UpdateApplicationsHero();
            if (AppsTabs.SelectedItem == AppsInstalledTab) RenderInstalledApps();
        }

        var matchingCache = _appCaches.FirstOrDefault(c =>
            c.AppName.Contains(app.Name, StringComparison.OrdinalIgnoreCase) ||
            app.Name.Contains(c.AppName, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(app.Publisher) && c.AppName.Contains(app.Publisher, StringComparison.OrdinalIgnoreCase)));

        var stack = new StackPanel { Spacing = 10, MinWidth = 440 };
        void AddField(string label, string val)
        {
            if (string.IsNullOrWhiteSpace(val)) val = "Unavailable";
            var g = Columns(130, -1);
            g.ColumnSpacing = 14;
            var l = Text(label, secondary: true, size: 13);
            var v = Text(val, size: 13);
            v.TextWrapping = TextWrapping.Wrap;
            v.IsTextSelectionEnabled = true;
            Place(g, l, v);
            stack.Children.Add(g);
        }

        AddField("Publisher", app.Publisher);
        AddField("Version", app.Version);
        AddField("Package Type", app.IsStoreApp ? "Microsoft Store / MSIX" : "Win32 / Desktop");
        AddField("Actual Disk Usage", app.DisplayBytes > 0 ? Size(app.DisplayBytes) : "Unknown");
        AddField("Last Used", app.LastUsed.HasValue ? $"{app.LastUsedText} ({app.LastUsed:yyyy-MM-dd HH:mm})" : "Unknown");
        AddField("Install Directory", app.InstallLocation);
        AddField("Executable Path", app.ExecutablePath);
        AddField("Cache Detected", matchingCache != null ? $"{Size(matchingCache.CacheBytes)} ({matchingCache.FileCount} files)" : "None found");
        AddField("Repair Support", app.SupportsRepair ? "Supported" : "Not advertised by installer");

        var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        var statusText = Text("", secondary: true, size: 12);
        statusText.TextWrapping = TextWrapping.Wrap;

        if (!string.IsNullOrEmpty(app.InstallLocation) && Directory.Exists(app.InstallLocation))
        {
            var openDir = new Button { Content = "Open folder" };
            openDir.Click += (_, _) => OpenPathInShell(app.InstallLocation);
            actionsRow.Children.Add(openDir);
        }
        if (!string.IsNullOrEmpty(app.ExecutablePath) && File.Exists(app.ExecutablePath))
        {
            var openExe = new Button { Content = "Locate EXE" };
            openExe.Click += (_, _) => OpenPathInShell("/select,\"" + app.ExecutablePath + "\"", isExplorerArg: true);
            actionsRow.Children.Add(openExe);
        }
        bool showFootprint = false;
        var footprintBtn = new Button { Content = "Footprint" };
        ToolTipService.SetToolTip(footprintBtn, "Every folder this app uses, across drives");
        actionsRow.Children.Add(footprintBtn);
        if (matchingCache != null)
        {
            var cleanCacheBtn = new Button { Content = $"Clean cache ({Size(matchingCache.CacheBytes)})" };
            cleanCacheBtn.Click += async (_, _) =>
            {
                cleanCacheBtn.IsEnabled = false;
                var (freed, files) = await Task.Run(() => ApplicationsService.CleanCacheEntry(matchingCache));
                statusText.Text = $"Cleaned {files} cache file(s), freed {Size(freed)}.";
                _appCaches.Remove(matchingCache);
                UpdateApplicationsHero();
                RenderActiveAppsTab();
            };
            actionsRow.Children.Add(cleanCacheBtn);
        }

        if (actionsRow.Children.Count > 0) stack.Children.Add(actionsRow);
        stack.Children.Add(statusText);

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            Title = app.Name,
            Content = new ScrollViewer { MaxHeight = 460, Content = stack },
            PrimaryButtonText = "Uninstall",
            SecondaryButtonText = app.SupportsRepair ? "Repair" : "",
            CloseButtonText = "Close",
            XamlRoot = ApplicationsPage.XamlRoot
        };

        footprintBtn.Click += (_, _) => { showFootprint = true; dialog.Hide(); };
        var choice = await dialog.ShowAsync();
        if (showFootprint)
        {
            await ShowFootprint(app);
            return;
        }
        if (choice == ContentDialogResult.Primary)
        {
            // Drivers, runtimes and Microsoft components are often needed by Windows or other programs.
            bool important = System.Text.RegularExpressions.Regex.IsMatch($"{app.Name} {app.Publisher}",
                @"driver|chipset|firmware|redistributable|runtime|\.net|visual c\+\+|webview|directx|microsoft|intel|nvidia|amd |realtek",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!await SafetyGuard.Ask(ApplicationsPage.XamlRoot, $"Uninstall {app.Name}?", important
                    ? "This looks like a driver, runtime or system component. Removing it can stop Windows, hardware or other programs from working. Do you wish to continue?"
                    : "The app is removed from this PC. Do you wish to continue?")) return;
            AppsHeroSubtitle.Text = $"Uninstalling {app.Name}…";
            var (ok, msg) = await ApplicationsService.RunUninstallerAsync(app);
            if (!ok)
            {
                await Details("Uninstall Result", [new Detail(app.Name, msg)]);
                return;
            }

            // Refresh installed inventory and automatically detect leftover folders for this uninstalled app
            await ReloadApplicationsAsync();
            var targetedLeftovers = await Task.Run(() => ApplicationsService.ScanLeftovers(_installedApps, app.Name, app.Publisher));
            if (targetedLeftovers.Count > 0)
            {
                _appLeftovers = targetedLeftovers.Concat(_appLeftovers.Where(l => !targetedLeftovers.Any(t => t.Location.Equals(l.Location, StringComparison.OrdinalIgnoreCase)))).ToList();
                AppsTabs.SelectedItem = AppsLeftoversTab;
                AppsLeftoverModeBox.SelectedIndex = 1;
                AppsLeftoversStatus.Text = $"Found {targetedLeftovers.Count} leftover folder(s) from {app.Name}. Review before deleting.";
                RenderLeftoversOrCaches();
            }
        }
        else if (choice == ContentDialogResult.Secondary && app.SupportsRepair)
        {
            AppsHeroSubtitle.Text = $"Repairing {app.Name}…";
            var (_, msg) = await ApplicationsService.RunRepairAsync(app);
            await Details("Repair Result", [new Detail(app.Name, msg)]);
        }
    }

    private void RenderStartupApps()
    {
        if (AppsStartupRows == null) return;
        AppsStartupRows.Children.Clear();

        int enabled = _startupApps.Count(s => s.IsEnabled);
        AppsStartupSummary.Text = $"{enabled} enabled  ·  {_startupApps.Count - enabled} disabled  ·  {_startupApps.Count} total startup entries";

        foreach (var item in _startupApps)
        {
            var row = Columns(38, -1, 0);
            row.ColumnSpacing = 12;

            var iconBadge = CreateAppIconBadge(ApplicationsService.ResolveAppIconByName(item.Name, item.Command));

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var nameText = Text(item.Name, size: 13.5);
            nameText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            left.Children.Add(nameText);
            var cmd = Text($"{item.Scope}  ·  {item.Command}", secondary: true, size: 11.5);
            cmd.TextTrimming = TextTrimming.CharacterEllipsis;
            left.Children.Add(cmd);

            Place(row, iconBadge, left, StartupControl(item));
            AppsStartupRows.Children.Add(CreateSpacedCardBorder(row));
        }
    }

    // A Store package cannot write other apps' startup keys (its registry writes are private to the package),
    // and machine-wide entries need administrator rights. Those open Windows Settings instead.
    private FrameworkElement StartupControl(StartupAppEntry item)
    {
        if (AppEnvironment.IsPackaged || item.IsMachineWide && !AppEnvironment.IsElevated)
        {
            var manage = new HyperlinkButton { Content = item.IsEnabled ? "Enabled · Manage" : "Disabled · Manage", VerticalAlignment = VerticalAlignment.Center };
            ToolTipService.SetToolTip(manage, "Change this in Windows Settings > Apps > Startup");
            manage.Click += async (_, _) => await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:startupapps"));
            return manage;
        }

        var toggle = new ToggleSwitch { IsOn = item.IsEnabled, OnContent = "Enabled", OffContent = "Disabled", MinWidth = 0 };
        toggle.Toggled += (_, _) =>
        {
            if (toggle.IsOn == item.IsEnabled) return;
            if (ApplicationsService.SetStartupEnabled(item, toggle.IsOn)) UpdateApplicationsHero();
            else toggle.IsOn = item.IsEnabled; // Windows refused the change
        };
        return toggle;
    }

    private void AppsUpdatesCard_Click(object sender, RoutedEventArgs e)
    {
        AppsTabs.SelectedItem = AppsUpdatesTab;
        if (_appUpdates.Count == 0)
            _ = CheckUpdatesCoreAsync();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckUpdatesCoreAsync();

    private async Task CheckUpdatesCoreAsync()
    {
        AppsCheckUpdatesButton.IsEnabled = false;
        AppsUpdatesProgress.Visibility = Visibility.Visible;
        AppsUpdatesPanelStatus.Text = "Querying winget for available application updates…";
        AppsUpdatesCountText.Text = "…";

        var (updates, status) = await ApplicationsService.CheckWingetUpdatesAsync(_lifetime.Token);
        _appUpdates = updates;
        AppsUpdatesPanelStatus.Text = status;
        AppsUpdatesSubtitle.Text = status;
        AppsUpdatesCountText.Text = updates.Count.ToString();

        AppsUpdatesProgress.Visibility = Visibility.Collapsed;
        AppsCheckUpdatesButton.IsEnabled = true;
        RenderUpdatesList();
    }

    private void RenderUpdatesList()
    {
        if (AppsUpdatesRows == null) return;
        AppsUpdatesRows.Children.Clear();
        if (_appUpdates.Count == 0)
        {
            AppsUpdatesRows.Children.Add(Text("No pending updates loaded. Click Check updates to scan.", secondary: true));
            return;
        }

        foreach (var upd in _appUpdates)
        {
            var row = Columns(38, -1, 0, 0);
            row.ColumnSpacing = 12;

            var iconBadge = CreateAppIconBadge(ApplicationsService.ResolveAppIconByName(upd.Name));

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var title = Text(upd.Name, size: 13.5);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            left.Children.Add(title);
            left.Children.Add(Text($"{upd.PackageId}  ·  {upd.CurrentVersion} → {upd.AvailableVersion}", secondary: true, size: 11.5));

            var updateBtn = new Button { Content = "Update" };
            updateBtn.Click += async (_, _) =>
            {
                updateBtn.IsEnabled = false;
                updateBtn.Content = "Updating…";
                var (ok, msg) = await ApplicationsService.RunWingetUpgradeAsync(upd.PackageId, _lifetime.Token);
                AppsUpdatesPanelStatus.Text = msg;
                if (ok)
                {
                    _appUpdates.Remove(upd);
                    AppsUpdatesCountText.Text = _appUpdates.Count.ToString();
                    RenderUpdatesList();
                }
                else
                {
                    updateBtn.Content = "Retry";
                    updateBtn.IsEnabled = true;
                }
            };

            Place(row, iconBadge, left, Text(upd.Source, secondary: true, size: 11.5), updateBtn);
            AppsUpdatesRows.Children.Add(CreateSpacedCardBorder(row));
        }
    }

    private void RenderPortableApps()
    {
        if (AppsPortableRows == null) return;
        AppsPortableRows.Children.Clear();

        if (_portableApps.Count == 0)
        {
            AppsPortableRows.Children.Add(Text("No standalone portable executables detected in common folders. Use Scan folder… to check another directory.", secondary: true));
            return;
        }

        foreach (var p in _portableApps)
        {
            var row = Columns(38, -1, 88, 0);
            row.ColumnSpacing = 14;

            var iconBadge = CreateAppIconBadge(p.ExecutablePath);
            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var nameText = Text(p.Name, size: 13.5);
            nameText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            left.Children.Add(nameText);
            string used = p.LastUsed.HasValue ? $"  ·  Last used {p.LastUsed:yyyy-MM-dd}" : "";
            var sub = Text($"{p.ExecutablePath}{used}", secondary: true, size: 11.5);
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            left.Children.Add(sub);

            var sizeText = Text(Size(p.SizeBytes), size: 13);
            sizeText.VerticalAlignment = VerticalAlignment.Center;
            sizeText.HorizontalAlignment = HorizontalAlignment.Right;

            var launchBtn = new Button { Content = "Launch" };
            launchBtn.Click += (_, _) => OpenPathInShell(p.ExecutablePath);

            Place(row, iconBadge, left, sizeText, launchBtn);
            var btn = CreateSpacedCardButton(row);
            btn.Click += async (_, _) => await Details(p.Name,
            [
                new Detail("Folder", p.FolderPath),
                new Detail("Executable", p.ExecutablePath),
                new Detail("Disk Usage", Size(p.SizeBytes)),
                new Detail("Last Used", p.LastUsed?.ToString("yyyy-MM-dd HH:mm") ?? "Unknown")
            ]);
            AppsPortableRows.Children.Add(btn);
        }
    }

    private async void ScanPortableFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;

        AppsPortableSummary.Text = $"Scanning {folder.Path}…";
        var extra = await Task.Run(() => ApplicationsService.ScanPortableApps(_installedApps, folder.Path));
        foreach (var item in extra)
        {
            if (!_portableApps.Any(x => x.ExecutablePath.Equals(item.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                _portableApps.Add(item);
        }
        _portableApps = [.. _portableApps.OrderByDescending(p => p.SizeBytes)];
        AppsPortableSummary.Text = $"{_portableApps.Count} portable application(s) found (including {folder.Path}).";
        UpdateApplicationsHero();
        RenderPortableApps();
    }

    private void AppsCleanupCard_Click(object sender, RoutedEventArgs e)
    {
        AppsTabs.SelectedItem = AppsLeftoversTab;
        RenderLeftoversOrCaches();
    }

    private void AppsLeftoverMode_Changed(object sender, SelectionChangedEventArgs e) => RenderLeftoversOrCaches();

    private async void RescanLeftovers_Click(object sender, RoutedEventArgs e)
    {
        AppsScanLeftoversButton.IsEnabled = false;
        AppsLeftoversStatus.Text = "Scanning application caches and orphaned folders…";
        var (caches, leftovers) = await Task.Run(() => (ApplicationsService.ScanAppCaches(), ApplicationsService.ScanLeftovers(_installedApps)));
        _appCaches = caches;
        _appLeftovers = leftovers;
        AppsLeftoversStatus.Text = $"Found {_appCaches.Count} app cache folders and {_appLeftovers.Count} potential leftover directories.";
        UpdateApplicationsHero();
        RenderLeftoversOrCaches();
        AppsScanLeftoversButton.IsEnabled = true;
    }

    private void RenderLeftoversOrCaches()
    {
        if (AppsLeftoversRows == null) return;
        AppsLeftoversRows.Children.Clear();
        bool showCaches = AppsLeftoverModeBox.SelectedIndex == 0;
        AppsCleanAllCachesButton.Visibility = showCaches ? Visibility.Visible : Visibility.Collapsed;

        if (showCaches)
        {
            if (_appCaches.Count == 0)
            {
                AppsLeftoversRows.Children.Add(Text("No significant application caches found.", secondary: true));
                return;
            }
            foreach (var c in _appCaches)
            {
                var row = Columns(38, -1, 0, 0);
                row.ColumnSpacing = 12;

                var iconBadge = CreateAppIconBadge(ApplicationsService.ResolveAppIconByName(c.AppName));
                var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var title = Text(c.AppName, size: 13.5);
                title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                left.Children.Add(title);
                left.Children.Add(Text($"{c.CacheDirectories.Count} cache folder(s)  ·  {c.FileCount} files", secondary: true, size: 11.5));

                var cleanBtn = new Button { Content = "Clean" };
                cleanBtn.Click += async (_, _) =>
                {
                    cleanBtn.IsEnabled = false;
                    var (freed, files) = await Task.Run(() => ApplicationsService.CleanCacheEntry(c));
                    AppsLeftoversStatus.Text = $"Cleaned {c.AppName}: freed {Size(freed)} ({files} files).";
                    _appCaches.Remove(c);
                    UpdateApplicationsHero();
                    RenderLeftoversOrCaches();
                };

                Place(row, iconBadge, left, Text(Size(c.CacheBytes), size: 13), cleanBtn);
                AppsLeftoversRows.Children.Add(CreateSpacedCardBorder(row));
            }
        }
        else
        {
            if (_appLeftovers.Count == 0)
            {
                AppsLeftoversRows.Children.Add(Text("No orphaned leftover application folders detected.", secondary: true));
                return;
            }
            foreach (var l in _appLeftovers)
            {
                var row = Columns(38, -1, 0, 0);
                row.ColumnSpacing = 12;

                var iconBadge = CreateAppIconBadge("", "\uE8B7");
                var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var title = Text(l.Name, size: 13.5);
                title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                left.Children.Add(title);
                var pathText = Text($"{l.Location}  ·  {l.Reason}", secondary: true, size: 11.5);
                pathText.TextTrimming = TextTrimming.CharacterEllipsis;
                left.Children.Add(pathText);

                var removeBtn = new Button { Content = "Delete" };
                removeBtn.Click += async (_, _) =>
                {
                    var confirm = new ContentDialog
                    {
                        RequestedTheme = ThemeBrushes.ActualTheme,
                        Title = $"Delete leftover '{l.Name}'?",
                        Content = $"This will permanently delete the folder and its contents ({Size(l.SizeBytes)}):\n{l.Location}",
                        PrimaryButtonText = "Delete",
                        CloseButtonText = "Cancel",
                        XamlRoot = ApplicationsPage.XamlRoot
                    };
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                    if (!await SafetyGuard.ConfirmPaths(ApplicationsPage.XamlRoot, new[] { l.Location }, "Deleting")) return;

                    if (await Task.Run(() => ApplicationsService.DeleteLeftoverFolder(l.Location)))
                    {
                        AppsLeftoversStatus.Text = $"Removed {l.Location}.";
                        _appLeftovers.Remove(l);
                        UpdateApplicationsHero();
                        RenderLeftoversOrCaches();
                    }
                    else
                    {
                        AppsLeftoversStatus.Text = $"Could not remove {l.Location} (in use or access denied).";
                    }
                };

                Place(row, iconBadge, left, Text(Size(l.SizeBytes), size: 13), removeBtn);
                var btn = CreateSpacedCardButton(row);
                btn.Click += (_, _) => OpenPathInShell(l.Location);
                AppsLeftoversRows.Children.Add(btn);
            }
        }
    }

    private async void CleanAllCaches_Click(object sender, RoutedEventArgs e)
    {
        if (_appCaches.Count == 0) return;
        AppsCleanAllCachesButton.IsEnabled = false;
        long totalFreed = 0;
        int totalFiles = 0;
        var list = _appCaches.ToList();

        await Task.Run(() =>
        {
            foreach (var c in list)
            {
                var (f, n) = ApplicationsService.CleanCacheEntry(c);
                totalFreed += f;
                totalFiles += n;
            }
        });

        _appCaches = await Task.Run(ApplicationsService.ScanAppCaches);
        AppsLeftoversStatus.Text = $"Cleaned {totalFiles} cache file(s), freed {Size(totalFreed)}.";
        UpdateApplicationsHero();
        RenderLeftoversOrCaches();
        AppsCleanAllCachesButton.IsEnabled = true;
    }

    private static void OpenPathInShell(string pathOrArgs, bool isExplorerArg = false)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = isExplorerArg ? "explorer.exe" : pathOrArgs,
                Arguments = isExplorerArg ? pathOrArgs : "",
                UseShellExecute = true
            });
        }
        catch { }
    }
}
