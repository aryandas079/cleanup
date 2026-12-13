using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Text;

namespace CleanApp;

public sealed partial class ExplorerPane : UserControl
{
    private readonly List<ExplorerTab> _tabs = new();
    private int _activeTabIndex;
    private List<ExplorerEntry> _rawEntries = new();
    private int _hiddenSkipped;
    private ExplorerSortField _sortField = ExplorerSortField.Name;
    private bool _sortDescending;
    private ExplorerGroupMode _groupMode = ExplorerGroupMode.None;
    private bool _showHidden;
    private string? _tagFilter;
    private bool _searchMode;
    private string _searchLabel = "";
    private CancellationTokenSource? _loadCts;
    private bool _isActive;

    internal event Action<ExplorerPane>? Activated;
    internal event Action? SessionChanged;
    internal event Action? SelectionUpdated;
    internal event Action? BookmarksUpdated;
    internal event Action<string>? AnalyzeInStorageRequested;
    internal event Action<ExplorerEntry>? PropertiesRequested;
    internal event Action<List<ExplorerEntry>, bool>? ClipboardRequested;
    internal event Action<string>? PasteRequested;
    internal event Action<List<ExplorerEntry>, bool>? SendToOtherPaneRequested;
    internal event Action<string>? VisualSearchRequested;
    internal Func<bool>? HasOtherPane { get; set; }
    internal Func<bool>? CanPaste { get; set; }

    public string CurrentLocation => ActiveTab.Location;
    public IReadOnlyList<ExplorerTab> Tabs => _tabs;
    public int ActiveTabIndex => _activeTabIndex;
    private ExplorerTab ActiveTab => _tabs[_activeTabIndex];

    public ExplorerPane()
    {
        InitializeComponent();
        _tabs.Add(new ExplorerTab { Location = "" });
        RenderTabs();
        Loaded += (_, _) => _ = LoadCurrentAsync();
    }

    internal void SetActive(bool active)
    {
        _isActive = active;
        PaneSurface.BorderBrush = active
            ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
            : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        PaneSurface.BorderThickness = active ? new Thickness(2) : new Thickness(1);
    }

    internal void RestoreTabs(List<string> locations, int activeIndex)
    {
        _tabs.Clear();
        foreach (var loc in locations)
        {
            string normalized = string.IsNullOrEmpty(loc) || Directory.Exists(loc) ? loc : "";
            _tabs.Add(new ExplorerTab { Location = normalized });
        }
        if (_tabs.Count == 0) _tabs.Add(new ExplorerTab { Location = "" });
        _activeTabIndex = Math.Clamp(activeIndex, 0, _tabs.Count - 1);
        RenderTabs();
        _ = LoadCurrentAsync();
    }

    internal List<ExplorerEntry> SelectedEntries() =>
        ItemsList.SelectedItems.OfType<ExplorerEntry>().ToList();

    internal List<ExplorerEntry> AllRawEntries() => _rawEntries.ToList();

    internal void SetTagFilter(string? tag)
    {
        _tagFilter = string.IsNullOrWhiteSpace(tag) ? null : tag;
        ClearTagFilterButton.Visibility = _tagFilter != null ? Visibility.Visible : Visibility.Collapsed;
        ApplyView();
    }

    internal void OpenNewTab(string location = "")
    {
        if (!string.IsNullOrEmpty(location))
        {
            if (location.Length == 2 && location[1] == ':') location += "\\";
            if (!Directory.Exists(location)) location = "";
        }
        _tabs.Add(new ExplorerTab { Location = location });
        _activeTabIndex = _tabs.Count - 1;
        RenderTabs();
        SessionChanged?.Invoke();
        _ = LoadCurrentAsync();
    }

    internal void CloseActiveTab()
    {
        if (_tabs.Count <= 1) return;
        CloseTabAt(_activeTabIndex);
    }

    private void CloseTabAt(int index)
    {
        if (_tabs.Count <= 1 || index < 0 || index >= _tabs.Count) return;
        _tabs.RemoveAt(index);
        if (_activeTabIndex >= _tabs.Count) _activeTabIndex = _tabs.Count - 1;
        else if (_activeTabIndex > index) _activeTabIndex--;
        RenderTabs();
        SessionChanged?.Invoke();
        _ = LoadCurrentAsync();
    }

