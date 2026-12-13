using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace CleanApp;

public sealed record CleanupItem(
    string Path,
    string Category,
    string Reason,
    long Bytes,
    DateTime WrittenUtc,
    DateTime CreatedUtc,
    string? GroupRoot = null)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Size => SystemData.Size(Bytes);
    public string Description => Category + "   ·   " + Reason;
}

// One bucket per scanned directory. Readers can take a snapshot while the scan continues.
internal sealed class CleanupIndex
{
    internal sealed record Group(
        string Path,
        string Category,
        string Advice,
        bool IncludeAllFiles = false,
        bool CanPruneEmptyDirs = false);

    private enum VersionFamily { None, FourPart, ThreePartUpdater, AppPrefix }

    private readonly ConcurrentDictionary<string, List<CleanupItem>> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime _today = DateTime.UtcNow;

    private static readonly string[] ProtectedSegments =
    [
        @"\Windows\WinSxS",
        @"\Windows\Installer",
        @"\Windows\System32",
        @"\Windows\SysWOW64",
        @"\Windows\servicing",
        @"\Windows\Boot",
        @"\Windows\Fonts",
        @"\Windows\assembly",
        @"\Windows\Microsoft.NET",
        @"\Windows\SystemApps",
        @"\Windows\ImmersiveControlPanel",
        @"\$Recycle.Bin",
        @"\System Volume Information",
        @"\WindowsApps",
        @"\GamePass",
        @"\Recovery"
    ];

    private static readonly string[] VersionExclusions =
    [
        @"\Windows",
        @"\dotnet",
        @"\Windows Kits",
        @"\Microsoft SDKs",
        @"\Reference Assemblies",
        @"\MSBuild",
        @"\Package Cache",
        @"\.nuget",
        @"\.cargo",
        @"\.rustup",
        @"\.gradle",
        @"\.m2",
        @"\node_modules",
        @"\.git",
        @"\.venv",
        @"\venv",
        @"\conda",
        @"\anaconda",
        @"\miniconda",
        @"\Java",
        @"\jdk",
        @"\jre",
        @"\Python",
        @"\nodejs",
        @"\Go",
        @"\LLVM",
        @"\CMake",
        @"\CUDA",
        @"\NVIDIA GPU Computing Toolkit",
        @"\SteamLibrary",
        @"\steamapps",
        @"\Epic Games"
    ];

    private static readonly string[] KnownUpdaterParents =
    [
        @"\EdgeCore",
        @"\Edge\Application",
        @"\EdgeWebView\Application",
        @"\EdgeUpdate",
        @"\Chrome\Application",
        @"\Chromium\Application",
        @"\Google\Update",
        @"\GoogleUpdater",
        @"\Brave-Browser\Application",
        @"\Vivaldi\Application",
        @"\Opera",
        @"\Microsoft OneDrive",
        @"\OneDrive",
        @"\Dropbox",
        @"\Slack",
        @"\Discord",
        @"\Spotify",
        @"\Zoom",
        @"\Teams",
        @"\Postman",
        @"\GitHubDesktop",
        @"\VantageService"
    ];

