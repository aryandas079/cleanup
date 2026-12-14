using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CrispHaze;

internal sealed record FootprintItem(string Kind, string Path, long Bytes);

internal sealed record Footprint(List<FootprintItem> Items)
{
    public long Bytes => Items.Where(i => i.Kind is "Program" or "Data" or "Other drives").Sum(i => i.Bytes);
    public int Drives => Items.Select(i => System.IO.Path.GetPathRoot(i.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
}

// Finds where an installed app keeps its files: the program folder, per-user and machine
// data folders, caches and databases inside them, and folders on other drives.
internal static class AppFootprint
{
    private static readonly HashSet<string> DatabaseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".sqlite", ".sqlite3", ".db3", ".ldb", ".mdb", ".accdb", ".edb", ".realm", ".sdf"
    };

    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "corporation", "inc", "llc", "ltd", "software", "the", "app", "apps", "update",
        "tools", "tool", "system", "common", "data", "packages", "program", "files", "x64", "x86", "setup",
        "launcher", "client", "main", "bin", "unins000", "uninstall", "helper", "service", "games"
    };

    private static IEnumerable<string> Names(InstalledAppInfo app)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value)
        {
            value = value?.Trim();
            if (!string.IsNullOrEmpty(value) && value.Length >= 3 && !Generic.Contains(value)) names.Add(value);
        }
        Add(app.Name);
        // "Visual Studio Code 1.96 (User)" -> "Visual Studio Code"
        Add(System.Text.RegularExpressions.Regex.Replace(app.Name, @"[\s\-]*(\(.*\)|v?\d+(\.\d+)*.*)$", ""));
        Add(Path.GetFileName(app.InstallLocation.TrimEnd('\\')));
        Add(Path.GetFileNameWithoutExtension(app.ExecutablePath));
        var publisher = app.Publisher.Split(',', '.')[0].Replace(" Corporation", "").Replace(" Inc", "").Trim();
        if (!string.IsNullOrEmpty(publisher) && !Generic.Contains(publisher)) Add(publisher + "\\" + app.Name);
        return names;
    }

    internal static Footprint Scan(InstalledAppInfo app, CancellationToken token)
    {
        var items = new List<FootprintItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Folder(string kind, string path)
        {
            token.ThrowIfCancellationRequested();
            path = path.TrimEnd('\\');
            if (path.Length <= 3 || !Directory.Exists(path)) return;
            // Skip a folder already inside one we listed.
            if (seen.Any(s => path.StartsWith(s + "\\", StringComparison.OrdinalIgnoreCase) || s.Equals(path, StringComparison.OrdinalIgnoreCase))) return;
            seen.Add(path);
            items.Add(new(kind, path, ApplicationsService.MeasureDirectoryBytes(path, token)));
        }

        if (app.InstallLocation.Length > 3) Folder("Program", app.InstallLocation);
        else if (Path.GetDirectoryName(app.ExecutablePath) is { Length: > 3 } exeDir) Folder("Program", exeDir);

        var names = Names(app).ToList();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dataRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            local,
            Path.Combine(Path.GetDirectoryName(local) ?? local, "LocalLow"),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games"),
            Path.Combine(local, "Programs"),
        };
        if (app.IsStoreApp && app.Id.Length > 0) Folder("Data", Path.Combine(local, "Packages", app.Id));
        foreach (var root in dataRoots)
            foreach (var name in names)
            {
                Folder("Data", Path.Combine(root, name));
                if (!name.Contains('\\'))
                    foreach (var vendor in SafeDirectories(root))
                        if (!Generic.Contains(Path.GetFileName(vendor)) && Directory.Exists(Path.Combine(vendor, name)))
                            Folder("Data", Path.Combine(vendor, name));
            }
        foreach (var name in names.Where(n => !n.Contains('\\')))
            Folder("Temporary files", Path.Combine(Path.GetTempPath(), name));

        // Every fixed drive: a top-level folder, or one under Program Files, Games or a Steam library.
        var systemRoot = Path.GetPathRoot(local);
        foreach (var drive in StorageReader.Drives())
            foreach (var name in names.Where(n => !n.Contains('\\')))
                foreach (var parent in new[] { drive, Path.Combine(drive, "Program Files"), Path.Combine(drive, "Program Files (x86)"),
                    Path.Combine(drive, "Games"), Path.Combine(drive, "SteamLibrary", "steamapps", "common") })
                    Folder(drive.Equals(systemRoot, StringComparison.OrdinalIgnoreCase) ? "Program" : "Other drives", Path.Combine(parent, name));

        // Caches and databases inside the data folders, as a breakdown of what was found.
        foreach (var data in items.Where(i => i.Kind is "Data" or "Other drives").ToList())
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 4 };
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(data.Path, "*cache*", options).Take(40))
                {
                    if (items.Any(i => i.Kind == "Caches" && dir.StartsWith(i.Path + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                    long bytes = ApplicationsService.MeasureDirectoryBytes(dir, token);
                    if (bytes > 0) items.Add(new("Caches", dir, bytes));
                }
                int files = 0;
                foreach (var file in new DirectoryInfo(data.Path).EnumerateFiles("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (++files > 20000) break;
                    if (DatabaseExtensions.Contains(file.Extension) || file.Directory?.Name.Equals("leveldb", StringComparison.OrdinalIgnoreCase) == true && file.Extension == ".ldb")
                        items.Add(new("Databases", file.FullName, file.Length));
                }
            }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
        }

        var databases = items.Where(i => i.Kind == "Databases").OrderByDescending(i => i.Bytes).Take(15).ToList();
        items.RemoveAll(i => i.Kind == "Databases");
        items.AddRange(databases);
        return new(items.Where(i => i.Bytes > 0 || i.Kind == "Program").ToList());
    }

    private static IEnumerable<string> SafeDirectories(string root)
    {
        try { return Directory.Exists(root) ? Directory.GetDirectories(root) : []; }
        catch (Exception e) when (StorageReader.Unavailable(e)) { return []; }
    }
}
