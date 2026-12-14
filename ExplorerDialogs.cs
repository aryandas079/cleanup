using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace CrispHaze;

internal static class ExplorerDialogs
{
    internal static async Task<string?> PromptTextAsync(XamlRoot root, string title, string placeholder, string initial = "", string primary = "Save")
    {
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = placeholder,
            MinWidth = 340
        };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            int dot = initial.LastIndexOf('.');
            if (dot > 0) box.Select(0, dot);
            else box.SelectAll();
        };
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = title,
            Content = box,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        var value = box.Text.Trim();
        return value.Length > 0 ? value : null;
    }

    internal static async Task<(ConflictResolution Resolution, bool ApplyToAll)?> ResolveConflictAsync(
        XamlRoot root, string fileName, string targetFolder, bool allowReplace)
    {
        var applyAll = new CheckBox { Content = "Apply to all remaining conflicts", IsChecked = false };
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = $"\"{fileName}\" already exists in:\n{targetFolder}\n\nChoose how to handle this conflict:",
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(applyAll);

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = "File or folder conflict",
            Content = stack,
            PrimaryButtonText = allowReplace ? "Replace file" : "",
            SecondaryButtonText = "Keep both",
            CloseButtonText = "Skip",
            DefaultButton = ContentDialogButton.Secondary
        };
        var result = await dialog.ShowAsync();
        bool all = applyAll.IsChecked == true;
        return result switch
        {
            ContentDialogResult.Primary => (ConflictResolution.Replace, all),
            ContentDialogResult.Secondary => (ConflictResolution.KeepBoth, all),
            _ => (ConflictResolution.Skip, all)
        };
    }

    internal static async Task<List<BulkRenamePreview>?> ShowBulkRenameAsync(XamlRoot root, IReadOnlyList<ExplorerEntry> entries)
    {
        var findBox = new TextBox { Header = "Find", PlaceholderText = "Text or regex to find" };
        var replaceBox = new TextBox { Header = "Replace with", PlaceholderText = "Replacement text" };
        var regexCheck = new CheckBox { Content = "Use regular expression", VerticalAlignment = VerticalAlignment.Bottom };
        var prefixBox = new TextBox { Header = "Prefix", PlaceholderText = "Added before name" };
        var suffixBox = new TextBox { Header = "Suffix", PlaceholderText = "Added before extension" };
        var numCheck = new CheckBox { Content = "Add numbering ({n} or suffix)", IsChecked = false };
        var startBox = new NumberBox { Header = "Start", Value = 1, Minimum = 0, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 100 };
        var stepBox = new NumberBox { Header = "Step", Value = 1, Minimum = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 100 };
        var padBox = new NumberBox { Header = "Digits", Value = 2, Minimum = 1, Maximum = 6, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 100 };
        var caseBox = new ComboBox { Header = "Case", SelectedIndex = 0, MinWidth = 140 };
        caseBox.Items.Add("Keep original");
        caseBox.Items.Add("lowercase");
        caseBox.Items.Add("UPPERCASE");
        caseBox.Items.Add("Title Case");

        var previewList = new ListView
        {
            MaxHeight = 240,
            SelectionMode = ListViewSelectionMode.None,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        var status = new TextBlock { FontSize = 12 };

        List<BulkRenamePreview> current = new();
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = $"Bulk rename ({entries.Count:N0} items)",
            PrimaryButtonText = "Apply rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        void RefreshPreview()
        {
            var rule = new BulkRenameRule(
                findBox.Text,
                replaceBox.Text,
                regexCheck.IsChecked == true,
                prefixBox.Text,
                suffixBox.Text,
                numCheck.IsChecked == true,
                (int)(double.IsNaN(startBox.Value) ? 1 : startBox.Value),
                (int)(double.IsNaN(stepBox.Value) ? 1 : stepBox.Value),
                (int)(double.IsNaN(padBox.Value) ? 2 : padBox.Value),
                (RenameCaseMode)Math.Max(0, caseBox.SelectedIndex));

            current = FileTransferHelper.PreviewBulkRename(entries, rule);
            previewList.Items.Clear();
            int conflicts = 0, changes = 0;
            foreach (var p in current)
            {
                if (p.HasConflict) conflicts++;
                if (!p.OldName.Equals(p.NewName, StringComparison.Ordinal)) changes++;
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(4, 2, 4, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var oldTb = new TextBlock { Text = p.OldName, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
                var arrow = new TextBlock { Text = "→", FontSize = 12 };
                var newTb = new TextBlock
                {
                    Text = p.HasConflict ? $"{p.NewName} (conflict)" : p.NewName,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                if (p.HasConflict) newTb.Foreground = new SolidColorBrush(Colors.OrangeRed);
                Grid.SetColumn(oldTb, 0);
                Grid.SetColumn(arrow, 1);
                Grid.SetColumn(newTb, 2);
                row.Children.Add(oldTb);
                row.Children.Add(arrow);
                row.Children.Add(newTb);
                previewList.Items.Add(row);
            }
            status.Text = conflicts > 0
                ? $"{conflicts} name conflict(s) detected — resolve before applying."
                : $"{changes} of {current.Count} item(s) will be renamed.";
            dialog.IsPrimaryButtonEnabled = conflicts == 0 && changes > 0;
        }

        findBox.TextChanged += (_, _) => RefreshPreview();
        replaceBox.TextChanged += (_, _) => RefreshPreview();
        regexCheck.Click += (_, _) => RefreshPreview();
        prefixBox.TextChanged += (_, _) => RefreshPreview();
        suffixBox.TextChanged += (_, _) => RefreshPreview();
        numCheck.Click += (_, _) => RefreshPreview();
        startBox.ValueChanged += (_, _) => RefreshPreview();
        stepBox.ValueChanged += (_, _) => RefreshPreview();
        padBox.ValueChanged += (_, _) => RefreshPreview();
        caseBox.SelectionChanged += (_, _) => RefreshPreview();

        var grid1 = new Grid { ColumnSpacing = 10 };
        grid1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(findBox, 0);
        Grid.SetColumn(replaceBox, 1);
        Grid.SetColumn(regexCheck, 2);
        grid1.Children.Add(findBox);
        grid1.Children.Add(replaceBox);
        grid1.Children.Add(regexCheck);

        var grid2 = new Grid { ColumnSpacing = 10 };
        grid2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(prefixBox, 0);
        Grid.SetColumn(suffixBox, 1);
        Grid.SetColumn(caseBox, 2);
        grid2.Children.Add(prefixBox);
        grid2.Children.Add(suffixBox);
        grid2.Children.Add(caseBox);

        var numRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        numCheck.VerticalAlignment = VerticalAlignment.Bottom;
        numRow.Children.Add(numCheck);
        numRow.Children.Add(startBox);
        numRow.Children.Add(stepBox);
        numRow.Children.Add(padBox);

        var body = new StackPanel { Spacing = 12, MinWidth = 560 };
        body.Children.Add(grid1);
        body.Children.Add(grid2);
        body.Children.Add(numRow);
        body.Children.Add(new TextBlock { Text = "Live preview", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13 });
        body.Children.Add(previewList);
        body.Children.Add(status);
        dialog.Content = body;

        RefreshPreview();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return current.Where(p => !p.HasConflict && !p.OldName.Equals(p.NewName, StringComparison.Ordinal)).ToList();
    }

    internal static async Task<(List<string> Add, List<string> Remove)?> ShowTagsDialogAsync(
        XamlRoot root, IReadOnlyList<ExplorerEntry> entries)
    {
        var store = ExplorerStateStore.Shared;
        var allTags = store.AllKnownTags();
        var common = entries.Count == 0
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(entries[0].Tags, StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries.Skip(1))
            common.IntersectWith(e.Tags);

        var anyPresent = new HashSet<string>(entries.SelectMany(e => e.Tags), StringComparer.OrdinalIgnoreCase);
        var checks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
        var listPanel = new StackPanel { Spacing = 6 };

        void AddCheck(string tag, bool? initialState)
        {
            if (checks.ContainsKey(tag)) return;
            var cb = new CheckBox
            {
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Children =
                {
                    new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 9, Height = 9, Fill = new ExplorerTag(tag).MarkerBrush },
                    new TextBlock { Text = tag }
                } },
                IsThreeState = initialState == null,
                IsChecked = initialState
            };
            checks[tag] = cb;
            listPanel.Children.Add(cb);
        }

        foreach (var tag in allTags)
        {
            bool? state = common.Contains(tag) ? true : anyPresent.Contains(tag) ? null : false;
            AddCheck(tag, state);
        }

        var customBox = new TextBox { PlaceholderText = "New tag name…", Width = 240 };
        var addBtn = new Button { Content = "Add tag" };
        addBtn.Click += (_, _) =>
        {
            var t = customBox.Text.Trim();
            if (t.Length == 0) return;
            if (checks.TryGetValue(t, out var existing))
                existing.IsChecked = true;
            else
                AddCheck(t, true);
            customBox.Text = "";
        };

        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addRow.Children.Add(customBox);
        addRow.Children.Add(addBtn);

        var body = new StackPanel { Spacing = 12, MinWidth = 340 };
        body.Children.Add(new TextBlock
        {
            Text = entries.Count == 1 ? $"Tags for {entries[0].Name}" : $"Tags for {entries.Count:N0} selected items",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        body.Children.Add(new ScrollViewer { MaxHeight = 220, Content = listPanel });
        body.Children.Add(addRow);

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = "Custom tags & labels",
            Content = body,
            PrimaryButtonText = "Apply tags",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var add = new List<string>();
        var remove = new List<string>();
        foreach (var (tag, cb) in checks)
        {
            if (cb.IsChecked == true) add.Add(tag);
            else if (cb.IsChecked == false) remove.Add(tag);
        }
        return (add, remove);
    }

    internal static async Task<bool> ConfirmSmartOrganizeAsync(
        XamlRoot root, string folder, List<SmartOrganizeMove> moves)
    {
        var summary = string.Join("\n", moves
            .GroupBy(m => m.Category)
            .OrderByDescending(g => g.Count())
            .Select(g => $"• {g.Key}/   ·   {g.Count():N0} {(g.Count() == 1 ? "file" : "files")}"));

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = "Smart organize folder",
            PrimaryButtonText = $"Organize {moves.Count:N0} files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer
            {
                MaxHeight = 300,
                Content = new TextBlock
                {
                    Text = $"Files in:\n{folder}\n\nwill be grouped into category subfolders (undoable via Ctrl+Z):\n\n{summary}",
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    internal static async Task<ExplorerWorkspace?> ShowWorkspacesDialogAsync(
        XamlRoot root, Func<string, ExplorerWorkspace> buildCurrent, Action<ExplorerWorkspace> loadWorkspace)
    {
        var store = ExplorerStateStore.Shared;
        var list = new ListView { MaxHeight = 240, SelectionMode = ListViewSelectionMode.Single };
        void Reload()
        {
            list.Items.Clear();
            foreach (var ws in store.GetWorkspaces())
            {
                string mode = ws.LayoutMode switch { 2 => "Dual-pane", 4 => "Quad-pane", _ => "Single-pane" };
                int tabs = ws.PaneTabs.Sum(p => p.Count);
                list.Items.Add(new StackPanel
                {
                    Tag = ws,
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = ws.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        new TextBlock { Text = $"{mode}   ·   {tabs} tab(s)", FontSize = 12, Opacity = 0.72 }
                    }
                });
            }
        }
        Reload();

        var nameBox = new TextBox { PlaceholderText = "Workspace name…", Width = 220 };
        var saveBtn = new Button { Content = "Save current" };
        saveBtn.Click += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            if (name.Length == 0) return;
            store.SaveWorkspace(buildCurrent(name));
            nameBox.Text = "";
            Reload();
        };

        var deleteBtn = new Button { Content = "Delete selected" };
        deleteBtn.Click += (_, _) =>
        {
            if (list.SelectedItem is StackPanel { Tag: ExplorerWorkspace ws })
            {
                store.DeleteWorkspace(ws.Name);
                Reload();
            }
        };

        var saveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        saveRow.Children.Add(nameBox);
        saveRow.Children.Add(saveBtn);
        saveRow.Children.Add(deleteBtn);

        var body = new StackPanel { Spacing = 12, MinWidth = 420 };
        body.Children.Add(saveRow);
        body.Children.Add(list);

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = "Workspaces & saved sessions",
            Content = body,
            PrimaryButtonText = "Open selected",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
            list.SelectedItem is StackPanel { Tag: ExplorerWorkspace selected })
        {
            loadWorkspace(selected);
            return selected;
        }
        return null;
    }

    internal sealed record CommandPaletteItem(string Title, string Subtitle, string Glyph, Action Execute);

    internal static async Task ShowCommandPaletteAsync(XamlRoot root, List<CommandPaletteItem> items,
        string title = "File tools", string? placeholder = null, Func<string, CommandPaletteItem?>? typed = null)
    {
        var box = new TextBox
        {
            PlaceholderText = placeholder ?? "Type a command, folder, bookmark, workspace, or saved search…",
            MinWidth = 430
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, "CommandPaletteBox");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, box.PlaceholderText);
        var list = new ListView
        {
            MaxHeight = 320,
            SelectionMode = ListViewSelectionMode.Single
        };

        List<CommandPaletteItem> visible = items.ToList();
        void Refresh()
        {
            string q = box.Text.Trim();
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            visible = string.IsNullOrEmpty(q)
                ? items.ToList()
                : items.Where(i => words.All(w =>
                    i.Title.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                    i.Subtitle.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(i => i.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                    .ToList();
            if (q.Length > 0 && typed?.Invoke(q) is { } extra)
            {
                if (visible.Count == 0 || SmartQuery.Looks(q)) visible.Insert(0, extra);
                else visible.Add(extra);
            }

            list.Items.Clear();
            foreach (var item in visible.Take(120))
            {
                var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(6, 8, 6, 8), Tag = item };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var icon = new FontIcon { Glyph = item.Glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
                // One line per row keeps the list calm; the longer hint is a tooltip and still searchable.
                var textStack = new TextBlock { Text = item.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                if (!string.IsNullOrEmpty(item.Subtitle))
                {
                    ToolTipService.SetToolTip(row, item.Subtitle);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(row, item.Subtitle);
                }
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, item.Title);
                Grid.SetColumn(icon, 0);
                Grid.SetColumn(textStack, 1);
                row.Children.Add(icon);
                row.Children.Add(textStack);
                list.Items.Add(row);
            }
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }

        CommandPaletteItem? chosen = null;
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = title,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.None
        };

        void RunSelected()
        {
            if (list.SelectedItem is Grid { Tag: CommandPaletteItem cmd })
            {
                chosen = cmd;
                dialog.Hide();
            }
        }

        box.TextChanged += (_, _) => Refresh();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { RunSelected(); e.Handled = true; }
            else if (e.Key == VirtualKey.Down && list.Items.Count > 0)
            {
                list.SelectedIndex = Math.Min(list.Items.Count - 1, list.SelectedIndex + 1);
                list.ScrollIntoView(list.SelectedItem);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Up && list.Items.Count > 0)
            {
                list.SelectedIndex = Math.Max(0, list.SelectedIndex - 1);
                list.ScrollIntoView(list.SelectedItem);
                e.Handled = true;
            }
        };
        list.IsItemClickEnabled = true;
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is Grid { Tag: CommandPaletteItem command })
            {
                chosen = command;
                dialog.Hide();
            }
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);

        var body = new StackPanel { Spacing = 10, MinWidth = 430 };
        body.Children.Add(box);
        body.Children.Add(list);
        dialog.Content = body;

        Refresh();
        await dialog.ShowAsync();
        chosen?.Execute();
    }
}
