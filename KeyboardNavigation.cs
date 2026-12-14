using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace CrispHaze;

internal static class KeyboardFocus
{
    internal static bool Down(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    internal static bool Inside(DependencyObject? element, DependencyObject root)
    {
        for (; element != null; element = VisualTreeHelper.GetParent(element))
            if (element == root) return true;
        return false;
    }

    internal static bool Move(Control? control)
    {
        if (control == null || !control.IsEnabled || !control.Focus(FocusState.Keyboard)) return false;
        control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return true;
    }
}

public sealed partial class MainWindow
{
    private async System.Threading.Tasks.Task ShowKeyboardHelp(bool files)
    {
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 14, 0) };
        var entries = new System.Collections.Generic.List<(TextBlock Heading, Grid Row, string Search)>();
        void Group(string title, params (string Keys, string Action)[] shortcuts)
        {
            var heading = Text(title, size: 15);
            heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            heading.Margin = new Thickness(0, panel.Children.Count > 0 ? 14 : 0, 0, 4);
            panel.Children.Add(heading);
            foreach (var (keys, action) in shortcuts)
            {
                var row = Columns(-.44, -.56);
                var label = Text(keys, size: 13);
                var description = Text(action, size: 13);
                label.TextWrapping = description.TextWrapping = TextWrapping.Wrap;
                label.TextTrimming = description.TextTrimming = TextTrimming.None;
                Place(row, new Border {
                    BorderBrush = Brush("CardStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
                    Background = Brush("SubtleFillColorSecondaryBrush"), CornerRadius = new CornerRadius(5),
                    HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4), Child = label
                }, description);
                panel.Children.Add(row);
                entries.Add((heading, row, $"{title} {keys} {action}"));
            }
        }

        void FilesGroup() => Group("Files",
            ("Tab / Shift+Tab", "Move between controls"),
            ("F6 / Shift+F6", "Cycle panes"),
            ("Ctrl+B", "Sidebar"),
            ("Ctrl+1 / 2 / 4", "Change layout"),
            ("Ctrl+T / W", "New tab / close tab"),
            ("Ctrl+Tab / Ctrl+Shift+Tab", "Next / previous tab"),
            ("Ctrl+L", "Edit address"),
            ("Alt+Left / Right / Up", "Back / forward / parent"),
            ("Ctrl+F", "Search"),
            ("↓", "Focus results"),
            ("Esc", "Leave search or clear selection"),
            ("Ctrl+K", "Search everything, including file tools"),
            ("F5", "Refresh"),
            ("Ctrl+H", "Show hidden items"),
            ("Ctrl+D", "Bookmark folder"),
            ("Ctrl+Enter", "Open folder in a new tab"),
            ("Enter", "Open"),
            ("Space", "Spotlight"),
            ("← / →", "Browse previews"),
            ("K", "Play or pause"),
            ("Shift+F10", "Context menu"),
            ("Alt+Enter", "Properties"),
            ("Ctrl+A", "Select all"),
            ("F2", "Rename"),
            ("Ctrl+C / X / V", "Copy / cut / paste"),
            ("Ctrl+Shift+C", "Copy paths"),
            ("Ctrl+Shift+N", "New folder"),
            ("Ctrl+Shift+T", "Edit tags"),
            ("Delete", "Recycle"),
            ("Shift+Delete", "Permanent delete prompt"),
            ("Ctrl+Z / Y", "Undo / redo"));
        if (files) FilesGroup();
        if (HealthPage?.Visibility == Visibility.Visible) HealthGroup();
        Group("Sections",
            ("Alt+1", "Dashboard"),
            ("Alt+2", "Memory"),
            ("Alt+3", "Storage"),
            ("Alt+4", "Files"),
            ("Alt+5", "System Health"),
            ("Alt+6", "Network"),
            ("Alt+7", "Applications"),
            ("Alt+8", "Automation"),
            ("Alt+9", "Settings"),
            ("Ctrl+PgUp / PgDn", "Previous / next section"),
            ("Alt+M", "Focus the section menu"),
            ("Right arrow", "Enter a page from the menu"),
            ("F6", "Switch menu and page, or cycle file panes"));
        Group("Navigation",
            ("Ctrl+K", "Search every feature and action"),
            ("Tab / Shift+Tab", "Next / previous control"),
            ("Arrow keys", "Move between controls"),
            ("Enter / Space", "Activate a button"),
            ("Home / End", "First / last control"),
            ("Page Up / Down", "Scroll"),
            ("Esc", "Collapse a section or return to the menu"),
            ("F1", "Keyboard shortcuts"));
        Group("Storage & cleanup",
            ("Alt+Up / Backspace", "Open the parent folder"),
            ("F5", "Refresh storage"),
            ("Ctrl+F", "Search cleanup results"),
            ("Down arrow", "Enter cleanup results"));
        void HealthGroup() => Group("System Health",
            ("F5", "Refresh readings and diagnostics"),
            ("Enter / Space", "Open details or expand a section"),
            ("Esc", "Close details or collapse a section"));
        if (HealthPage?.Visibility != Visibility.Visible) HealthGroup();
        if (!files) FilesGroup();

