using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace CrispHaze;

internal sealed class InstalledAppInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Publisher { get; init; }
    public required string InstallLocation { get; init; }
    public required string ExecutablePath { get; init; }
    public string IconPath { get; init; } = "";
    public required string UninstallCommand { get; init; }
    public required string QuietUninstallCommand { get; init; }
    public required string RepairCommand { get; init; }
    public required bool SupportsRepair { get; init; }
    public required bool IsStoreApp { get; init; }
    public required string StorePackageFullName { get; init; }
    public required long EstimatedBytes { get; init; }
    public long? ActualDiskBytes { get; set; }
    public DateTime? LastUsed { get; init; }
    public DateTime? InstalledOn { get; init; }

    public long DisplayBytes => ActualDiskBytes ?? EstimatedBytes;
    public int? DaysSinceUse => LastUsed.HasValue ? Math.Max(0, (DateTime.Today - LastUsed.Value.Date).Days) : null;
    public string LastUsedText => DaysSinceUse switch
    {
        null => "Unknown",
        0 => "Today",
        1 => "1 day ago",
        _ => $"{DaysSinceUse} days ago"
    };
}

internal sealed class StartupAppEntry
{
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Scope { get; init; }
    public required string RegistrySubKey { get; init; }
    public required bool IsMachineWide { get; init; }
    public required string ApprovedSubKey { get; init; }
    public required bool IsFolderShortcut { get; init; }
    public bool IsEnabled { get; set; }
}

internal sealed record PortableAppEntry(
    string Name,
    string FolderPath,
    string ExecutablePath,
    long SizeBytes,
    DateTime? LastUsed);

internal sealed record AppUpdateEntry(
    string Name,
    string PackageId,
    string CurrentVersion,
    string AvailableVersion,
    string Source);

internal sealed record AppCacheEntry(
    string AppName,
    string RootFolder,
    List<string> CacheDirectories,
    long CacheBytes,
    int FileCount);

internal sealed record LeftoverEntry(
    string Name,
    string Kind,
    string Location,
    long SizeBytes,
    string Reason);