    internal void Navigate(string target, bool recordHistory = true)
    {
        if (!string.IsNullOrEmpty(target))
        {
            if (target.Length == 2 && target[1] == ':') target += "\\";
            if (!Directory.Exists(target))
            {
                StatusText.Text = $"Location unavailable: {target}";
                return;
            }
            target = Path.GetFullPath(target);
        }

        var tab = ActiveTab;
        if (recordHistory && !string.Equals(tab.Location, target, StringComparison.OrdinalIgnoreCase))
        {
            tab.Back.Push(tab.Location);
            tab.Forward.Clear();
        }
        tab.Location = target;
        _searchMode = false;
        _searchLabel = "";
        ExitSearchButton.Visibility = Visibility.Collapsed;
        SearchBox.Text = "";
        _tagFilter = null;
        ClearTagFilterButton.Visibility = Visibility.Collapsed;
        RenderTabs();
        SessionChanged?.Invoke();
        _ = LoadCurrentAsync();
    }

    internal async Task RefreshAsync() => await LoadCurrentAsync();

    private void RenderTabs()
    {
        TabStrip.Children.Clear();
        for (int i = 0; i < _tabs.Count; i++)
        {
            int idx = i;
            var tab = _tabs[i];
            bool selected = idx == _activeTabIndex;

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var label = new TextBlock
            {
                Text = tab.Title,
                FontSize = 12,
                FontWeight = selected ? new FontWeight { Weight = 600 } : new FontWeight { Weight = 400 },
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 130,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            row.Children.Add(label);

            if (_tabs.Count > 1)
            {
                var closeBtn = new Button
                {
                    Padding = new Thickness(4, 2, 4, 2),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 9 },
                    VerticalAlignment = VerticalAlignment.Center
                };
                closeBtn.Click += (_, e) =>
                {
                    Activated?.Invoke(this);
                    CloseTabAt(idx);
                };
                row.Children.Add(closeBtn);
            }

            var tabBtn = new Button
            {
                Content = row,
                Padding = new Thickness(10, 4, 8, 4),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(selected ? 1 : 0),
                Background = selected
                    ? (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = selected
                    ? (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"]
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            ToolTipService.SetToolTip(tabBtn, string.IsNullOrEmpty(tab.Location) ? "This PC" : tab.Location);
            tabBtn.Click += (_, _) =>
            {
                Activated?.Invoke(this);
                if (_activeTabIndex == idx) return;
                _activeTabIndex = idx;
                RenderTabs();
                SessionChanged?.Invoke();
                _ = LoadCurrentAsync();
            };
            TabStrip.Children.Add(tabBtn);
        }
    }

    private void UpdateChrome()
    {
        var tab = ActiveTab;
        BackButton.IsEnabled = tab.Back.Count > 0;
        ForwardButton.IsEnabled = tab.Forward.Count > 0;
        bool atRoot = string.IsNullOrEmpty(tab.Location);
        UpButton.IsEnabled = !atRoot;
        BookmarkButton.IsEnabled = !atRoot;
        bool bookmarked = !atRoot && ExplorerStateStore.Shared.IsBookmarked(tab.Location);
        BookmarkIcon.Glyph = bookmarked ? "\uE735" : "\uE734";
        BookmarkIcon.Foreground = bookmarked
            ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
            : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        var crumbs = new List<ExplorerCrumb> { new("This PC", "") };
        if (!atRoot)
        {
            var root = Path.GetPathRoot(tab.Location) ?? tab.Location;
            crumbs.Add(new(root.TrimEnd('\\'), root));
            var remainder = tab.Location[root.Length..].Trim('\\');
            if (remainder.Length > 0)
            {
                string current = root;
                foreach (var part in remainder.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, part);
                    crumbs.Add(new(part, current));
                }
            }
        }
        Breadcrumb.ItemsSource = crumbs;
        PathBox.Text = atRoot ? "This PC" : tab.Location;
    }

    private async Task LoadCurrentAsync()
    {
        UpdateChrome();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var token = cts.Token;

        string target = ActiveTab.Location;
        EmptyText.Text = "";

        if (string.IsNullOrEmpty(target))
        {
            ItemsList.Visibility = Visibility.Collapsed;
            ColumnHeader.Visibility = Visibility.Collapsed;
            DrivesScroll.Visibility = Visibility.Visible;
            LoadingBar.Visibility = Visibility.Collapsed;
            RenderDrives();
            SelectionUpdated?.Invoke();
            return;
        }

        DrivesScroll.Visibility = Visibility.Collapsed;
        ColumnHeader.Visibility = Visibility.Visible;
        ItemsList.Visibility = Visibility.Visible;
        LoadingBar.Visibility = Visibility.Visible;
        LoadingBar.IsIndeterminate = true;
        StatusText.Text = $"Loading {target}…";

        try
        {
            bool showHidden = _showHidden;
            var result = await Task.Run(() => FileExplorerService.ReadDirectory(target, showHidden, token), token);
            if (token.IsCancellationRequested || _loadCts != cts) return;

            _rawEntries = result.Entries;
            _hiddenSkipped = result.HiddenSkipped;
            ApplyView();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (StorageReader.Unavailable(ex))
        {
            if (!token.IsCancellationRequested && _loadCts == cts)
            {
                _rawEntries = new List<ExplorerEntry>();
                ItemsList.ItemsSource = null;
                EmptyText.Text = $"Unable to open folder: {ex.Message}";
                StatusText.Text = ex.Message;
            }
        }
        finally
        {
            if (_loadCts == cts)
            {
                LoadingBar.IsIndeterminate = false;
                LoadingBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderDrives()
    {
        DrivesPanel.Children.Clear();
        var drives = FileExplorerService.GetDrives();
        foreach (var drive in drives)
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 11, 14, 11)
            };

            var stack = new StackPanel { Spacing = 6 };
            var header = new Grid { ColumnSpacing = 10 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = "\uEDA2",
                FontSize = 18,
                Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
            };
            var title = new TextBlock
            {
                Text = drive.Title,
                FontSize = 14,
                FontWeight = new FontWeight { Weight = 600 },
                VerticalAlignment = VerticalAlignment.Center
            };
            var fmt = new TextBlock
            {
                Text = drive.Format,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(title, 1);
            Grid.SetColumn(fmt, 2);
            header.Children.Add(icon);
            header.Children.Add(title);
            header.Children.Add(fmt);

            var bar = new ProgressBar { Maximum = 100, Value = drive.Percent, Height = 7 };
            var info = new TextBlock
            {
                Text = $"{SystemData.Size(drive.Free)} free of {SystemData.Size(drive.Total)}   ·   {drive.Percent:0.0}% used",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };

            stack.Children.Add(header);
            stack.Children.Add(bar);
            stack.Children.Add(info);
            card.Child = stack;

            var btn = new Button
            {
                Content = card,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(9)
            };
            btn.Click += (_, _) =>
            {
                Activated?.Invoke(this);
                Navigate(drive.Root);
            };
            DrivesPanel.Children.Add(btn);
        }
        StatusText.Text = $"{drives.Count:N0} {(drives.Count == 1 ? "drive" : "drives")}";
    }

    internal void ShowSearchResults(string label, List<ExplorerEntry> results, bool loading)
    {
        _searchMode = true;
        _searchLabel = label;
        _rawEntries = results;
        _hiddenSkipped = 0;

        DrivesScroll.Visibility = Visibility.Collapsed;
        ColumnHeader.Visibility = Visibility.Visible;
        ItemsList.Visibility = Visibility.Visible;
        LoadingBar.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        LoadingBar.IsIndeterminate = loading;
        ExitSearchButton.Visibility = Visibility.Visible;

        var sorted = FileExplorerService.Sort(_rawEntries, SearchBox.Text.Trim(), _tagFilter, _sortField, _sortDescending);
        if (_groupMode == ExplorerGroupMode.None)
        {
            GroupedSource.Source = null;
            ItemsList.ItemsSource = sorted;
        }
        else
        {
            GroupedSource.Source = FileExplorerService.GroupEntries(sorted, _groupMode);
            ItemsList.ItemsSource = GroupedSource.View;
        }

        EmptyText.Text = sorted.Count > 0 ? "" : loading ? $"Searching {label}…" : "No matching files found.";
        StatusText.Text = loading
            ? $"Searching {label}…  {sorted.Count:N0} found so far"
            : $"Search ({label}): {sorted.Count:N0} {(sorted.Count == 1 ? "result" : "results")}";
        SelectionUpdated?.Invoke();
    }

    internal void ExitSearchMode()
    {
        if (!_searchMode) return;
        _searchMode = false;
        _searchLabel = "";
        ExitSearchButton.Visibility = Visibility.Collapsed;
        _ = LoadCurrentAsync();
    }

    private void ExitSearch_Click(object sender, RoutedEventArgs e) => ExitSearchMode();

    private void ApplyView()
    {
        if (string.IsNullOrEmpty(ActiveTab.Location) && !_searchMode) return;
        var sorted = FileExplorerService.Sort(_rawEntries, SearchBox.Text.Trim(), _tagFilter, _sortField, _sortDescending);

        if (_groupMode == ExplorerGroupMode.None)
        {
            GroupedSource.Source = null;
            ItemsList.ItemsSource = sorted;
        }
        else
        {
            GroupedSource.Source = FileExplorerService.GroupEntries(sorted, _groupMode);
            ItemsList.ItemsSource = GroupedSource.View;
        }

        EmptyText.Text = sorted.Count > 0 ? ""
            : _rawEntries.Count == 0 ? (_searchMode ? "No matching files found." : "This folder is empty.")
            : "No matching items.";
        UpdateStatus(sorted.Count);
        SelectionUpdated?.Invoke();
    }

    private void UpdateStatus(int visibleCount)
    {
        if (string.IsNullOrEmpty(ActiveTab.Location) && !_searchMode) return;
        string text = _searchMode
            ? $"Search ({_searchLabel}): {visibleCount:N0} {(visibleCount == 1 ? "result" : "results")}"
            : $"{visibleCount:N0} {(visibleCount == 1 ? "item" : "items")}";
        if (_hiddenSkipped > 0) text += $" · {_hiddenSkipped:N0} hidden";
        if (_tagFilter != null) text += $" · Tag: {_tagFilter}";

        var selected = SelectedEntries();
        if (selected.Count == 1)
        {
            var s = selected[0];
            text += s.IsFolder ? $" · Selected: {s.Name}" : $" · Selected: {s.Name} ({s.SizeText})";
        }
        else if (selected.Count > 1)
        {
            long bytes = selected.Where(s => !s.IsFolder).Sum(s => s.Bytes);
            text += $" · {selected.Count:N0} selected ({SystemData.Size(bytes)})";
        }
        StatusText.Text = text;
    }

    private void Pane_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isActive) Activated?.Invoke(this);
    }

    private void NewTab_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        OpenNewTab(ActiveTab.Location);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        var tab = ActiveTab;
        if (tab.Back.Count == 0) return;
        tab.Forward.Push(tab.Location);
        Navigate(tab.Back.Pop(), recordHistory: false);
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        var tab = ActiveTab;
        if (tab.Forward.Count == 0) return;
        tab.Back.Push(tab.Location);
        Navigate(tab.Forward.Pop(), recordHistory: false);
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        if (string.IsNullOrEmpty(ActiveTab.Location)) return;
        var parent = Directory.GetParent(ActiveTab.Location);
        Navigate(parent == null ? "" : parent.FullName);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        _ = LoadCurrentAsync();
    }

    private void Bookmark_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        if (string.IsNullOrEmpty(ActiveTab.Location)) return;
        bool added = ExplorerStateStore.Shared.ToggleBookmark(ActiveTab.Location);
        UpdateChrome();
        BookmarksUpdated?.Invoke();
        StatusText.Text = added ? $"Bookmarked {ActiveTab.Title}" : $"Removed bookmark for {ActiveTab.Title}";
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        Activated?.Invoke(this);
        _searchMode = false;
        ExitSearchButton.Visibility = Visibility.Collapsed;
        if (args.Item is ExplorerCrumb crumb && !string.Equals(crumb.Path, ActiveTab.Location, StringComparison.OrdinalIgnoreCase))
            Navigate(crumb.Path);
    }

