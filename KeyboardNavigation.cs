using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace CleanApp;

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
    private const string AppKeys = """
        Alt+1 to Alt+5    Dashboard, Memory, Storage, Files, About
        Ctrl+Page Up / Page Down    Previous / next section
        Alt+M    Focus the section menu
        Right from menu    Enter the selected page
        F6    Menu / page, or cycle panes in Files
        Tab / Shift+Tab    Next / previous control
        Arrows    Move between nearby controls
        Enter or Space    Activate a focused button
        Home / End    First / last control
        Page Up / Page Down    Scroll
        Esc    Collapse a dashboard section or return to menu
        Storage    Alt+Up or Backspace for parent, F5 to refresh
        Cleanup review    Ctrl+F to search, Down to enter results
        """;

    private void FocusSection()
    {
        if (Navigation.SelectedItem is not NavigationViewItem item) return;
        switch (item.Tag as string)
        {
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
        if (alt && key is >= VirtualKey.Number1 and <= VirtualKey.Number5)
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

        bool menu = !KeyboardFocus.Inside(focused, PageBackground);
        if (key == VirtualKey.F1)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown)
                _ = Report("Keyboard shortcuts", AppKeys + (current.Tag as string == "Files" ? "\n\nFiles\n" + ExplorerKeys : ""));
            return;
        }
        if (alt && key == VirtualKey.M || !menu && key == VirtualKey.F6 && FilesPage.Visibility != Visibility.Visible)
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
        if (FilesPage.Visibility == Visibility.Visible)
        {
            FilesPage_KeyDown(sender, e);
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
        else if (StoragePage.Visibility == Visibility.Visible && _activeDisk != null &&
                 (alt && key == VirtualKey.Up || key == VirtualKey.Back))
        {
            StorageParent();
            KeyboardFocus.Move(DiskPicker);
        }
        else if (StoragePage.Visibility == Visibility.Visible && key == VirtualKey.F5 && _storageScan == null && _activeDisk != null)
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
