using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CrispHaze;

// Snapshots of folder sizes taken after each full drive scan, plus cheap free-space
// samples, so the app can say what grew between two scans and where free space went.
internal sealed class ScanSnapshot
{
    public string Root { get; set; } = "";
    public DateTime TakenUtc { get; set; }
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    public long ScannedBytes { get; set; }
    public Dictionary<string, long> Folders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record SpaceSample(string Root, DateTime Utc, long Free, long Total);

internal sealed record FolderChange(string Path, long Before, long After)
{
    public long Delta => After - Before;
    public bool IsNew => Before == 0;
    public bool IsGone => After == 0;
}

internal sealed record ScanDiff(ScanSnapshot Before, ScanSnapshot After, List<FolderChange> Grew, List<FolderChange> Shrank)
{
    public long UsedDelta => (After.TotalBytes - After.FreeBytes) - (Before.TotalBytes - Before.FreeBytes);
    public long ScannedDelta => After.ScannedBytes - Before.ScannedBytes;
    // Growth the scan could not see: restore points, page file, protected folders.
    public long HiddenDelta => UsedDelta - ScannedDelta;
}

internal static class ScanHistory
{
    private const int MaxDepth = 4;
    private const long KeepAbove = 8L * 1024 * 1024;
    private const long ReportAbove = 64L * 1024 * 1024;
    private const int KeepSnapshots = 8;
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    internal static string Directory_ => Path.Combine(AppSettingsStore.DataDirectory, "History");
    private static string SamplesPath => Path.Combine(Directory_, "free-space.json");

    private static string DriveFolder(string root) =>
        Path.Combine(Directory_, root.TrimEnd('\\', ':').Replace(":", "") is { Length: > 0 } name ? name : "root");

    private static int Depth(string path, string root)
    {
        int depth = 0;
        for (int i = root.Length; i < path.Length; i++)
            if (path[i] == '\\') depth++;
        return path.Length > root.Length ? depth + 1 : 0;
    }

    // Called off the UI thread with the scan's folder totals (caller holds their lock).
    internal static ScanSnapshot Capture(string root, IReadOnlyDictionary<string, (long Bytes, int Skipped)> totals)
    {
        var snapshot = new ScanSnapshot { Root = root, TakenUtc = DateTime.UtcNow };
        foreach (var (path, value) in totals)
        {
            if (value.Bytes < KeepAbove || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (Depth(path, root) <= MaxDepth) snapshot.Folders[path] = value.Bytes;
        }
        snapshot.ScannedBytes = totals.TryGetValue(root, out var top) ? top.Bytes : 0;
        try
        {
            var drive = new DriveInfo(root);
            snapshot.TotalBytes = drive.TotalSize;
            snapshot.FreeBytes = drive.AvailableFreeSpace;
        }
        catch (Exception e) when (StorageReader.Unavailable(e) || e is ArgumentException) { }
        return snapshot;
    }

    internal static void Save(ScanSnapshot snapshot)
    {
        lock (Gate)
        {
            try
            {
                var folder = DriveFolder(snapshot.Root);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, snapshot.TakenUtc.ToString("yyyyMMddHHmmss") + ".json"),
                    JsonSerializer.Serialize(snapshot, Json));
                foreach (var old in Directory.GetFiles(folder, "*.json").OrderByDescending(f => f).Skip(KeepSnapshots))
                    File.Delete(old);
            }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
        }
        RecordFreeSpace(snapshot.Root, snapshot.FreeBytes, snapshot.TotalBytes);
    }

    internal static List<(DateTime TakenUtc, string File)> List(string root)
    {
        try
        {
            var folder = DriveFolder(root);
            if (!Directory.Exists(folder)) return [];
            return Directory.GetFiles(folder, "*.json")
                .Select(f => (Stamp: Path.GetFileNameWithoutExtension(f), File: f))
                .Where(f => f.Stamp.Length == 14)
                .Select(f => (DateTime.SpecifyKind(DateTime.ParseExact(f.Stamp, "yyyyMMddHHmmss", null), DateTimeKind.Utc), f.File))
                .OrderByDescending(f => f.Item1).ToList();
        }
        catch (Exception e) when (StorageReader.Unavailable(e) || e is FormatException) { return []; }
    }

