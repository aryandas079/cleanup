using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Search;
using Path = System.IO.Path;

namespace CrispHaze;

public sealed partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellRequest
    {
        public int Size, Mask;
        public IntPtr Window;
        public string Verb, File;
        public IntPtr Parameters, Directory;
        public int Show;
        public IntPtr Instance, IdList, Class, ClassKey;
        public uint HotKey;
        public IntPtr Icon, Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref ShellRequest request);

    private Task WindowsProperties(string path)
    {
        var request = new ShellRequest
        {
            Size = Marshal.SizeOf<ShellRequest>(), Mask = 0x0000000C, Verb = "properties",
            File = path, Window = WinRT.Interop.WindowNative.GetWindowHandle(this), Show = 1
        };
        if (!ShellExecuteExW(ref request)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return Task.CompletedTask;
    }

    private async Task IndexedSearch(string path, ExplorerPane pane)
    {
        var term = await ExplorerDialogs.PromptTextAsync(FilesPage.XamlRoot, "Windows index", "Name, content or Windows search query", primary: "Search");
        if (term == null) return;
        var folder = await StorageFolder.GetFolderFromPathAsync(path);
        var options = new QueryOptions(CommonFileQuery.DefaultQuery, Array.Empty<string>())
        {
            FolderDepth = FolderDepth.Deep, IndexerOption = IndexerOption.OnlyUseIndexerAndOptimizeForIndexedProperties,
            UserSearchFilter = term
        };
        ExplorerGlobalStatus.Text = "Querying the Windows index…";
        var files = await folder.CreateFileQueryWithOptions(options).GetFilesAsync(0, 500);
        if (files.Count == 0) { ExplorerGlobalStatus.Text = "No indexed results. Use Search to include unindexed files."; return; }
        ExplorerGlobalStatus.Text = $"{files.Count} indexed files · up to 500 shown";
        await ChoosePath("Indexed results · open location", files.Select(f => f.Path), result => pane.OpenNewTab(Path.GetDirectoryName(result)!));
    }

    private async Task DefenderScan(string path)
    {
        string program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(program)) throw new IOException("Microsoft Defender command-line scanner unavailable.");
        if (await ToolDialog("Microsoft Defender", "Request a custom scan without remediation?\n" + path, "Scan").ShowAsync() != ContentDialogResult.Primary) return;
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-Scan", "-ScanType", "3", "-File", path, "-DisableRemediation" }
        };
        ExplorerGlobalStatus.Text = "Scanning with Microsoft Defender…";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        ExplorerGlobalStatus.Text = "Defender exited with code " + process.ExitCode;
        await Report("Microsoft Defender", await output + "\n" + await error);
    }

    private async Task DiskStatus()
    {
        var result = await Task.Run(() =>
        {
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT FriendlyName,HealthStatus,Size FROM MSFT_PhysicalDisk");
            using var disks = searcher.Get();
            return string.Join("\n\n", disks.Cast<ManagementObject>().Select(disk =>
            {
                var status = disk["HealthStatus"]?.ToString() switch { "0" => "Healthy", "1" => "Warning", "2" => "Unhealthy", _ => "Unknown" };
                return $"{disk["FriendlyName"]}   ·   {SystemData.Size(Convert.ToInt64(disk["Size"]))}\nWindows health status   {status}";
            }));
        });
        await Report("Physical disks", result);
    }

    private async Task QuickAccessWindow(ExplorerPane pane)
    {
        var bookmarks = ExplorerStateStore.Shared.GetBookmarks().Select(b => b.Path).ToList();
        if (bookmarks.Count == 0) throw new IOException("Bookmark folders with Ctrl+D first.");
        var list = new ListView { ItemsSource = bookmarks, IsItemClickEnabled = true };
        var window = new Window { Title = "Quick access", Content = list };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(420, 360));
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.IsAlwaysOnTop = true;
        list.ItemClick += (_, args) => { (_activePane ?? pane).OpenNewTab((string)args.ClickedItem); Activate(); };
        void ClosePanel(object sender, WindowEventArgs args) => window.Close();
        Closed += ClosePanel;
        window.Closed += (_, _) => Closed -= ClosePanel;
        window.Activate();
        await Task.CompletedTask;
    }
}
