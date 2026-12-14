using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace CrispHaze;

internal sealed record RecoveryEntry(string Batch, string Label, string Original, string Stored, long Bytes, DateTime DeletedUtc);

internal sealed record RecoveryBatch(string Id, string Label, DateTime DeletedUtc, List<RecoveryEntry> Entries)
{
    public long Bytes => Entries.Sum(e => e.Bytes);
    public DateTime ExpiresUtc => DeletedUtc.AddDays(Quarantine.RetentionDays);
}

// Cleanup moves files here instead of unlinking them. Each drive keeps its own folder so a
// move is a rename on the same volume: instant, and no extra space is used. Batches are
// deleted for good after RetentionDays, or earlier from the Recovery center.
internal static class Quarantine
{
    internal const int RetentionDays = 7;
    private const string Manifest = "manifest.jsonl";
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new();
    private static readonly Dictionary<string, string> Labels = new();
    private static int _counter;

    private static string SystemRoot => Path.GetPathRoot(AppEnvironment.SystemRecoveryDirectory) ?? @"C:\";

    internal static string FolderFor(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? throw new IOException("Unknown drive.");
        // The system drive uses a folder in the app data (or the profile, when packaged). Other drives get a hidden folder
        // at their root. Both contain a "Recovery" segment, which the cleanup scanner never lists.
        return root.Equals(SystemRoot, StringComparison.OrdinalIgnoreCase)
            ? AppEnvironment.SystemRecoveryDirectory
            : Path.Combine(root, ".crisphaze", "Recovery");
    }

