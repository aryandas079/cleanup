using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.ApplicationModel.DataTransfer;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private sealed record FilesPreferences(bool Places = true, bool Actions = false, int Theme = 0);
    private static string PreferencesFile => Path.Combine(ExplorerLibrary.Home, "view.json");
    private bool _loadingPreferences;

    private void LoadFilesView()
    {
        _loadingPreferences = true;
        FilesPreferences prefs = new();
        try { prefs = JsonSerializer.Deserialize<FilesPreferences>(File.ReadAllText(PreferencesFile)) ?? prefs; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        ShowPlaces.IsChecked = prefs.Places;
        ShowActions.IsChecked = prefs.Actions;
        FilesTheme.SelectedIndex = Math.Clamp(prefs.Theme, 0, 2);
        _loadingPreferences = false;
        ApplyFilesView();
    }

    private void Appearance_Click(object sender, RoutedEventArgs e) => ApplyFilesView();
    private void FilesTheme_Changed(object sender, SelectionChangedEventArgs e) => ApplyFilesView();
    private void ApplyFilesView()
    {
        if (!_explorerInitialized || _loadingPreferences) return;
        var prefs = new FilesPreferences(ShowPlaces.IsChecked == true, ShowActions.IsChecked == true, FilesTheme.SelectedIndex);
        PlacesPanel.Visibility = prefs.Places ? Visibility.Visible : Visibility.Collapsed;
        UpdateToolbarState();
        FilesPage.RequestedTheme = (ElementTheme)Math.Max(0, prefs.Theme);
        FilesPage.Background = prefs.Theme == 0 ? null : new Microsoft.UI.Xaml.Media.SolidColorBrush(
            prefs.Theme == 1 ? Microsoft.UI.Colors.WhiteSmoke : Microsoft.UI.Colors.Black);
        try
        {
            Directory.CreateDirectory(ExplorerLibrary.Home);
            File.WriteAllText(PreferencesFile, JsonSerializer.Serialize(prefs));
        }
        catch (Exception ex) { ExplorerGlobalStatus.Text = ex.Message; }
    }

    private async Task RunTool(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { ExplorerGlobalStatus.Text = ex.GetBaseException().Message; }
    }

    private ContentDialog ToolDialog(string heading, object content, string primary = "") => new()
    {
        XamlRoot = FilesPage.XamlRoot, RequestedTheme = FilesPage.RequestedTheme, Title = heading, Content = content,
        CloseButtonText = "Close", PrimaryButtonText = primary
    };

    private async Task Report(string heading, string body)
    {
        await ToolDialog(heading, new ScrollViewer { MaxHeight = 420, Content = new TextBlock
        {
            IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, Text = string.IsNullOrWhiteSpace(body) ? "No results." : body
        }}).ShowAsync();
    }

    private async Task ChoosePath(string title, IEnumerable<string> paths, Action<string> open)
    {
        var list = new ListView { MaxHeight = 380, MinWidth = 350, IsItemClickEnabled = true, ItemsSource = paths.ToList() };
        var dialog = ToolDialog(title, list);
        string? choice = null;
        list.ItemClick += (_, e) => { choice = e.ClickedItem as string; dialog.Hide(); };
        await dialog.ShowAsync();
        if (choice != null) open(choice);
    }

    private IEnumerable<ExplorerDialogs.CommandPaletteItem> FileTools()
    {
        var pane = _activePane!;
        var selected = pane.SelectedEntries();
        var current = pane.CurrentLocation;
        var rows = pane.AllRawEntries();
        var tools = new List<ExplorerDialogs.CommandPaletteItem>();
        void Add(string label, string detail, Func<Task> action, string glyph = "\uE8A5") =>
            tools.Add(new(label, detail, glyph, () => _ = RunTool(action)));
        ExplorerEntry One(bool file = false)
        {
            if (selected.Count != 1 || file && selected[0].IsFolder)
                throw new InvalidOperationException(file ? "Select one file first." : "Select one item first.");
            return selected[0];
        }
        string Folder() => Directory.Exists(current) ? current : throw new IOException("Open a folder first.");
        async Task Results(string title, Func<List<ExplorerEntry>> work)
        {
            ExplorerGlobalStatus.Text = "Checking visible folder contents…";
            var matches = await Task.Run(work);
            if (pane.CurrentLocation == current) pane.ShowSearchResults(title, matches, false);
            ExplorerGlobalStatus.Text = $"{matches.Count:N0} matches";
        }
        Add("Quick access panel", "Keep bookmarks in a floating window", () => QuickAccessWindow(pane));
        Add("Rebuild file index", "Refresh device filenames in the background", () =>
        {
            _globalSearchCts?.Cancel();
            _searchPane?.ExitSearchMode();
            ExplorerNameIndex.ClearCache();
            WarmFileIndex();
            ExplorerGlobalStatus.Text = "Refreshing the filename index…";
            return Task.CompletedTask;
        });
        Add("Search Windows index", "Find files in an indexed folder and subfolders", () => IndexedSearch(Folder(), pane));
        Add("List view", "Details and sortable columns", () => { pane.SetTiles(false); return Task.CompletedTask; });
        Add("Grid and gallery view", "Thumbnails for pictures and videos", () => { pane.SetTiles(true); return Task.CompletedTask; });
        Add("Quick preview", "Select a file and press Space", () => PreviewFile(One(true)), "\uE890");
        Add("Local assistant", "Ask about names, suggest folders or summarize a selection with Ollama", () => AskLocal(rows, selected));
        Add("Folder insights", "Live space, file age and type breakdown", () => FolderInsights(Folder(), rows, pane));
        Add("Find duplicates", "Compare same-size files here with SHA-256", () => Results("Duplicate contents", () =>
            rows.Where(r => !r.IsFolder).GroupBy(r => r.Bytes).Where(g => g.Count() > 1)
                .SelectMany(g => g.GroupBy(r => ExplorerLibrary.Digest(r.Path)).Where(h => h.Count() > 1).SelectMany(h => h)).ToList()));
        Add("Find empty folders", "Check immediate child folders", () => Results("Empty folders", () =>
            rows.Where(r => r.IsFolder && !Directory.EnumerateFileSystemEntries(r.Path).Any()).ToList()));
        Add("Review old files", "Last access over a year ago · estimated", () => Results("Last access over a year ago", () =>
            rows.Where(r => !r.IsFolder && File.GetLastAccessTimeUtc(r.Path) < DateTime.UtcNow.AddYears(-1)).ToList()));
        Add("Review temporary files", "Show .tmp, .temp and .bak files for manual review", () => Results("Temporary and backup files", () =>
            rows.Where(r => !r.IsFolder && Path.GetExtension(r.Name).ToLowerInvariant() is ".tmp" or ".temp" or ".bak").ToList()));
        Add("Read text from image", "Windows OCR · selected image", async () => await Report("Recognized text", await ReadImageText(One(true).Path)));
        Add("Search image text", "Windows OCR · first 100 images here", async () =>
        {
            var q = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Search images", "Words to find", primary: "Search");
            if (q == null) return;
            var hits = new List<ExplorerEntry>();
            int skipped = 0, n = 0;
            foreach (var row in rows.Where(r => r.SmartCategory == "Images").Take(100))
            {
                if (current != pane.CurrentLocation) return;
                ExplorerGlobalStatus.Text = $"Reading image {++n}…";
                try { if ((await ReadImageText(row.Path)).Contains(q, StringComparison.OrdinalIgnoreCase)) hits.Add(row); }
                catch { skipped++; }
            }
            pane.ShowSearchResults(q, hits, false);
            ExplorerGlobalStatus.Text = $"{hits.Count} matches · {skipped} unreadable";
        });
        Add("Convert image", "Save a new JPEG at 80% quality", async () => { await ConvertImage(One(true).Path); await pane.RefreshAsync(); });
        Add("Text editor", "Save edits to a new UTF-8 copy", () => EditCopy(One(true), false, pane));
        Add("Hex editor", "Edit up to 64 KiB and save a copy", () => EditCopy(One(true), true, pane));
        Add("Compare two items", "Select two files or folders · checks contents recursively", async () =>
        {
            if (selected.Count != 2 || selected[0].IsFolder != selected[1].IsFolder) throw new IOException("Select two files or two folders.");
            await Report("Comparison", await Task.Run(() => ExplorerLibrary.Compare(selected[0].Path, selected[1].Path)));
        });
        Add("SHA-256 and verification", "Generate a file hash and compare an expected digest", async () =>
        {
            var hash = await Task.Run(() => ExplorerLibrary.Digest(One(true).Path));
            var expected = new TextBox { PlaceholderText = "Paste expected SHA-256" };
            var status = new TextBlock();
            expected.TextChanged += (_, _) => status.Text = expected.Text.Trim().Equals(hash, StringComparison.OrdinalIgnoreCase) ? "Match" : "No match";
            await ToolDialog("SHA-256", new StackPanel { Spacing = 12, Children = {
                new TextBlock { Text = hash, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, expected, status } }).ShowAsync();
        });
        Add("Password vault", "Encrypt a file or folder, or unlock a .clvault copy", async () =>
        {
            var item = One();
            bool unlock = !item.IsFolder && item.Name.EndsWith(".clvault", StringComparison.OrdinalIgnoreCase);
            var password = new PasswordBox { Header = "Password" };
            var repeat = new PasswordBox { Header = "Confirm password", Visibility = unlock ? Visibility.Collapsed : Visibility.Visible };
            var form = new StackPanel { Spacing = 8, Children = { new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = unlock ? "Creates an unencrypted folder next to the vault." : "Creates an encrypted copy alongside the original. Originals remain readable. Up to 32 MiB. Links are skipped. There is no password recovery." }, password, repeat } };
            if (await ToolDialog(item.Name, form, unlock ? "Unlock copy" : "Encrypt copy").ShowAsync() != ContentDialogResult.Primary) return;
            string pass = password.Password;
            if (!unlock && pass != repeat.Password) throw new IOException("Passwords differ.");
            password.Password = repeat.Password = "";
            var result = await Task.Run(() => unlock ? ExplorerVault.Unprotect(item.Path, pass) : ExplorerVault.Protect(item.Path, pass));
            await pane.RefreshAsync();
            ExplorerGlobalStatus.Text = "Created " + result;
        });
        Add("Windows properties", "Edit supported metadata and manage permissions in Details or Security", () => WindowsProperties(One().Path));
        Add("Scan with Microsoft Defender", "Request a custom scan of the selection", () => DefenderScan(One().Path));
        Add("Review disguised files", "Look for double extensions and right-to-left overrides", () => Results("Names to review", () =>
            rows.Where(r => !r.IsFolder && (r.Name.Contains('\u202e') ||
                Path.HasExtension(Path.GetFileNameWithoutExtension(r.Name)) && Path.GetExtension(r.Name).ToLowerInvariant() is ".exe" or ".cmd" or ".scr" or ".bat" or ".vbs" or ".lnk" or ".ps1")).ToList()));
        Add("Storage health", "Physical disk status reported by Windows", DiskStatus);
        Add("View permissions", "Windows access rules for the selection", async () =>
        {
            var item = One();
            FileSystemSecurity acl = item.IsFolder ? new DirectoryInfo(item.Path).GetAccessControl() : new FileInfo(item.Path).GetAccessControl();
            await Report("Permissions", string.Join("\n", acl.GetAccessRules(true, true, typeof(NTAccount)).Cast<FileSystemAccessRule>()
                .Select(r => $"{r.IdentityReference}   {r.AccessControlType}   {r.FileSystemRights}")));
        });
        Add("Create snapshot", "Incremental local backup of selected item · skips links", async () =>
        {
            var entry = One();
            if (await ToolDialog("Back up " + entry.Name, "Saves unencrypted copies under " + ExplorerLibrary.Home + ". Linked items are skipped.", "Back up").ShowAsync() != ContentDialogResult.Primary) return;
            ExplorerGlobalStatus.Text = "Saving snapshot…";
            ExplorerGlobalStatus.Text = await Task.Run(() => ExplorerLibrary.Snapshot(entry.Path));
        });
        Add("Version history and recovery", "Restore a snapshot by original path into a new folder", async () =>
        {
            var name = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Original path", "Full path", selected.FirstOrDefault()?.Path ?? Folder(), "Find versions");
            if (name == null) return;
            var versions = ExplorerLibrary.History(name);
            if (versions.Length == 0) throw new IOException("No snapshots for this path.");
            var list = new ListView { ItemsSource = versions.Select(v => Path.GetFileNameWithoutExtension(v)).ToArray(), SelectedIndex = 0, MaxHeight = 320 };
            if (await ToolDialog("Versions (UTC)", list, "Restore here").ShowAsync() != ContentDialogResult.Primary || list.SelectedIndex < 0) return;
            var version = versions[list.SelectedIndex];
            var folder = Folder();
            pane.OpenNewTab(await Task.Run(() => ExplorerLibrary.Restore(version, folder)));
        });
        Add("Cloud and network locations", "Local sync folders and mapped drives", () => ChoosePath("Available locations", ConnectedLocations(), path => pane.OpenNewTab(path)));
        Add("Connect to SMB share", @"Open \\server\share with Windows credentials", async () =>
        {
            var share = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Network folder", @"\\server\share", primary: "Open");
            if (share == null) return;
            if (!share.StartsWith(@"\\") || !await Task.Run(() => Directory.Exists(share))) throw new IOException("Network folder unavailable.");
            pane.OpenNewTab(share);
        });
        Add("Browse folder tree", "Expand subfolders and open in a tab", () => BrowseTree(Folder(), pane));
        Add("File automation", "Schedule backups or organize Downloads by file pattern", () => ConfigureRule(pane));
        Add("Copy to Windows clipboard", "Paste selected files into other apps", async () =>
        {
            if (selected.Count == 0) throw new IOException("Select files first.");
            var items = new List<IStorageItem>();
            foreach (var item in selected)
            {
                if (item.IsFolder) items.Add(await StorageFolder.GetFolderFromPathAsync(item.Path));
                else items.Add(await StorageFile.GetFileFromPathAsync(item.Path));
            }
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetStorageItems(items, true);
            Clipboard.SetContent(package);
            ExplorerGlobalStatus.Text = $"Copied {items.Count} items to Windows.";
        });
        Add("Paste from Windows clipboard", "Copy files from another app to this folder", async () =>
        {
            var folder = Folder();
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.StorageItems)) throw new IOException("Copy files in Windows first.");
            var paths = (await data.GetStorageItemsAsync()).Select(i => i.Path).Where(Path.IsPathFullyQualified).ToList();
            await TransferFilesAsync(paths, folder, false);
        });
        Add("Create symbolic link", "Add a link here to the selected file or folder", async () =>
        {
            var item = One();
            var dir = Folder();
            var name = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Create link", "Name", item.Name + " - link", "Create");
            if (name == null) return;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.')) throw new IOException("Enter a name without a path.");
            if (item.IsFolder) Directory.CreateSymbolicLink(Path.Combine(dir, name), item.Path);
            else File.CreateSymbolicLink(Path.Combine(dir, name), item.Path);
            await pane.RefreshAsync();
        });
        Add("Git repository", "View local branch and recent HEAD changes", async () =>
        {
            var dir = new DirectoryInfo(Folder());
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, ".git"))) dir = dir.Parent;
            if (dir == null) throw new IOException("No Git repository found.");
            var git = Path.Combine(dir.FullName, ".git");
            var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
            var log = Path.Combine(git, "logs", "HEAD");
            var changes = File.Exists(log) ? await Task.Run(() => File.ReadLines(log).TakeLast(30).Reverse().Select(l => l.Split('\t').Last()).ToArray()) : [];
            await Report(dir.Name, head + "\n\n" + string.Join("\n", changes));
        });
        Add("Windows PowerShell", "Launch a separate terminal in this folder", () => LaunchConsole(@"WindowsPowerShell\v1.0\powershell.exe", Folder(), "-NoProfile"));
        Add("WSL", "Open a Windows Subsystem for Linux shell", () => LaunchConsole("wsl.exe", Folder()));
        foreach (string client in new[] { "ssh", "sftp" })
        {
            Add(client.ToUpperInvariant(), "Connect using Windows OpenSSH in a separate terminal", async () =>
            {
                var host = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Connect", "user@host", primary: "Connect");
                if (host == null) return;
                if (!System.Text.RegularExpressions.Regex.IsMatch(host, @"^[\w][\w.@-]*$")) throw new IOException("Enter a hostname or user@host.");
                await LaunchConsole(@"OpenSSH\" + client + ".exe", Environment.SystemDirectory, host);
            });
        }
        Add("Environment variables", "Open the Windows environment editor", () =>
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "rundll32.exe")) {
                UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory, ArgumentList = { "sysdm.cpl,EditEnvironmentVariables" } });
            return Task.CompletedTask;
        });
        Add("Monitor changes", "Watch this folder while the window is open", () => WatchChanges(Folder()));
        Add("Show in Windows Explorer", "Open the current folder in the shell", () => { Process.Start(new ProcessStartInfo(Folder()) { UseShellExecute = true }); return Task.CompletedTask; });
        Add("File clipboard history", "Reuse an earlier copy as a copy · this session", () => ChoosePath("Copied files", _fileHistory, path =>
        {
            _clipboardPaths.Clear(); _clipboardPaths.Add(path); _clipboardCut = false; UpdateToolbarState();
        }));
        Add("Recent files", "Files opened here in this session", () => ChoosePath("Recent files", _openedFiles, path => pane.OpenNewTab(Path.GetDirectoryName(path)!)));
        Add("Customize commands", "Assign Ctrl+Shift+letter and pin tools to the context menu", () => CustomizeCommands(tools));
        return tools;
    }

    private async Task LaunchConsole(string program, string directory, params string[] args)
    {
        var path = Path.Combine(Environment.SystemDirectory, program);
        if (!File.Exists(path)) throw new IOException("Windows component unavailable: " + program);
        if (await ToolDialog("Open terminal?", $"The terminal inherits the app’s privileges, which may include administrator rights.\n{path}\n{directory}", "Open").ShowAsync() != ContentDialogResult.Primary) return;
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = directory };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        Process.Start(start);
    }

    private readonly List<string> _fileHistory = new(), _openedFiles = new();
    private static void RememberFile(List<string> history, string path)
    {
        history.Remove(path);
        history.Insert(0, path);
        if (history.Count > 50) history.RemoveAt(50);
    }

    private static IEnumerable<string> ConnectedLocations()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable)
            .Concat(new[] { "OneDrive", "Dropbox", "iCloudDrive", "Google Drive" }.Select(name => Path.Combine(home, name)))
            .Concat(DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network || d.IsReady && d.VolumeLabel.Contains("Google Drive")).Select(d => d.Name))
            .Where(Directory.Exists).Select(p => p!).Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
