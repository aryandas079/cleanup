using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using static CrispHaze.SystemData;

namespace CrispHaze;

// What changed, Recovery, System timeline, App footprint and the Ctrl+K palette.
// Each one is a dialog reached from a small link or button, so the pages stay as they were.
public sealed partial class MainWindow
{
    private bool _sheetOpen;

    private void InitializeInsights()
    {
        _ = Task.Run(() =>
        {
            try { ScanHistory.SampleAllDrives(); } catch { }
            try { Quarantine.PurgeExpired(); } catch { }
        }).ContinueWith(_ => DispatcherQueue.TryEnqueue(UpdateRecoveryLink), TaskScheduler.Default);
    }

    private async void UpdateRecoveryLink()
    {
        var (count, bytes) = await Task.Run(() => { try { return Quarantine.Summary(); } catch { return (0, 0L); } });
        if (_lifetime.IsCancellationRequested) return;
        RecoveryLink.Content = $"Recovery  ·  {Size(bytes)}";
        RecoveryLink.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveScanSnapshot(string root, Dictionary<string, (long Bytes, int Skipped)> totals) => _ = Task.Run(() =>
    {
        ScanSnapshot snapshot;
        lock (totals) snapshot = ScanHistory.Capture(root, totals);
        ScanHistory.Save(snapshot);
    });

    private static Task<string?> FolderWarning(string folder) =>
        Task.Run(() => Dependencies.FolderWarning(folder, CancellationToken.None));

    // ---- Shared dialog pieces ----

    private async Task<ContentDialogResult> ShowSheet(ContentDialog dialog)
    {
        if (_sheetOpen) return ContentDialogResult.None;
        _sheetOpen = true;
        dialog.RequestedTheme = ThemeBrushes.ActualTheme;
        dialog.XamlRoot = Navigation.XamlRoot;
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;
        try { return await dialog.ShowAsync(); }
        catch (COMException) { return ContentDialogResult.None; } // another dialog is open
        finally { _sheetOpen = false; }
    }

    private static StackPanel WithInfo(FrameworkElement content, string info)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        content.VerticalAlignment = VerticalAlignment.Center;
        if (content is TextBlock t) t.TextWrapping = TextWrapping.NoWrap;
        row.Children.Add(content);
        row.Children.Add(new InfoTip(info) { VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private static TextBlock Para(string text, bool secondary = false, double size = 14)
    {
        var block = Text(text, secondary, size);
        block.TextWrapping = TextWrapping.Wrap;
        block.TextTrimming = TextTrimming.None;
        return block;
    }

    private static TextBlock Heading(string text)
    {
        var block = Text(text, false, 15);
        block.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        block.Margin = new Thickness(0, 14, 0, 2);
        return block;
    }

    // Title over subtitle, value on the right. Clickable when an action is given.
    private FrameworkElement Line(string title, string subtitle, string value, Action? click = null, string? glyph = null)
    {
        var grid = Columns(glyph == null ? 0.01 : 22, -1, 0);
        grid.ColumnSpacing = 12;
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var name = Text(title, false, 13.5);
        name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        text.Children.Add(name);
        if (subtitle.Length > 0) text.Children.Add(Text(subtitle, true, 12));
        var amount = Text(value, false, 13.5);
        Place(grid, glyph == null ? new Border() : Icon(glyph, 15), text, amount);
        ToolTipService.SetToolTip(grid, subtitle.Length > 0 ? subtitle : title);
        if (click == null)
        {
            grid.Padding = new Thickness(8, 5, 8, 5);
            return grid;
        }
        var button = RowButton(grid);
        AutomationProperties.SetName(button, $"{title}  {value}");
        button.Click += (_, _) => click();
        return button;
    }

    private static ScrollViewer Scroll(UIElement content, double height = 460) =>
        new() { Content = content, MaxHeight = height, Padding = new Thickness(0, 0, 14, 0), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private static string Signed(long bytes) => (bytes >= 0 ? "+" : "−") + Size(Math.Abs(bytes));

    private static string When(DateTime utc) => utc.ToLocalTime().ToString("d MMM, h:mm tt");

    // ---- What changed / Where did my space go ----

    private void WhatChanged_Click(object sender, RoutedEventArgs e) => _ = ShowWhatChanged(_activeDisk?.Root);

    private async Task ShowWhatChanged(string? root = null)
    {
        root ??= _activeDisk?.Root ?? Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var drive = root.TrimEnd('\\');
        var (diff, drop) = await Task.Run(() =>
        {
            var (latest, previous) = ScanHistory.LatestPair(root);
            var diff = latest != null && previous != null ? ScanHistory.Compare(previous, latest) : null;
            return (diff, ScanHistory.LargestRecentDrop(root, TimeSpan.FromDays(14)));
        });

        var panel = new StackPanel { Spacing = 4, MinWidth = 520 };
        string? jump = null;
        if (diff != null)
        {
            long used = diff.UsedDelta;
            panel.Children.Add(Para(Math.Abs(used) < 64L * 1024 * 1024
                ? $"Used space on {drive} barely changed between {When(diff.Before.TakenUtc)} and {When(diff.After.TakenUtc)}."
                : $"Used space on {drive} {(used > 0 ? "grew" : "shrank")} by {Size(Math.Abs(used))} between {When(diff.Before.TakenUtc)} and {When(diff.After.TakenUtc)}.", size: 16));
            if (Math.Abs(diff.HiddenDelta) >= 1024L * 1024 * 1024)
                panel.Children.Add(WithInfo(Para($"{Size(Math.Abs(diff.HiddenDelta))} of that is outside the scan", true, 13), "Restore points, the page file, hibernation and protected folders are not readable by the scan."));
        }
        else panel.Children.Add(WithInfo(Para($"No earlier scan of {drive} yet", size: 15), "Each full scan is saved. Scan again later to see what changed."));

        if (drop is { } fall && fall.From.Free - fall.To.Free >= 1024L * 1024 * 1024)
        {
            var text = $"Free space fell by {Size(fall.From.Free - fall.To.Free)} between {When(fall.From.Utc)} and {When(fall.To.Utc)}.";
            if (diff == null || fall.To.Utc > diff.After.TakenUtc.AddHours(1)) text += " Scan again to see which folders explain it.";
            var line = Para(text, true, 13);
            line.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(line);
        }

        ContentDialog dialog = new() { Title = $"What changed on {drive}", CloseButtonText = "Close", PrimaryButtonText = "Scan now" };
        void Rows(string title, List<FolderChange> changes)
        {
            if (changes.Count == 0) return;
            panel.Children.Add(Heading(title));
            foreach (var change in changes)
            {
                var path = change.Path;
                var parent = Path.GetDirectoryName(path) ?? "";
                var note = change.IsNew ? "New folder  ·  " : change.IsGone ? "Removed  ·  " : "";
                panel.Children.Add(Line(Path.GetFileName(path), note + parent, Signed(change.Delta), () => { jump = path; dialog.Hide(); }));
            }
        }
        if (diff != null)
        {
            Rows("Grew", diff.Grew);
            Rows("Shrank", diff.Shrank);
            if (diff.Grew.Count == 0 && diff.Shrank.Count == 0)
                panel.Children.Add(Para("No folder changed by more than 64 MB.", true, 13));
        }
        dialog.Content = Scroll(panel);
        var result = await ShowSheet(dialog);
        if (jump != null) OpenStorageAt(Directory.Exists(jump) ? jump : Path.GetDirectoryName(jump) ?? root);
        else if (result == ContentDialogResult.Primary)
        {
            _driveSizes.Remove(root);
            OpenStorageAt(root);
        }
    }

    // ---- Recovery center ----

    private void Recovery_Click(object sender, RoutedEventArgs e) => _ = ShowRecovery();

    private async Task ShowRecovery()
    {
        var panel = new StackPanel { Spacing = 6, MinWidth = 560 };
        var dialog = new ContentDialog { Title = "Recovery", CloseButtonText = "Close", Content = Scroll(panel) };
        var status = Para("", true, 13);

        // A destructive button asks twice: the first press turns it into a confirm.
        Button Confirming(string label, string confirm, Func<Task> run)
        {
            var button = new Button { Content = label };
            Microsoft.UI.Dispatching.DispatcherQueueTimer? reset = null;
            button.Click += async (_, _) =>
            {
                if ((string)button.Content != confirm)
                {
                    button.Content = confirm;
                    button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
                    reset = DispatcherQueue.CreateTimer();
                    reset.Interval = TimeSpan.FromSeconds(4);
                    reset.IsRepeating = false;
                    reset.Tick += (_, _) => { button.Content = label; button.ClearValue(FrameworkElement.StyleProperty); };
                    reset.Start();
                    return;
                }
                reset?.Stop();
                button.IsEnabled = false;
                await run();
            };
            return button;
        }

        async Task Render()
        {
            var batches = await Task.Run(() => { try { return Quarantine.Batches(); } catch { return []; } });
            panel.Children.Clear();
            var summary = Columns(-1, 0);
            Place(summary, WithInfo(Para(batches.Count == 0
                ? "Nothing to restore"
                : $"{Size(batches.Sum(b => b.Bytes))} in {batches.Count} {(batches.Count == 1 ? "cleanup" : "cleanups")}", true, 13),
                $"Cleaned files stay here for {Quarantine.RetentionDays} days, then they are deleted for good."));
            if (batches.Count > 0)
            {
                var empty = Confirming("Empty Recovery", "Delete everything for good", async () =>
                {
                    var (deleted, bytes) = await Task.Run(() => Quarantine.Purge(batches.SelectMany(b => b.Entries).ToList()));
                    status.Text = $"Deleted {deleted:N0} files for good, {Size(bytes)} freed.";
                    await Render();
                });
                Grid.SetColumn(empty, 1);
                summary.Children.Add(empty);
            }
            panel.Children.Add(summary);
            panel.Children.Add(status);
            foreach (var batch in batches)
            {
                var row = Columns(-1, 0, 0);
                row.ColumnSpacing = 8;
                row.Padding = new Thickness(0, 6, 0, 6);
                var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                var name = Text(batch.Label, false, 13.5);
                name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                ToolTipService.SetToolTip(name, batch.Label);
                info.Children.Add(name);
                info.Children.Add(Text($"{batch.Entries.Count:N0} {(batch.Entries.Count == 1 ? "file" : "files")}  ·  {Size(batch.Bytes)}  ·  " +
                    $"cleaned {When(batch.DeletedUtc)}  ·  kept until {batch.ExpiresUtc.ToLocalTime():d MMM}", true, 12));
                var restore = new Button { Content = "Restore" };
                AutomationProperties.SetName(restore, $"Restore {batch.Label}");
                restore.Click += async (_, _) =>
                {
                    restore.IsEnabled = false;
                    var (restored, failed) = await Task.Run(() => Quarantine.Restore(batch.Entries));
                    status.Text = $"Restored {restored:N0} {(restored == 1 ? "file" : "files")} to where they were" + (failed > 0 ? $". {failed:N0} could not be restored." : ".");
                    _driveSizes.Remove(Path.GetPathRoot(batch.Entries[0].Original) ?? "");
                    await Render();
                };
                var purge = Confirming("Delete now", "Delete for good", async () =>
                {
                    var (deleted, bytes) = await Task.Run(() => Quarantine.Purge(batch.Entries));
                    status.Text = $"Deleted {deleted:N0} files for good, {Size(bytes)} freed.";
                    await Render();
                });
                Place(row, info, restore, purge);
                panel.Children.Add(row);
            }
        }

        await Render();
        await ShowSheet(dialog);
        UpdateRecoveryLink();
    }

    // ---- System timeline ----

    private void Timeline_Click(object sender, RoutedEventArgs e) => _ = ShowTimeline();

    private async Task ShowTimeline()
    {
        var filter = new ComboBox { MinWidth = 170 };
        AutomationProperties.SetName(filter, "Show events");
        filter.Items.Add("Everything");
        foreach (var kind in Timeline.Kinds) filter.Items.Add(kind);
        filter.SelectedIndex = 0;
        var list = new StackPanel { Spacing = 2, MinWidth = 560 };
        list.Children.Add(Para("Reading event history…", true, 13));
        var body = new StackPanel { Spacing = 10 };
        var top = Columns(-1, 0);
        Place(top, WithInfo(Para("Last 60 days", true, 13), "Installs, storage changes, cleanups, crashes and slow boots."), filter);
        body.Children.Add(top);
        body.Children.Add(Scroll(list, 440));
        var dialog = new ContentDialog { Title = "System timeline", CloseButtonText = "Close", Content = body };

        List<TimelineEvent> events = [];
        void Render()
        {
            list.Children.Clear();
            var kind = filter.SelectedIndex > 0 ? (string)filter.SelectedItem : null;
            var shown = events.Where(e => kind == null || e.Kind == kind).ToList();
            if (shown.Count == 0) list.Children.Add(Para("Nothing recorded for this period.", true, 13));
            foreach (var day in shown.GroupBy(e => e.When.Date))
            {
                var label = Text(day.Key == DateTime.Today ? "Today" : day.Key == DateTime.Today.AddDays(-1) ? "Yesterday" : day.Key.ToString("dddd, d MMMM"), true, 12);
                label.Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 12, 0, 2);
                list.Children.Add(label);
                foreach (var item in day)
                    list.Children.Add(Line(item.Title, item.Detail, item.When.ToString("h:mm tt"), glyph: item.Kind switch
                    {
                        "Installs" => "\uE896",
                        "Storage" => "\uEDA2",
                        "Cleanup" => "\uE74D",
                        "Crashes" => "\uE7BA",
                        _ => "\uE9D9"
                    }));
            }
        }
        filter.SelectionChanged += (_, _) => Render();
        var load = Task.Run(() => Timeline.Read());
        _ = load.ContinueWith(t => DispatcherQueue.TryEnqueue(() =>
        {
            events = t.IsCompletedSuccessfully ? t.Result : [];
            Render();
        }), TaskScheduler.Default);
        await ShowSheet(dialog);
    }

    // ---- App footprint ----

    private async Task ShowFootprint(InstalledAppInfo app)
    {
        var panel = new StackPanel { Spacing = 2, MinWidth = 560 };
        panel.Children.Add(Para($"Looking for {app.Name} on every drive…", true, 13));
        var dialog = new ContentDialog { Title = $"{app.Name}: where its files are", CloseButtonText = "Close", Content = Scroll(panel) };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = Task.Run(() => AppFootprint.Scan(app, cancel.Token), cancel.Token).ContinueWith(t => DispatcherQueue.TryEnqueue(() =>
        {
            panel.Children.Clear();
            if (!t.IsCompletedSuccessfully)
            {
                if (!cancel.IsCancellationRequested) panel.Children.Add(Para("Could not read this app's folders.", true, 13));
                return;
            }
            var footprint = t.Result;
            panel.Children.Add(Para($"{Size(footprint.Bytes)} across {footprint.Drives} {(footprint.Drives == 1 ? "drive" : "drives")}", size: 18));
            foreach (var (kind, title) in new[] { ("Program", "Program files"), ("Data", "Settings and data"), ("Caches", "Caches"),
                ("Databases", "Databases"), ("Temporary files", "Temporary files"), ("Other drives", "Other drives") })
            {
                var items = footprint.Items.Where(i => i.Kind == kind).OrderByDescending(i => i.Bytes).ToList();
                if (items.Count == 0) continue;
                panel.Children.Add(Heading(kind is "Caches" or "Databases" ? $"{title}  ·  inside the folders above" : title));
                foreach (var item in items)
                {
                    var path = item.Path;
                    panel.Children.Add(Line(Path.GetFileName(path), Path.GetDirectoryName(path) ?? path, Size(item.Bytes),
                        () => OpenPathInShell(kind == "Databases" ? $"/select,\"{path}\"" : path, kind == "Databases")));
                }
            }
            if (footprint.Items.Count == 0) panel.Children.Add(Para("No folders found for this app.", true, 13));
        }), TaskScheduler.Default);
        await ShowSheet(dialog);
        cancel.Cancel();
    }

    // ---- Smart search ----

    private async void RunSmartSearch(string text)
    {
        bool fresh = !_explorerInitialized;
        OpenSectionByTag("Files");
        for (int i = 0; i < 40 && _activePane == null; i++) await Task.Delay(50);
        if (_activePane == null) return;
        // A first visit restores the last folder asynchronously; let it land before searching.
        if (fresh) await Task.Delay(800);
        if (_lifetime.IsCancellationRequested || _activePane == null) return;
        GlobalSearchBox.Text = text;
        SearchScopeBox.SelectedIndex = 2;
        await RunGlobalSearchAsync();
    }

    // ---- Command palette (Ctrl+K) ----

    private void Navigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag as string == "Palette") _ = OpenGlobalPaletteAsync();
    }

    private async Task OpenGlobalPaletteAsync()
    {
        if (_sheetOpen) return;
        var items = new List<ExplorerDialogs.CommandPaletteItem>();
        void Add(string title, string subtitle, string glyph, Action run) => items.Add(new(title, subtitle, glyph, run));
        string drive = _activeDisk?.Root ?? Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        Add("What changed since the last scan?", $"Compare {drive.TrimEnd('\\')} with its previous scan", "\uE81C", () => _ = ShowWhatChanged(drive));
        Add("Where did my space go?", "Explain a sudden drop in free space", "\uEDA2", () => _ = ShowWhatChanged(drive));
        Add("Smart search", "Try: videos over 2GB older than 6 months", "\uE721", () =>
        {
            OpenSectionByTag("Files");
            DispatcherQueue.TryEnqueue(() => { GlobalSearchBox.Focus(FocusState.Programmatic); GlobalSearchBox.PlaceholderText = "Try: videos over 2GB older than 6 months"; });
        });
        Add("Cleanup simulator", $"See what a cleanup of {drive.TrimEnd('\\')} would free, without deleting", "\uE9F9", () => SimulateDrive(drive));
        Add("Recovery center", "Restore files that were cleaned up", "\uE777", () => _ = ShowRecovery());
        Add("System timeline", "Installs, storage changes, crashes and slow boots", "\uE81C", () => _ = ShowTimeline());
        Add("App footprint", "See every folder an app uses, across drives", "\uE71D", () => OpenSectionByTag("Applications"));
        if (AppEnvironment.CanRestartElevated)
            Add("Restart as administrator", "Scan and clean protected folders", "\uE7EF", () => AppEnvironment.RestartElevated());
        Add("Keyboard shortcuts", "F1", "\uE765", () => _ = ShowKeyboardHelp(FilesPage.Visibility == Visibility.Visible));

        foreach (var entry in Navigation.MenuItems.Concat(Navigation.FooterMenuItems))
            if (entry is NavigationViewItem { Tag: string tag } nav && tag != "Palette")
                Add($"Go to {nav.Content}", "Section", "\uE8A7", () => Navigation.SelectedItem = nav);

        foreach (var root in StorageReader.Drives())
        {
            var target = root;
            Add($"Scan {root.TrimEnd('\\')}", "Measure folders in Storage", "\uEDA2", () => OpenStorageAt(target));
            Add($"Clean up {root.TrimEnd('\\')}", "Review useless files on this drive", "\uE90F", () => { if (OpenStorageAt(target)) ReviewDrive(); });
        }

        var apps = _installedApps.Count > 0 ? _installedApps : Dependencies.Cached;
        foreach (var app in apps)
        {
            var target = app;
            Add($"Footprint: {app.Name}", "Program, data, caches and databases", "\uE71D", () => _ = ShowFootprint(target));
        }
        if (FilesPage.Visibility == Visibility.Visible && _explorerInitialized) items.InsertRange(0, FilesPaletteItems());

        // Run the chosen action after the palette has closed, so it can open its own dialog.
        ExplorerDialogs.CommandPaletteItem Later(ExplorerDialogs.CommandPaletteItem item) =>
            item with { Execute = () => DispatcherQueue.TryEnqueue(() => item.Execute()) };
        _sheetOpen = true;
        try
        {
            await ExplorerDialogs.ShowCommandPaletteAsync(Navigation.XamlRoot, items.Select(Later).ToList(), "Search everything",
                "Search features, actions, apps and drives",
                typed => typed.Length < 3 ? null : Later(new($"Find files: {typed}", "Search all drives with this query", "\uE721", () => RunSmartSearch(typed))));
        }
        catch (COMException) { }
        finally { _sheetOpen = false; }
    }

    private void SimulateDrive(string root)
    {
        if (!OpenStorageAt(root)) return;
        ReviewDrive();
        if (_review != null && _storageScan == null) _ = _review.Simulate();
    }
}
