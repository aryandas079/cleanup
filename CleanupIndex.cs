using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace CleanApp;

public sealed record CleanupItem(string Path, string Category, string Reason, long Bytes, DateTime WrittenUtc, DateTime CreatedUtc)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Size => SystemData.Size(Bytes);
    public string Description => Category + "   ·   " + Reason;
}

// One bucket per scanned directory. Readers can take a snapshot while the scan continues.
internal sealed class CleanupIndex
{
    internal sealed record Group(string Path, string Category, string Advice);

    private readonly ConcurrentDictionary<string, List<CleanupItem>> _folders = new(StringComparer.Ordinal);
    private readonly DateTime _today = DateTime.UtcNow;
    private static readonly HashSet<string> Caches = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Caches", ".cache", "Code Cache", "GPUCache", "ShaderCache", "D3DSCache",
        "GrShaderCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "CacheStorage",
        "INetCache", "WebCache", "Media Cache", "ImageCache", "Cache_Data", "Cache2",
        "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", "npm-cache",
        "GLCache", "DXCache", "DerivedDataCache", "TempState", "LocalCache", "http-cache"
    };

    internal static Group? GroupFor(string path)
    {
        var name = Path.GetFileName(path);
        if (path.EndsWith(@"\Windows\SoftwareDistribution\Download", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(@"\DeliveryOptimization\Cache", StringComparison.OrdinalIgnoreCase))
            return new(path, "Update downloads", "Use Windows Storage settings to check eligibility");
        string? kind = name.ToLowerInvariant() switch
        {
            "gpucache" or "shadercache" or "d3dscache" or "grshadercache" or "dawncache" or "dawngraphitecache"
                or "dawnwebgpucache" or "glcache" or "dxcache" or "vkcache" or "nvcache" or "gpucaches" => "Graphics caches",
            "code cache" or "cache_data" or "cache2" or "inetcache" or "webcache" or "cachestorage"
                or "scriptcache" or "browsercache" => "Web caches",
            "imagecache" or "thumbnailcache" or "thumbnails" or ".thumbnails" or "iconcache" => "Image caches",
            "media cache" or "media cache files" or "mediacache" or "peak files" => "Media caches",
            "npm-cache" or "_cacache" or "yarn-cache" or "http-cache" or "nugethttpcache" or "pip-cache" => "Package caches",
            "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache" or ".eslintcache" or "deriveddatacache"
                or ".parcel-cache" or ".turbo" or ".vite" or ".sass-cache" => "Developer caches",
            "crashpad" or "crashreports" or "crash reports" or "crashdumps" or "minidump" => "Crash reports",
            "reportarchive" or "reportqueue" when path.Contains(@"\WER\", StringComparison.OrdinalIgnoreCase) => "Error reports",
            _ => null
        };
        if (kind != null) return new(path, kind, kind.EndsWith("reports") ? "Keep for troubleshooting" : "Close the owning app first");
        if (Caches.Contains(name))
            return new(path, "Cache", "Review in the app that created it");
        if (name.Equals("Temp", StringComparison.OrdinalIgnoreCase) || name.Equals("tmp", StringComparison.OrdinalIgnoreCase))
            return new(path, "Temporary files", "Some files may still be in use");
        if (name.Equals("CrashDumps", StringComparison.OrdinalIgnoreCase) || name.Equals("Minidump", StringComparison.OrdinalIgnoreCase))
            return new(path, "Crash reports", "Keep if troubleshooting");
        return null;
    }

    internal static Group? AncestorGroup(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (GroupFor(p) is { } group) return group;
        return null;
    }

    internal void Store(string path, List<CleanupItem>? items)
    {
        if (items != null) _folders[path] = items;
        else _folders.TryRemove(path, out _);
    }

    internal void Remove(IEnumerable<CleanupItem> files)
    {
        foreach (var group in files.GroupBy(i => Path.GetDirectoryName(i.Path)!))
        {
            var removed = group.Select(i => (i.Path, i.Bytes, i.WrittenUtc, i.CreatedUtc)).ToHashSet();
            while (_folders.TryGetValue(group.Key, out var batch))
                if (_folders.TryUpdate(group.Key, batch.Where(i =>
                    !removed.Contains((i.Path, i.Bytes, i.WrittenUtc, i.CreatedUtc))).ToList(), batch)) break;
        }
    }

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
        Add(".tmp .temp .tmpfile .tem .~tmp", "Temporary files", 7, "Check for active work");
        Add(".part .crdownload .partial .download .opdownload .filepart .aria2 .bc! .td", "Incomplete downloads", 7, "May be resumable");
        Add(".dmp .mdmp .hdmp .dump .crash .wer", "Crash reports", 7, "Keep for troubleshooting");
        Add(".log .log1 .log2 .oldlog .trace .trc", "Old logs", 30, "Check diagnostics and retention needs");
        Add(".etl .blg .nettrace .diagsession .vsp .speedscope", "Performance traces", 30, "Diagnostic recording");
        Add(".bak .backup .bkp .old .orig .wbk .xlk .savbak", "Backup copies", 90, "Verify another working copy exists");
        Add(".swp .swo .asd .autosave .recovery", "Recovery files", 30, "Check for unsaved changes first");
        Add(".cache .cached .cache2 .shadercache .vscodecache", "Cache", 0, "Cache file name");
        Add(".pyc .pyo .tsbuildinfo .ilk .ipch .pch", "Build caches", 14, "Check that the project can regenerate it");
        Add(".pek .cfa .sfk .pkf", "Media previews", 30, "Check the source media is available");
        Add(".msu", "Update packages", 0, "Check installation and rollback needs");
        return rules;
    }

    internal CleanupItem? Inspect(ref FileSystemEntry entry, Group? group)
    {
        if (entry.Length <= 0 || (entry.Attributes & (FileAttributes.Offline | FileAttributes.System |
            FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        var name = entry.FileName;
        var ext = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        const StringComparison ci = StringComparison.OrdinalIgnoreCase;
        if (InstalledAssets.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext) ||
            entry.Directory.Contains(@"\Windows\WinSxS", ci) || entry.Directory.Contains(@"\Windows\Installer", ci) ||
            entry.Directory.Contains(@"\Windows\System32", ci) || entry.Directory.Contains(@"\Windows\SysWOW64", ci) ||
            entry.Directory.Contains(@"\$Recycle.Bin", ci) || entry.Directory.Contains(@"\System Volume Information", ci) ||
            entry.Directory.Contains(@"\WindowsApps\", ci) || entry.Directory.Contains(@"\GamePass\", ci)) return null;
        var write = entry.LastWriteTimeUtc.UtcDateTime;
        var access = entry.LastAccessTimeUtc.UtcDateTime;
        int days = (_today - (access > write ? access : write)).Days;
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
            reason = "Similar name only • compare contents";
        }
        else if (days >= 30 && (name.EndsWith(".log.gz", ci) || name.EndsWith(".log.zip", ci) ||
                 name.Contains(".log.", ci) && int.TryParse(ext.TrimStart('.'), out _)))
        {
            category = "Archived logs";
            reason = "Older diagnostic archive";
        }
        else if (download && days >= 30 && ext.ToString().ToLowerInvariant() switch
            {
                ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".msp" or ".cab" or ".apk" => true,
                _ => false
            })
        {
            category = "Old installers";
            reason = "Downloaded package • check installation";
        }
        else if (download && days >= 60 && ext.ToString().ToLowerInvariant() is ".zip" or ".rar" or ".7z" or ".gz" or ".tar" or ".xz" or ".bz2" or ".tgz")
        {
            category = "Downloaded archives";
            reason = "Verify extracted contents first";
        }
        else if (download && days >= 30 && ext.ToString().ToLowerInvariant() is ".iso" or ".img" or ".dmg")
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
            reason = $"No recorded activity for {days:N0} days • check before removing";
        }
        else return null;
        return new(entry.ToFullPath(), category, reason, entry.Length, write, entry.CreationTimeUtc.UtcDateTime);
    }

    internal List<CleanupItem> Snapshot(string path)
    {
        var prefix = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        var results = new List<CleanupItem>();
        foreach (var (folder, batch) in _folders)
            if (folder == path || folder.StartsWith(prefix, StringComparison.Ordinal)) results.AddRange(batch);
        results.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return results;
    }
}
