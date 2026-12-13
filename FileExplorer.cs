using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using static CleanApp.SystemData;

namespace CleanApp;

public sealed partial class MainWindow
{
    private bool _explorerInitialized;
    private int _explorerLayoutMode = 1; // 1 = Single, 2 = Dual, 4 = Quad
    private readonly List<ExplorerPane> _panes = new();
    private ExplorerPane? _activePane;
    private readonly List<string> _clipboardPaths = new();
    private bool _clipboardCut;
    private CancellationTokenSource? _globalSearchCts;
    private ExplorerPane? _searchPane;

    private void InitializeExplorer()
    {
        if (_explorerInitialized) return;
        _explorerInitialized = true;

        SearchScopeBox.SelectedIndex = 2;
        WarmFileIndex();
        ExplorerSidebar.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Right) { _activePane?.FocusFiles(); e.Handled = true; return; }
            if (e.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End)) return;
            var buttons = ExplorerSidebar.Children.OfType<Button>().ToList();
            if (buttons.Count == 0) return;
            int pos = buttons.FindIndex(b => b.FocusState != FocusState.Unfocused);
            int index = e.Key switch { VirtualKey.Home => 0, VirtualKey.End => buttons.Count - 1, VirtualKey.Up => pos - 1, _ => pos + 1 };
            buttons[Math.Clamp(index, 0, buttons.Count - 1)].Focus(FocusState.Keyboard);
            e.Handled = true;
        };
        Closed += (_, _) => { ClearSpotlight(); ExplorerNameIndex.Reset(); };
        ExplorerGlobalStatus.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            ExplorerGlobalStatus.Visibility = string.IsNullOrEmpty(ExplorerGlobalStatus.Text) ? Visibility.Collapsed : Visibility.Visible);
        LoadFilesView();
        LoadCommandSettings();
        BuildColorToolbarMenu();
        PopulateSearchFilterChoices();
        ExplorerUndoManager.Shared.Changed += () => DispatcherQueue.TryEnqueue(UpdateUndoRedoUi);
        ExplorerOperationQueue.Shared.Changed += () => DispatcherQueue.TryEnqueue(UpdateQueueBadge);

        var last = ExplorerStateStore.Shared.GetLastSession();
        if (last != null)
            ApplyWorkspace(last, saveSession: false);
        else
            SetExplorerLayout(1, saveSession: false);

        PopulateExplorerSidebar();
        UpdateUndoRedoUi();
        UpdateQueueBadge();
        UpdateToolbarState();
    }

    private void BuildColorToolbarMenu()
    {
        ColorToolbarMenu.Items.Clear();
        foreach (var (name, hex) in ExplorerColorPalette.Presets)
        {
            var item = new MenuFlyoutItem
            {
                Text = name,
                Icon = new FontIcon { Glyph = "\uE91F", Foreground = ExplorerColorPalette.BrushFromHex(hex) }
            };
            item.Click += (_, _) =>
            {
                if (_activePane != null)
                    _ = _activePane.SetColorAsync(_activePane.SelectedEntries(), hex);
            };
            ColorToolbarMenu.Items.Add(item);
        }
        ColorToolbarMenu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "Clear color" };
        clear.Click += (_, _) =>
        {
            if (_activePane != null)
                _ = _activePane.SetColorAsync(_activePane.SelectedEntries(), null);
        };
        ColorToolbarMenu.Items.Add(clear);
    }

    private ExplorerPane CreatePane()
    {
        var pane = new ExplorerPane
        {
            HasOtherPane = () => _panes.Count > 1,
            CanPaste = () => _clipboardPaths.Count > 0
        };
        pane.PreviewRequested += entry => _ = RunTool(() => PreviewFile(entry));
        pane.OpenedFile += path => RememberFile(_openedFiles, path);
        pane.AvailableTools = FileTools;
        pane.IsPinned = _pinnedTools.Contains;
        pane.Activated += SetActivePane;
        pane.SessionChanged += SaveCurrentSession;
        pane.SearchEnded += target =>
        {
            if (_searchPane != target) return;
            _globalSearchCts?.Cancel();
            if (target == _activePane && GlobalSearchBox.FocusState == FocusState.Unfocused)
                GlobalSearchBox.Text = "";
        };
        pane.SelectionUpdated += UpdateToolbarState;
        pane.BookmarksUpdated += PopulateExplorerSidebar;
        pane.AnalyzeInStorageRequested += path =>
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return;
            _activeDisk = new DiskLocation(root) { Path = path };
            DiskLabel.Text = $"Disk   ·   {root}";
            foreach (var nav in Navigation.MenuItems)
            {
                if (nav is NavigationViewItem navItem && navItem.Tag is string tag && tag == "Storage")
                {
                    Navigation.SelectedItem = navItem;
                    break;
                }
            }
        };
        pane.PropertiesRequested += entry =>
        {
            var fields = new List<Detail>
            {
                new("Type", entry.TypeLabel),
                new("Category", entry.SmartCategory),
                new("Location", Path.GetDirectoryName(entry.Path) ?? entry.Path)
            };
            if (!entry.IsFolder) fields.Add(new("Size", Size(entry.Bytes)));
            fields.Add(new("Created", entry.CreatedUtc.ToLocalTime().ToString("g")));
            fields.Add(new("Modified", entry.ModifiedUtc.ToLocalTime().ToString("g")));
            if (!string.IsNullOrEmpty(entry.CustomColorHex))
                fields.Add(new("Color label", ExplorerColorPalette.NameForHex(entry.CustomColorHex)));
            if (entry.Tags.Count > 0)
                fields.Add(new("Tags", entry.TagsText));
            _ = Details(entry.Name, fields);
        };
        pane.ClipboardRequested += (items, cut) => SetClipboard(items, cut);
        pane.PasteRequested += targetFolder => _ = PasteToFolderAsync(targetFolder);
        pane.SendToOtherPaneRequested += (items, move) => _ = SendToOtherPaneAsync(pane, items, move);
        pane.VisualSearchRequested += path => _ = RunVisualSearchAsync(path);
        return pane;
    }

    private void SetActivePane(ExplorerPane pane)
    {
        if (_activePane != pane) _autoSearch?.Cancel();
        _activePane = pane;
        foreach (var p in _panes)
            p.SetActive(p == pane);
        UpdateToolbarState();
    }

    private void SetExplorerLayout(int mode, bool saveSession = true)
    {
        _explorerLayoutMode = mode is 2 or 4 ? mode : 1;

        while (_panes.Count < _explorerLayoutMode)
            _panes.Add(CreatePane());
        while (_panes.Count > _explorerLayoutMode)
        {
            if (_panes[^1] == _searchPane) _globalSearchCts?.Cancel();
            _panes.RemoveAt(_panes.Count - 1);
        }

        PaneGrid.Children.Clear();
        PaneGrid.RowDefinitions.Clear();
        PaneGrid.ColumnDefinitions.Clear();

        if (_explorerLayoutMode == 1)
        {
            PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            PaneGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            PaneGrid.Children.Add(_panes[0]);
        }
        else if (_explorerLayoutMode == 2)
        {
            PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            PaneGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < 2; i++)
            {
                Grid.SetColumn(_panes[i], i);
                PaneGrid.Children.Add(_panes[i]);
            }
        }
        else
        {
            PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            PaneGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            PaneGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            PaneGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < 4; i++)
            {
                Grid.SetRow(_panes[i], i / 2);
                Grid.SetColumn(_panes[i], i % 2);
                PaneGrid.Children.Add(_panes[i]);
            }
        }

        if (_activePane == null || !_panes.Contains(_activePane))
            SetActivePane(_panes[0]);
        else
            SetActivePane(_activePane);

        UpdateLayoutButtons();
        if (saveSession) SaveCurrentSession();
    }

    private void UpdateLayoutButtons()
    {
        void StyleBtn(Button btn, bool selected)
        {
            btn.Background = selected
                ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]
                : new SolidColorBrush(Colors.Transparent);
            btn.Foreground = selected
                ? new SolidColorBrush(Colors.White)
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            btn.BorderThickness = new Thickness(0);
        }
        StyleBtn(LayoutSingleBtn, _explorerLayoutMode == 1);
        StyleBtn(LayoutDualBtn, _explorerLayoutMode == 2);
        StyleBtn(LayoutQuadBtn, _explorerLayoutMode == 4);
    }

    private ExplorerWorkspace BuildWorkspaceSnapshot(string name)
    {
        return new ExplorerWorkspace
        {
            Name = name,
            LayoutMode = _explorerLayoutMode,
            PaneTabs = _panes.Select(p => p.Tabs.Select(t => t.Location).ToList()).ToList(),
            ActiveTabs = _panes.Select(p => p.ActiveTabIndex).ToList()
        };
    }

    private void SaveCurrentSession()
    {
        if (!_explorerInitialized || _panes.Count == 0) return;
        ExplorerStateStore.Shared.SaveLastSession(BuildWorkspaceSnapshot("_last_session"));
    }

    private void ApplyWorkspace(ExplorerWorkspace ws, bool saveSession = true)
    {
        int mode = ws.LayoutMode is 2 or 4 ? ws.LayoutMode : 1;
        SetExplorerLayout(mode, saveSession: false);
        for (int i = 0; i < _panes.Count; i++)
        {
            var tabs = i < ws.PaneTabs.Count ? ws.PaneTabs[i] : new List<string> { "" };
            int active = i < ws.ActiveTabs.Count ? ws.ActiveTabs[i] : 0;
            _panes[i].RestoreTabs(tabs, active);
        }
        SetActivePane(_panes[0]);
        if (saveSession) SaveCurrentSession();
    }

    private void PopulateExplorerSidebar()
    {
        ExplorerSidebar.Children.Clear();

        void AddSectionHeader(string text)
        {
            var header = Text(text, true, 11);
            header.Margin = new Thickness(8, 10, 6, 3);
            ExplorerSidebar.Children.Add(header);
        }

        void AddNavItem(string label, string glyph, string target, Action? onRemove = null)
        {
            var grid = Columns(18, -1, onRemove != null ? 24 : 0);
            grid.ColumnSpacing = 8;
            var icon = Icon(glyph, 14);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var text = Text(label, false, 12);

            if (onRemove != null)
            {
                var del = new Button
                {
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 9 },
                    Padding = new Thickness(4, 2, 4, 2),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                del.Click += (_, _) => onRemove();
                Place(grid, icon, text, del);
            }
            else
            {
                Place(grid, icon, text);
            }

            var btn = RowButton(grid);
            btn.Padding = new Thickness(8, 5, 6, 5);
            btn.CornerRadius = new CornerRadius(6);
            ToolTipService.SetToolTip(btn, string.IsNullOrEmpty(target) ? "This PC" : target);
            btn.Click += (_, _) => _activePane?.Navigate(target);
            ExplorerSidebar.Children.Add(btn);
        }

        AddNavItem("This PC", "\uE7F8", "");

        var bookmarks = ExplorerStateStore.Shared.GetBookmarks();
        if (bookmarks.Count > 0)
        {
            AddSectionHeader("Bookmarks");
            foreach (var bm in bookmarks)
            {
                string path = bm.Path;
                AddNavItem(bm.Name, "\uE735", path, () =>
                {
                    ExplorerStateStore.Shared.RemoveBookmark(path);
                    PopulateExplorerSidebar();
                    _ = _activePane?.RefreshAsync();
                });
            }
        }

        AddSectionHeader("Quick access");
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads))
            AddNavItem("Downloads", "\uE896", downloads);

        (string Label, string Glyph, Environment.SpecialFolder Folder)[] quick =
        [
            ("Desktop", "\uE8FC", Environment.SpecialFolder.Desktop),
            ("Documents", "\uE8A5", Environment.SpecialFolder.MyDocuments),
            ("Pictures", "\uE91B", Environment.SpecialFolder.MyPictures),
            ("Videos", "\uE8B2", Environment.SpecialFolder.MyVideos),
            ("Music", "\uE8D6", Environment.SpecialFolder.MyMusic),
            ("User profile", "\uE77B", Environment.SpecialFolder.UserProfile)
        ];
        foreach (var (label, glyph, folder) in quick)
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                AddNavItem(label, glyph, path);
        }

        AddSectionHeader("Drives");
        foreach (var drive in FileExplorerService.GetDrives())
            AddNavItem(drive.Title, "\uEDA2", drive.Root);

        AddSectionHeader("Tags");
        foreach (var tag in ExplorerStateStore.Shared.AllKnownTags())
        {
            string currentTag = tag;
            var grid = Columns(18, -1);
            grid.ColumnSpacing = 8;
            var icon = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 10, Height = 10, Fill = new ExplorerTag(tag).MarkerBrush };
            icon.VerticalAlignment = VerticalAlignment.Center;
            Place(grid, icon, Text(currentTag, false, 12));
            var btn = RowButton(grid);
            btn.Padding = new Thickness(8, 5, 6, 5);
            btn.CornerRadius = new CornerRadius(6);
            btn.Click += (_, _) =>
            {
                _autoSearch?.Cancel();
                GlobalSearchBox.Text = "";
                _ = RunGlobalSearchAsync(new ExplorerSearchQuery { Tag = currentTag, Scope = ExplorerSearchScope.AllDrives }, false);
            };
            ExplorerSidebar.Children.Add(btn);
        }
    }

    private void UpdateToolbarState()
    {
        if (!_explorerInitialized) return;
        var pane = _activePane;
        bool inFolder = pane != null && !string.IsNullOrEmpty(pane.CurrentLocation);
        var selected = pane?.SelectedEntries() ?? new List<ExplorerEntry>();
        bool hasSelection = selected.Count > 0;
        FileActionsBar.Visibility = ShowActions.IsChecked == true && hasSelection ? Visibility.Visible : Visibility.Collapsed;

        CmdNewFolder.IsEnabled = inFolder;
        CmdCopy.IsEnabled = hasSelection;
        CmdCut.IsEnabled = hasSelection;
        CmdPaste.IsEnabled = inFolder && _clipboardPaths.Count > 0;
        CmdRename.IsEnabled = hasSelection;
        CmdRenameLabel.Text = selected.Count > 1 ? "Bulk rename" : "Rename";
        CmdTags.IsEnabled = hasSelection;
        CmdColor.IsEnabled = hasSelection;
        CmdOrganize.IsEnabled = inFolder;
        CmdZip.IsEnabled = hasSelection;
        CmdRecycle.IsEnabled = hasSelection;
        CmdDelete.IsEnabled = hasSelection;
    }

    private void UpdateUndoRedoUi()
    {
        if (!_explorerInitialized) return;
        var mgr = ExplorerUndoManager.Shared;
        UndoButton.IsEnabled = mgr.CanUndo;
        RedoButton.IsEnabled = mgr.CanRedo;
        ToolTipService.SetToolTip(UndoButton, mgr.UndoLabel);
        ToolTipService.SetToolTip(RedoButton, mgr.RedoLabel);
    }

    private void UpdateQueueBadge()
    {
        if (!_explorerInitialized) return;
        int active = ExplorerOperationQueue.Shared.ActiveCount;
        QueueLabel.Text = active > 0 ? active.ToString() : "";
        QueueLabel.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetClipboard(List<ExplorerEntry> items, bool cut)
    {
        if (items.Count == 0) return;
        _clipboardPaths.Clear();
        _clipboardPaths.AddRange(items.Select(i => i.Path));
        foreach (var item in items) RememberFile(_fileHistory, item.Path);
        _clipboardCut = cut;
        ExplorerGlobalStatus.Text = $"{(cut ? "Cut" : "Copied")} {items.Count:N0} {(items.Count == 1 ? "item" : "items")} to clipboard.";
        UpdateToolbarState();
    }

    private async Task PasteToFolderAsync(string destFolder)
    {
        if (_clipboardPaths.Count == 0 || string.IsNullOrEmpty(destFolder) || !Directory.Exists(destFolder)) return;
        await TransferFilesAsync(_clipboardPaths.ToList(), destFolder, _clipboardCut);
        if (_clipboardCut)
        {
            _clipboardPaths.Clear();
            _clipboardCut = false;
            UpdateToolbarState();
        }
    }

    private async Task SendToOtherPaneAsync(ExplorerPane sourcePane, List<ExplorerEntry> items, bool move)
    {
        int idx = _panes.IndexOf(sourcePane);
        if (idx < 0 || _panes.Count < 2) return;
        var targetPane = _panes.Skip(idx + 1).Concat(_panes.Take(idx))
            .FirstOrDefault(p => !string.IsNullOrEmpty(p.CurrentLocation));
        if (targetPane == null)
        {
            ExplorerGlobalStatus.Text = "Open a destination folder in another pane first.";
            return;
        }
        await TransferFilesAsync(items.Select(i => i.Path).ToList(), targetPane.CurrentLocation, move);
    }

    private async Task TransferFilesAsync(List<string> sources, string destFolder, bool move)
    {
        var planned = new List<(string Source, string Dest, bool Replace)>();
        ConflictResolution? applyAll = null;

        foreach (var src in sources)
        {
            if (!File.Exists(src) && !Directory.Exists(src)) continue;
            string baseName = Path.GetFileName(src.TrimEnd('\\'));
            string candidate = Path.Combine(destFolder, baseName);

            bool same = string.Equals(Path.GetFullPath(src).TrimEnd('\\'), Path.GetFullPath(candidate).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            ConflictResolution? resolution = null;
            if (same)
            {
                if (move) continue;
                resolution = ConflictResolution.KeepBoth;
            }
            else if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                bool allowReplace = File.Exists(src) && File.Exists(candidate);
                if (applyAll.HasValue && (allowReplace || applyAll != ConflictResolution.Replace))
                {
                    resolution = applyAll.Value;
                }
                else
                {
                    var choice = await ExplorerDialogs.ResolveConflictAsync(FilesPage.XamlRoot, baseName, destFolder, allowReplace);
                    if (choice == null) continue;
                    resolution = choice.Value.Resolution;
                    if (choice.Value.ApplyToAll) applyAll = resolution;
                }
            }

            if (resolution == ConflictResolution.Skip) continue;
            string? resolved = FileTransferHelper.ResolveDestinationPath(src, destFolder, resolution);
            if (!string.IsNullOrEmpty(resolved))
                planned.Add((src, resolved, resolution == ConflictResolution.Replace));
        }

        if (planned.Count == 0) return;

        string opLabel = $"{(move ? "Move" : "Copy")} {planned.Count} item(s)";
        ExplorerOperationQueue.Shared.Enqueue(opLabel, planned.Count, job =>
        {
            var completed = new List<(string Source, string Dest)>();
            try
            {
                foreach (var (src, dst, replace) in planned)
                {
                    job.Detail = $"{Path.GetFileName(src)} → {Path.GetFileName(destFolder)}";
                    ExplorerTransfer.Run(src, dst, move, replace, job);
                    if (move) ExplorerStateStore.Shared.MoveMeta(src, dst);
                    if (!replace && (move || File.Exists(dst))) completed.Add((src, dst));
                    job.Done++;
                    ExplorerOperationQueue.Shared.NotifyProgress();
                }
            }
            finally
            {
                if (completed.Count > 0)
                {
                    if (move)
                        ExplorerUndoManager.Shared.Record(new MovePairsOp(completed, new List<string>(), $"Move {completed.Count} item(s)"));
                    else
                        ExplorerUndoManager.Shared.Record(new CopyPairsOp(completed, $"Copy {completed.Count} file(s)"));
                }
            }

            DispatcherQueue.TryEnqueue(async () =>
            {
                foreach (var p in _panes.ToArray()) await p.RefreshAsync();
                ExplorerGlobalStatus.Text = $"Completed: {opLabel}";
            });
            return Task.CompletedTask;
        });
    }

    private void LayoutMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int mode))
            SetExplorerLayout(mode);
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        var result = await Task.Run(() => ExplorerUndoManager.Shared.Undo());
        ExplorerGlobalStatus.Text = result.Message;
        foreach (var p in _panes) await p.RefreshAsync();
    }

    private async void Redo_Click(object sender, RoutedEventArgs e)
    {
        var result = await Task.Run(() => ExplorerUndoManager.Shared.Redo());
        ExplorerGlobalStatus.Text = result.Message;
        foreach (var p in _panes) await p.RefreshAsync();
    }

    private async void Workspaces_Click(object sender, RoutedEventArgs e)
    {
        await ExplorerDialogs.ShowWorkspacesDialogAsync(
            FilesPage.XamlRoot,
            BuildWorkspaceSnapshot,
            ws => ApplyWorkspace(ws));
    }

    private void QueueButton_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 360, MaxHeight = 360 };
        var listPanel = new StackPanel { Spacing = 8 };

        void RenderJobs()
        {
            listPanel.Children.Clear();
            var jobs = ExplorerOperationQueue.Shared.Snapshot();
            if (jobs.Count == 0)
            {
                listPanel.Children.Add(Text("No operations in queue.", true, 13));
                return;
            }
            foreach (var job in jobs)
            {
                var card = new Border
                {
                    Background = Brush("CardBackgroundFillColorSecondaryBrush"),
                    BorderBrush = Brush("CardStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8)
                };
                var stack = new StackPanel { Spacing = 4 };
                var top = Columns(-1, 0, 0);
                top.ColumnSpacing = 6;
                var title = Text($"{job.Title} ({job.Status})", false, 12);
                var pauseBtn = new Button
                {
                    Content = job.IsPaused ? "Resume" : "Pause",
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 11,
                    IsEnabled = job.Status is ExplorerJobStatus.Running or ExplorerJobStatus.Paused
                };
                pauseBtn.Click += (_, _) => { job.TogglePause(); RenderJobs(); };
                var cancelBtn = new Button
                {
                    Content = "Cancel",
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 11,
                    IsEnabled = job.Status is ExplorerJobStatus.Pending or ExplorerJobStatus.Running or ExplorerJobStatus.Paused
                };
                cancelBtn.Click += (_, _) => { job.Cancel(); RenderJobs(); };
                Place(top, title, pauseBtn, cancelBtn);
                stack.Children.Add(top);

                if (!string.IsNullOrEmpty(job.Detail))
                    stack.Children.Add(Text(job.Detail, true, 11));
                if (job.Speed.Length > 0) stack.Children.Add(Text(job.Speed, false, 12));
                stack.Children.Add(new ProgressBar { Maximum = job.Total, Value = job.Done, Height = 5 });
                card.Child = stack;
                listPanel.Children.Add(card);
            }
        }

        RenderJobs();
        var clearBtn = new Button { Content = "Clear finished", HorizontalAlignment = HorizontalAlignment.Right };
        clearBtn.Click += (_, _) => { ExplorerOperationQueue.Shared.ClearCompleted(); RenderJobs(); };
        panel.Children.Add(clearBtn);
        panel.Children.Add(new ScrollViewer { MaxHeight = 300, Content = listPanel });

        var flyout = new Flyout { Content = panel };
        void OnChanged() => DispatcherQueue.TryEnqueue(RenderJobs);
        ExplorerOperationQueue.Shared.Changed += OnChanged;
        flyout.Closed += (_, _) => ExplorerOperationQueue.Shared.Changed -= OnChanged;
        flyout.ShowAt(QueueButton);
    }

    private void CmdNewFolder_Click(object sender, RoutedEventArgs e) => _ = _activePane?.CreateNewFolderAsync();
    private void CmdCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) SetClipboard(_activePane.SelectedEntries(), cut: false);
    }
    private void CmdCut_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) SetClipboard(_activePane.SelectedEntries(), cut: true);
    }
    private void CmdPaste_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null && !string.IsNullOrEmpty(_activePane.CurrentLocation))
            _ = PasteToFolderAsync(_activePane.CurrentLocation);
    }
    private void CmdRename_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) _ = _activePane.RenameEntriesAsync(_activePane.SelectedEntries());
    }
    private void CmdTags_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) _ = _activePane.SetTagsAsync(_activePane.SelectedEntries());
    }
    private void CmdOrganize_Click(object sender, RoutedEventArgs e) => _ = _activePane?.SmartOrganizeCurrentFolderAsync();
    private void CmdZip_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) _ = _activePane.CompressEntriesAsync(_activePane.SelectedEntries());
    }
    private void CmdRecycle_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) _ = _activePane.RecycleEntriesAsync(_activePane.SelectedEntries());
    }
    private void CmdDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_activePane != null) _ = _activePane.PermanentDeleteEntriesAsync(_activePane.SelectedEntries());
    }

    private void PopulateSearchFilterChoices()
    {
        FilterColorBox.Items.Clear();
        FilterColorBox.Items.Add("Any color");
        foreach (var (name, _) in ExplorerColorPalette.Presets)
            FilterColorBox.Items.Add(name);
        FilterColorBox.SelectedIndex = 0;

        FilterTagBox.Items.Clear();
        FilterTagBox.Items.Add("Any tag");
        foreach (var tag in ExplorerStateStore.Shared.AllKnownTags())
            FilterTagBox.Items.Add(tag);
        FilterTagBox.SelectedIndex = 0;
    }

    private ExplorerSearchQuery BuildCurrentSearchQuery()
    {
        string? colorHex = null;
        if (FilterColorBox.SelectedIndex > 0 && FilterColorBox.SelectedItem is string colorName)
        {
            foreach (var (name, hex) in ExplorerColorPalette.Presets)
                if (name.Equals(colorName, StringComparison.OrdinalIgnoreCase)) colorHex = hex;
        }
        string? tag = FilterTagBox.SelectedIndex > 0 ? FilterTagBox.SelectedItem as string : null;
        return new ExplorerSearchQuery
        {
            Text = GlobalSearchBox.Text.Trim(),
            Scope = SearchScopeBox.SelectedIndex switch
            {
                1 => ExplorerSearchScope.CurrentDrive,
                2 => ExplorerSearchScope.AllDrives,
                _ => ExplorerSearchScope.CurrentFolder
            },
            Category = FilterCategoryBox.SelectedItem as string ?? "Any",
            SizePreset = FilterSizeBox.SelectedItem as string ?? "Any",
            DatePreset = FilterDateBox.SelectedItem as string ?? "Any",
            Extension = FilterExtBox.Text.Trim(),
            UseRegex = SearchRegexToggle.IsChecked == true,
            SearchContent = SearchContentToggle.IsChecked == true,
            ColorHex = colorHex,
            Tag = tag
        };
    }

    private void ApplyQueryToSearchUi(ExplorerSearchQuery q)
    {
        GlobalSearchBox.Text = q.Text;
        SearchScopeBox.SelectedIndex = q.Scope switch
        {
            ExplorerSearchScope.CurrentDrive => 1,
            ExplorerSearchScope.AllDrives => 2,
            _ => 0
        };
        SearchRegexToggle.IsChecked = q.UseRegex;
        SearchContentToggle.IsChecked = q.SearchContent;
        FilterCategoryBox.SelectedItem = q.Category;
        FilterSizeBox.SelectedItem = q.SizePreset;
        FilterDateBox.SelectedItem = q.DatePreset;
        FilterExtBox.Text = q.Extension;
        PopulateSearchFilterChoices();
        if (!string.IsNullOrEmpty(q.ColorHex))
            FilterColorBox.SelectedItem = ExplorerColorPalette.NameForHex(q.ColorHex);
        if (!string.IsNullOrEmpty(q.Tag))
            FilterTagBox.SelectedItem = q.Tag;
    }

    private CancellationTokenSource? _autoSearch;

    private void WarmFileIndex() => _ = Task.Run(() =>
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (_lifetime.IsCancellationRequested) return;
            if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady)
                ExplorerNameIndex.For(drive.Name);
        }
    });

    private void SearchScope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (GlobalSearchBox == null) return;
        GlobalSearchBox.PlaceholderText = SearchScopeBox.SelectedIndex switch
        {
            0 => "Search this folder", 1 => "Search this drive", _ => "Search all drives"
        };
    }

    private async void GlobalSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_explorerInitialized || _activePane == null || GlobalSearchBox.FocusState == FocusState.Unfocused) return;
        _autoSearch?.Cancel();
        _autoSearch?.Dispose();
        if (_searchPane == _activePane) _globalSearchCts?.Cancel();
        var text = GlobalSearchBox.Text.Trim();
        if (text.Length < 2 || SearchContentToggle.IsChecked == true || SearchRegexToggle.IsChecked == true ||
            text.Contains(':') || text.StartsWith("find ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("show ", StringComparison.OrdinalIgnoreCase))
        {
            _activePane.ExitSearchMode();
            return;
        }
        var pending = _autoSearch = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var target = _activePane;
        var location = target.CurrentLocation;
        try
        {
            await Task.Delay(155, pending.Token);
            if (pending == _autoSearch && !pending.IsCancellationRequested && target == _activePane && location == target.CurrentLocation)
                await RunGlobalSearchAsync(null, false);
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunGlobalSearchAsync(ExplorerSearchQuery? overrideQuery = null, bool save = true)
    {
        if (_activePane == null) return;
        _autoSearch?.Cancel();
        ExplorerGlobalStatus.Text = "";
        var query = overrideQuery ?? BuildCurrentSearchQuery();
        if (string.IsNullOrWhiteSpace(query.Text) &&
            query.Category == "Any" &&
            query.SizePreset == "Any" &&
            query.DatePreset == "Any" &&
            string.IsNullOrWhiteSpace(query.Extension) &&
            string.IsNullOrEmpty(query.ColorHex) &&
            string.IsNullOrWhiteSpace(query.Tag))
        {
            _activePane.ExitSearchMode();
            return;
        }

        if (_searchPane != _activePane && _globalSearchCts != null && !_globalSearchCts.IsCancellationRequested)
            _searchPane?.ExitSearchMode();
        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _globalSearchCts = cts;

        if (save) ExplorerStateStore.Shared.AddSearchHistory(query);
        bool completed = false;
        var targetPane = _activePane;
        _searchPane = targetPane;
        string label = query.SummaryText;
        targetPane.ShowSearchResults(label, new List<ExplorerEntry>(), loading: true);

        try
        {
            var results = await ExplorerSearchEngine.SearchAsync(
                query,
                targetPane.CurrentLocation,
                batch => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!completed && !cts.IsCancellationRequested && _globalSearchCts == cts)
                        targetPane.ShowSearchResults(label, batch, loading: true);
                }),
                cts.Token);

            if (!cts.IsCancellationRequested && _globalSearchCts == cts)
            {
                targetPane.ShowSearchResults(label, results, loading: false);

            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || _globalSearchCts != cts) return;
            ExplorerGlobalStatus.Text = $"Search failed: {ex.Message}";
            targetPane.ShowSearchResults(label, new List<ExplorerEntry>(), loading: false);
        }
        finally { completed = true; }
    }

    private async Task RunVisualSearchAsync(string referencePath)
    {
        if (_activePane == null || string.IsNullOrEmpty(referencePath) || !File.Exists(referencePath)) return;
        if (_searchPane != _activePane && _globalSearchCts != null && !_globalSearchCts.IsCancellationRequested)
            _searchPane?.ExitSearchMode();
        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _globalSearchCts = cts;

        var targetPane = _activePane;
        _searchPane = targetPane;
        string scope = !string.IsNullOrEmpty(targetPane.CurrentLocation)
            ? targetPane.CurrentLocation
            : Path.GetDirectoryName(referencePath) ?? "";
        string label = $"Visually similar to {Path.GetFileName(referencePath)}";
        targetPane.ShowSearchResults(label, new List<ExplorerEntry>(), loading: true);

        try
        {
            var results = await ExplorerSearchEngine.FindVisuallySimilarImagesAsync(referencePath, scope, cts.Token);
            if (!cts.IsCancellationRequested && _globalSearchCts == cts)
            {
                targetPane.ShowSearchResults(label, results, loading: false);
                ExplorerGlobalStatus.Text = $"Visual similarity search: {results.Count:N0} similar image(s) found";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ExplorerGlobalStatus.Text = ex.Message;
            targetPane.ExitSearchMode();
        }
    }

    private void GlobalSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down)
        {
            _activePane?.FocusFiles();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            _ = RunGlobalSearchAsync();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            GlobalSearchBox.Text = "";
            _activePane?.ExitSearchMode();
            _activePane?.FocusFiles();
            e.Handled = true;
        }
    }

    private void GlobalSearchGo_Click(object sender, RoutedEventArgs e) => _ = RunGlobalSearchAsync();

    private void SearchFiltersToggle_Click(object sender, RoutedEventArgs e)
    {
        bool open = SearchFiltersToggle.IsChecked == true;
        AdvancedSearchPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) PopulateSearchFilterChoices();
    }

    private void ResetSearchFilters_Click(object sender, RoutedEventArgs e)
    {
        FilterCategoryBox.SelectedIndex = 0;
        FilterExtBox.Text = "";
        FilterSizeBox.SelectedIndex = 0;
        FilterDateBox.SelectedIndex = 0;
        FilterColorBox.SelectedIndex = 0;
        FilterTagBox.SelectedIndex = 0;
        SearchRegexToggle.IsChecked = false;
        SearchContentToggle.IsChecked = false;
    }

    private async void VisualSearch_Click(object sender, RoutedEventArgs e)
    {
        var selected = _activePane?.SelectedEntries().FirstOrDefault(x => !x.IsFolder && ExplorerSearchEngine.IsImageFile(x.Path));
        if (selected != null)
        {
            await RunVisualSearchAsync(selected.Path);
            return;
        }
        var path = await ExplorerDialogs.PromptTextAsync(
            FilesPage.XamlRoot,
            "Visual similarity search",
            @"Enter full path to a reference image (e.g. C:\Pictures\photo.jpg)",
            "",
            "Find similar");
        if (!string.IsNullOrEmpty(path))
            await RunVisualSearchAsync(path.Trim('"'));
    }

    private void SearchHistory_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 380, MaxHeight = 420 };
        var contentPanel = new StackPanel { Spacing = 6 };
        var flyout = new Flyout { Content = panel };

        void Render()
        {
            contentPanel.Children.Clear();
            var saved = ExplorerStateStore.Shared.GetSavedQueries();
            contentPanel.Children.Add(Text("Saved queries", true, 12));
            if (saved.Count == 0)
                contentPanel.Children.Add(Text("No saved queries yet.", true, 12));
            foreach (var q in saved)
            {
                var query = q;
                var row = Columns(-1, 28);
                row.ColumnSpacing = 6;
                var runBtn = RowButton(new StackPanel
                {
                    Spacing = 1,
                    Children = { Text(query.Name, false, 13), Text(query.SummaryText, true, 11) }
                });
                runBtn.Padding = new Thickness(8, 5, 8, 5);
                runBtn.Click += (_, _) =>
                {
                    flyout.Hide();
                    ApplyQueryToSearchUi(query);
                    _ = RunGlobalSearchAsync(query);
                };
                var delBtn = new Button
                {
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
                    Padding = new Thickness(6, 4, 6, 4),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0)
                };
                delBtn.Click += (_, _) => { ExplorerStateStore.Shared.DeleteSavedQuery(query.Name); Render(); };
                Place(row, runBtn, delBtn);
                contentPanel.Children.Add(row);
            }

            var history = ExplorerStateStore.Shared.GetSearchHistory();
            contentPanel.Children.Add(Text("Recent searches", true, 12));
            if (history.Count == 0)
                contentPanel.Children.Add(Text("No recent searches.", true, 12));
            foreach (var h in history.Take(10))
            {
                var query = h;
                var btn = RowButton(Text(query.SummaryText, false, 12));
                btn.Padding = new Thickness(8, 5, 8, 5);
                btn.Click += (_, _) =>
                {
                    flyout.Hide();
                    ApplyQueryToSearchUi(query);
                    _ = RunGlobalSearchAsync(query);
                };
                contentPanel.Children.Add(btn);
            }
        }

        var saveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var saveBtn = new Button { Content = "Save current query…" };
        saveBtn.Click += async (_, _) =>
        {
            flyout.Hide();
            var name = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Save search query", "Query name…", GlobalSearchBox.Text.Trim(), "Save");
            if (string.IsNullOrEmpty(name)) return;
            var q = BuildCurrentSearchQuery();
            q.Name = name;
            ExplorerStateStore.Shared.SaveQuery(q);
            ExplorerGlobalStatus.Text = $"Saved search query \"{name}\"";
        };
        var clearBtn = new Button { Content = "Clear history" };
        clearBtn.Click += (_, _) => { ExplorerStateStore.Shared.ClearSearchHistory(); Render(); };
        saveRow.Children.Add(saveBtn);
        saveRow.Children.Add(clearBtn);

        Render();
        panel.Children.Add(saveRow);
        panel.Children.Add(new ScrollViewer { MaxHeight = 320, Content = contentPanel });
        flyout.ShowAt(SearchHistoryButton);
    }

    private async void CommandPalette_Click(object sender, RoutedEventArgs e) => await OpenCommandPaletteAsync();

    private async Task OpenCommandPaletteAsync()
    {
        var items = new List<ExplorerDialogs.CommandPaletteItem>
        {
            new("Layout: Single pane", "Switch Files to 1-pane mode", "\uE737", () => SetExplorerLayout(1)),
            new("Layout: Dual pane", "Switch Files to 2-pane side-by-side mode", "\uE737", () => SetExplorerLayout(2)),
            new("Layout: Quad pane", "Switch Files to 4-pane grid mode", "\uE80A", () => SetExplorerLayout(4)),
            new("New tab", "Open a new tab in the active pane (Ctrl+T)", "\uE710", () => _activePane?.OpenNewTab(_activePane.CurrentLocation)),
            new("Close current tab", "Close the active tab (Ctrl+W)", "\uE711", () => _activePane?.CloseActiveTab()),
            new("New folder…", "Create a new folder in the active pane", "\uE8F4", () => _ = _activePane?.CreateNewFolderAsync()),
            new("Rename / Bulk rename…", "Rename selected files or folders (F2)", "\uE8AC", () => { if (_activePane != null) _ = _activePane.RenameEntriesAsync(_activePane.SelectedEntries()); }),
            new("Tags & labels…", "Manage custom tags on selected items", "\uE8EC", () => { if (_activePane != null) _ = _activePane.SetTagsAsync(_activePane.SelectedEntries()); }),
            new("Smart organize folder…", "Auto-group loose files into category subfolders", "\uE8CB", () => _ = _activePane?.SmartOrganizeCurrentFolderAsync()),
            new("Visual similarity search…", "Find visually similar images", "\uE91B", () => VisualSearch_Click(this, new RoutedEventArgs())),
            new("Bookmark current folder", "Add or remove bookmark (Ctrl+D)", "\uE734", () =>
            {
                if (_activePane != null && !string.IsNullOrEmpty(_activePane.CurrentLocation))
                {
                    ExplorerStateStore.Shared.ToggleBookmark(_activePane.CurrentLocation);
                    PopulateExplorerSidebar();
                    _ = _activePane.RefreshAsync();
                }
            }),
            new("Undo", ExplorerUndoManager.Shared.UndoLabel + " (Ctrl+Z)", "\uE7A7", () => Undo_Click(this, new RoutedEventArgs())),
            new("Redo", ExplorerUndoManager.Shared.RedoLabel + " (Ctrl+Y)", "\uE7A6", () => Redo_Click(this, new RoutedEventArgs())),
            new("Workspaces & saved sessions…", "Save or switch multi-pane workspaces", "\uE7F4", () => Workspaces_Click(this, new RoutedEventArgs())),
            new("Focus global search", "Jump to Global Search (Ctrl+F)", "\uE721", () => GlobalSearchBox.Focus(FocusState.Programmatic)),
            new("Go to This PC", "Show all drives in active pane", "\uE7F8", () => _activePane?.Navigate("")),
            new("Open Memory & Trim RAM", "Switch to Memory section", "\uEEA0", () => OpenSectionByTag("Memory")),
            new("Open Storage Analyzer", "Switch to Storage section", "\uEDA2", () => OpenSectionByTag("Storage"))
        };

        foreach (var bm in ExplorerStateStore.Shared.GetBookmarks())
        {
            string p = bm.Path;
            items.Add(new($"Bookmark: {bm.Name}", p, "\uE735", () => _activePane?.Navigate(p)));
        }
        foreach (var d in FileExplorerService.GetDrives())
        {
            string root = d.Root;
            items.Add(new($"Drive: {d.Title}", $"{Size(d.Free)} free of {Size(d.Total)}", "\uEDA2", () => _activePane?.Navigate(root)));
        }
        foreach (var ws in ExplorerStateStore.Shared.GetWorkspaces())
        {
            var workspace = ws;
            items.Add(new($"Workspace: {ws.Name}", $"{ws.LayoutMode}-pane layout", "\uE7F4", () => ApplyWorkspace(workspace)));
        }
        foreach (var sq in ExplorerStateStore.Shared.GetSavedQueries())
        {
            var query = sq;
            items.Add(new($"Saved search: {sq.Name}", sq.SummaryText, "\uE721", () =>
            {
                ApplyQueryToSearchUi(query);
                _ = RunGlobalSearchAsync(query);
            }));
        }

        items.InsertRange(0, FileTools());
        await ExplorerDialogs.ShowCommandPaletteAsync(FilesPage.XamlRoot, items);
    }

    private void OpenSectionByTag(string tag)
    {
        foreach (var entry in Navigation.MenuItems)
        {
            if (entry is NavigationViewItem item && item.Tag is string t && t == tag)
            {
                Navigation.SelectedItem = item;
                break;
            }
        }
    }

    private const string ExplorerKeys = """
        Tab / Shift+Tab    Move between controls
        F6 / Shift+F6    Cycle panes     Ctrl+B    Sidebar
        Ctrl+1 / 2 / 4    Change layout
        Ctrl+T / W    New tab / close tab
        Ctrl+Tab / Ctrl+Shift+Tab    Next / previous tab
        Ctrl+L    Edit address
        Alt+Left / Right / Up    Back / forward / parent
        Ctrl+F    Search     ↓    Focus results
        Esc    Leave search or clear selection
        Ctrl+K    Tools     F5    Refresh
        Ctrl+H    Show hidden items
        Ctrl+D    Bookmark folder
        Ctrl+Enter    Open folder in a new tab
        Enter    Open     Space    Spotlight
        ← / →    Browse previews     K    Play or pause
        Shift+F10    Context menu     Alt+Enter    Properties
        Ctrl+A    Select all     F2    Rename
        Ctrl+C / X / V    Copy / cut / paste
        Ctrl+Shift+C    Copy paths
        Ctrl+Shift+N    New folder
        Ctrl+Shift+T    Edit tags
        Delete    Recycle     Shift+Delete    Permanent delete prompt
        Ctrl+Z / Y    Undo / redo
        """;

    private static bool IsCtrlDown() =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void FilesPage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_activePane == null || FilesPage.Visibility != Visibility.Visible || Spotlight.Visibility == Visibility.Visible) return;
        static bool Down(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var pane = _activePane;
        bool ctrl = IsCtrlDown(), shift = Down(VirtualKey.Shift), alt = Down(VirtualKey.Menu);
        bool editing = FocusManager.GetFocusedElement(FilesPage.XamlRoot) is TextBox or PasswordBox;
        if (e.OriginalSource is DependencyObject origin)
        {
            bool inside = false;
            for (var parent = origin; parent != null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is TextBox or PasswordBox) editing = true;
                if (parent == FilesPage) { inside = true; break; }
            }
            if (!inside && !(ctrl && e.Key is VirtualKey.K or VirtualKey.F or VirtualKey.L) && e.Key is not (VirtualKey.F6 or VirtualKey.F1)) return;
        }
        if (ctrl && e.Key == VirtualKey.B && !editing)
        {
            if (PlacesPanel.Visibility == Visibility.Visible)
                ExplorerSidebar.Children.OfType<Button>().FirstOrDefault()?.Focus(FocusState.Keyboard);
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.F6)
        {
            int i = _panes.IndexOf(pane);
            var next = _panes[(i + _panes.Count + (shift ? -1 : 1)) % _panes.Count];
            SetActivePane(next);
            next.FocusFiles();
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.F3 || ctrl && e.Key == VirtualKey.F)
        {
            GlobalSearchBox.Focus(FocusState.Keyboard);
            GlobalSearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.L || alt && e.Key == VirtualKey.D)
        {
            pane.Go(VirtualKey.L);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.Tab)
        {
            pane.SwitchTab(shift ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (editing && !(ctrl && e.Key is VirtualKey.K or VirtualKey.T or VirtualKey.W)) return;
        if (alt && e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Enter)
        {
            pane.Go(e.Key);
            e.Handled = true;
            return;
        }
        if (!ctrl)
        {
            if (e.Key == VirtualKey.F5) _ = pane.RefreshAsync();
            else if (e.Key == (VirtualKey)0x5D || shift && e.Key == VirtualKey.F10) pane.ShowKeyboardMenu();
            else if (e.Key == VirtualKey.Escape) pane.Go(e.Key);
            else if (shift && e.Key == VirtualKey.Delete) _ = pane.PermanentDeleteEntriesAsync(pane.SelectedEntries());
            else if (e.Key == VirtualKey.F1) _ = Report("Keyboard shortcuts", ExplorerKeys);
            else return;
            e.Handled = true;
            return;
        }
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
            && _shortcuts.TryGetValue(e.Key.ToString(), out var title))
        {
            FileTools().FirstOrDefault(item => item.Title == title)?.Execute();
            e.Handled = true;
            return;
        }
        if (shift)
        {
            if (e.Key == VirtualKey.N) _ = pane.CreateNewFolderAsync();
            else if (e.Key == VirtualKey.T) _ = pane.SetTagsAsync(pane.SelectedEntries());
            else if (e.Key == VirtualKey.C)
            {
                var paths = pane.SelectedEntries();
                if (paths.Count > 0)
                {
                    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    package.SetText(string.Join(Environment.NewLine, paths.Select(item => item.Path)));
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                }
            }
            else return;
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case VirtualKey.A:
            case VirtualKey.H:
                pane.Go(e.Key);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                if (pane.SelectedEntries().FirstOrDefault() is { IsFolder: true } dir) pane.OpenNewTab(dir.Path);
                e.Handled = true;
                break;
            case VirtualKey.Number1:
            case VirtualKey.Number2:
            case VirtualKey.Number4:
                SetExplorerLayout((int)e.Key - (int)VirtualKey.Number0);
                e.Handled = true;
                break;
            case VirtualKey.K:
                _ = OpenCommandPaletteAsync();
                e.Handled = true;
                break;
            case VirtualKey.F:
                GlobalSearchBox.Focus(FocusState.Programmatic);
                GlobalSearchBox.SelectAll();
                e.Handled = true;
                break;
            case VirtualKey.T:
                _activePane.OpenNewTab(_activePane.CurrentLocation);
                e.Handled = true;
                break;
            case VirtualKey.W:
                _activePane.CloseActiveTab();
                e.Handled = true;
                break;
            case VirtualKey.C:
                SetClipboard(_activePane.SelectedEntries(), cut: false);
                e.Handled = true;
                break;
            case VirtualKey.X:
                SetClipboard(_activePane.SelectedEntries(), cut: true);
                e.Handled = true;
                break;
            case VirtualKey.V:
                if (!string.IsNullOrEmpty(_activePane.CurrentLocation))
                    _ = PasteToFolderAsync(_activePane.CurrentLocation);
                e.Handled = true;
                break;
            case VirtualKey.Z:
                Undo_Click(sender, e);
                e.Handled = true;
                break;
            case VirtualKey.Y:
                Redo_Click(sender, e);
                e.Handled = true;
                break;
            case VirtualKey.D:
                if (!string.IsNullOrEmpty(_activePane.CurrentLocation))
                {
                    ExplorerStateStore.Shared.ToggleBookmark(_activePane.CurrentLocation);
                    PopulateExplorerSidebar();
                    _ = _activePane.RefreshAsync();
                }
                e.Handled = true;
                break;
        }
    }
}
