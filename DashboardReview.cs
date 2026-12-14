using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static CleanApp.SystemData;

namespace CleanApp;

public sealed partial class MainWindow
{
    private List<Software>? _apps;
    private ScanResult? _results;
    private CancellationTokenSource? _scan;

    private async Task LoadSoftware()
    {
        try
        {
            var (apps, uninstallers) = await Task.Run(() => (UsageReview.SoftwareList(), ReadUninstallers()));
            if (_lifetime.IsCancellationRequested) return;
            _apps = apps;
            _uninstallers = uninstallers;
            int old = apps.Count(a => a.Days >= 30);
            AppsSummary.Text = $"{old} {(old == 1 ? "app" : "apps")} with last recorded launch 30+ days ago   ·   {apps.Count(a => a.Last == null)} unknown   ·   {apps.Count} installed";
            ShowApps();
        }
        catch (Exception) { AppsSummary.Text = "Software inventory unavailable"; }
    }

    private static bool Toggle(StackPanel panel, FontIcon arrow)
    {
        bool open = panel.Visibility != Visibility.Visible;
        panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        arrow.Glyph = open ? "\uE70E" : "\uE70D";
        return open;
    }
    private void Reveal(FrameworkElement header)
    {
        PageScroll.UpdateLayout();
        var y = header.TransformToVisual(PageScroll).TransformPoint(default).Y;
        PageScroll.ChangeView(null, PageScroll.VerticalOffset + y - 20, null, true);
    }
    private void Apps_Click(object sender, RoutedEventArgs args)
    {
        if (Toggle(AppPanel, AppsArrow))
        {
            ShowApps();
            Reveal(AppsButton);
        }
    }
    private void AppFilter_Changed(object sender, SelectionChangedEventArgs e) => ShowApps();
    private void ShowApps()
    {
        if (_apps == null || AppPanel.Visibility != Visibility.Visible) return;
        var matches = _apps.Where(a => AppAge.SelectedIndex switch
        {
            0 => a.Days >= 30, 1 => a.Days >= 90, 2 => a.Last != null, _ => a.Last == null
        }).ToList();
        ShowPage(AppResults, matches, app =>
        {
            var grid = Columns(38, -1, 0, 0, 12);
            grid.ColumnSpacing = 12;

            var iconBadge = CreateAppIconBadge(string.IsNullOrEmpty(app.IconPath) ? ApplicationsService.ResolveAppIconByName(app.Name) : app.IconPath);
            var panel = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var title = Text(app.Name, size: 13.5);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            panel.Children.Add(title);
            if (!string.IsNullOrEmpty(app.Publisher))
                panel.Children.Add(Text(app.Publisher, true, 12));

            var ageText = Text(app.Age, true, 12);
            ageText.VerticalAlignment = VerticalAlignment.Center;

            _uninstallers.TryGetValue(app.Name, out var uninstaller);
            var uninstallButton = new Button
            {
                Content = "Uninstall",
                Padding = new Thickness(12, 4, 12, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = uninstaller != null ? Visibility.Visible : Visibility.Collapsed
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(uninstallButton, $"Uninstall {app.Name}");
            ToolTipService.SetToolTip(uninstallButton, $"Uninstall {app.Name}");

            Place(grid, iconBadge, panel, ageText, uninstallButton, Icon("\uE76C", 11));
            var button = CreateSpacedCardButton(grid);
            if (uninstaller != null)
            {
                uninstallButton.Click += async (_, _) => await UninstallUnusedAppAsync(uninstaller, uninstallButton);
                var menu = new MenuFlyout();
                var uninstallItem = new MenuFlyoutItem { Text = "Uninstall", Icon = new FontIcon { Glyph = "\uE74D" } };
                uninstallItem.Click += async (_, _) => await UninstallUnusedAppAsync(uninstaller, uninstallButton);
                menu.Items.Add(uninstallItem);
                button.ContextFlyout = menu;
            }
            button.Click += async (_, _) =>
            {
                var details = new List<Detail> { new("Last recorded launch", app.Last?.ToString("f") ?? "Unknown"), new("Days since launch", app.Days?.ToString() ?? "Unknown") };
                if (app.Version.Length > 0) details.Add(new("Version", app.Version));
                if (app.Publisher.Length > 0) details.Add(new("Publisher", app.Publisher));
                if (app.Bytes > 0) details.Add(new("Estimated size", Size(app.Bytes)));
                if (app.Location.Length > 0) details.Add(new("Location", app.Location));
                await Details(app.Name, details);
            };
            return button;
        }, 0);
    }
    private Dictionary<string, InstalledAppInfo> _uninstallers = new(StringComparer.OrdinalIgnoreCase);

    // Apps the "Unused software" list can offer to uninstall: Store packages, or programs
    // that register an uninstall command. System components never appear in that list.
    private static Dictionary<string, InstalledAppInfo> ReadUninstallers()
    {
        Dictionary<string, InstalledAppInfo> map = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var app in ApplicationsService.ReadInstalledApps())
            {
                bool removable = app.IsStoreApp
                    ? !string.IsNullOrEmpty(app.StorePackageFullName)
                    : !string.IsNullOrWhiteSpace(app.UninstallCommand) || !string.IsNullOrWhiteSpace(app.QuietUninstallCommand);
                if (removable) map.TryAdd(app.Name, app);
            }
        }
        catch (Exception) { }
        return map;
    }