internal static class ApplicationsService
{
    private static readonly ConcurrentDictionary<string, string> ProcessExeCache = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string>? _appNameIconMap;
    private static readonly object AppMapLock = new();
    private static readonly HashSet<string> ProtectedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "WindowsApps", "Common Files", "Internet Explorer",
        "Windows Defender", "Windows Mail", "Windows Media Player", "Windows NT",
        "Windows Photo Viewer", "Windows Portable Devices", "WindowsPowerShell",
        "Packages", "Temp", "D3DSCache", "ConnectedDevicesPlatform", "PeerDistRepub",
        "Diagnostics", "History", "Temporary Internet Files", "Intel", "AMD", "NVIDIA",
        "NVIDIA Corporation", "Realtek", "Reference Assemblies", "MSBuild", "dotnet",
        "ModifiableWindowsApps", "Uninstall Information", "Package Cache", "Application Data",
        "Publishers", "ElevatedDiagnostics", "Programs", "CrispHaze", "CleanApp"
    };

    private static readonly string[] CacheFolderNames =
    [
        "Cache", "Cache_Data", "Code Cache", "GPUCache", "ShaderCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "GraphiteDawnCache", "GrShaderCache",
        "Media Cache", "logs", "Logs", "CrashDumps", "blob_storage", "Temp", "cache"
    ];

    internal static Dictionary<string, DateTime> ReadUserAssistLaunches()
    {
        Dictionary<string, DateTime> launches = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var history = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
            foreach (var group in history?.GetSubKeyNames() ?? [])
            {
                using var count = history!.OpenSubKey(group + @"\Count");
                foreach (var encoded in count?.GetValueNames() ?? [])
                {
                    if (count!.GetValue(encoded) is not byte[] { Length: >= 68 } bytes) continue;
                    long stamp = BitConverter.ToInt64(bytes, 60);
                    if (stamp <= 0 || stamp > DateTime.Now.ToFileTime()) continue;
                    var last = DateTime.FromFileTime(stamp);
                    var path = DecodeRot13(encoded);
                    foreach (var (guid, folder) in KnownFolderGuids)
                        path = path.Replace(guid, Environment.GetFolderPath(folder), StringComparison.OrdinalIgnoreCase);
                    if (last > launches.GetValueOrDefault(path))
                        launches[path] = last;
                }
            }
        }
        catch { }
        return launches;
    }

    private static string DecodeRot13(string value) => new(value.Select(c => c switch
    {
        >= 'A' and <= 'Z' => (char)('A' + (c - 'A' + 13) % 26),
        >= 'a' and <= 'z' => (char)('a' + (c - 'a' + 13) % 26),
        _ => c
    }).ToArray());

    private static readonly (string Guid, Environment.SpecialFolder Folder)[] KnownFolderGuids =
    [
        ("{905E63B6-C1BF-494E-B29C-65B732D3D21A}", Environment.SpecialFolder.ProgramFiles),
        ("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.SpecialFolder.ProgramFiles),
        ("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", Environment.SpecialFolder.ProgramFilesX86),
        ("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", Environment.SpecialFolder.LocalApplicationData),
        ("{5E6C858F-0E22-4760-9AFE-EA3317B67173}", Environment.SpecialFolder.UserProfile)
    ];

    internal static List<InstalledAppInfo> ReadInstalledApps()
    {
        var launches = ReadUserAssistLaunches();
        Dictionary<string, InstalledAppInfo> apps = new(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        foreach (var prefix in new[] { @"SOFTWARE\", @"SOFTWARE\WOW6432Node\" })
        {
            using var root = hive.OpenSubKey(prefix + @"Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (string id in root?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var key = root!.OpenSubKey(id);
                    if (key == null) continue;
                    string Get(string field) => key.GetValue(field)?.ToString()?.Trim() ?? "";

                    string name = Get("DisplayName");
                    if (string.IsNullOrEmpty(name) || Get("SystemComponent") == "1" || !string.IsNullOrEmpty(Get("ParentKeyName")))
                        continue;

                    string displayIcon = Get("DisplayIcon");
                    string uninstall = Get("UninstallString");
                    string quietUninstall = Get("QuietUninstallString");
                    string modify = Get("ModifyPath");
                    string location = NormalizeFolder(Get("InstallLocation"));

                    string exe = ExtractExecutablePath(displayIcon);
                    if (string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(location) && Directory.Exists(location))
                        exe = FindMainExecutableInFolder(location, name);

                    if (string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(exe))
                        location = Path.GetDirectoryName(exe) ?? "";

                    string iconFile = ExtractDisplayIconFile(displayIcon);
                    if (string.IsNullOrEmpty(iconFile) && !string.IsNullOrEmpty(exe) && File.Exists(exe))
                        iconFile = exe;

                    // Determine repair support (ModifyPath or Windows Installer MSI ProductCode)
                    bool isMsi = id.StartsWith('{') && id.EndsWith('}') && Guid.TryParse(id, out _)
                        && (uninstall.Contains("msiexec", StringComparison.OrdinalIgnoreCase) || string.Equals(Get("WindowsInstaller"), "1", StringComparison.Ordinal));
                    bool noRepair = Get("NoRepair") == "1";
                    string repairCmd = !noRepair && !string.IsNullOrWhiteSpace(modify)
                        ? modify
                        : (!noRepair && isMsi ? $"msiexec.exe /fa {id}" : "");

                    DateTime? lastUsed = FindBestLastUsed(exe, location, launches);
                    long.TryParse(Get("EstimatedSize"), out long estKb);

                    var entry = new InstalledAppInfo
                    {
                        Id = id,
                        Name = name,
                        Version = Get("DisplayVersion"),
                        Publisher = Get("Publisher"),
                        InstallLocation = location,
                        ExecutablePath = exe,
                        IconPath = iconFile,
                        UninstallCommand = uninstall,
                        QuietUninstallCommand = quietUninstall,
                        RepairCommand = repairCmd,
                        SupportsRepair = !string.IsNullOrWhiteSpace(repairCmd),
                        IsStoreApp = false,
                        StorePackageFullName = "",
                        EstimatedBytes = estKb * 1024,
                        LastUsed = lastUsed,
                        InstalledOn = DateTime.TryParseExact(Get("InstallDate"), "yyyyMMdd",
                            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var installed)
                            ? installed : null
                    };

                    if (!apps.TryGetValue(name, out var prev) ||
                        (entry.LastUsed ?? DateTime.MinValue) > (prev.LastUsed ?? DateTime.MinValue) ||
                        string.IsNullOrEmpty(prev.InstallLocation) && !string.IsNullOrEmpty(entry.InstallLocation))
                    {
                        apps[name] = entry;
                    }
                }
                catch { }
            }
        }

        // Microsoft Store / MSIX packages
        try
        {
            foreach (var pkg in new PackageManager().FindPackagesForUser(""))
            {
                try
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle || pkg.IsOptional ||
                        (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && pkg.IsStub))
                        continue;

                    string name = pkg.DisplayName;
                    if (string.IsNullOrWhiteSpace(name) || apps.ContainsKey(name) ||
                        pkg.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System)
                        continue;

                    string installPath = "";
                    try { installPath = pkg.InstalledLocation?.Path ?? ""; } catch { }

                    var v = pkg.Id.Version;
                    DateTime? last = launches
                        .Where(l => l.Key.StartsWith(pkg.Id.FamilyName + "!", StringComparison.OrdinalIgnoreCase))
                        .Select(l => (DateTime?)l.Value)
                        .Max();

                    string exePath = string.IsNullOrEmpty(installPath) ? "" : FindMainExecutableInFolder(installPath, name);
                    string logoPath = ResolveStoreLogoPath(pkg);
                    if (string.IsNullOrEmpty(logoPath)) logoPath = exePath;

                    apps[name] = new InstalledAppInfo
                    {
                        Id = pkg.Id.FamilyName,
                        Name = name,
                        Version = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}",
                        Publisher = pkg.PublisherDisplayName,
                        InstallLocation = installPath,
                        ExecutablePath = exePath,
                        IconPath = logoPath,
                        UninstallCommand = "",
                        QuietUninstallCommand = "",
                        RepairCommand = $"powershell -NoProfile -Command \"Reset-AppxPackage -Package '{pkg.Id.FullName}'\"",
                        SupportsRepair = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041),
                        IsStoreApp = true,
                        StorePackageFullName = pkg.Id.FullName,
                        EstimatedBytes = 0,
                        LastUsed = last,
                        InstalledOn = InstalledDate(pkg)
                    };
                }
                catch { }
            }
        }
        catch { }

        return [.. apps.Values.OrderByDescending(a => a.DisplayBytes).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static DateTime? InstalledDate(Windows.ApplicationModel.Package pkg)
    {
        try { return pkg.InstalledDate.LocalDateTime; }
        catch { return null; }
    }

    internal static long MeasureDirectoryBytes(string folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        // Skip system/drive root paths so we don't sum all of C:\Program Files
        string norm = folder.TrimEnd('\\');
        if (norm.Length <= 3 ||
            norm.Equals(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase) ||
            norm.Equals(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), StringComparison.OrdinalIgnoreCase) ||
            norm.Equals(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
            return 0;

        long total = 0;
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var fi in new DirectoryInfo(folder).EnumerateFiles("*", opts))
            {
                if (ct.IsCancellationRequested) break;
                try { total += fi.Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    internal static async Task MeasureInstalledSizesAsync(
        IReadOnlyList<InstalledAppInfo> apps,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        var targets = apps.Where(a => !a.ActualDiskBytes.HasValue && !string.IsNullOrEmpty(a.InstallLocation) && Directory.Exists(a.InstallLocation)).ToList();
        int done = 0;
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (app, token) =>
        {
            long measured = MeasureDirectoryBytes(app.InstallLocation, token);
            if (measured > 0)
                app.ActualDiskBytes = measured;
            else if (app.EstimatedBytes > 0)
                app.ActualDiskBytes = app.EstimatedBytes;

            int count = Interlocked.Increment(ref done);
            if (count % 5 == 0 || count == targets.Count)
                progress?.Report(count);
            return ValueTask.CompletedTask;
        });
    }

    internal static async Task<(bool Launched, string Message)> RunUninstallerAsync(InstalledAppInfo app)
    {
        if (app.IsStoreApp && !string.IsNullOrEmpty(app.StorePackageFullName))
        {
            try
            {
                var op = new PackageManager().RemovePackageAsync(app.StorePackageFullName, RemovalOptions.None);
                await op.AsTask();
                return (true, $"Removed Store app {app.Name}.");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to remove Store package: {ex.Message}");
            }
        }

        string cmd = !string.IsNullOrWhiteSpace(app.UninstallCommand) ? app.UninstallCommand : app.QuietUninstallCommand;
        if (string.IsNullOrWhiteSpace(cmd))
            return (false, "No uninstall command registered for this application.");

        return await LaunchCommandAndWaitAsync(cmd, app.Name);
    }

    internal static async Task<(bool Ok, string Message)> RunRepairAsync(InstalledAppInfo app)
    {
        if (string.IsNullOrWhiteSpace(app.RepairCommand))
            return (false, "This application does not advertise a repair command.");

        return await LaunchCommandAndWaitAsync(app.RepairCommand, $"Repair {app.Name}");
    }

    private static async Task<(bool Ok, string Message)> LaunchCommandAndWaitAsync(string rawCommand, string label)
    {
        var (exe, args) = SplitCommandLine(rawCommand);
        if (string.IsNullOrEmpty(exe))
            return (false, $"Unable to parse command: {rawCommand}");

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = true
                }
            };
            if (!proc.Start())
                return (false, $"Could not start {label}.");

            await proc.WaitForExitAsync();
            return (true, $"{label} exited with code {proc.ExitCode}.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static List<LeftoverEntry> ScanLeftovers(IEnumerable<InstalledAppInfo> installedApps, string? targetAppName = null, string? targetPublisher = null)
    {
        HashSet<string> knownTokens = new(StringComparer.OrdinalIgnoreCase);
        foreach (var app in installedApps)
        {
            if (!string.IsNullOrWhiteSpace(targetAppName) && app.Name.Equals(targetAppName, StringComparison.OrdinalIgnoreCase))
                continue;
            AddTokens(knownTokens, app.Name);
            AddTokens(knownTokens, app.Publisher);
            if (!string.IsNullOrEmpty(app.InstallLocation))
                AddTokens(knownTokens, Path.GetFileName(app.InstallLocation));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] candidateRoots = [localAppData, roamingAppData, programData, progFiles, progFilesX86];
        List<LeftoverEntry> leftovers = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string root in candidateRoots.Where(Directory.Exists))
        {
            try
            {
                foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
                {
                    string name = dir.Name;
                    if (ProtectedFolders.Contains(name) || name.StartsWith('.') || name.StartsWith('{')) continue;
                    if (!seen.Add(dir.FullName)) continue;

                    if (!string.IsNullOrWhiteSpace(targetAppName))
                    {
                        bool matchesTarget = MatchesAnyToken(name, targetAppName) || (!string.IsNullOrWhiteSpace(targetPublisher) && MatchesAnyToken(name, targetPublisher));
                        if (!matchesTarget) continue;
                    }
                    else if (IsMatchedByInstalled(name, knownTokens))
                    {
                        continue;
                    }

                    long bytes = MeasureDirectoryBytes(dir.FullName);
                    if (bytes <= 0 && string.IsNullOrWhiteSpace(targetAppName)) continue;

                    leftovers.Add(new LeftoverEntry(
                        name,
                        "Orphaned Folder",
                        dir.FullName,
                        bytes,
                        string.IsNullOrWhiteSpace(targetAppName)
                            ? $"No matching installed app in {Path.GetFileName(root)}"
                            : $"Leftover folder matching uninstalled '{targetAppName}'"));
                }
            }
            catch { }
        }

        return [.. leftovers.OrderByDescending(l => l.SizeBytes).Take(60)];
    }

    internal static List<AppCacheEntry> ScanAppCaches()
    {
        List<AppCacheEntry> caches = [];
        string[] appDataRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        ];

        foreach (string root in appDataRoots.Where(Directory.Exists))
        {
            try
            {
                foreach (var appDir in new DirectoryInfo(root).EnumerateDirectories())
                {
                    if (ProtectedFolders.Contains(appDir.Name) || appDir.Name.StartsWith('.')) continue;

                    List<string> subCaches = [];
                    long totalBytes = 0;
                    int fileCount = 0;

                    try
                    {
                        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                        foreach (string cName in CacheFolderNames)
                        {
                            string candidate = Path.Combine(appDir.FullName, cName);
                            if (Directory.Exists(candidate))
                                AddCacheDir(candidate, subCaches, ref totalBytes, ref fileCount);
                        }

                        // Check 1 level deeper (e.g. Vendor\App\Cache or User Data\Default\Cache)
                        foreach (var sub in appDir.EnumerateDirectories("*", opts).Take(12))
                        {
                            if (CacheFolderNames.Contains(sub.Name, StringComparer.OrdinalIgnoreCase)) continue;
                            foreach (string cName in CacheFolderNames)
                            {
                                string candidate = Path.Combine(sub.FullName, cName);
                                if (Directory.Exists(candidate))
                                    AddCacheDir(candidate, subCaches, ref totalBytes, ref fileCount);
                            }
                        }
                    }
                    catch { }

                    if (totalBytes > 64 * 1024 && subCaches.Count > 0)
                        caches.Add(new AppCacheEntry(appDir.Name, appDir.FullName, subCaches.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), totalBytes, fileCount));
                }
            }
            catch { }
        }

        return [.. caches.OrderByDescending(c => c.CacheBytes).Take(50)];
    }

    private static void AddCacheDir(string path, List<string> target, ref long bytes, ref int count)
    {
        if (target.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        target.Add(path);
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", opts))
            {
                try { bytes += f.Length; count++; } catch { }
            }
        }
        catch { }
    }

    internal static (long FreedBytes, int DeletedFiles) CleanCacheEntry(AppCacheEntry entry)
    {
        long freed = 0;
        int deleted = 0;
        foreach (string dir in entry.CacheDirectories)
        {
            if (!Directory.Exists(dir)) continue;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", opts).ToList())
            {
                try
                {
                    long len = file.Length;
                    file.Attributes = FileAttributes.Normal;
                    file.Delete();
                    freed += len;
                    deleted++;
                }
                catch { }
            }
        }
        return (freed, deleted);
    }

    internal static bool DeleteLeftoverFolder(string folderPath)
    {
        try
        {
            SafetyGuard.ThrowIfCritical(folderPath);
            if (Directory.Exists(folderPath))
                Directory.Delete(folderPath, recursive: true);
            return !Directory.Exists(folderPath);
        }
        catch { return false; }
    }

    internal static List<StartupAppEntry> ReadStartupApps()
    {
        List<StartupAppEntry> items = [];

        ReadRunKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "Current User", false, items);
        ReadRunKey(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "All Users (x64)", true, items);
        ReadRunKey(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", "All Users (x86)", true, items);

        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", "Startup Folder (User)", false, items);
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", "Startup Folder (All Users)", true, items);

        return [.. items.OrderByDescending(i => i.IsEnabled).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static void ReadRunKey(RegistryKey root, string runPath, string approvedPath, string scope, bool machineWide, List<StartupAppEntry> target)
    {
        try
        {
            using var runKey = root.OpenSubKey(runPath);
            using var appKey = root.OpenSubKey(approvedPath);
            foreach (string valueName in runKey?.GetValueNames() ?? [])
            {
                if (string.IsNullOrWhiteSpace(valueName)) continue;
                string cmd = runKey!.GetValue(valueName)?.ToString()?.Trim() ?? "";
                bool enabled = true;
                if (appKey?.GetValue(valueName) is byte[] { Length: >= 4 } flagBytes)
                    enabled = (flagBytes[0] & 1) == 0 && flagBytes[0] is not (0x03 or 0x07);

                target.Add(new StartupAppEntry
                {
                    Name = valueName,
                    Command = cmd,
                    Scope = scope,
                    RegistrySubKey = runPath,
                    IsMachineWide = machineWide,
                    ApprovedSubKey = approvedPath,
                    IsFolderShortcut = false,
                    IsEnabled = enabled
                });
            }
        }
        catch { }
    }

    private static void ReadStartupFolder(string folder, string approvedPath, string scope, bool machineWide, List<StartupAppEntry> target)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        try
        {
            var root = machineWide ? Registry.LocalMachine : Registry.CurrentUser;
            using var appKey = root.OpenSubKey(approvedPath);
            foreach (var fi in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (fi.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                bool enabled = true;
                if (appKey?.GetValue(fi.Name) is byte[] { Length: >= 4 } flagBytes)
                    enabled = (flagBytes[0] & 1) == 0 && flagBytes[0] is not (0x03 or 0x07);

                target.Add(new StartupAppEntry
                {
                    Name = Path.GetFileNameWithoutExtension(fi.Name),
                    Command = fi.FullName,
                    Scope = scope,
                    RegistrySubKey = folder,
                    IsMachineWide = machineWide,
                    ApprovedSubKey = approvedPath,
                    IsFolderShortcut = true,
                    IsEnabled = enabled
                });
            }
        }
        catch { }
    }

    internal static bool SetStartupEnabled(StartupAppEntry item, bool enable)
    {
        try
        {
            var hive = item.IsMachineWide ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = hive.CreateSubKey(item.ApprovedSubKey);
            if (key == null) return false;

            string valueName = item.IsFolderShortcut ? Path.GetFileName(item.Command) : item.Name;
            byte[] data = new byte[12];
            data[0] = enable ? (byte)0x02 : (byte)0x03;
            key.SetValue(valueName, data, RegistryValueKind.Binary);
            item.IsEnabled = enable;
            return true;
        }
        catch { return false; }
    }

    internal static List<PortableAppEntry> ScanPortableApps(IEnumerable<InstalledAppInfo> installed, string? customRoot = null)
    {
        HashSet<string> installedRoots = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> installedExes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var app in installed)
        {
            if (!string.IsNullOrEmpty(app.InstallLocation)) installedRoots.Add(app.InstallLocation.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(app.ExecutablePath)) installedExes.Add(app.ExecutablePath);
        }

        var launches = ReadUserAssistLaunches();
        List<string> searchRoots = [];
        if (!string.IsNullOrWhiteSpace(customRoot) && Directory.Exists(customRoot))
        {
            searchRoots.Add(customRoot);
        }
        else
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] common =
            [
                Path.Combine(profile, "Downloads"),
                Path.Combine(profile, "Desktop"),
                Path.Combine(profile, "Apps"),
                Path.Combine(profile, "Portable"),
                Path.Combine(profile, "Tools"),
                @"C:\Tools",
                @"C:\Portable",
                @"D:\Apps",
                @"D:\Tools",
                @"D:\Portable"
            ];
            searchRoots.AddRange(common.Where(Directory.Exists));
        }

        List<PortableAppEntry> results = [];
        HashSet<string> seenDirs = new(StringComparer.OrdinalIgnoreCase);

        foreach (string root in searchRoots)
        {
            try
            {
                var rootInfo = new DirectoryInfo(root);
                // 1) Loose portable executables directly in Downloads/Desktop/Tools
                foreach (var exe in rootInfo.EnumerateFiles("*.exe"))
                {
                    string lower = exe.Name.ToLowerInvariant();
                    if (lower.Contains("setup") || lower.Contains("install") || lower.Contains("unins") || installedExes.Contains(exe.FullName))
                        continue;

                    results.Add(new PortableAppEntry(
                        Path.GetFileNameWithoutExtension(exe.Name),
                        root,
                        exe.FullName,
                        exe.Length,
                        launches.GetValueOrDefault(exe.FullName) == default ? null : launches[exe.FullName]));
                }

                // 2) Subfolders containing executables that are NOT registered in Uninstall
                foreach (var sub in rootInfo.EnumerateDirectories())
                {
                    if (sub.Name.StartsWith('.') || installedRoots.Contains(sub.FullName) || !seenDirs.Add(sub.FullName)) continue;
                    var exes = sub.EnumerateFiles("*.exe").Where(f =>
                        !f.Name.Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                        !f.Name.Contains("setup", StringComparison.OrdinalIgnoreCase) &&
                        !f.Name.Contains("crash", StringComparison.OrdinalIgnoreCase)).ToList();

                    if (exes.Count == 0 || exes.Any(e => installedExes.Contains(e.FullName))) continue;
                    var mainExe = exes.OrderByDescending(e => e.Length).First();
                    long folderBytes = MeasureDirectoryBytes(sub.FullName);
                    DateTime? last = FindBestLastUsed(mainExe.FullName, sub.FullName, launches);

                    results.Add(new PortableAppEntry(sub.Name, sub.FullName, mainExe.FullName, folderBytes, last));
                }
            }
            catch { }
        }

        return [.. results.OrderByDescending(p => p.SizeBytes).Take(60)];
    }

    internal static async Task<(List<AppUpdateEntry> Updates, string RawStatus)> CheckWingetUpdatesAsync(CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "winget",
                        Arguments = "upgrade --accept-source-agreements --disable-interactivity",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    }
                };
                proc.Start();
                using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
                string stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(20000);

                var updates = ParseWingetTable(stdout);
                string status = updates.Count == 0
                    ? "All supported packages appear up to date."
                    : $"{updates.Count} update(s) available via winget.";
                return (updates, status);
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Check for updates");
                return (new List<AppUpdateEntry>(), ex is System.ComponentModel.Win32Exception
                    ? "Update checks need winget. Install \"App Installer\" from the Microsoft Store."
                    : "Could not check for updates.");
            }
        }, ct);
    }

    private static List<AppUpdateEntry> ParseWingetTable(string stdout)
    {
        List<AppUpdateEntry> updates = [];
        if (string.IsNullOrWhiteSpace(stdout)) return updates;

        // A progress spinner can precede a line; only the text after the last carriage return is shown.
        string[] lines = stdout.Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l[(l.LastIndexOf('\r') + 1)..]).ToArray();
        int dashIdx = Array.FindIndex(lines, l => l.TrimStart().StartsWith("---", StringComparison.Ordinal));
        if (dashIdx <= 0) return updates;

        string header = lines[dashIdx - 1];
        // winget translates the headings, so columns are found by position: Name, Id, Version, Available, Source.
        var starts = Enumerable.Range(0, header.Length).Where(c => header[c] != ' ' && (c == 0 || header[c - 1] == ' ')).ToArray();
        if (starts.Length is not (4 or 5)) return updates;
        int idCol = starts[1], verCol = starts[2], availCol = starts[3];
        int srcCol = starts.Length == 5 ? starts[4] : -1;
        if (idCol <= 0 || verCol <= idCol || availCol <= verCol) return updates;

        for (int i = dashIdx + 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.Length < availCol + 2) continue;
            if (line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase)) break;

            string Slice(int start, int end)
                => start >= line.Length ? "" : line[start..Math.Min(end, line.Length)].Trim();

            string name = Slice(0, idCol);
            string id = Slice(idCol, verCol);
            string ver = Slice(verCol, availCol);
            string avail = srcCol > availCol ? Slice(availCol, srcCol) : line[availCol..].Trim();
            string src = srcCol > availCol ? Slice(srcCol, line.Length) : "";

            // Package ids never contain spaces; summary sentences after the table do.
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(id) && !id.Contains(' ') && !string.IsNullOrEmpty(avail))
                updates.Add(new AppUpdateEntry(name, id, ver, avail, src));
        }
        return updates;
    }

    internal static async Task<(bool Ok, string Message)> RunWingetUpgradeAsync(string packageId, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "winget",
                        Arguments = $"upgrade --id \"{packageId}\" --exact --silent --accept-package-agreements --accept-source-agreements --disable-interactivity",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    }
                };
                proc.Start();
                using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                bool ok = proc.ExitCode == 0;
                return (ok, ok ? $"Updated {packageId}." : $"Upgrade exited ({proc.ExitCode}): {output.Trim().Split('\n').LastOrDefault()}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }, ct);
    }

    private static string ExtractExecutablePath(string displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return "";
        int end = displayIcon.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (end < 0) return "";
        string path = displayIcon[..(end + 4)].Trim('"', ' ');
        return File.Exists(path) ? path : path;
    }

    internal static string ExtractDisplayIconFile(string displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return "";
        string clean = displayIcon.Trim();
        if (clean.StartsWith('"'))
        {
            int endQuote = clean.IndexOf('"', 1);
            if (endQuote > 1) clean = clean[1..endQuote];
        }
        else
        {
            int comma = clean.LastIndexOf(',');
            if (comma > 2 && int.TryParse(clean[(comma + 1)..].Trim(), out _))
                clean = clean[..comma].Trim();
        }
        if (File.Exists(clean) &&
            (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
             clean.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
             clean.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
            return clean;
        return "";
    }

    internal static string ResolveStoreLogoPath(Windows.ApplicationModel.Package pkg)
    {
        try
        {
            string? raw = pkg.Logo?.LocalPath;
            if (string.IsNullOrEmpty(raw)) return "";
            if (File.Exists(raw)) return raw;

            string? dir = Path.GetDirectoryName(raw);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "";
            string stem = Path.GetFileNameWithoutExtension(raw);
            int dot = stem.IndexOf('.');
            if (dot > 0) stem = stem[..dot];

            return Directory.EnumerateFiles(dir, $"{stem}*.png").FirstOrDefault() ?? "";
        }
        catch { return ""; }
    }

    internal static string NormalizeFolder(string raw)
        => string.IsNullOrWhiteSpace(raw) ? "" : raw.Trim('"', ' ').TrimEnd('\\');

    internal static string FindMainExecutableInFolder(string folder, string appName)
    {
        try
        {
            var dirInfo = new DirectoryInfo(folder);
            var exes = dirInfo.EnumerateFiles("*.exe")
                .Where(f => !f.Name.Contains("unins", StringComparison.OrdinalIgnoreCase) && !f.Name.Contains("update", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (exes.Count == 0)
            {
                // Check 1 level deeper for apps like Acrobat DC\Acrobat\Acrobat.exe or bin\App.exe
                foreach (var sub in dirInfo.EnumerateDirectories().Take(6))
                {
                    try
                    {
                        exes.AddRange(sub.EnumerateFiles("*.exe")
                            .Where(f => !f.Name.Contains("unins", StringComparison.OrdinalIgnoreCase) && !f.Name.Contains("update", StringComparison.OrdinalIgnoreCase)));
                    }
                    catch { }
                }
            }
            if (exes.Count == 0) return "";

            string cleanApp = Regex.Replace(appName, @"[^a-zA-Z0-9]", "").ToLowerInvariant();
            var match = exes.FirstOrDefault(e => Regex.Replace(Path.GetFileNameWithoutExtension(e.Name), @"[^a-zA-Z0-9]", "").Equals(cleanApp, StringComparison.OrdinalIgnoreCase));
            return (match ?? exes.OrderByDescending(e => e.Length).First()).FullName;
        }
        catch { return ""; }
    }

    private static DateTime? FindBestLastUsed(string exe, string location, Dictionary<string, DateTime> launches)
    {
        DateTime best = string.IsNullOrEmpty(exe) ? default : launches.GetValueOrDefault(exe);
        if (location.Length > 3 && Path.IsPathFullyQualified(location) && location.Count(c => c == '\\') >= 2)
        {
            foreach (var (path, when) in launches)
                if (when > best && path.StartsWith(location + "\\", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    best = when;
        }
        return best == default ? null : best;
    }

    internal static string ResolveCommandIconPath(string commandOrPath)
    {
        if (string.IsNullOrWhiteSpace(commandOrPath)) return "";
        string expanded = Environment.ExpandEnvironmentVariables(commandOrPath.Trim());
        var (exe, _) = SplitCommandLine(expanded);
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) return exe;
        return File.Exists(expanded) ? expanded : "";
    }

    internal static string ResolveProcessIconPath(int pid, string processName, Process? process = null)
    {
        if (!string.IsNullOrEmpty(processName) && ProcessExeCache.TryGetValue(processName, out string? cached))
            return cached;

        string path = "";
        try
        {
            if (process != null && pid is not (0 or 4))
                path = process.MainModule?.FileName ?? "";
            else if (pid > 4)
            {
                using var p = Process.GetProcessById(pid);
                path = p.MainModule?.FileName ?? "";
            }
        }
        catch { }

        if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(processName))
            path = ResolveAppIconByName(processName);

        if (!string.IsNullOrEmpty(processName))
            ProcessExeCache.TryAdd(processName, path);
        return path;
    }

    internal static string ResolveSrumIconPath(string rawId, string friendlyName)
    {
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            // \device\harddiskvolume2\users\aryan\...\app.exe -> swap volume prefix with matching drive root
            int idx = rawId.IndexOf(@"\harddiskvolume", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int slashAfter = rawId.IndexOf('\\', idx + 15);
                if (slashAfter > 0)
                {
                    string tail = rawId[(slashAfter + 1)..];
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                        string candidate = Path.Combine(drive.RootDirectory.FullName, tail);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            if (File.Exists(rawId)) return rawId;
        }
        return ResolveAppIconByName(friendlyName);
    }

    internal static string ResolveAppIconByName(string appName, string? fallbackCommand = null)
    {
        if (!string.IsNullOrWhiteSpace(fallbackCommand))
        {
            string fromCmd = ResolveCommandIconPath(fallbackCommand);
            if (!string.IsNullOrEmpty(fromCmd)) return fromCmd;
        }

        if (string.IsNullOrWhiteSpace(appName)) return "";
        EnsureAppIconMap();

        if (_appNameIconMap != null)
        {
            if (_appNameIconMap.TryGetValue(appName, out string? exact) && !string.IsNullOrEmpty(exact))
                return exact;

            string norm = Regex.Replace(appName, @"[^a-zA-Z0-9]", "");
            if (norm.Length >= 3)
            {
                foreach (var kv in _appNameIconMap)
                {
                    if (Regex.Replace(kv.Key, @"[^a-zA-Z0-9]", "").Equals(norm, StringComparison.OrdinalIgnoreCase))
                        return kv.Value;
                }
            }
        }
        return "";
    }

    private static void EnsureAppIconMap()
    {
        if (_appNameIconMap != null) return;
        lock (AppMapLock)
        {
            if (_appNameIconMap != null) return;
            Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var app in ReadInstalledApps())
                {
                    string icon = !string.IsNullOrEmpty(app.IconPath) ? app.IconPath : app.ExecutablePath;
                    if (string.IsNullOrEmpty(icon)) continue;
                    map.TryAdd(app.Name, icon);
                    if (!string.IsNullOrEmpty(app.ExecutablePath))
                        map.TryAdd(Path.GetFileNameWithoutExtension(app.ExecutablePath), icon);
                    if (!string.IsNullOrEmpty(app.Id))
                        map.TryAdd(app.Id, icon);
                }
            }
            catch { }
            _appNameIconMap = map;
        }
    }

    private static (string Exe, string Args) SplitCommandLine(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            int endQuote = command.IndexOf('"', 1);
            if (endQuote > 1)
                return (command[1..endQuote], command[(endQuote + 1)..].Trim());
        }
        int exeIdx = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return (command[..(exeIdx + 4)].Trim(), command[(exeIdx + 4)..].Trim());
        int space = command.IndexOf(' ');
        return space > 0 ? (command[..space], command[(space + 1)..].Trim()) : (command, "");
    }

    private static void AddTokens(HashSet<string> set, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        set.Add(raw.Trim());
        foreach (string part in Regex.Split(raw, @"[\s\-_.,()]+"))
        {
            if (part.Length >= 4)
                set.Add(part);
        }
    }

    private static bool IsMatchedByInstalled(string folderName, HashSet<string> knownTokens)
    {
        if (knownTokens.Contains(folderName)) return true;
        foreach (string token in Regex.Split(folderName, @"[\s\-_.,()]+"))
        {
            if (token.Length >= 4 && knownTokens.Contains(token))
                return true;
        }
        return false;
    }

    private static bool MatchesAnyToken(string folderName, string target)
    {
        if (folderName.Contains(target, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string token in Regex.Split(target, @"[\s\-_.,()]+"))
        {
            if (token.Length >= 4 && folderName.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
