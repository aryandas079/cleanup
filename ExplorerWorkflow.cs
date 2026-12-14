using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _fileTimer = new();
    private Action? _runFileRule;
    private string _fileRule = "";
    private ExplorerJob? _ruleJob;

    private async Task ConfigureRule(ExplorerPane pane)
    {
        var folder = pane.CurrentLocation;
        var source = new TextBox { Header = "Watch this folder", Text = folder };
        var downloads = new Button { Content = "Use Downloads" };
        downloads.Click += (_, _) => source.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var pattern = new TextBox { Header = "Filename pattern", Text = "*.pdf" };
        var action = new ComboBox { Header = "For each match", ItemsSource = new[] { "Back up changes locally", "Copy into category folders", "Move into category folders" }, SelectedIndex = 0 };
        var schedule = new ComboBox { Header = "Schedule", ItemsSource = new[] { "Run once", "Every 5 minutes", "Every hour", "Every day" }, SelectedIndex = 0 };
        var panel = new StackPanel { Spacing = 6, Width = 450, Children = {
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = _fileTimer.IsEnabled ? "Running · " + _fileRule : "One rule can run while the app is open. Backups are unencrypted." },
            source, downloads, pattern, action, schedule,
            new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Includes existing files. Skips links, hidden files, files modified in the last minute and existing destinations. Starting a rule replaces the current schedule." }
        }};
        var dialog = ToolDialog("File automation", panel, "Review");
        if (_fileTimer.IsEnabled) dialog.SecondaryButtonText = "Stop schedule";
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Secondary)
        {
            _fileTimer.Stop();
            _runFileRule = null;
            ExplorerGlobalStatus.Text = "Schedule stopped. Use Queue to cancel any active job.";
            return;
        }
        if (choice != ContentDialogResult.Primary) return;
        if (!Path.IsPathFullyQualified(source.Text)) throw new IOException("Use a full folder path.");
        folder = Path.GetFullPath(source.Text);
        string filter = pattern.Text.Trim();
        if (filter.Length == 0 || filter.IndexOfAny(['/', '\\', ':']) >= 0 || filter is "." or "..") throw new IOException("Use a filename pattern without a path.");
        var mode = action.SelectedIndex;
        FileInfo[] Matches()
        {
            var root = new DirectoryInfo(folder);
            if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Select the original folder.");
            return root.EnumerateFiles(filter, new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint })
                .Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-1)).ToArray();
        }
        var files = await Task.Run(Matches);
        string description = $"{action.SelectedItem} · {schedule.SelectedItem}\n{folder}\n{filter}";
        if (await ToolDialog("Start file rule?", new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"{description}\n\n{files.Length:N0} current matches\n" + string.Join("\n", files.Take(8).Select(f => f.Name)) }, "Start").ShowAsync() != ContentDialogResult.Primary) return;
        if (_ruleJob?.Status is ExplorerJobStatus.Pending or ExplorerJobStatus.Paused or ExplorerJobStatus.Running)
            throw new IOException("Wait for the current rule or cancel it in Queue.");
        _fileTimer.Stop();
        _fileRule = description;
        var saved = new Dictionary<string, (long, DateTime)>(StringComparer.OrdinalIgnoreCase);
        void QueueRule()
        {
            if (_ruleJob?.Status is ExplorerJobStatus.Pending or ExplorerJobStatus.Paused or ExplorerJobStatus.Running) return;
            _ruleJob = ExplorerOperationQueue.Shared.Enqueue("File rule · " + filter, 1, job =>
            {
                var moved = new List<(string, string)>();
                int count = 0;
                try
                {
                    foreach (var file in Matches())
                    {
                        job.WaitIfPaused();
                        job.Detail = file.Name;
                        if (mode == 0)
                        {
                            var version = (file.Length, file.LastWriteTimeUtc);
                            if (saved.GetValueOrDefault(file.FullName) == version) continue;
                            ExplorerLibrary.Snapshot(file.FullName);
                            saved[file.FullName] = version;
                        }
                        else
                        {
                            var dir = Path.Combine(folder, FileExplorerService.ClassifySmartCategory(false, file.Extension));
                            var target = Path.Combine(dir, file.Name);
                            if (Path.Exists(target)) continue;
                            if (Directory.CreateDirectory(dir).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Cannot organize into a link.");
                            ExplorerTransfer.Run(file.FullName, target, mode == 2, false, job);
                            if (mode == 2)
                            {
                                moved.Add((file.FullName, target));
                                ExplorerStateStore.Shared.MoveMeta(file.FullName, target);
                            }
                        }
                        count++;
                    }
                    job.Detail = $"Processed {count:N0} files";
                    job.Done = 1;
                }
                finally
                {
                    if (moved.Count > 0) ExplorerUndoManager.Shared.Record(new MovePairsOp(moved, [], "Organize files"));
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (pane.CurrentLocation == folder && mode != 0) _ = pane.RefreshAsync();
                    });
                }
                return Task.CompletedTask;
            });
        }
        _runFileRule = QueueRule;
        _fileTimer.Tick -= FileTimerTick;
        _fileTimer.Tick += FileTimerTick;
        if (schedule.SelectedIndex > 0)
        {
            _fileTimer.Interval = TimeSpan.FromMinutes(schedule.SelectedIndex switch { 1 => 5, 2 => 60, _ => 1440 });
            _fileTimer.Start();
        }
        QueueRule();
    }

    private void FileTimerTick(object? sender, object args) => _runFileRule?.Invoke();
}
