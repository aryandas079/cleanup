using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using Microsoft.UI.Xaml.Input;

namespace CrispHaze;

public sealed partial class CleanupWindow : Window
{
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly MinimumWindowSize _minimum;
    private CleanupIndex? _index;
    internal event Action<CleanupIndex, List<CleanupItem>>? FilesDeleted;
    private CancellationTokenSource? _batch;
    private bool _loading;
    private bool _dialogOpen, _closed;
    private string _path = "", _status = "";
    private List<CleanupItem> _items = [];
    private List<CleanupItem> _visible = [];
    private int _version;

    public CleanupWindow()
    {
        InitializeComponent();
        _minimum = new MinimumWindowSize(WinRT.Interop.WindowNative.GetWindowHandle(this));
        AdminNotice.IsOpen = !AppEnvironment.IsElevated;
        if (AppEnvironment.IsPackaged)
        {
            // A Store app cannot restart itself as administrator, so say how to start it that way.
            AdminNotice.Title = "Protected system folders";
            AdminNotice.Message = "To clean them, close CrispHaze, then right-click it in Start and choose Run as administrator.";
            AdminNotice.ActionButton = null;
        }
        Category.Items.Add("All categories");
        Category.SelectedIndex = 0;
        Category.SelectionChanged += (_, _) => Filter();
        Search.TextChanged += (_, _) => Filter();
        Surface.PreviewKeyDown += (_, e) =>
        {
            if (_dialogOpen || Category.IsDropDownOpen) return;
            if (e.Key == VirtualKey.F && KeyboardFocus.Down(VirtualKey.Control))
            {
                KeyboardFocus.Move(Search);
                Search.SelectAll();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                if (Search.FocusState != FocusState.Unfocused) Search.Text = "";
                KeyboardFocus.Move(Search);
            }
            else if (e.Key == VirtualKey.Down && Search.FocusState != FocusState.Unfocused && Candidates.Items.Count > 0)
            {
                Candidates.ScrollIntoView(Candidates.Items[0]);
                Candidates.UpdateLayout();
                KeyboardFocus.Move(Candidates.ContainerFromIndex(0) as Control);
            }
            else return;
            e.Handled = true;
        };
        _poll.Tick += (_, _) => UpdateList();
        Closed += (_, _) =>
        {
            _closed = true; _version++;
            _batch?.Cancel();
            _poll.Stop();
            _minimum.Remove();
        };
    }

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_path)) AppEnvironment.RestartElevated();
        else AppEnvironment.RestartElevated("--cleanup", _path);
    }

    internal string CurrentPath => _path;

    internal void UpdateStatus(CleanupIndex index, string status)
    {
        if (_index != index) return;
        _status = status;
        Busy.IsIndeterminate = status == "Scanning…";
        Busy.Visibility = Busy.IsIndeterminate ? Visibility.Visible : Visibility.Collapsed;
        UpdateList();
    }

    internal void Display(string path, CleanupIndex index, string status)
    {
        _batch?.Cancel();
        if (_path != path || _index != index)
        {
            Notice.Text = "";
            _items = [];
            Candidates.ItemsSource = null;
            Category.SelectedIndex = 0;
            Search.Text = "";
            Location.Text = path;
            ToolTipService.SetToolTip(Location, path);
        }
        _index = index;

        _path = path;
        _status = status;
        Busy.IsIndeterminate = status == "Scanning…";
        Busy.Visibility = Busy.IsIndeterminate ? Visibility.Visible : Visibility.Collapsed;
        UpdateList();
    }

    private async void UpdateList()
    {
        if (_closed) return;
        _loading = true;
        if (_batch == null) DeleteAll.IsEnabled = false;
        _poll.Stop();
        var version = ++_version;
        var index = _index!;
        var path = _path;

        var items = await Task.Run(() => index.Snapshot(path));
        if (version != _version) return;
        _items = items;
        var categories = items.Select(i => i.Category)
            .Concat(Category.SelectedIndex > 0 ? [(string)Category.SelectedItem] : Array.Empty<string>())
            .Distinct().Order().ToArray();
        if (!Category.Items.Cast<string>().Skip(1).SequenceEqual(categories))
        {
            var selection = Category.SelectedItem as string;
            Category.Items.Clear();
            Category.Items.Add("All categories");
            foreach (var category in categories) Category.Items.Add(category);
            Category.SelectedIndex = Math.Max(0, Category.Items.IndexOf(selection ?? ""));
        }
        _loading = false;
        Filter();
        if (Busy.IsIndeterminate) _poll.Start();
    }

    private void Filter()
    {
        var query = Search.Text.Trim();
        var selection = Category.SelectedItem as string;
        var visible = _items.Where(i => (Category.SelectedIndex <= 0 || i.Category == selection) &&
            i.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        _visible = visible;
        if (Candidates.ItemsSource is not List<CleanupItem> old || !old.SequenceEqual(visible))
        {
            var focus = Surface.IsLoaded ? FocusManager.GetFocusedElement(Surface.XamlRoot) as FrameworkElement : null;
            var prior = KeyboardFocus.Inside(focus, Candidates) ? focus?.DataContext as CleanupItem : null;
            Candidates.ItemsSource = visible;
            if (prior != null)
            {
                int index = visible.FindIndex(i => i.Path == prior.Path);
                if (index >= 0)
                {
                    Candidates.ScrollIntoView(visible[index]);
                    Candidates.UpdateLayout();
                }
                if (index < 0 || !KeyboardFocus.Move(Candidates.ContainerFromIndex(index) as Control)) KeyboardFocus.Move(Search);
            }
        }
        if (_batch == null)
        {
            DeleteAll.IsEnabled = SimulateButton.IsEnabled = !_loading && !Busy.IsIndeterminate && visible.Count > 0;
            DeleteLabel.Text = query.Length > 0 || Category.SelectedIndex > 0 ? "Clean up matches" : "Clean up";
        }
        Summary.Text = $"{visible.Count:N0} {(visible.Count == 1 ? "item" : "items")}   ·   {SystemData.Size(visible.Sum(i => i.Bytes))} to review" +
            (_status.Length == 0 ? "" : "   ·   " + _status);
        Empty.Text = visible.Count > 0 ? "" : Busy.IsIndeterminate ? "Looking for cleanup candidates…" :
            _items.Count == 0 ? "No cleanup candidates found." : "No matching items.";
    }

    // Checks which files other apps may need. Shows progress in the notice line.
    private async Task<CleanupSimulation?> SimulateAsync(IReadOnlyList<CleanupItem> files)
    {
        Notice.Text = "Checking whether other apps need these files…";
        Busy.Visibility = Visibility.Visible;
        bool wasIndeterminate = Busy.IsIndeterminate;
        Busy.IsIndeterminate = true;
        try
        {
            using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await Task.Run(() => CleanupSimulator.Run(files, source.Token));
        }
        catch (OperationCanceledException) { return null; }
        finally
        {
            if (!_closed)
            {
                Busy.IsIndeterminate = wasIndeterminate;
                if (!wasIndeterminate && _batch == null) Busy.Visibility = Visibility.Collapsed;
                Notice.Text = "";
            }
        }
    }

    private async void Simulate_Click(object sender, RoutedEventArgs e) => await Simulate();

    internal async Task Simulate()
    {
        if (_dialogOpen || _loading || Busy.IsIndeterminate || _visible.Count == 0) return;
        _dialogOpen = true;
        try
        {
            SimulateButton.IsEnabled = false;
            var simulation = await SimulateAsync(_visible.ToArray());
            if (simulation == null || _closed) return;
            await new ContentDialog
            {
                RequestedTheme = ThemeBrushes.ActualTheme, XamlRoot = Surface.XamlRoot,
                Title = "Cleanup simulation", CloseButtonText = "Close",
                Content = CleanupSimulator.Render(simulation)
            }.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
            if (!_closed) Filter();
        }
    }

    private async void DeleteAll_Click(object sender, RoutedEventArgs e)
    {
        if (_batch != null)
        {
            _batch.Cancel();
            DeleteAll.IsEnabled = false;
            return;
        }
        if (_dialogOpen || _loading || Busy.IsIndeterminate || _index == null || _visible.Count == 0) return;

        var index = _index;
        var directory = _path;
        var visible = _visible;
        var version = _version;
        var query = Search.Text.Trim();
        var scope = $"{directory}\n{Category.SelectedItem}" + (query.Length > 0 ? $"   ·   Search: {query}" : "");
        _dialogOpen = true;
        try
        {
            DeleteAll.IsEnabled = SimulateButton.IsEnabled = false;
            var simulation = await SimulateAsync(visible.ToArray());
            if (simulation == null || _closed) return;
            var files = simulation.Safe.ToArray();
            if (files.Length == 0)
            {
                Notice.Text = "Every listed file may be needed by another app, so nothing was cleaned.";
                return;
            }
            var categories = string.Join("\n", files.GroupBy(i => i.Category).OrderByDescending(g => g.Sum(i => i.Bytes))
                .Select(g => $"{g.Key}   ·   {g.Count():N0}   ·   {SystemData.Size(g.Sum(i => i.Bytes))}"));
            string? warning = simulation.Flagged.Count == 0 ? null :
                $"{simulation.Flagged.Count:N0} files that other apps may need are left out, for example {simulation.Flagged[0].Item.Name}: {simulation.Flagged[0].Reason}.";
            var (safe, important) = await Task.Run(() =>
            {
                var rated = files.Select(f => (File: f, Risk: SafetyGuard.Path(f.Path))).ToList();
                return (rated.Where(r => r.Risk != Risk.Critical).Select(r => r.File).ToArray(),
                    rated.Where(r => r.Risk == Risk.Important).Select(r => r.File.Path).ToList());
            });
            files = safe;
            if (files.Length == 0) { Notice.Text = "These are critical system files, so nothing was cleaned."; return; }
            if (important.Count > 0 && !await SafetyGuard.Ask(Surface.XamlRoot, "Important system files",
                    $"{important.Count:N0} of these are system, program or configuration files, for example:\n{important[0]}\n\nDeleting them can break Windows or an app. Do you wish to continue?"))
                return;
            var choice = await FileActions.ConfirmCleanup(Surface.XamlRoot,
                $"Clean up {files.Length:N0} {(files.Length == 1 ? "file" : "files")}?",
                $"{scope}\n\nFrees about {SystemData.Size(simulation.Reclaim)}.\n\n{categories}", warning);
            if (choice == null || _closed) return;
            if (_version != version || _visible != visible)
            {
                Notice.Text = "The list changed. Review it again before cleaning up.";
                return;
            }
            string? recovery = choice == true ? null : Quarantine.NewBatch($"Cleanup in {directory}");

            using var source = new CancellationTokenSource();
            _batch = source;
            Search.IsEnabled = Category.IsEnabled = Candidates.IsEnabled = false;
            DeleteAll.IsEnabled = true;
            DeleteLabel.Text = "Stop";
            Busy.Visibility = Visibility.Visible;
            Busy.Maximum = files.Length;
            Busy.Value = 0;
            Notice.Text = "Cleaning up… Stop leaves the remaining files untouched.";
            var progress = new Progress<(int Done, int Skipped)>(p =>
            {
                if (_closed || _batch != source || source.IsCancellationRequested) return;
                Busy.Value = p.Done;
                Notice.Text = $"{p.Done:N0} of {files.Length:N0} processed   ·   {p.Skipped:N0} skipped";
            });
            var result = await Task.Run(() =>
            {
                var batch = PermanentDeletion.DeleteBatch(directory, files, source.Token, progress, recovery);
                index.Remove(batch.Deleted);
                return batch;
            });
            if (result.Deleted.Count > 0) FilesDeleted?.Invoke(index, result.Deleted);
            if (_closed || _path != directory || _index != index) return;
            int skipped = result.Done - result.Deleted.Count;
            Notice.Text = $"{(recovery == null ? "Deleted" : "Moved to Recovery")} {result.Deleted.Count:N0}   ·   {SystemData.Size(result.Deleted.Sum(i => i.Bytes))}" +
                (skipped > 0 ? $"   ·   {skipped:N0} skipped (in use by another app or access denied)" : "") +
                (result.Done < files.Length ? $"   ·   {files.Length - result.Done:N0} unprocessed" : "") +
                (simulation.Flagged.Count > 0 ? $"   ·   {simulation.Flagged.Count:N0} left out for other apps" : "");
            if (result.AccessDenied > 0 && !PermanentDeletion.IsAdministrator())
            {
                AdminNotice.Severity = InfoBarSeverity.Warning;
                AdminNotice.Title = AppEnvironment.IsPackaged ? "Some files were left in place" : "Administrator rights required";
                AdminNotice.Message = $"{result.AccessDenied:N0} protected {(result.AccessDenied == 1 ? "file was" : "files were")} denied access." +
                    (AppEnvironment.CanRestartElevated ? " Restart as administrator to clean them."
                        : AppEnvironment.IsPackaged ? " Right-click CrispHaze in Start and choose Run as administrator to clean them." : " They were left in place.");
                AdminNotice.IsOpen = true;
            }
        }
        finally
        {
            _dialogOpen = false;
            if (_batch != null && !_closed)
            {
                _batch = null;
                Search.IsEnabled = Category.IsEnabled = Candidates.IsEnabled = true;
                if (!Busy.IsIndeterminate) Busy.Visibility = Visibility.Collapsed;
                UpdateList();
            }
            else if (!_closed) Filter();
        }
    }

    private async void Candidate_Click(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CleanupItem item) await Describe(item);
    }

    private void Candidate_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (_dialogOpen || sender is not FrameworkElement { DataContext: CleanupItem item } row) return;
        var menu = FileActions.Menu(Surface.XamlRoot, item.Path, false, () => Describe(item), () => DeleteFile(item), exclude: () => ExcludeItem(item));
        if (args.TryGetPosition(row, out var point)) menu.ShowAt(row, point);
        else menu.ShowAt(row);
        args.Handled = true;
    }

    private void ExcludeItem(CleanupItem item)
    {
        if (_batch != null || _index == null) return;
        _index.Exclude(item);
        Notice.Text = $"Excluded {item.Name} from cleanup list.";
        UpdateList();
    }

    private async Task Describe(CleanupItem item)
    {
        if (_dialogOpen) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Surface.XamlRoot, Title = item.Category, CloseButtonText = "Close",
            Content = new TextBlock
            {
                Text = $"{item.Path}\n\n{item.Size}   ·   {item.Reason}\n\nCheck whether you still need this item. File activity dates can be incomplete.",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            }
        };
        _dialogOpen = true;
        try { await dialog.ShowAsync(); }
        finally { _dialogOpen = false; }
    }

    private async void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CleanupItem item }) await DeleteFile(item, confirm: false);
    }

    // The row button moves one file to Recovery straight away; the menu asks first. A file
    // another app may need always asks.
    private async Task DeleteFile(CleanupItem item, bool confirm = true)
    {
        if (_dialogOpen || _index == null) return;
        _dialogOpen = true;
        var index = _index;
        var directory = _path;
        try
        {
            var flags = await Task.Run(() => Dependencies.Check(new[] { item.Path }, CancellationToken.None));
            if (_closed) return;
            string? warning = flags.TryGetValue(item.Path, out var reason) ? $"Another app may need this file: {reason}." : null;
            bool permanent = false;
            if (confirm || warning != null)
            {
                var choice = await FileActions.ConfirmCleanup(Surface.XamlRoot, "Clean up this file?",
                    $"{item.Path}\n\n{item.Size}   ·   {item.Category}\nModified {item.WrittenUtc.ToLocalTime():g}\n{item.Reason}", warning);
                if (choice == null || _closed) return;
                permanent = choice == true;
            }
            if (_index != index || _path != directory)
            {
                Notice.Text = "The reviewed directory changed. No file was cleaned.";
                return;
            }

            if (!await SafetyGuard.ConfirmPaths(Surface.XamlRoot, new[] { item.Path }, "Deleting")) return;
            var recovery = permanent ? null : Quarantine.NewBatch(item.Name);
            try { await Task.Run(() => PermanentDeletion.Delete(directory, item, recovery)); }
            catch (Exception error) when (StorageReader.Unavailable(error) || error is Win32Exception)
            {
                if (!_closed) Notice.Text = $"Could not clean up {item.Name}: {error.Message}";
                return;
            }

            var removed = new List<CleanupItem> { item };
            index.Remove(removed);
            FilesDeleted?.Invoke(index, removed);
            if (_closed || _index != index || _path != directory) return;
            Notice.Text = $"{(permanent ? "Permanently deleted" : "Moved to Recovery:")} {item.Name}   ·   {item.Size}";
            UpdateList();
        }
        finally { _dialogOpen = false; }
    }
}