    private void CrumbSubfolders_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        if (sender is not Button { Tag: string path } anchor) return;

        var menu = new MenuFlyout();
        try
        {
            if (string.IsNullOrEmpty(path))
            {
                foreach (var drive in FileExplorerService.GetDrives())
                {
                    var d = drive;
                    var mi = new MenuFlyoutItem { Text = d.Title, Icon = new FontIcon { Glyph = "\uEDA2" } };
                    mi.Click += (_, _) => Navigate(d.Root);
                    menu.Items.Add(mi);
                }
            }
            else
            {
                var options = new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, IgnoreInaccessible = true };
                foreach (var dir in Directory.EnumerateDirectories(path, "*", options).OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).Take(40))
                {
                    string target = dir;
                    var mi = new MenuFlyoutItem { Text = Path.GetFileName(dir), Icon = new FontIcon { Glyph = "\uE8B7" } };
                    mi.Click += (_, _) => Navigate(target);
                    menu.Items.Add(mi);
                }
            }
        }
        catch { }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuFlyoutItem { Text = "No subfolders", IsEnabled = false });
        menu.ShowAt(anchor);
    }

    private void EditPath_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        bool editing = PathBox.Visibility == Visibility.Visible;
        PathBox.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        BreadcrumbScroll.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        if (!editing)
        {
            PathBox.Text = string.IsNullOrEmpty(ActiveTab.Location) ? "" : ActiveTab.Location;
            PathBox.Focus(FocusState.Programmatic);
            PathBox.SelectAll();
        }
    }

    private void PathBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            PathBox.Visibility = Visibility.Collapsed;
            BreadcrumbScroll.Visibility = Visibility.Visible;
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Enter)
        {
            var raw = PathBox.Text.Trim().Trim('"');
            PathBox.Visibility = Visibility.Collapsed;
            BreadcrumbScroll.Visibility = Visibility.Visible;
            if (string.IsNullOrEmpty(raw) || raw.Equals("This PC", StringComparison.OrdinalIgnoreCase))
                Navigate("");
            else if (File.Exists(raw))
                OpenFilePath(raw);
            else
                Navigate(raw);
            e.Handled = true;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyView();

    private void GroupBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GroupBox == null || _tabs.Count == 0) return;
        _groupMode = (ExplorerGroupMode)Math.Max(0, GroupBox.SelectedIndex);
        ApplyView();
    }

    private void Hidden_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        _showHidden = HiddenToggle.IsChecked == true;
        _ = LoadCurrentAsync();
    }

    private void ClearTagFilter_Click(object sender, RoutedEventArgs e) => SetTagFilter(null);

    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        Activated?.Invoke(this);
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<ExplorerSortField>(tag, out var field))
            return;
        if (_sortField == field) _sortDescending = !_sortDescending;
        else { _sortField = field; _sortDescending = field is ExplorerSortField.Size or ExplorerSortField.Modified; }
        ApplyView();
    }

    private void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int visible = ItemsList.ItemsSource is List<ExplorerEntry> flat ? flat.Count : _rawEntries.Count;
        UpdateStatus(visible);
        SelectionUpdated?.Invoke();
    }

    private void ItemsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        Activated?.Invoke(this);
        if (ItemsList.SelectedItem is ExplorerEntry entry)
            OpenEntry(entry);
    }

    private void ItemsList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ItemsList.SelectedItem is ExplorerEntry entry)
        {
            OpenEntry(entry);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Back)
        {
            Up_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.F2)
        {
            var selected = SelectedEntries();
            if (selected.Count > 0) _ = RenameEntriesAsync(selected);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete)
        {
            var selected = SelectedEntries();
            if (selected.Count > 0) _ = RecycleEntriesAsync(selected);
            e.Handled = true;
        }
    }

    private void OpenEntry(ExplorerEntry entry)
    {
        if (entry.IsFolder) Navigate(entry.Path);
        else OpenFilePath(entry.Path);
    }

    private void OpenFilePath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = $"Could not open: {ex.Message}"; }
    }

    internal async Task RenameEntriesAsync(List<ExplorerEntry> entries)
    {
        if (entries.Count == 0 || string.IsNullOrEmpty(CurrentLocation)) return;
        if (entries.Count == 1)
        {
            var entry = entries[0];
            var nextName = await ExplorerDialogs.PromptTextAsync(XamlRoot, "Rename", "New name", entry.Name, "Rename");
            if (string.IsNullOrEmpty(nextName) || nextName == entry.Name) return;
            string dir = Path.GetDirectoryName(entry.Path)!;
            string newPath = Path.Combine(dir, nextName);
            try
            {
                if (entry.IsFolder) Directory.Move(entry.Path, newPath);
                else File.Move(entry.Path, newPath);
                ExplorerStateStore.Shared.MoveMeta(entry.Path, newPath);
                ExplorerUndoManager.Shared.Record(new RenamePairsOp(new List<(string, string)> { (entry.Path, newPath) }, $"Rename {entry.Name}"));
                await LoadCurrentAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Rename failed: {ex.Message}";
            }
            return;
        }

        var previews = await ExplorerDialogs.ShowBulkRenameAsync(XamlRoot, entries);
        if (previews == null || previews.Count == 0) return;

        var pairs = new List<(string OldPath, string NewPath)>();
        ExplorerOperationQueue.Shared.Enqueue($"Bulk rename {previews.Count} items", previews.Count, job =>
        {
            foreach (var p in previews)
            {
                job.WaitIfPaused();
                job.Detail = $"{p.OldName} → {p.NewName}";
                if (p.Entry.IsFolder) Directory.Move(p.OldPath, p.NewPath);
                else File.Move(p.OldPath, p.NewPath);
                ExplorerStateStore.Shared.MoveMeta(p.OldPath, p.NewPath);
                pairs.Add((p.OldPath, p.NewPath));
                job.Done++;
                ExplorerOperationQueue.Shared.NotifyProgress();
            }
            if (pairs.Count > 0)
                ExplorerUndoManager.Shared.Record(new RenamePairsOp(pairs, $"Bulk rename {pairs.Count} items"));
            DispatcherQueue.TryEnqueue(() => _ = LoadCurrentAsync());
            return Task.CompletedTask;
        });
    }

    internal async Task RecycleEntriesAsync(List<ExplorerEntry> entries)
    {
        if (entries.Count == 0) return;
        var paths = entries.Select(e => e.Path).ToArray();
        bool ok = await Task.Run(() => FileTransferHelper.SendToRecycleBin(paths));
        if (!ok) StatusText.Text = "Some items could not be moved to Recycle Bin.";
        await LoadCurrentAsync();
    }

    internal async Task PermanentDeleteEntriesAsync(List<ExplorerEntry> entries)
    {
        if (entries.Count == 0 || (string.IsNullOrEmpty(CurrentLocation) && !_searchMode)) return;
        if (entries.Count == 1)
        {
            var e = entries[0];
            string parentDir = Path.GetDirectoryName(e.Path) ?? CurrentLocation;
            if (e.IsFolder)
            {
                if (!await FileActions.ConfirmDeleteFolder(XamlRoot, e.Path, 0)) return;
                await Task.Run(() => PermanentDeletion.DeleteFolder(parentDir, e.Path));
            }
            else
            {
                var item = new CleanupItem(e.Path, e.TypeLabel, "Deleted from Files.", e.Bytes, e.ModifiedUtc, e.CreatedUtc);
                if (!await FileActions.ConfirmDelete(XamlRoot, item)) return;
                await Task.Run(() => PermanentDeletion.Delete(parentDir, item));
            }
        }
        else
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"Permanently delete {entries.Count:N0} items?",
                PrimaryButtonText = "Permanently delete",
                CloseButtonText = "Discard",
                DefaultButton = ContentDialogButton.Close,
                Content = $"All {entries.Count:N0} selected items will bypass the Recycle Bin. This cannot be undone."
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            ExplorerOperationQueue.Shared.Enqueue($"Delete {entries.Count} items", entries.Count, job =>
            {
                foreach (var e in entries)
                {
                    job.WaitIfPaused();
                    job.Detail = e.Name;
                    string parentDir = Path.GetDirectoryName(e.Path) ?? CurrentLocation;
                    try
                    {
                        if (e.IsFolder) PermanentDeletion.DeleteFolder(parentDir, e.Path);
                        else PermanentDeletion.Delete(parentDir, new CleanupItem(e.Path, e.TypeLabel, "", e.Bytes, e.ModifiedUtc, e.CreatedUtc));
                    }
                    catch { }
                    job.Done++;
                    ExplorerOperationQueue.Shared.NotifyProgress();
                }
                DispatcherQueue.TryEnqueue(() => _ = LoadCurrentAsync());
                return Task.CompletedTask;
            });
            return;
        }
        if (_searchMode)
        {
            var deletedPaths = entries.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _rawEntries.RemoveAll(x => deletedPaths.Contains(x.Path));
            ApplyView();
        }
        else
        {
            await LoadCurrentAsync();
        }
    }

    internal async Task SetTagsAsync(List<ExplorerEntry> entries)
    {
        if (entries.Count == 0) return;
        var result = await ExplorerDialogs.ShowTagsDialogAsync(XamlRoot, entries);
        if (result == null) return;
        ExplorerStateStore.Shared.UpdateTags(entries.Select(e => e.Path), result.Value.Add, result.Value.Remove);
        await LoadCurrentAsync();
    }

    internal async Task SetColorAsync(List<ExplorerEntry> entries, string? hex)
    {
        if (entries.Count == 0) return;
        ExplorerStateStore.Shared.SetColor(entries.Select(e => e.Path), hex);
        await LoadCurrentAsync();
    }

    internal async Task CompressEntriesAsync(List<ExplorerEntry> entries)
    {
        if (entries.Count == 0 || string.IsNullOrEmpty(CurrentLocation)) return;
        string defaultName = entries.Count == 1 ? Path.GetFileNameWithoutExtension(entries[0].Name) + ".zip" : "Archive.zip";
        var zipName = await ExplorerDialogs.PromptTextAsync(XamlRoot, "Compress to ZIP", "Archive name.zip", defaultName, "Create ZIP");
        if (string.IsNullOrEmpty(zipName)) return;
        if (!zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) zipName += ".zip";
        string zipPath = FileTransferHelper.UniquePath(Path.Combine(CurrentLocation, zipName));

        ExplorerOperationQueue.Shared.Enqueue($"Compress {entries.Count} items", 1, job =>
        {
            job.Detail = Path.GetFileName(zipPath);
            FileTransferHelper.CompressToZip(entries, zipPath);
            job.Done = 1;
            DispatcherQueue.TryEnqueue(() => _ = LoadCurrentAsync());
            return Task.CompletedTask;
        });
    }

    internal async Task ExtractZipAsync(ExplorerEntry zipEntry)
    {
        if (string.IsNullOrEmpty(CurrentLocation)) return;
        string target = FileTransferHelper.UniquePath(Path.Combine(CurrentLocation, Path.GetFileNameWithoutExtension(zipEntry.Name)));
        ExplorerOperationQueue.Shared.Enqueue($"Extract {zipEntry.Name}", 1, job =>
        {
            job.Detail = Path.GetFileName(target);
            FileTransferHelper.ExtractZip(zipEntry.Path, target);
            job.Done = 1;
            DispatcherQueue.TryEnqueue(() => _ = LoadCurrentAsync());
            return Task.CompletedTask;
        });
    }

    internal async Task CreateNewFolderAsync()
    {
        if (string.IsNullOrEmpty(CurrentLocation)) return;
        var name = await ExplorerDialogs.PromptTextAsync(XamlRoot, "New folder", "Folder name", "New folder", "Create");
        if (string.IsNullOrEmpty(name)) return;
        string full = FileTransferHelper.UniquePath(Path.Combine(CurrentLocation, name));
        try
        {
            Directory.CreateDirectory(full);
            ExplorerUndoManager.Shared.Record(new CreateFolderOp(full));
            await LoadCurrentAsync();
        }
        catch (Exception ex) { StatusText.Text = $"Could not create folder: {ex.Message}"; }
    }

    internal async Task SmartOrganizeCurrentFolderAsync()
    {
        if (string.IsNullOrEmpty(CurrentLocation)) return;
        var moves = FileTransferHelper.PlanSmartOrganize(CurrentLocation, _rawEntries);
        if (moves.Count == 0)
        {
            StatusText.Text = "No loose files in this folder to organize.";
            return;
        }
        if (!await ExplorerDialogs.ConfirmSmartOrganizeAsync(XamlRoot, CurrentLocation, moves)) return;

        string dir = CurrentLocation;
        ExplorerOperationQueue.Shared.Enqueue($"Smart organize {Path.GetFileName(dir)}", moves.Count, job =>
        {
            var movedPairs = new List<(string Source, string Dest)>();
            var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in moves)
            {
                job.WaitIfPaused();
                job.Detail = Path.GetFileName(m.SourcePath);
                if (!Directory.Exists(m.TargetFolder))
                {
                    Directory.CreateDirectory(m.TargetFolder);
                    createdDirs.Add(m.TargetFolder);
                }
                string dest = FileTransferHelper.UniquePath(Path.Combine(m.TargetFolder, Path.GetFileName(m.SourcePath)));
                FileTransferHelper.MoveRaw(m.SourcePath, dest);
                ExplorerStateStore.Shared.MoveMeta(m.SourcePath, dest);
                movedPairs.Add((m.SourcePath, dest));
                job.Done++;
                ExplorerOperationQueue.Shared.NotifyProgress();
            }
            if (movedPairs.Count > 0)
                ExplorerUndoManager.Shared.Record(new MovePairsOp(movedPairs, createdDirs.ToList(), $"Smart organize {movedPairs.Count} files"));
            DispatcherQueue.TryEnqueue(() => _ = LoadCurrentAsync());
            return Task.CompletedTask;
        });
    }

    private void ItemsList_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        Activated?.Invoke(this);
        if (string.IsNullOrEmpty(CurrentLocation) && !_searchMode) return;

        ExplorerEntry? clicked = null;
        if (args.OriginalSource is DependencyObject dep)
        {
            while (dep != null && dep != ItemsList)
            {
                if (dep is FrameworkElement { DataContext: ExplorerEntry item })
                {
                    clicked = item;
                    break;
                }
                dep = VisualTreeHelper.GetParent(dep);
            }
        }

        if (clicked != null && !ItemsList.SelectedItems.Contains(clicked))
            ItemsList.SelectedItem = clicked;

        var selected = SelectedEntries();
        var menu = new MenuFlyout();

        void Add(string text, string glyph, Action run, bool enabled = true)
        {
            var mi = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            mi.Click += (_, _) => run();
            menu.Items.Add(mi);
        }

        if (selected.Count == 0)
        {
            Add("New folder…", "\uE8F4", () => _ = CreateNewFolderAsync());
            Add("Paste", "\uE77F", () => PasteRequested?.Invoke(CurrentLocation), CanPaste?.Invoke() == true);
            Add("Smart organize folder…", "\uE8CB", () => _ = SmartOrganizeCurrentFolderAsync());
            Add("Refresh", "\uE72C", () => _ = LoadCurrentAsync());
            Add("Bookmark this folder", "\uE734", () => Bookmark_Click(this, new RoutedEventArgs()));
        }
        else
        {
            var first = selected[0];
            if (selected.Count == 1)
            {
                Add("Open", first.IsFolder ? "\uE8B7" : "\uE8E5", () => OpenEntry(first));
                if (first.IsFolder)
                    Add("Open in new tab", "\uE710", () => OpenNewTab(first.Path));
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            Add("Copy", "\uE8C8", () => ClipboardRequested?.Invoke(selected, false));
            Add("Cut", "\uE8C6", () => ClipboardRequested?.Invoke(selected, true));
            if (CanPaste?.Invoke() == true)
                Add("Paste here", "\uE77F", () => PasteRequested?.Invoke(selected.Count == 1 && first.IsFolder ? first.Path : CurrentLocation));

            if (HasOtherPane?.Invoke() == true)
            {
                Add("Copy to other pane", "\uE8C8", () => SendToOtherPaneRequested?.Invoke(selected, false));
                Add("Move to other pane", "\uE8DE", () => SendToOtherPaneRequested?.Invoke(selected, true));
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            Add(selected.Count > 1 ? "Bulk rename…" : "Rename…", "\uE8AC", () => _ = RenameEntriesAsync(selected));
            Add("Tags & labels…", "\uE8EC", () => _ = SetTagsAsync(selected));

            var colorSub = new MenuFlyoutSubItem { Text = "Color label", Icon = new FontIcon { Glyph = "\uE790" } };
            foreach (var (name, hex) in ExplorerColorPalette.Presets)
            {
                var ci = new MenuFlyoutItem { Text = name, Icon = new FontIcon { Glyph = "\uE91F", Foreground = ExplorerColorPalette.BrushFromHex(hex) } };
                ci.Click += (_, _) => _ = SetColorAsync(selected, hex);
                colorSub.Items.Add(ci);
            }
            colorSub.Items.Add(new MenuFlyoutSeparator());
            var clearColor = new MenuFlyoutItem { Text = "Clear color" };
            clearColor.Click += (_, _) => _ = SetColorAsync(selected, null);
            colorSub.Items.Add(clearColor);
            menu.Items.Add(colorSub);

            Add("Compress to ZIP…", "\uF012", () => _ = CompressEntriesAsync(selected));
            if (selected.Count == 1 && !first.IsFolder && first.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                Add("Extract ZIP here", "\uE8B7", () => _ = ExtractZipAsync(first));

            if (selected.Count == 1)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                if (first.IsFolder)
                {
                    Add("Bookmark folder", "\uE734", () =>
                    {
                        ExplorerStateStore.Shared.ToggleBookmark(first.Path);
                        BookmarksUpdated?.Invoke();
                    });
                    Add("Analyze in Storage", "\uEDA2", () => AnalyzeInStorageRequested?.Invoke(first.Path));
                }
                else if (ExplorerSearchEngine.IsImageFile(first.Path))
                {
                    Add("Find visually similar images…", "\uE91B", () => VisualSearchRequested?.Invoke(first.Path));
                }
                Add("Reveal in Windows Explorer", "\uE838", () =>
                    Process.Start(new ProcessStartInfo("explorer.exe", first.IsFolder ? $"\"{first.Path}\"" : $"/select,\"{first.Path}\"") { UseShellExecute = true }));
                Add("Copy path", "\uE8C8", () =>
                {
                    var pkg = new DataPackage();
                    pkg.SetText(first.Path);
                    Clipboard.SetContent(pkg);
                });
                Add("Properties", "\uE946", () => PropertiesRequested?.Invoke(first));
            }
            else
            {
                Add("Copy all paths", "\uE8C8", () =>
                {
                    var pkg = new DataPackage();
                    pkg.SetText(string.Join(Environment.NewLine, selected.Select(s => s.Path)));
                    Clipboard.SetContent(pkg);
                });
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Move to Recycle Bin", "\uE74D", () => _ = RecycleEntriesAsync(selected));
            Add("Permanently delete…", "\uE74D", () => _ = PermanentDeleteEntriesAsync(selected));
        }

        if (args.TryGetPosition(ItemsList, out var point)) menu.ShowAt(ItemsList, point);
        else menu.ShowAt(ItemsList);
        args.Handled = true;
    }
}