        var search = new TextBox { PlaceholderText = "Find a shortcut or action" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(search, search.PlaceholderText);
        var empty = Text("No matching shortcuts", true);
        empty.Visibility = Visibility.Collapsed;
        panel.Children.Add(empty);
        var results = new ScrollViewer { Content = panel, Height = Math.Clamp(Navigation.XamlRoot.Size.Height - 260, 140, 420) };
        search.TextChanged += (_, _) =>
        {
            string query = search.Text.Trim();
            foreach (var item in entries) item.Heading.Visibility = Visibility.Collapsed;
            bool found = false;
            foreach (var item in entries)
            {
                bool match = item.Search.Contains(query, StringComparison.OrdinalIgnoreCase);
                item.Row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (!match) continue;
                item.Heading.Visibility = Visibility.Visible;
                found = true;
            }
            empty.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
            results.ChangeView(null, 0, null, true);
        };
        search.PreviewKeyDown += (_, e) =>
        {
            double step = e.Key switch
            {
                VirtualKey.PageDown => results.ViewportHeight * .85,
                VirtualKey.PageUp => -results.ViewportHeight * .85,
                VirtualKey.Down => 38,
                VirtualKey.Up => -38,
                _ => 0
            };
            if (step == 0) return;
            e.Handled = true;
            results.ChangeView(null, Math.Clamp(results.VerticalOffset + step, 0, results.ScrollableHeight), null, true);
        };
        var body = new StackPanel { Width = Math.Clamp(Navigation.XamlRoot.Size.Width - 120, 280, 480), Spacing = 12 };
        body.Children.Add(search);
        body.Children.Add(results);
        var dialog = new ContentDialog {
            Title = "Keyboard shortcuts", CloseButtonText = "Close", XamlRoot = Navigation.XamlRoot, Content = body
        };
        dialog.Opened += (_, _) => search.Focus(FocusState.Keyboard);
        await dialog.ShowAsync();
    }

    private void FocusSection()
    {
        if (Navigation.SelectedItem is not NavigationViewItem item) return;
        switch (item.Tag as string)
        {
            case "Health": KeyboardFocus.Move(HealthThermalButton); break;
            case "Files": _activePane?.FocusFiles(); break;
            case "Memory": KeyboardFocus.Move(MemoryTabs.SelectedItem); break;
            case "Storage": KeyboardFocus.Move(DiskPicker); break;
            case "Dashboard": KeyboardFocus.Move(FocusManager.FindFirstFocusableElement(Dashboard) as Control); break;
            default: KeyboardFocus.Move(item); break;
        }
    }

