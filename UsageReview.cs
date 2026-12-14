using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace CrispHaze;

internal record Software(string Name, string Version, string Publisher, string Location, long Bytes, DateTime? Last, string IconPath = "")
{
    public int? Days => Last.HasValue ? (DateTime.Today - Last.Value.Date).Days : null;
    public string Age => Days switch { null => "Unknown", 0 => "Today", 1 => "1 day ago", _ => $"{Days} days ago" };
}

internal static class UsageReview
{
    private static bool Inaccessible(Exception e) => e is IOException or UnauthorizedAccessException or SecurityException;

    // Explorer records some GUI launches as ROT13 names with a FILETIME at offset 60.
    private static Dictionary<string, DateTime> Launches()
    {
        Dictionary<string, DateTime> launches = new(StringComparer.OrdinalIgnoreCase);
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
                var path = new string(encoded.Select(c => c switch
                {
                    >= 'A' and <= 'Z' => (char)('A' + (c - 'A' + 13) % 26),
                    >= 'a' and <= 'z' => (char)('a' + (c - 'a' + 13) % 26),
                    _ => c
                }).ToArray());
                foreach (var (guid, folder) in KnownFolders)
                    path = path.Replace(guid, Environment.GetFolderPath(folder), StringComparison.OrdinalIgnoreCase);
                if (last > launches.GetValueOrDefault(path)) launches[path] = last;
            }
        }
        return launches;
    }

    private static readonly (string, Environment.SpecialFolder)[] KnownFolders =
    [
        ("{905E63B6-C1BF-494E-B29C-65B732D3D21A}", Environment.SpecialFolder.ProgramFiles),
        ("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.SpecialFolder.ProgramFiles),
        ("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", Environment.SpecialFolder.ProgramFilesX86),
        ("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", Environment.SpecialFolder.LocalApplicationData),
        ("{5E6C858F-0E22-4760-9AFE-EA3317B67173}", Environment.SpecialFolder.UserProfile)
    ];

    internal static List<Software> SoftwareList()
    {
        Dictionary<string, DateTime> launches;
        try { launches = Launches(); }
        catch (Exception e) when (Inaccessible(e)) { launches = new(); }
        Dictionary<string, Software> apps = new(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        foreach (var prefix in new[] { @"SOFTWARE\", @"SOFTWARE\WOW6432Node\" })
        {
            using var root = hive.OpenSubKey(prefix + @"Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (var id in root?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var key = root!.OpenSubKey(id);
                    string Get(string field) => key?.GetValue(field)?.ToString()?.Trim() ?? "";
                    string name = Get("DisplayName");
                    if (name == "" || Get("SystemComponent") == "1" || Get("ParentKeyName") != "") continue;
                    string icon = Get("DisplayIcon");
                    int end = icon.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    string exe = end >= 0 ? icon[..(end + 4)].Trim('"') : "";
                    var location = Get("InstallLocation").Trim('"').TrimEnd('\\');
                    var date = launches.GetValueOrDefault(exe);
                    if (location.Length > 3 && Path.IsPathFullyQualified(location) && location.Count(c => c == '\\') >= 2)
                    {
                        foreach (var (path, when) in launches)
                            if (when > date && path.StartsWith(location + "\\", StringComparison.OrdinalIgnoreCase)
                                && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) date = when;
                    }
                    long.TryParse(Get("EstimatedSize"), out long kb);
                    string iconFile = ApplicationsService.ExtractDisplayIconFile(icon);
                    if (string.IsNullOrEmpty(iconFile) && File.Exists(exe)) iconFile = exe;
                    var app = new Software(name, Get("DisplayVersion"), Get("Publisher"), location, kb * 1024, date == default ? null : date, iconFile);
                    if (!apps.TryGetValue(name, out var other) || date > other.Last.GetValueOrDefault()) apps[name] = app;
                }
                catch (Exception e) when (Inaccessible(e)) { }
            }
        }
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(""))
            {
                try
                {
                    if (package.IsFramework || package.IsResourcePackage || package.IsBundle || package.IsOptional ||
                        (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && package.IsStub)) continue;
                    string name = package.DisplayName;
                    if (string.IsNullOrWhiteSpace(name) || apps.ContainsKey(name) || package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System) continue;
                    var version = package.Id.Version;
                    var last = launches.Where(l => l.Key.StartsWith(package.Id.FamilyName + "!", StringComparison.OrdinalIgnoreCase))
                        .Select(l => (DateTime?)l.Value).Max();
                    string logo = ApplicationsService.ResolveStoreLogoPath(package);
                    apps[name] = new(name, $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}", package.PublisherDisplayName, package.InstalledLocation.Path, 0, last, logo);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { /* Package changed or is inaccessible. */ }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { /* Package inventory can be restricted by policy. */ }
        return apps.Values.OrderByDescending(a => a.Days).ThenBy(a => a.Name).ToList();
    }

    internal static ScanResult Scan(IEnumerable<string> roots, CancellationToken token, IProgress<string> progress)
    {
        List<LargeItem> items = [];
        long files = 0;
        int skipped = 0;
        foreach (var root in roots)
        {
            var result = StorageReader.Search(root, token, progress);
            items.AddRange(result.Items);
            files += result.Files;
            skipped += result.Skipped;
        }
        return new(items.OrderByDescending(i => i.Bytes).ToList(), files, skipped);
    }
}
