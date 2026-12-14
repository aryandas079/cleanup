using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using static CrispHaze.SystemData;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private sealed class DiskLocation(string root)
    {
        public string Root { get; } = root;
        public string Path = root;
    }

    private sealed class DriveScan
    {
        public readonly Dictionary<string, (long Bytes, int Skipped)> Totals = new();
        public readonly CleanupIndex Cleanup = new();
        public bool RootScanned;
    }
    private readonly Dictionary<string, DriveScan> _driveSizes = new();
    private CleanupWindow? _review;

    private string _reviewStatus = "";

    private void ReviewDirectory_Click(object sender, RoutedEventArgs args)
        => ReviewDirectory();

    private void ReviewDrive_Click(object sender, RoutedEventArgs args)
        => ReviewDrive();

    private void ReviewDrive()
    {
        if (_activeDisk is not { } disk) return;
        if (!_driveSizes.TryGetValue(disk.Root, out var scan))
            _driveSizes[disk.Root] = scan = new();
        if (!scan.RootScanned && (_storageScan == null || disk.Path != disk.Root))
        {
            disk.Path = disk.Root;
            ShowStorage();
        }
        OpenCleanupWindow(disk.Root, scan.Cleanup);
    }

    private void ReviewDirectory()
    {
        if (_activeDisk is not { } disk) return;
        if (!_driveSizes.TryGetValue(disk.Root, out var scan))
            _driveSizes[disk.Root] = scan = new();
        OpenCleanupWindow(disk.Path, scan.Cleanup);
    }

    private void OpenCleanupWindow(string targetPath, CleanupIndex index)
    {
        if (_review == null)
        {
            _review = new CleanupWindow();
            _review.FilesDeleted += OnFilesDeleted;
            _review.Closed += (_, _) => _review = null;
        }
        _review.Activate();
        _review.Display(targetPath, index, _reviewStatus);
    }

    internal void OpenCleanupTarget(string targetPath)
    {
        if (OpenStorageAt(targetPath)) ReviewDirectory();
    }

    // Shows a folder in Storage, starting or reusing that drive's scan.
    internal bool OpenStorageAt(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return false;
        if (targetPath.Length == 2 && targetPath[1] == ':') targetPath += "\\";
        var root = Path.GetPathRoot(targetPath);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;

        _activeDisk = new DiskLocation(root)
        {
            Path = Directory.Exists(targetPath) ? Path.GetFullPath(targetPath) : root
        };
        DiskLabel.Text = $"Disk   ·   {root}";
        AutomationProperties.SetName(DiskPicker, $"Change disk, current drive {root}");

        if (StoragePage.Visibility == Visibility.Visible) ShowStorage();
        else foreach (var entry in Navigation.MenuItems)
        {
            if (entry is NavigationViewItem item && item.Tag is string tag && tag == "Storage")
            {
                Navigation.SelectedItem = item;
                break;
            }
        }
        return true;
    }
    private DiskLocation? _activeDisk;
    private CancellationTokenSource? _storageScan;

    private async void OnFilesDeleted(CleanupIndex index, List<CleanupItem> files)
    {
        if (files.Count == 0) return;
        string root = Path.GetPathRoot(files[0].Path)!;
        if (!_driveSizes.TryGetValue(root, out var scan) || scan.Cleanup != index) return;
        await Task.Run(() =>
        {
            lock (scan.Totals)
            {
                foreach (var group in files.GroupBy(item => Path.GetDirectoryName(item.Path)!))
                {
                    long bytes = group.Sum(i => i.Bytes);
                    for (string? folder = group.Key; folder != null; folder = Path.GetDirectoryName(folder))
                        if (scan.Totals.TryGetValue(folder, out var total))
                            scan.Totals[folder] = (Math.Max(0, total.Bytes - bytes), total.Skipped);
                }
                index.Remove(files);
            }
        });
        if (_lifetime.IsCancellationRequested) return;
        _results = null;
        UpdateRecoveryLink();
        if (_activeDisk?.Root == root && _storageScan == null && StoragePage?.Visibility == Visibility.Visible)
            ShowStorage();
    }

    private bool _storageInitialized;

    private void InitializeStorage()
    {
        if (_storageInitialized || DiskPicker == null) return;
        _storageInitialized = true;
        Closed += (_, _) => _review?.Close();
        DiskPicker.Click += (_, _) => ChooseDisk();
        StorageHome.Click += (_, _) =>
        {
            if (_activeDisk is not { } disk || disk.Path == disk.Root) return;
            disk.Path = disk.Root;
            ShowStorage();
        };
        StorageUp.Click += (_, _) => StorageParent();
        StorageRefresh.Click += (_, _) => RefreshStorage();
    }

    private void StorageParent()
    {
        if (_activeDisk is { } disk && Directory.GetParent(disk.Path) is { } parent)
        {
            disk.Path = parent.FullName;
            ShowStorage();
        }
    }

    private void RefreshStorage()
    {
        if (_storageScan != null) _storageScan.Cancel();
        else if (_activeDisk is { } disk)
        {
            _driveSizes.Remove(disk.Root);
            ShowStorage();
        }
    }

    private void ChooseDisk()
    {
        var menu = new MenuFlyout();
        try
        {
            foreach (var root in StorageReader.Drives())
            {
                var choice = new MenuFlyoutItem { Text = root, Icon = Icon("\uEDA2") };
                choice.Click += (_, _) =>
                {
                    _activeDisk = new DiskLocation(root);
                    DiskLabel.Text = $"Disk   ·   {root}";
                    AutomationProperties.SetName(DiskPicker, $"Change disk, current drive {root}");
                    ShowStorage();
                };
                menu.Items.Add(choice);
            }
        }
        catch (Exception e) when (StorageReader.Unavailable(e)) { }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuFlyoutItem { Text = "No local drives available", IsEnabled = false });
        menu.ShowAt(DiskPicker);
    }

    // An element has no XamlRoot until it is on screen, and asking for focus without one throws.
    private static object? FocusedIn(FrameworkElement element) =>
        element.XamlRoot is { } root ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) : null;

    private async void ShowStorage()
    {
        _storageScan?.Cancel();

        if (_activeDisk is not { } disk) return;
        if (!_driveSizes.TryGetValue(disk.Root, out var scan))
            _driveSizes[disk.Root] = scan = new();
        var totals = scan.Totals;
        var path = disk.Path;

        var oldFocus = FocusedIn(StoragePage) as Control;
        bool fromRows = oldFocus?.FocusState == FocusState.Keyboard &&
            (KeyboardFocus.Inside(oldFocus, StorageRows) || KeyboardFocus.Inside(oldFocus, StorageBar));
        if (fromRows) KeyboardFocus.Move(DiskPicker);
        _reviewStatus = "Scanning…";
        if (_review != null && (_review.CurrentPath.Equals(path, StringComparison.OrdinalIgnoreCase) || path == disk.Root))
            _review.UpdateStatus(scan.Cleanup, _reviewStatus);
        UsageCard.Visibility = Visibility.Visible;
        StoragePath.Text = path;
        ToolTipService.SetToolTip(StoragePath, path);
        StorageHome.IsEnabled = StorageUp.IsEnabled = path != disk.Root;
        ReviewFolderButton.Visibility = path != disk.Root ? Visibility.Visible : Visibility.Collapsed;
        ClearUsage();
        StorageStatus.Text = "Measuring folder sizes…";
        StorageProgress.Visibility = Visibility.Visible;
        StorageProgress.IsIndeterminate = true;
        StorageRefresh.Content = "Cancel";
        PageScroll.ChangeView(null, 0, null, true);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _storageScan = source;
        var token = source.Token;
        string measured = "";
        var progress = new Progress<string>(message =>
        {
            if (_storageScan == source && !token.IsCancellationRequested)
                StorageStatus.Text = message + measured;
        });
        var preview = new Progress<StorageListing>(partial =>
        {
            if (_storageScan != source || token.IsCancellationRequested || partial.Bytes == 0) return;
            measured = $"   ·   {Size(partial.Bytes)} so far";
            var focus = FocusedIn(StoragePage) as DependencyObject;
            if (!KeyboardFocus.Inside(focus, StorageRows) && !KeyboardFocus.Inside(focus, StorageBar))
                DrawUsage(disk, partial, true);
        });
        try
        {
            var result = await Task.Run(() =>
            {
                lock (totals)
                    return StorageReader.Read(path, totals, token, progress, path == disk.Root ? preview : null, scan.Cleanup);
            }, token);
            token.ThrowIfCancellationRequested();
            if (path == disk.Root)
            {
                scan.RootScanned = true;
                SaveScanSnapshot(disk.Root, totals);
            }
            var focused = FocusedIn(StoragePage) as Button;
            bool restore = KeyboardFocus.Inside(focused, StorageRows) || KeyboardFocus.Inside(focused, StorageBar);
            DrawUsage(disk, result);
            if (fromRows && focused == DiskPicker && DiskPicker.FocusState == FocusState.Keyboard)
                KeyboardFocus.Move(StorageRows.Children.OfType<Button>().FirstOrDefault());
            else if (restore)
            {
                var match = StorageRows.Children.OfType<Button>().FirstOrDefault(b => b.Tag is string path && path == focused?.Tag as string);
                KeyboardFocus.Move(match ?? DiskPicker);
            }

            _reviewStatus = result.Skipped == 0 ? "" : $"{result.Skipped:N0} links or unreadable entries skipped";
        }
        catch (OperationCanceledException)
        {
            if (_storageScan == source && !_lifetime.IsCancellationRequested)
            {
                ClearUsage();
                _reviewStatus = "Partial results • scan canceled";
                StorageStatus.Text = "Scan canceled. Refresh to try again.";
            }
        }
        catch (Exception e) when (StorageReader.Unavailable(e))
        {
            if (_storageScan == source && !_lifetime.IsCancellationRequested)
            {
                _reviewStatus = "Unable to read this folder";
                StorageStatus.Text = $"Unable to read this folder. {e.Message}";
            }
        }
        finally
        {
            if (_storageScan == source)
            {
                _storageScan = null;
                if (!_lifetime.IsCancellationRequested)
                {
                    StorageProgress.IsIndeterminate = false;
                    StorageProgress.Visibility = Visibility.Collapsed;
                    StorageRefresh.Content = "Refresh";
                    if (_review != null && (_review.CurrentPath.Equals(path, StringComparison.OrdinalIgnoreCase) || path == disk.Root))
                        _review.UpdateStatus(scan.Cleanup, _reviewStatus);
                }
            }
        }
    }

    private void ClearUsage()
    {
        StorageRows.Children.Clear();
        StorageBar.Children.Clear();
        StorageBar.ColumnDefinitions.Clear();
        StorageBar.Visibility = Visibility.Collapsed;
    }

    private void DrawUsage(DiskLocation disk, StorageListing result, bool preview = false)
    {
        ClearUsage();
        var items = result.Items;
        if (!preview)
        {
            StorageStatus.Text = $"{Size(result.Bytes)} in {items.Count:N0} items" +
                (result.Skipped > 0 ? $"   ·   {result.Skipped:N0} links or unreadable entries skipped" : "");
            if (_driveSizes.TryGetValue(disk.Root, out var currentScan))
            {
                var (cleanupCount, cleanupBytes) = currentScan.Cleanup.Summary(disk.Path);
                if (cleanupCount > 0)
                    StorageStatus.Text += $"   ·   {cleanupCount:N0} useless {(cleanupCount == 1 ? "file" : "files")} ({Size(cleanupBytes)}) found";
            }
        }
        if (items.Count == 0) return;
        uint[] colors = [0x3984E5, 0x13AE96, 0xA275E3, 0xEBA134, 0xE56683, 0x41B8DB, 0x91B849, 0xE57943, 0x8893A4];
        var brushes = colors.Select(c => new SolidColorBrush(Color.FromArgb(255,
            (byte)(c >> 16), (byte)(c >> 8), (byte)c))).ToArray();
        int separate = items.Take(8).TakeWhile(i => i.Bytes > result.Bytes * 0.01).Count();

        Task Describe(StorageEntry entry)
        {
            List<Detail> fields = [new("Type", entry.Folder ? "Folder" : "File"),
                new("Size", Size(entry.Bytes)), new("Location", entry.Path)];
            if (!entry.Folder)
            {
                fields.Add(new("Created", entry.CreatedUtc.ToLocalTime().ToString("g")));
                fields.Add(new("Modified", entry.WrittenUtc.ToLocalTime().ToString("g")));
            }
            return Details(Path.GetFileName(entry.Path), fields);
        }

        async Task Open(StorageEntry entry)
        {
            if (entry.Folder)
            {
                disk.Path = entry.Path;
                ShowStorage();
            }
            else await Describe(entry);
        }

        var directory = disk.Path;
        var scan = _driveSizes[disk.Root];
        async Task DeleteFile(StorageEntry entry)
        {
            var file = new CleanupItem(entry.Path, "File", "Check that you no longer need this file.",
                entry.Bytes, entry.WrittenUtc, entry.CreatedUtc);
            var flags = await Task.Run(() => Dependencies.Check(new[] { entry.Path }, CancellationToken.None));
            if (!await SafetyGuard.ConfirmPaths(StoragePage.XamlRoot, new[] { entry.Path }, "Deleting")) return;
            var choice = await FileActions.ConfirmCleanup(StoragePage.XamlRoot, "Clean up this file?",
                $"{entry.Path}\n\n{Size(entry.Bytes)}\nModified {entry.WrittenUtc.ToLocalTime():g}",
                flags.TryGetValue(entry.Path, out var reason) ? $"Another app may need this file: {reason}." : null);
            if (choice == null || _lifetime.IsCancellationRequested) return;
            if (_activeDisk != disk || disk.Path != directory || _driveSizes.GetValueOrDefault(disk.Root) != scan)
                throw new IOException("The storage location changed. No file was deleted.");
            var recovery = choice == true ? null : Quarantine.NewBatch(Path.GetFileName(entry.Path));
            try { await Task.Run(() => PermanentDeletion.Delete(directory, file, recovery)); }
            catch (System.ComponentModel.Win32Exception error) { throw new IOException(error.Message, error); }
            OnFilesDeleted(scan.Cleanup, [file]);
        }

        async Task DeleteFolder(StorageEntry entry)
        {
            if (!await SafetyGuard.ConfirmPaths(StoragePage.XamlRoot, new[] { entry.Path }, "Deleting")) return;
            var choice = await FileActions.ConfirmCleanup(StoragePage.XamlRoot, "Clean up this folder?",
                $"{entry.Path}\n\n{Size(entry.Bytes)}\n\nEverything inside the folder is cleaned up.",
                await FolderWarning(entry.Path));
            if (choice == null || _lifetime.IsCancellationRequested) return;
            if (_activeDisk != disk || disk.Path != directory || _driveSizes.GetValueOrDefault(disk.Root) != scan)
                throw new IOException("The storage location changed. No folder was deleted.");
            var recovery = choice == true ? null : Quarantine.NewBatch(entry.Path);
            (int deletedFiles, long deletedBytes, int failed) outcome;
            try { outcome = await Task.Run(() => PermanentDeletion.DeleteFolder(directory, entry.Path, recovery)); }
            catch (System.ComponentModel.Win32Exception error) { throw new IOException(error.Message, error); }

            await Task.Run(() =>
            {
                lock (scan.Totals)
                {
                    var folderPrefix = Path.EndsInDirectorySeparator(entry.Path) ? entry.Path : entry.Path + Path.DirectorySeparatorChar;
                    foreach (var key in scan.Totals.Keys.Where(k =>
                        k.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) ||
                        k.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
                        scan.Totals.Remove(key);
                    for (string? parent = Path.GetDirectoryName(entry.Path); parent != null; parent = Path.GetDirectoryName(parent))
                        if (scan.Totals.TryGetValue(parent, out var total))
                            scan.Totals[parent] = (Math.Max(0, total.Bytes - outcome.deletedBytes), total.Skipped);
                    scan.Cleanup.Remove(scan.Cleanup.Snapshot(entry.Path));
                }
            });
            if (_lifetime.IsCancellationRequested) return;
            _results = null;
            UpdateRecoveryLink();
            if (_activeDisk?.Root == disk.Root && _storageScan == null && StoragePage.Visibility == Visibility.Visible)
                ShowStorage();
            if (outcome.failed > 0)
                throw new IOException($"Deleted {outcome.deletedFiles:N0} files, but {outcome.failed:N0} items could not be deleted (in use, protected, or access denied).");
        }

        // Paint the entire strip once. Adjacent colors share a stop at each boundary.
        var strip = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
        StorageBar.Background = strip;
        long offset = 0;
        void Segment(int index, string name, long bytes, Func<Task> click)
        {
            if (bytes <= 0) return;
            StorageBar.Visibility = Visibility.Visible;
            var label = $"{name}   ·   {Size(bytes)}   ·   {(double)bytes / result.Bytes:P1}";
            var color = brushes[index].Color;
            strip.GradientStops.Add(new GradientStop { Offset = (double)offset / result.Bytes, Color = color });
            offset += bytes;
            strip.GradientStops.Add(new GradientStop { Offset = (double)offset / result.Bytes, Color = color });
            var part = new Button
            {
                Template = (ControlTemplate)PageBackground.Resources["StorageHitTarget"],
                MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
            };
            AutomationProperties.SetName(part, label);
            ToolTipService.SetToolTip(part, label);
            part.Click += async (_, _) => await click();
            Grid.SetColumn(part, StorageBar.ColumnDefinitions.Count);
            StorageBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1000d * bytes / result.Bytes, GridUnitType.Star) });
            StorageBar.Children.Add(part);
        }

        Button Row(StorageEntry entry)
        {
            var row = Columns(10, 20, -1, 0, 14);
            int index = items.IndexOf(entry, 0, separate);
            var name = Path.GetFileName(entry.Path);
            var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5),
                Background = brushes[index >= 0 ? index : 8] };
            Place(row, dot, Icon(entry.Folder ? "\uE8B7" : "\uE7C3"), Text(name), Text(Size(entry.Bytes)),
                Icon(entry.Folder ? "\uE76C" : "\uE946", 12));
            var button = RowButton(row);
            button.Tag = entry.Path;
            AutomationProperties.SetName(button, $"{name}   {Size(entry.Bytes)}");
            ToolTipService.SetToolTip(button, name);
            button.Click += async (_, _) => await Open(entry);
            button.ContextFlyout = FileActions.Menu(StoragePage.XamlRoot, entry.Path, entry.Folder,
                () => Describe(entry),
                delete: entry.Folder ? () => DeleteFolder(entry) : () => DeleteFile(entry),
                open: entry.Folder ? () => Open(entry) : null,
                review: entry.Folder ? () =>
                {
                    disk.Path = entry.Path;
                    ShowStorage();
                    ReviewDirectory();
                } : null);
            return button;
        }

        foreach (var entry in items.Take(separate))
            Segment(items.IndexOf(entry), Path.GetFileName(entry.Path), entry.Bytes, () => Open(entry));
        var remaining = items.Skip(separate).ToList();
        if (remaining.Count > 0)
        {
            Segment(8, "Other items", remaining.Sum(i => i.Bytes), () =>
            {
                StorageRows.Children.Clear();
                var subset = new StackPanel { Spacing = 2 };
                var all = new Button { Content = "Show all items" };
                all.Click += (_, _) => ShowPage(StorageRows, items, Row, 0);
                StorageRows.Children.Add(all);
                StorageRows.Children.Add(subset);
                ShowPage(subset, remaining, Row, 0);
                return Task.CompletedTask;
            });
        }
        ShowPage(StorageRows, items, Row, 0);
    }
}