    private void App_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || Spotlight.Visibility == Visibility.Visible ||
            Navigation.SelectedItem is not NavigationViewItem current) return;
        var focused = FocusManager.GetFocusedElement(Navigation.XamlRoot) as DependencyObject;
        bool ctrl = IsCtrlDown(), alt = KeyboardFocus.Down(VirtualKey.Menu);
        var key = e.Key;
        int index = Navigation.MenuItems.IndexOf(current);
        int target = -1;
        if (alt && key is >= VirtualKey.Number1 and <= VirtualKey.Number9)
            target = (int)key - (int)VirtualKey.Number1;
        else if (ctrl && key is VirtualKey.PageUp or VirtualKey.PageDown)
            target = (index + Navigation.MenuItems.Count + (key == VirtualKey.PageUp ? -1 : 1)) % Navigation.MenuItems.Count;
        if (target >= 0 && target < Navigation.MenuItems.Count)
        {
            e.Handled = true;
            Navigation.SelectedItem = Navigation.MenuItems[target];
            DispatcherQueue.TryEnqueue(FocusSection);
            return;
        }

        if (ctrl && !alt && key == VirtualKey.K)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) _ = OpenGlobalPaletteAsync();
            return;
        }
        bool menu = !KeyboardFocus.Inside(focused, PageBackground);
        if (key == VirtualKey.F1)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown)
                _ = ShowKeyboardHelp(current.Tag as string == "Files");
            return;
        }
        if (alt && key == VirtualKey.M || !menu && key == VirtualKey.F6 && FilesPage?.Visibility != Visibility.Visible)
        {
            e.Handled = true;
            KeyboardFocus.Move(current);
            return;
        }
        if (menu && (key == VirtualKey.F6 || key == VirtualKey.Right && focused is NavigationViewItem))
        {
            e.Handled = true;
            if (focused is NavigationViewItem nav) Navigation.SelectedItem = nav;
            DispatcherQueue.TryEnqueue(FocusSection);
            return;
        }
        if (FilesPage?.Visibility == Visibility.Visible)
        {
            FilesPage_KeyDown(sender, e);
            return;
        }
        if (HealthPage?.Visibility == Visibility.Visible)
        {
            if (key == VirtualKey.F5)
            {
                if (HealthRefreshButton.IsEnabled && !e.KeyStatus.WasKeyDown) ShowHealth();
                e.Handled = true;
                return;
            }
            if (key == VirtualKey.Escape && focused is not ComboBox { IsDropDownOpen: true })
            {
                foreach (var (button, panel, arrow) in new[] {
                    (HealthPowerButton, HealthPowerPanel, HealthPowerArrow),
                    (HealthCrashButton, HealthCrashPanel, HealthCrashArrow),
                    (HealthHardwareButton, HealthHardwarePanel, HealthHardwareArrow),
                    (HealthDriverButton, HealthDriverContainer, HealthDriverArrow),
                    (HealthIntegrityButton, HealthIntegrityContainer, HealthIntegrityArrow) })
                {
                    if (panel.Visibility != Visibility.Visible || focused != button && !KeyboardFocus.Inside(focused, panel)) continue;
                    KeyboardFocus.Move(button);
                    ToggleHealthBlock(panel, arrow);
                    e.Handled = true;
                    return;
                }
            }
        }
        if (NetworkPage?.Visibility == Visibility.Visible && key == VirtualKey.F5 && !e.KeyStatus.WasKeyDown)
        {
            RefreshNetwork_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (ApplicationsPage?.Visibility == Visibility.Visible && key == VirtualKey.F5 && !e.KeyStatus.WasKeyDown)
        {
            RefreshApps_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (AutomationPage?.Visibility == Visibility.Visible && key == VirtualKey.F5 && !e.KeyStatus.WasKeyDown)
        {
            RefreshAutomation_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (menu || (focused is TextBox or ComboBox or SelectorBarItem && key != VirtualKey.Escape)) return;
        if (focused is ComboBox { IsDropDownOpen: true }) return;
        if (!ctrl && !alt && focused is Button && key is VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right)
        {
            var direction = key switch
            {
                VirtualKey.Up => FocusNavigationDirection.Up,
                VirtualKey.Down => FocusNavigationDirection.Down,
                VirtualKey.Left => FocusNavigationDirection.Left,
                _ => FocusNavigationDirection.Right
            };
            var next = FocusManager.FindNextElement(direction, new FindNextElementOptions { SearchRoot = PageScroll.Content as DependencyObject }) as Control;
            if (KeyboardFocus.Move(next)) e.Handled = true;
            return;
        }
        if (key == VirtualKey.Escape)
        {
            if (KeyboardFocus.Inside(focused, AppPanel) || focused == AppsButton && AppPanel.Visibility == Visibility.Visible)
            {
                Toggle(AppPanel, AppsArrow);
                KeyboardFocus.Move(AppsButton);
            }
            else if (KeyboardFocus.Inside(focused, TipsPanel) || focused == TipsButton && TipsPanel.Visibility == Visibility.Visible)
            {
                Toggle(TipsPanel, TipsArrow);
                KeyboardFocus.Move(TipsButton);
            }
            else KeyboardFocus.Move(current);
        }
        else if (StoragePage?.Visibility == Visibility.Visible && _activeDisk != null &&
                 (alt && key == VirtualKey.Up || key == VirtualKey.Back))
        {
            StorageParent();
            KeyboardFocus.Move(DiskPicker);
        }
        else if (StoragePage?.Visibility == Visibility.Visible && key == VirtualKey.F5 && _storageScan == null && _activeDisk != null)
            RefreshStorage();
        else if (ctrl || alt) return;
        else if (key is VirtualKey.Home or VirtualKey.End)
        {
            var content = PageScroll.Content as DependencyObject;
            var edge = key == VirtualKey.Home ? FocusManager.FindFirstFocusableElement(content) : FocusManager.FindLastFocusableElement(content);
            KeyboardFocus.Move(edge as Control);
        }
        else if (key is VirtualKey.PageUp or VirtualKey.PageDown)
        {
            double step = PageScroll.ViewportHeight * .85 * (key == VirtualKey.PageDown ? 1 : -1);
            PageScroll.ChangeView(null, Math.Clamp(PageScroll.VerticalOffset + step, 0, PageScroll.ScrollableHeight), null, true);
        }
        else return;
        e.Handled = true;
    }
}
