using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace CrispHaze;

internal static class FileActions
{
    internal static MenuFlyout Menu(XamlRoot root, string path, bool folder, Func<Task> details,
        Func<Task>? delete = null, Func<Task>? open = null, Action? review = null, Action? exclude = null)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) =>
            {
                try { await run(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or System.Runtime.InteropServices.COMException or ArgumentException)
                {
                    await new ContentDialog
                    {
                        RequestedTheme = ThemeBrushes.ActualTheme,
                        XamlRoot = root, Title = "Action unavailable", Content = error.Message, CloseButtonText = "Close"
                    }.ShowAsync();
                }
            };
            menu.Items.Add(item);
        }

        if (open != null) Add("Open in Storage", "\uE8B7", open);
        Add("Open in File Explorer", "\uE838", async () =>
        {
            try
            {
                var target = await StorageFolder.GetFolderFromPathAsync(folder ? path : Path.GetDirectoryName(path)!);
                var options = new FolderLauncherOptions();
                if (!folder) options.ItemsToSelect.Add(await StorageFile.GetFileFromPathAsync(path));
                if (await Launcher.LaunchFolderAsync(target, options)) return;
            }
            catch
            {
                // Fall back to explorer.exe (e.g., when running elevated).
            }
            Process.Start(new ProcessStartInfo("explorer.exe", folder ? $"\"{path}\"" : $"/select,\"{path}\"") { UseShellExecute = true });
        });
        if (review != null) Add("Clean up in this directory", "\uE90F", () =>
        {
            review();
            return Task.CompletedTask;
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Copy path", "\uE8C8", () => Copy(path));
        Add("Copy name", "\uE8A5", () => Copy(Path.GetFileName(path)));
        Add("Details", "\uE946", details);
        if (exclude != null)
        {
            Add("Exclude from list", "\uE711", () =>
            {
                exclude();
                return Task.CompletedTask;
            });
        }
        if (delete != null)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Clean up…", "\uE74D", delete);
        }
        return menu;
    }

    private static Task Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        return Task.CompletedTask;
    }

    internal static async Task<bool> ConfirmDelete(XamlRoot root, CleanupItem item)
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = "Permanently delete this file?",
            PrimaryButtonText = "Permanently delete",
            CloseButtonText = "Discard",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                MaxHeight = Math.Max(120, root.Size.Height - 260),
                Content = new TextBlock
                {
                    Text = $"{item.Path}\n\n{item.Size}   ·   {item.Category}\nModified {item.WrittenUtc.ToLocalTime():g}\n{item.Reason}\n\nThis skips the Recycle Bin and cannot be undone. Discard keeps the file.",
                    IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap
                }
            }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // Cleanup confirmation. Files go to Recovery unless the person ticks the box to free the
    // space right away. Returns null when cancelled, true when the deletion is permanent.
    internal static async Task<bool?> ConfirmCleanup(XamlRoot root, string title, string details, string? warning = null)
    {
        var skip = new CheckBox { Content = "Skip Recovery and free the space now (cannot be undone)" };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock { Text = details, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
        if (warning != null)
            body.Children.Add(new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushes.Get("SystemFillColorCautionBrush") });
        body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrushes.Get("TextFillColorSecondaryBrush"),
            Text = $"Cleaned files stay in Recovery for {Quarantine.RetentionDays} days so you can restore them, then they are deleted for good." });
        body.Children.Add(skip);
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = title,
            PrimaryButtonText = "Clean up",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { MaxHeight = Math.Max(120, root.Size.Height - 260), Content = body }
        };
        skip.Click += (_, _) => dialog.PrimaryButtonText = skip.IsChecked == true ? "Permanently delete" : "Clean up";
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return skip.IsChecked == true;
    }

    internal static async Task<bool> ConfirmDeleteFolder(XamlRoot root, string path, long bytes)
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = "Permanently delete this folder?",
            PrimaryButtonText = "Permanently delete",
            CloseButtonText = "Discard",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                MaxHeight = Math.Max(120, root.Size.Height - 260),
                Content = new TextBlock
                {
                    Text = $"{path}\n\n{SystemData.Size(bytes)}\n\nThis permanently deletes the folder and its contents, skipping the Recycle Bin. This cannot be undone. Discard keeps the folder.",
                    IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap
                }
            }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