    internal static ScanSnapshot? Load(string file)
    {
        try { return JsonSerializer.Deserialize<ScanSnapshot>(File.ReadAllText(file), Json); }
        catch (Exception e) when (StorageReader.Unavailable(e) || e is JsonException) { return null; }
    }

    // The two most recent snapshots of a drive, newest first.
    internal static (ScanSnapshot? Latest, ScanSnapshot? Previous) LatestPair(string root)
    {
        var files = List(root);
        var latest = files.Count > 0 ? Load(files[0].File) : null;
        var previous = files.Count > 1 ? Load(files[1].File) : null;
        return (latest, previous);
    }

    internal static ScanDiff Compare(ScanSnapshot before, ScanSnapshot after)
    {
        var changes = new List<FolderChange>();
        foreach (var path in before.Folders.Keys.Union(after.Folders.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (path.Equals(after.Root, StringComparison.OrdinalIgnoreCase)) continue;
            long was = before.Folders.GetValueOrDefault(path);
            long now = after.Folders.GetValueOrDefault(path);
            if (Math.Abs(now - was) >= ReportAbove) changes.Add(new(path, was, now));
        }

        // Keep the deepest folder that explains a change. A parent whose growth is mostly
        // one child's growth only repeats it.
        List<FolderChange> Explain(IEnumerable<FolderChange> side)
        {
            var list = side.OrderBy(c => c.Path.Length).ToList();
            var kept = new List<FolderChange>();
            foreach (var change in list)
            {
                var prefix = change.Path.TrimEnd('\\') + "\\";
                bool explained = list.Any(child => child != change &&
                    child.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(child.Delta) >= Math.Abs(change.Delta) * 0.7);
                if (!explained) kept.Add(change);
            }
            return kept.OrderByDescending(c => Math.Abs(c.Delta)).ToList();
        }

        return new(before, after,
            Explain(changes.Where(c => c.Delta > 0)).Take(10).ToList(),
            Explain(changes.Where(c => c.Delta < 0)).Take(6).ToList());
    }

    internal static List<SpaceSample> Samples()
    {
        lock (Gate)
        {
            try
            {
                return File.Exists(SamplesPath)
                    ? JsonSerializer.Deserialize<List<SpaceSample>>(File.ReadAllText(SamplesPath), Json) ?? []
                    : [];
            }
            catch (Exception e) when (StorageReader.Unavailable(e) || e is JsonException) { return []; }
        }
    }

    // Free space is cheap to read, so the app samples every fixed drive at launch.
    internal static void SampleAllDrives()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    RecordFreeSpace(drive.Name, drive.AvailableFreeSpace, drive.TotalSize);
            }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
        }
    }

    private static void RecordFreeSpace(string root, long free, long total)
    {
        if (total <= 0) return;
        lock (Gate)
        {
            var samples = Samples();
            var now = DateTime.UtcNow;
            var last = samples.LastOrDefault(s => s.Root.Equals(root, StringComparison.OrdinalIgnoreCase));
            // One sample per drive per half hour is plenty unless the drive changed a lot.
            if (last != null && now - last.Utc < TimeSpan.FromMinutes(30) && Math.Abs(last.Free - free) < 512L * 1024 * 1024)
                return;
            samples.Add(new(root, now, free, total));
            samples = samples.Where(s => now - s.Utc < TimeSpan.FromDays(120)).TakeLast(600).ToList();
            try
            {
                Directory.CreateDirectory(Directory_);
                File.WriteAllText(SamplesPath, JsonSerializer.Serialize(samples, Json));
            }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
        }
    }

    // The biggest fall in free space over the recent samples of a drive, newest first.
    internal static (SpaceSample From, SpaceSample To)? LargestRecentDrop(string root, TimeSpan window)
    {
        var mine = Samples().Where(s => s.Root.Equals(root, StringComparison.OrdinalIgnoreCase) &&
            DateTime.UtcNow - s.Utc <= window).ToList();
        if (mine.Count < 2) return null;
        var latest = mine[^1];
        var highest = mine.MaxBy(s => s.Free)!;
        return highest.Free - latest.Free > 0 ? (highest, latest) : null;
    }
}
