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

namespace CleanApp;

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
        AdminNotice.IsOpen = !PermanentDeletion.IsAdministrator();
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
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            if (!string.IsNullOrEmpty(_path))
            {
                psi.ArgumentList.Add("--cleanup");
                psi.ArgumentList.Add(_path);
            }
            if (Process.Start(psi) != null)
                Application.Current.Exit();
        }
        catch (Win32Exception)
        {
            // User declined the elevation prompt.
        }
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
            Notice.Text = "Review each file carefully. Confirmed deletions bypass the Recycle Bin.";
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
            DeleteAll.IsEnabled = !_loading && !Busy.IsIndeterminate && visible.Count > 0;
            DeleteLabel.Text = query.Length > 0 || Category.SelectedIndex > 0 ? "Permanently delete matches" : "Permanently delete";
        }
        Summary.Text = $"{visible.Count:N0} {(visible.Count == 1 ? "item" : "items")}   ·   {SystemData.Size(visible.Sum(i => i.Bytes))} to review" +
            (_status.Length == 0 ? "" : "   ·   " + _status);
        Empty.Text = visible.Count > 0 ? "" : Busy.IsIndeterminate ? "Looking for cleanup candidates…" :
            _items.Count == 0 ? "No cleanup candidates found." : "No matching items.";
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
        var files = visible.ToArray();
        var version = _version;
        var query = Search.Text.Trim();
        var scope = $"{directory}\n{Category.SelectedItem}" + (query.Length > 0 ? $"   ·   Search: {query}" : "");
        var categories = string.Join("\n", files.GroupBy(i => i.Category).OrderByDescending(g => g.Sum(i => i.Bytes))
            .Select(g => $"{g.Key}   ·   {g.Count():N0}   ·   {SystemData.Size(g.Sum(i => i.Bytes))}"));
        _dialogOpen = true;
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = Surface.XamlRoot,
                Title = $"Permanently delete {files.Length:N0} {(files.Length == 1 ? "file" : "files")}?",
                PrimaryButtonText = "Permanently delete",
                CloseButtonText = "Discard",
                DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    MaxHeight = Math.Max(120, Surface.ActualHeight - 260),
                    Content = new TextBlock
                    {
                        Text = $"{scope}\n\nAll listed unneeded files ({SystemData.Size(files.Sum(i => i.Bytes))}) will be permanently deleted, bypassing the Recycle Bin. This cannot be undone.\n\n{categories}",
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                    }
                }
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || _closed) return;
            if (_version != version || _visible != visible)
            {
                Notice.Text = "The list changed. Review it again before deleting.";
                return;
            }

            using var source = new CancellationTokenSource();
            _batch = source;
            Search.IsEnabled = Category.IsEnabled = Candidates.IsEnabled = false;
            DeleteLabel.Text = "Stop";
            Busy.Visibility = Visibility.Visible;
            Busy.Maximum = files.Length;
            Busy.Value = 0;
            Notice.Text = "Deleting files… Stop leaves the remaining files untouched.";
            var progress = new Progress<(int Done, int Skipped)>(p =>
            {
                if (_closed || _batch != source || source.IsCancellationRequested) return;
                Busy.Value = p.Done;
                Notice.Text = $"{p.Done:N0} of {files.Length:N0} processed   ·   {p.Skipped:N0} skipped";
            });
            var result = await Task.Run(() =>
            {
                var batch = PermanentDeletion.DeleteBatch(directory, files, source.Token, progress);
                index.Remove(batch.Deleted);
                return batch;
            });
            if (result.Deleted.Count > 0) FilesDeleted?.Invoke(index, result.Deleted);
            if (_closed || _path != directory || _index != index) return;
            int skipped = result.Done - result.Deleted.Count;
            Notice.Text = $"Deleted {result.Deleted.Count:N0}   ·   {SystemData.Size(result.Deleted.Sum(i => i.Bytes))}" +
                (skipped > 0 ? $"   ·   {skipped:N0} skipped (in use by another app or access denied)" : "") +
                (result.Done < files.Length ? $"   ·   {files.Length - result.Done:N0} unprocessed" : "");
            if (result.AccessDenied > 0 && !PermanentDeletion.IsAdministrator())
            {
                AdminNotice.Severity = InfoBarSeverity.Warning;
                AdminNotice.Title = "Administrator rights required";
                AdminNotice.Message = $"{result.AccessDenied:N0} protected {(result.AccessDenied == 1 ? "file was" : "files were")} denied access. Restart as administrator to delete them.";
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

    private async Task DeleteFile(CleanupItem item, bool confirm = true)
    {
        if (_dialogOpen || _index == null) return;
        _dialogOpen = true;
        var index = _index;
        var directory = _path;
        try
        {
            if (confirm && (!await FileActions.ConfirmDelete(Surface.XamlRoot, item) || _closed)) return;
            if (_index != index || _path != directory)
            {
                Notice.Text = "The reviewed directory changed. No file was deleted.";
                return;
            }

            try { await Task.Run(() => PermanentDeletion.Delete(directory, item)); }
            catch (Exception error) when (StorageReader.Unavailable(error) || error is Win32Exception)
            {
                if (!_closed) Notice.Text = $"Could not delete {item.Name}: {error.Message}";
                return;
            }

            var removed = new List<CleanupItem> { item };
            index.Remove(removed);
            FilesDeleted?.Invoke(index, removed);
            if (_closed || _index != index || _path != directory) return;
            Notice.Text = $"Permanently deleted {item.Name}   ·   {item.Size}";
            UpdateList();
        }
        finally { _dialogOpen = false; }
    }
}
