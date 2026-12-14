using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace CrispHaze;

// Flags cleanup candidates that another application may still need: files inside a
// running program's folder, files open in another process, shared components, and
// program files inside an installed app's folder.
internal static class Dependencies
{
    private static List<InstalledAppInfo>? _apps;
    private static DateTime _appsRead;
    private static readonly object Gate = new();

    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".sys", ".ocx", ".config", ".json", ".ini", ".xml", ".db", ".sqlite", ".manifest", ".pak", ".dat", ".node"
    };

    internal static List<InstalledAppInfo> InstalledApps()
    {
        lock (Gate)
        {
            if (_apps == null || DateTime.UtcNow - _appsRead > TimeSpan.FromMinutes(10))
            {
                try { _apps = ApplicationsService.ReadInstalledApps(); }
                catch { _apps = []; }
                _appsRead = DateTime.UtcNow;
            }
            return _apps;
        }
    }

    internal static List<InstalledAppInfo> Cached
    {
        get { lock (Gate) return _apps ?? []; }
    }

    private static string Folder(string path) => path.TrimEnd('\\') + "\\";

    // Path -> reason. Runs off the UI thread; checks at most `limit` paths for open handles.
    internal static Dictionary<string, string> Check(IReadOnlyList<string> paths, CancellationToken token, int limit = 1500)
    {
        var flagged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return flagged;

        var running = new List<(string Folder, string Name)>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id <= 4 || process.MainModule?.FileName is not { } exe) continue;
                var dir = Path.GetDirectoryName(exe);
                if (dir != null && dir.Length > 3 && !dir.Equals(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase) &&
                    !dir.Equals(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
                    running.Add((Folder(dir), process.ProcessName));
            }
            catch { }
            finally { process.Dispose(); }
        }

        var installs = InstalledApps()
            .Where(a => a.InstallLocation.Length > 3 && !string.IsNullOrEmpty(Path.GetFileName(a.InstallLocation.TrimEnd('\\'))))
            .Select(a => (Folder: Folder(a.InstallLocation), a.Name))
            .Where(a => !a.Folder.Equals(Folder(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)), StringComparison.OrdinalIgnoreCase) &&
                        !a.Folder.Equals(Folder(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)), StringComparison.OrdinalIgnoreCase))
            .ToList();

        int probed = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var owner = running.FirstOrDefault(r => path.StartsWith(r.Folder, StringComparison.OrdinalIgnoreCase));
            if (owner.Name != null)
            {
                flagged[path] = $"In the folder of {owner.Name}, which is running";
                continue;
            }
            if (path.Contains(@"\Common Files\", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\SharedDLLs\", StringComparison.OrdinalIgnoreCase))
            {
                flagged[path] = "Shared component that several apps can load";
                continue;
            }
            var ext = Path.GetExtension(path);
            if (ProgramExtensions.Contains(ext))
            {
                var app = installs.FirstOrDefault(a => path.StartsWith(a.Folder, StringComparison.OrdinalIgnoreCase));
                if (app.Name != null)
                {
                    flagged[path] = $"Part of {app.Name}";
                    continue;
                }
            }
            if (probed++ < limit && InUse(path))
                flagged[path] = "Open in another app right now";
        }
        return flagged;
    }

    // A warning for cleaning up a whole folder: an app installed in or below it, or files
    // in it that other apps may need (from a sample of the first files).
    internal static string? FolderWarning(string folder, CancellationToken token)
    {
        var prefix = Folder(folder);
        var app = InstalledApps().FirstOrDefault(a => a.InstallLocation.Length > 3 &&
            (Folder(a.InstallLocation).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
             prefix.StartsWith(Folder(a.InstallLocation), StringComparison.OrdinalIgnoreCase)));
        if (app != null) return $"{app.Name} is installed here. Uninstall it from Applications instead.";
        List<string> sample;
        try
        {
            sample = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint }).Take(400).ToList();
        }
        catch (Exception e) when (StorageReader.Unavailable(e)) { return null; }
        var flags = Check(sample, token, 200);
        if (flags.Count == 0) return null;
        var first = flags.First();
        return $"{flags.Count:N0} files here may be needed by other apps, for example {Path.GetFileName(first.Key)}: {first.Value}.";
    }

    private static bool InUse(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33) { return true; } // sharing or lock violation
        catch { return false; }
    }
}