    private static readonly HashSet<string> Caches = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Caches", ".cache", "Code Cache", "GPUCache", "ShaderCache", "D3DSCache",
        "GrShaderCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "CacheStorage",
        "INetCache", "WebCache", "Media Cache", "ImageCache", "Cache_Data", "Cache2",
        "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", "npm-cache",
        "GLCache", "DXCache", "DerivedDataCache", "TempState", "LocalCache", "http-cache"
    };

    private static bool ContainsSegment(ReadOnlySpan<char> path, string segment)
    {
        int start = 0;
        while (start < path.Length)
        {
            int idx = path[start..].IndexOf(segment.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            int end = start + idx + segment.Length;
            if (end == path.Length || path[end] == '\\') return true;
            start += idx + 1;
        }
        return false;
    }

    private static readonly HashSet<string> ProtectedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log", "DumpStack.log.tmp",
        "bootmgr", "BOOTNXT", "bootsect.bak", "ntldr", "NTDETECT.COM"
    };

    internal static bool IsProtectedPath(ReadOnlySpan<char> path)
    {
        foreach (var segment in ProtectedSegments)
            if (ContainsSegment(path, segment)) return true;

        // Protect critical drive-root OS files and NTFS metafiles (e.g. C:\pagefile.sys, C:\$MFT).
        if (path.Length > 3 && path[1] == ':' && path[2] == '\\')
        {
            var rest = path[3..];
            if (!rest.Contains('\\'))
            {
                if (rest.StartsWith("$", StringComparison.Ordinal)) return true;
                if (ProtectedRootFiles.GetAlternateLookup<ReadOnlySpan<char>>().Contains(rest)) return true;
            }
        }
        return false;
    }

    private static bool IsVersionExcluded(ReadOnlySpan<char> path)
    {
        if (IsProtectedPath(path)) return true;
        foreach (var segment in VersionExclusions)
            if (ContainsSegment(path, segment)) return true;
        return false;
    }

    private static bool IsKnownUpdaterParent(ReadOnlySpan<char> path)
    {
        foreach (var segment in KnownUpdaterParents)
            if (ContainsSegment(path, segment)) return true;
        return false;
    }

    private static bool IsBrowserCacheParent(ReadOnlySpan<char> path) =>
        ContainsSegment(path, @"\Edge\User Data") ||
        ContainsSegment(path, @"\Edge SxS\User Data") ||
        ContainsSegment(path, @"\Edge Beta\User Data") ||
        ContainsSegment(path, @"\Chrome\User Data") ||
        ContainsSegment(path, @"\Chromium\User Data") ||
        ContainsSegment(path, @"\Brave-Browser\User Data") ||
        ContainsSegment(path, @"\Vivaldi\User Data") ||
        ContainsSegment(path, @"\Opera Software") ||
        ContainsSegment(path, @"\Mozilla\Firefox\Profiles") ||
        ContainsSegment(path, @"\Discord") ||
        ContainsSegment(path, @"\Slack") ||
        ContainsSegment(path, @"\Teams") ||
        ContainsSegment(path, @"\Spotify") ||
        ContainsSegment(path, @"\Code");

    private static bool IsDriveRootFolder(string path, string folderName)
    {
        var parent = Path.GetDirectoryName(path);
        return parent != null && parent.Length == 3 && parent[1] == ':' && parent[2] == '\\' &&
            Path.GetFileName(path).Equals(folderName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseVersionName(string name, bool allowThreePart, out VersionFamily family, out Version version)
    {
        family = VersionFamily.None;
        version = new Version(0, 0);
        if (string.IsNullOrEmpty(name)) return false;

        ReadOnlySpan<char> span = name.AsSpan();
        bool appPrefix = span.StartsWith("app-", StringComparison.OrdinalIgnoreCase);
        if (appPrefix) span = span[4..];

        int[] parts = new int[4];
        int count = 0;
        int pos = 0;
        while (pos < span.Length)
        {
            if (count == 4) return false;
            int dot = span[pos..].IndexOf('.');
            ReadOnlySpan<char> token = dot < 0 ? span[pos..] : span[pos..(pos + dot)];
            if (token.IsEmpty) return false;
            for (int i = 0; i < token.Length; i++)
                if (!char.IsAsciiDigit(token[i])) return false;
            if (!int.TryParse(token, out int val) || val < 0) return false;
            parts[count++] = val;
            if (dot < 0) break;
            pos += dot + 1;
            if (pos == span.Length) return false; // trailing dot
        }

        if (appPrefix)
        {
            if (count is < 3 or > 4) return false;
            family = VersionFamily.AppPrefix;
            version = count == 4
                ? new Version(parts[0], parts[1], parts[2], parts[3])
                : new Version(parts[0], parts[1], parts[2], 0);
            return true;
        }

        if (count == 4)
        {
            family = VersionFamily.FourPart;
            version = new Version(parts[0], parts[1], parts[2], parts[3]);
            return true;
        }

        if (count == 3 && allowThreePart)
        {
            family = VersionFamily.ThreePartUpdater;
            version = new Version(parts[0], parts[1], parts[2], 0);
            return true;
        }

        return false;
    }

    internal static void MarkSupersededChildren<T>(
        string parentPath,
        IReadOnlyList<T> children,
        Func<T, string> getPath,
        Action<T, Group> setGroup)
    {
        if (children.Count < 2 || IsVersionExcluded(parentPath)) return;
        bool allowThreePart = IsKnownUpdaterParent(parentPath);

        Dictionary<VersionFamily, List<(T Item, string Path, string Name, Version Ver)>>? buckets = null;
        foreach (var child in children)
        {
            var childPath = getPath(child);
            var name = Path.GetFileName(childPath);
            if (!TryParseVersionName(name, allowThreePart, out var family, out var ver)) continue;
            buckets ??= new();
            if (!buckets.TryGetValue(family, out var list))
                buckets[family] = list = [];
            list.Add((child, childPath, name, ver));
        }
        if (buckets == null) return;

        var safeCutoff = DateTime.UtcNow.AddMinutes(-10);
        foreach (var list in buckets.Values)
        {
            if (list.Count < 2) continue;
            list.Sort((a, b) => b.Ver.CompareTo(a.Ver));
            var latest = list[0];
            for (int i = 1; i < list.Count; i++)
            {
                var candidate = list[i];
                if (candidate.Ver == latest.Ver) continue;
                try
                {
                    if (Directory.GetLastWriteTimeUtc(candidate.Path) > safeCutoff) continue;
                }
                catch (Exception e) when (StorageReader.Unavailable(e)) { continue; }
                setGroup(candidate.Item, new Group(
                    candidate.Path,
                    "Previous app updates",
                    $"Old version superseded by {latest.Name}",
                    IncludeAllFiles: true,
                    CanPruneEmptyDirs: true));
            }
        }
    }

    private static Group? CheckIfSupersededFolder(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || IsVersionExcluded(parent)) return null;
        var name = Path.GetFileName(path);
        bool allowThreePart = IsKnownUpdaterParent(parent);
        if (!TryParseVersionName(name, allowThreePart, out var targetFamily, out var targetVer)) return null;

        try
        {
            Version? maxVer = null;
            string? maxName = null;
            foreach (var sibling in Directory.EnumerateDirectories(parent))
            {
                var sibName = Path.GetFileName(sibling);
                if (!TryParseVersionName(sibName, allowThreePart, out var fam, out var ver) || fam != targetFamily) continue;
                if (maxVer == null || ver > maxVer)
                {
                    maxVer = ver;
                    maxName = sibName;
                }
            }
            if (maxVer != null && targetVer < maxVer && Directory.GetLastWriteTimeUtc(path) <= DateTime.UtcNow.AddMinutes(-10))
                return new Group(path, "Previous app updates", $"Old version superseded by {maxName}", IncludeAllFiles: true, CanPruneEmptyDirs: true);
        }
        catch (Exception e) when (StorageReader.Unavailable(e)) { }
        return null;
    }

    internal static Group? GroupFor(string path)
    {
        if (IsProtectedPath(path)) return null;

        var name = Path.GetFileName(path);
        if (IsDriveRootFolder(path, "Windows.old"))
            return new(path, "Previous Windows installation", "Old Windows installation files after an OS upgrade", IncludeAllFiles: true, CanPruneEmptyDirs: true);
        if (IsDriveRootFolder(path, "$Windows.~BT") || IsDriveRootFolder(path, "$Windows.~WS") || IsDriveRootFolder(path, "$GetCurrent"))
            return new(path, "Windows upgrade files", "Temporary Windows upgrade staging files", IncludeAllFiles: true, CanPruneEmptyDirs: true);

        if (path.EndsWith(@"\Windows\SoftwareDistribution\Download", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\DeliveryOptimization\Cache", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\EdgeUpdate\Download", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\EdgeUpdate\Install", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Google\Update\Download", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Google\Update\Install", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Google\GoogleUpdater\crx_cache", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\NVIDIA Corporation\Downloader", StringComparison.OrdinalIgnoreCase))
            return new(path, "Update downloads", "Downloaded update or installer packages", IncludeAllFiles: true, CanPruneEmptyDirs: true);

        if (path.EndsWith(@"\Windows\Temp", StringComparison.OrdinalIgnoreCase))
            return new(path, "Temporary files", "Windows temporary files", IncludeAllFiles: true, CanPruneEmptyDirs: true);

        if (path.EndsWith(@"\Windows\LiveKernelReports", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Windows\Minidump", StringComparison.OrdinalIgnoreCase))
            return new(path, "Crash reports", "System crash dump files", IncludeAllFiles: true, CanPruneEmptyDirs: false);

        if (path.EndsWith(@"\Windows\Logs\CBS", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Windows\Logs\DISM", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Windows\Logs\DPX", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Windows\Logs\MoSetup", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\Windows\Logs\WindowsUpdate", StringComparison.OrdinalIgnoreCase))
            return new(path, "Old logs", "Windows diagnostic servicing logs", IncludeAllFiles: true, CanPruneEmptyDirs: false);

        if ((name.Equals("SetupMetrics", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("BrowserMetrics", StringComparison.OrdinalIgnoreCase)) &&
            (ContainsSegment(path, @"\Edge") || ContainsSegment(path, @"\EdgeCore") ||
             ContainsSegment(path, @"\EdgeWebView") || ContainsSegment(path, @"\Chrome") ||
             ContainsSegment(path, @"\Chromium") || ContainsSegment(path, @"\Brave-Browser")))
            return new(path, "Telemetry & metrics", "Browser setup and usage metric snapshots", IncludeAllFiles: true, CanPruneEmptyDirs: true);

        if (name.Equals("SquirrelTemp", StringComparison.OrdinalIgnoreCase))
            return new(path, "Temporary files", "App updater staging folder", IncludeAllFiles: true, CanPruneEmptyDirs: true);

        string? kind = name.ToLowerInvariant() switch
        {
            "gpucache" or "shadercache" or "d3dscache" or "grshadercache" or "dawncache" or "dawngraphitecache"
                or "dawnwebgpucache" or "glcache" or "dxcache" or "vkcache" or "nvcache" or "gpucaches"
                or "computecache" => "Graphics caches",
            "code cache" or "cache_data" or "cache2" or "inetcache" or "webcache" or "cachestorage"
                or "scriptcache" or "browsercache" or "startupcache" or "jumplistcache" or "offlinecache" => "Web caches",
            "imagecache" or "thumbnailcache" or "thumbnails" or ".thumbnails" or "iconcache"
                or "thumbcachetodelete" => "Image caches",
            "media cache" or "media cache files" or "mediacache" or "peak files" => "Media caches",
            "npm-cache" or "_cacache" or "yarn-cache" or "http-cache" or "nugethttpcache" or "pip-cache"
                or "v3-cache" or "plugins-cache" => "Package caches",
            "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache" or ".eslintcache" or "deriveddatacache"
                or ".parcel-cache" or ".turbo" or ".vite" or ".sass-cache" => "Developer caches",
            "crashpad" or "crashreports" or "crash reports" or "crashdumps" or "minidump"
                or "livekernelreports" => "Crash reports",
            "reportarchive" or "reportqueue" or "reportmetadata"
                when ContainsSegment(path, @"\WER") => "Error reports",
            "temp" when ContainsSegment(path, @"\WER") => "Error reports",
            _ => null
        };
        if (kind != null)
        {
            bool prune = kind is "Package caches" or "Developer caches";
            string advice = kind.EndsWith("reports", StringComparison.Ordinal)
                ? "Crash or error diagnostics"
                : "Regenerated automatically when needed";
            return new(path, kind, advice, IncludeAllFiles: true, CanPruneEmptyDirs: prune);
        }

        if (name.Equals("Cache", StringComparison.OrdinalIgnoreCase))
        {
            if (IsBrowserCacheParent(path) || ContainsSegment(path, @"\pip\"))
                return new(path, "Web caches", "Application cache files", IncludeAllFiles: true, CanPruneEmptyDirs: false);
            return new(path, "Cache", "Review in the app that created it");
        }

        if (Caches.Contains(name))
            return new(path, "Cache", "Review in the app that created it");

        if (name.Equals("Temp", StringComparison.OrdinalIgnoreCase) || name.Equals("tmp", StringComparison.OrdinalIgnoreCase))
        {
            bool standardTemp = ContainsSegment(path, @"\AppData") ||
                                ContainsSegment(path, @"\ProgramData") ||
                                ContainsSegment(path, @"\Windows") ||
                                IsDriveRootFolder(path, "Temp") ||
                                IsDriveRootFolder(path, "tmp");
            return new(path, "Temporary files",
                standardTemp ? "Temporary files (in-use files are skipped)" : "Some files may still be in use",
                IncludeAllFiles: standardTemp, CanPruneEmptyDirs: standardTemp);
        }

        return null;
    }

    internal static Group? AncestorGroup(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            if (GroupFor(p) is { } group) return group;
            if (CheckIfSupersededFolder(p) is { } oldVersion) return oldVersion;
        }
        return null;
    }

    internal void Store(string path, List<CleanupItem>? items)
    {
        if (items != null) _folders[path] = items;
        else _folders.TryRemove(path, out _);
    }

    internal void Remove(IEnumerable<CleanupItem> files)
    {
        foreach (var group in files.GroupBy(i => Path.GetDirectoryName(i.Path)!, StringComparer.OrdinalIgnoreCase))
        {
            var removed = group.Select(i => (i.Path, i.Bytes, i.WrittenUtc, i.CreatedUtc)).ToHashSet();
            while (_folders.TryGetValue(group.Key, out var batch))
                if (_folders.TryUpdate(group.Key, batch.Where(i =>
                    !removed.Contains((i.Path, i.Bytes, i.WrittenUtc, i.CreatedUtc))).ToList(), batch)) break;
        }
    }

    internal void Exclude(CleanupItem item) => Remove(new[] { item });

    private static readonly Dictionary<string, (string Category, int Days, string Reason)> Rules = BuildRules();
    private static readonly HashSet<string> InstalledAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".sys", ".drv", ".so", ".dylib", ".ocx", ".efi", ".psarc", ".psolib", ".pak",
        ".ucas", ".utoc", ".ddp", ".vpk", ".rpf", ".pck", ".bundle", ".assets", ".uasset",
        ".umap", ".bsa", ".ba2", ".wad", ".mpq", ".vhd", ".vhdx", ".vmdk", ".sqlite", ".sqlite3"
    };
    private static readonly HashSet<string> ReviewableLargeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".iso", ".img", ".mkv", ".mp4", ".avi", ".mov",
        ".webm", ".wmv", ".m4v", ".flac", ".wav", ".mp3", ".pdf", ".pptx", ".psd", ".tiff"
    };

    private static Dictionary<string, (string, int, string)> BuildRules()
    {
        var rules = new Dictionary<string, (string, int, string)>(StringComparer.OrdinalIgnoreCase);
        void Add(string extensions, string category, int days, string reason)
        {
            foreach (string ext in extensions.Split(' ')) rules.Add(ext, (category, days, reason));
        }
        Add(".tmp .temp .tmpfile .tem .~tmp", "Temporary files", 1, "Temporary file leftover");
        Add(".part .crdownload .partial .download .opdownload .filepart .aria2 .bc! .td", "Incomplete downloads", 1, "Interrupted or partial download");
        Add(".dmp .mdmp .hdmp .dump .crash .wer", "Crash reports", 0, "Crash dump diagnostic file");
        Add(".log .log1 .log2 .oldlog .trace .trc", "Old logs", 7, "Diagnostic log file");
        Add(".etl .blg .nettrace .diagsession .vsp .speedscope .pma", "Performance traces", 7, "Diagnostic recording or metric file");
        Add(".bak .backup .bkp .old .orig .wbk .xlk .savbak", "Backup copies", 30, "Verify another working copy exists");
        Add(".swp .swo .asd .autosave .recovery", "Recovery files", 14, "Editor recovery or swap file");
        Add(".cache .cached .cache2 .shadercache .vscodecache", "Cache", 0, "Cache file");
        Add(".pyc .pyo .tsbuildinfo .ilk .ipch .pch", "Build caches", 7, "Regenerable compiler or build cache");
        Add(".pek .cfa .sfk .pkf", "Media previews", 14, "Regenerable media peak or index file");
        Add(".msu", "Update packages", 0, "Standalone Windows update package");
        return rules;
    }

    private const FileAttributes CloudPlaceholderAttributes =
        FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    internal CleanupItem? Inspect(ref FileSystemEntry entry, Group? group)
    {
        if (entry.Length < 0 || (entry.Attributes & (CloudPlaceholderAttributes |
            FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;

        if (IsProtectedPath(entry.Directory)) return null;

        var name = entry.FileName;
        if ((entry.Attributes & FileAttributes.System) != 0 &&
            !(group is { IncludeAllFiles: true } &&
              (group.Category is "Previous Windows installation" or "Windows upgrade files")) &&
            !name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase))
            return null;

        if (entry.Directory.Length == 3 && ProtectedRootFiles.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name))
            return null;
        var ext = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        const StringComparison ci = StringComparison.OrdinalIgnoreCase;
        var write = entry.LastWriteTimeUtc.UtcDateTime;
        var access = entry.LastAccessTimeUtc.UtcDateTime;
        int days = (_today - (access > write ? access : write)).Days;

        // Inside an explicit junk/cache/temp/superseded-update group, include all files (including .dll, .exe, 0-byte temp).
        if (group is { IncludeAllFiles: true })
        {
            return new(
                entry.ToFullPath(),
                group.Category,
                group.Advice,
                entry.Length,
                write,
                entry.CreationTimeUtc.UtcDateTime,
                group.CanPruneEmptyDirs ? group.Path : null);
        }

        if (entry.Length == 0 && !(ext.Equals(".tmp", ci) || ext.Equals(".temp", ci) || ext.Equals(".tmpfile", ci)))
            return null;

        if (name.StartsWith("old_", ci) && ext.Equals(".exe", ci) &&
            (ContainsSegment(entry.Directory, @"\Edge\Application") ||
             ContainsSegment(entry.Directory, @"\Chrome\Application") ||
             ContainsSegment(entry.Directory, @"\Chromium\Application") ||
             ContainsSegment(entry.Directory, @"\Brave-Browser\Application")))
        {
            return new(entry.ToFullPath(), "Previous app updates", "Obsolete browser binary left after update",
                entry.Length, write, entry.CreationTimeUtc.UtcDateTime);
        }

        if (name.Equals("MEMORY.DMP", ci) && entry.Directory.EndsWith(@"\Windows", ci))
        {
            return new(entry.ToFullPath(), "Crash reports", "Full Windows memory crash dump",
                entry.Length, write, entry.CreationTimeUtc.UtcDateTime);
        }

        if (name.EndsWith("-delta.nupkg", ci) && ContainsSegment(entry.Directory, @"\packages") &&
            ContainsSegment(entry.Directory, @"\AppData\Local"))
        {
            return new(entry.ToFullPath(), "Previous app updates", "Applied Squirrel delta update package",
                entry.Length, write, entry.CreationTimeUtc.UtcDateTime);
        }

        if (InstalledAssets.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext)) return null;

        bool download = entry.Directory.EndsWith(@"\Downloads", ci) || entry.Directory.Contains(@"\Downloads\", ci);
        if (!download && (ext.Equals(".exe", ci) || ext.Equals(".msi", ci) || ext.Equals(".msp", ci))) return null;

        bool copy = stem.EndsWith(" - Copy", ci) || stem.StartsWith("Copy of ", ci) || stem.EndsWith(" copy", ci);
        if (!copy && stem.EndsWith(")"))
        {
            int start = stem.LastIndexOf(" (");
            copy = start > 0 && int.TryParse(stem[(start + 2)..^1], out int n) && n > 0 && n < 1000;
        }

        string category, reason;
        if (group != null)
        {
            category = group.Category;
            reason = group.Advice;
        }
        else if (Rules.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ext, out var rule) && days >= rule.Days)
        {
            category = rule.Category;
            reason = rule.Reason;
        }
        else if (name.StartsWith("thumbcache_", ci) || name.StartsWith("iconcache_", ci) ||
                 name.Equals("thumbs.db", ci) || name.Equals(".DS_Store", ci))
        {
            category = "Explorer caches";
            reason = "Thumbnail or folder display metadata";
        }
        else if (copy)
        {
            category = "Possible copies";
            reason = "Similar name only · compare contents";
        }
        else if (days >= 14 && (name.EndsWith(".log.gz", ci) || name.EndsWith(".log.zip", ci) ||
                 (name.Contains(".log.", ci) && int.TryParse(ext.TrimStart('.'), out _))))
        {
            category = "Archived logs";
            reason = "Older diagnostic archive";
        }
        else if (download && days >= 14 && ext.ToString().ToLowerInvariant() switch
            {
                ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".msp" or ".cab" or ".apk" => true,
                _ => false
            })
        {
            category = "Old installers";
            reason = "Downloaded package · check installation";
        }
        else if (download && days >= 30 && ext.ToString().ToLowerInvariant() is ".zip" or ".rar" or ".7z" or ".gz" or ".tar" or ".xz" or ".bz2" or ".tgz")
        {
            category = "Downloaded archives";
            reason = "Verify extracted contents first";
        }
        else if (download && days >= 14 && ext.ToString().ToLowerInvariant() is ".iso" or ".img" or ".dmg")
        {
            category = "Disk images";
            reason = "Check that the image is no longer needed";
        }
        else if (days >= 90 && entry.Length >= 100L * 1024 * 1024 &&
                 ReviewableLargeFiles.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext) &&
                 !entry.Directory.Contains(@"\Games\", ci) && !entry.Directory.Contains(@"\steamapps\", ci) &&
                 !entry.Directory.Contains(@"\Windows\", ci) && !entry.Directory.Contains(@"\Program Files", ci) &&
                 !entry.Directory.Contains(@"\ProgramData", ci) && !entry.Directory.Contains(@"\AppData", ci))
        {
            category = "Inactive files";
            reason = $"No recorded activity for {days:N0} days · check before removing";
        }
        else return null;

        return new(entry.ToFullPath(), category, reason, entry.Length, write, entry.CreationTimeUtc.UtcDateTime);
    }

    internal List<CleanupItem> Snapshot(string path)
    {
        var prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        var results = new List<CleanupItem>();
        foreach (var (folder, batch) in _folders)
            if (folder.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                results.AddRange(batch);
        results.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return results;
    }

    internal (int Count, long Bytes) Summary(string path)
    {
        var prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        int count = 0;
        long bytes = 0;
        foreach (var (folder, batch) in _folders)
        {
            if (folder.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                count += batch.Count;
                for (int i = 0; i < batch.Count; i++) bytes += batch[i].Bytes;
            }
        }
        return (count, bytes);
    }
}