    private static IEnumerable<string> Folders()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            string? folder = null;
            try
            {
                if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady)
                    folder = FolderFor(drive.Name);
            }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
            if (folder == null) continue;
            if (Directory.Exists(folder)) yield return folder;
            // Files cleaned by an earlier version stay restorable from its hidden folder.
            var legacy = Path.Combine(drive.Name, ".cleanup", "Recovery");
            if (Directory.Exists(legacy)) yield return legacy;
        }
    }

    internal static string NewBatch(string label)
    {
        var id = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        lock (Gate) Labels[id] = label;
        return id;
    }

    // Reserve a target path for a file in the same drive's recovery folder.
    internal static string Reserve(string original, string batch)
    {
        var folder = Path.Combine(FolderFor(original), batch);
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            var top = Path.GetDirectoryName(Path.GetDirectoryName(folder)!)!;
            if (Path.GetFileName(top) == ".crisphaze")
            {
                try { File.SetAttributes(top, File.GetAttributes(top) | FileAttributes.Hidden); }
                catch (Exception e) when (StorageReader.Unavailable(e)) { }
            }
        }
        return Path.Combine(folder, Interlocked.Increment(ref _counter).ToString("x") + "-" + Path.GetFileName(original));
    }

    internal static void Record(string batch, string original, string stored, long bytes)
    {
        string label;
        lock (Gate) label = Labels.GetValueOrDefault(batch, "Cleanup");
        var entry = new RecoveryEntry(batch, label, original, stored, bytes, DateTime.UtcNow);
        var manifest = Path.Combine(FolderFor(original), Manifest);
        lock (Gate) File.AppendAllText(manifest, JsonSerializer.Serialize(entry, Json) + "\n");
    }

    private static List<RecoveryEntry> Read(string folder)
    {
        var list = new List<RecoveryEntry>();
        var manifest = Path.Combine(folder, Manifest);
        if (!File.Exists(manifest)) return list;
        foreach (var line in File.ReadAllLines(manifest))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<RecoveryEntry>(line, Json) is not { } e) continue;
                // The data folder was renamed with the app: follow the file to its new place.
                if (e.Stored.StartsWith(AppEnvironment.LegacyDataDirectory + "\\", StringComparison.OrdinalIgnoreCase) && !File.Exists(e.Stored))
                    e = e with { Stored = AppEnvironment.DataDirectory + e.Stored[AppEnvironment.LegacyDataDirectory.Length..] };
                list.Add(e);
            }
            catch (JsonException) { }
        }
        return list;
    }

    internal static List<RecoveryBatch> Batches()
    {
        var all = new List<RecoveryEntry>();
        lock (Gate)
        {
            foreach (var folder in Folders())
            {
                try { all.AddRange(Read(folder)); }
                catch (Exception e) when (StorageReader.Unavailable(e)) { }
            }
        }
        return all.GroupBy(e => e.Batch)
            .Select(g => new RecoveryBatch(g.Key, g.First().Label, g.Min(e => e.DeletedUtc), g.ToList()))
            .OrderByDescending(b => b.DeletedUtc).ToList();
    }

    internal static (int Count, long Bytes) Summary()
    {
        var batches = Batches();
        return (batches.Sum(b => b.Entries.Count), batches.Sum(b => b.Bytes));
    }

    // Removes the given entries from their manifests. Caller holds Gate.
    private static void Forget(IEnumerable<RecoveryEntry> entries)
    {
        // A stored file is <recovery folder>\<batch>\<file>, which also covers folders of earlier versions.
        foreach (var group in entries.GroupBy(e => Path.GetDirectoryName(Path.GetDirectoryName(e.Stored)!)!, StringComparer.OrdinalIgnoreCase))
        {
            var drop = group.Select(e => e.Stored).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var keep = Read(group.Key).Where(e => !drop.Contains(e.Stored)).ToList();
            var manifest = Path.Combine(group.Key, Manifest);
            File.WriteAllLines(manifest, keep.Select(e => JsonSerializer.Serialize(e, Json)));
            foreach (var batch in group.Select(e => e.Batch).Distinct())
            {
                var folder = Path.Combine(group.Key, batch);
                try
                {
                    if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder);
                }
                catch (Exception e) when (StorageReader.Unavailable(e)) { }
            }
        }
    }

    // Puts files back where they were. A file that now exists at the original path is
    // restored next to it with "(restored)" in its name, so nothing is overwritten.
    internal static (int Restored, int Failed) Restore(IReadOnlyList<RecoveryEntry> entries)
    {
        int restored = 0, failed = 0;
        var done = new List<RecoveryEntry>();
        lock (Gate)
        {
            foreach (var entry in entries)
            {
                try
                {
                    if (!File.Exists(entry.Stored)) { done.Add(entry); failed++; continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.Original)!);
                    var target = entry.Original;
                    for (int n = 1; File.Exists(target) || Directory.Exists(target); n++)
                        target = Path.Combine(Path.GetDirectoryName(entry.Original)!,
                            $"{Path.GetFileNameWithoutExtension(entry.Original)} (restored{(n > 1 ? " " + n : "")}){Path.GetExtension(entry.Original)}");
                    File.Move(entry.Stored, target);
                    done.Add(entry);
                    restored++;
                }
                catch (Exception e) when (StorageReader.Unavailable(e)) { failed++; }
            }
            try { Forget(done); }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
        }
        return (restored, failed);
    }

    internal static (int Deleted, long Bytes) Purge(IReadOnlyList<RecoveryEntry> entries)
    {
        int deleted = 0;
        long bytes = 0;
        var done = new List<RecoveryEntry>();
        lock (Gate)
        {
            foreach (var entry in entries)
            {
                try
                {
                    if (File.Exists(entry.Stored))
                    {
                        File.SetAttributes(entry.Stored, FileAttributes.Normal);
                        File.Delete(entry.Stored);
                        deleted++;
                        bytes += entry.Bytes;
                    }
                    done.Add(entry);
                }
                catch (Exception e) when (StorageReader.Unavailable(e)) { }
            }
            try { Forget(done); }
            catch (Exception e) when (StorageReader.Unavailable(e)) { }
        }
        return (deleted, bytes);
    }

    // Runs at launch, off the UI thread.
    internal static void PurgeExpired()
    {
        var expired = Batches().Where(b => DateTime.UtcNow >= b.ExpiresUtc).SelectMany(b => b.Entries).ToList();
        if (expired.Count > 0) Purge(expired);
    }
}