    private async Task UninstallUnusedAppAsync(InstalledAppInfo app, Button source)
    {
        var confirm = new ContentDialog
        {
            Title = $"Uninstall {app.Name}?",
            Content = new TextBlock
            {
                Text = app.IsStoreApp
                    ? $"{app.Name} will be removed from this PC."
                    : $"The uninstaller for {app.Name} will open. Follow its steps to finish removing it.",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = Dashboard.XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        source.IsEnabled = false;
        source.Content = "Uninstalling…";
        try
        {
            var (ok, message) = await ApplicationsService.RunUninstallerAsync(app);
            if (_lifetime.IsCancellationRequested) return;
            if (!ok) await Details("Uninstall result", [new Detail(app.Name, message)]);
        }
        catch (Exception ex)
        {
            await Details("Uninstall result", [new Detail(app.Name, ex.Message)]);
        }
        finally
        {
            if (!_lifetime.IsCancellationRequested)
            {
                source.IsEnabled = true;
                source.Content = "Uninstall";
            }
        }
        if (_lifetime.IsCancellationRequested) return;
        await LoadSoftware();
        if (_appsLoaded) _ = ReloadApplicationsAsync();
    }

    private void Tips_Click(object sender, RoutedEventArgs args)
    {
        if (Toggle(TipsPanel, TipsArrow))
        {
            if (_results == null && _scan == null) BeginScan();
            Reveal(TipsButton);
        }
        else _scan?.Cancel();
    }
    private void Scan_Click(object sender, RoutedEventArgs args)
    {
        if (_scan != null) _scan.Cancel();
        else BeginScan();
    }
    private async void BeginScan()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scan = source;
        _results = null;
        FileResults.Children.Clear();
        ScanButton.Content = "Cancel";
        ScanStatus.Text = "Checking local drives…";
        var progress = new Progress<string>(message =>
        {
            if (_scan == source && !source.IsCancellationRequested) ScanStatus.Text = message;
        });
        try
        {
            _results = await Task.Run(() =>
            {
                var roots = DiskData.Roots();
                if (roots.Length == 0) throw new IOException("No accessible local volumes");
                return UsageReview.Scan(roots, source.Token, progress);
            }, source.Token);
            if (!source.IsCancellationRequested) ShowFiles();
        }
        catch (OperationCanceledException) { ScanStatus.Text = "Scan cancelled"; }
        catch (IOException) { ScanStatus.Text = "A drive could not be read. Try scanning again."; }
        catch (UnauthorizedAccessException) { ScanStatus.Text = "Drive access unavailable"; }
        finally
        {
            _scan = null;
            ScanButton.Content = "Rescan";
        }
    }

    private void FileFilter_Changed(object sender, SelectionChangedEventArgs e) => ShowFiles();
    private void ShowFiles()
    {
        if (_results == null) return;
        long bytes = (Minimum.SelectedIndex switch { 1 => 500, 2 => 1024, 3 => 5120, _ => 100 }) * MiB;
        int days = Age.SelectedIndex switch { 1 => 30, 2 => 90, 3 => 365, _ => 0 };
        var cutoff = DateTime.Today.AddDays(-days);
        int kind = Kind.SelectedIndex;
        var matches = _results.Items.Where(i => i.Bytes >= bytes && (days == 0 || i.Last.Date <= cutoff) &&
            (kind == 0 || i.Folder == (kind == 2))).ToList();
        ScanStatus.Text = $"{matches.Count:N0} matches   ·   {_results.Files:N0} files checked   ·   {_results.Skipped:N0} skipped";
        ShowPage(FileResults, matches, item =>
        {
            string type = item.Folder ? "Folder" : "File";
            return ResultRow(Path.GetFileName(item.Path), $"{type}   ·   {item.Last:d}   ·   {item.Path}", Size(item.Bytes),
                () => Details(Path.GetFileName(item.Path), [new("Type", type), new("Size", Size(item.Bytes)), new("Latest file activity", item.Last.ToString("f")), new("Location", item.Path)]));
        }, 0);
    }

    private Button ResultRow(string name, string subtitle, string value, Func<Task> click)
    {
        var grid = Columns(-1, 0, 12);
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(Text(name));
        if (subtitle != "") panel.Children.Add(Text(subtitle, true, 12));
        Place(grid, panel, Text(value), Icon("\uE76C", 11));
        var button = RowButton(grid);
        button.Click += async (_, _) => await click();
        return button;
    }

    private void ShowPage<T>(StackPanel target, List<T> items, Func<T, Button> render, int start)
    {
        const int count = 15;
        bool restore = KeyboardFocus.Inside(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(target.XamlRoot) as DependencyObject, target);
        target.Children.Clear();
        if (items.Count == 0) target.Children.Add(Text("No matching items. Try a different filter.", true));
        if (items.Count > count)
        {
            var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 4, 0, 8) };
            var previous = new Button { Content = "Previous", IsEnabled = start > 0 };
            var next = new Button { Content = "Next", IsEnabled = start + count < items.Count };
            previous.Click += (_, _) => ShowPage(target, items, render, start - count);
            next.Click += (_, _) => ShowPage(target, items, render, start + count);
            pager.Children.Add(previous);
            pager.Children.Add(Text($"{start + 1}–{Math.Min(start + count, items.Count)} of {items.Count:N0}", true));
            pager.Children.Add(next);
            target.Children.Add(pager);
        }
        foreach (var item in items.Skip(start).Take(count)) target.Children.Add(render(item));
        if (restore) KeyboardFocus.Move(target.Children.OfType<Button>().FirstOrDefault());
    }
}
