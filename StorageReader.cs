using System.IO.Enumeration;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CrispHaze;

internal record LargeItem(string Path, bool Folder, long Bytes, DateTime Last);
internal record ScanResult(List<LargeItem> Items, long Files, int Skipped);

internal record StorageEntry(string Path, long Bytes, bool Folder, DateTime WrittenUtc = default, DateTime CreatedUtc = default);
internal record StorageListing(List<StorageEntry> Items, long Bytes, int Skipped);

internal static class StorageReader
{
    internal static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException
        or System.Security.SecurityException;

    internal static List<string> Drives() => DriveInfo.GetDrives()
        .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady)
        .Select(d => d.Name).ToList();

    private sealed class Folder(string path, Folder? parent)
    {
        public readonly string Path = path;
        public readonly Folder? Parent = parent;
        public long Bytes;
        public int Skipped;
        public DateTime Last;
        public List<Folder>? Children;
        public Folder? Branch;
        public CleanupIndex.Group? Group;
        public long Measured;
    }

    private readonly record struct Entry(string? Path, bool Directory, long Size, DateTime Last, bool Skip);

    internal static StorageListing Read(string path, Dictionary<string, (long Bytes, int Skipped)> totals,
        CancellationToken token, IProgress<string>? progress = null, IProgress<StorageListing>? preview = null,
        CleanupIndex? cleanup = null)
    {
        var items = new List<StorageEntry>();
        var summary = Walk(path, token, progress, totals, items, null, preview, cleanup);
        items.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return new(items, summary.Bytes, summary.Skipped);
    }

    internal static ScanResult Search(string path, CancellationToken token, IProgress<string> progress)
    {
        var large = new List<LargeItem>();
        var result = Walk(path, token, progress, null, null, large, null, null);
        return new(large, result.Files, result.Skipped);
    }

    // Read metadata directly from directory buffers. Only materialize paths we will use.
    private static (long Bytes, int Skipped, long Files) Walk(string path, CancellationToken token,
        IProgress<string>? progress, Dictionary<string, (long Bytes, int Skipped)>? totals,
        List<StorageEntry>? items, List<LargeItem>? large, IProgress<StorageListing>? preview, CleanupIndex? cleanup)
    {
        const long minimum = 100L * 1024 * 1024;
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 16384 };
        var parallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 12) };
        var root = new Folder(path, null);
        if (cleanup != null) root.Group = CleanupIndex.AncestorGroup(path);
        List<Folder> branches = [];
        long nextPreview = Environment.TickCount64 + 350;
        long files = 0;
        long nextUpdate = Environment.TickCount64 + 250;
        var excluded = FileAttributes.ReparsePoint | (large != null ? FileAttributes.Offline : 0);

        Entry Metadata(ref FileSystemEntry entry, bool list)
        {
            if ((entry.Attributes & excluded) != 0) return new(null, false, 0, default, true);
            if (entry.IsDirectory) return new(entry.ToFullPath(), true, 0, default, false);
            long size = entry.Length;
            DateTime last = default;
            if (large != null)
            {
                var access = entry.LastAccessTimeUtc;
                var write = entry.LastWriteTimeUtc;
                last = (access > write ? access : write).UtcDateTime;
            }
            return new(list || (large != null && size >= minimum) ? entry.ToFullPath() : null, false, size, last, false);
        }

        void Scan(Folder current)
        {
            token.ThrowIfCancellationRequested();
            bool list = current == root && items != null;
            int count = 0;

            List<CleanupItem>? candidates = null;
            try
            {
                if (current == root && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("This folder is a link. Refresh its parent folder.");
                var entries = new FileSystemEnumerable<Entry>(current.Path,
                    (ref FileSystemEntry e) =>
                    {
                        var data = Metadata(ref e, list);
                        if (list && !data.Directory && !data.Skip)
                            items!.Add(new(data.Path!, data.Size, false, e.LastWriteTimeUtc.UtcDateTime, e.CreationTimeUtc.UtcDateTime));
                        if (cleanup != null && !data.Directory && !data.Skip && !e.Attributes.HasFlag(FileAttributes.Offline))
                        {

                            if (cleanup.Inspect(ref e, current.Group) is { } candidate)
                                (candidates ??= []).Add(candidate);
                        }
                        return data;
                    }, options);
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Skip) { current.Skipped++; continue; }
                    if (entry.Directory)
                    {
                        if (totals != null && totals.TryGetValue(entry.Path!, out var cached))
                        {
                            current.Bytes += cached.Bytes;
                            current.Skipped += cached.Skipped;
                            if (list) items!.Add(new(entry.Path!, cached.Bytes, true));
                        }
                        else
                        {
                            var child = new Folder(entry.Path!, current);
                            if (cleanup != null) child.Group = current.Group ?? CleanupIndex.GroupFor(child.Path);
                            child.Branch = current.Branch ?? child;
                            (current.Children ??= []).Add(child);
                        }
                        continue;
                    }
                    count++;
                    current.Bytes += entry.Size;
                    if (large != null)
                    {
                        if (entry.Last > current.Last) current.Last = entry.Last;
                        if (entry.Size >= minimum)
                            lock (large) large.Add(new(entry.Path!, false, entry.Size, entry.Last.ToLocalTime()));
                    }
                }
            }
            catch (Exception e) when ((current != root || large != null) && Unavailable(e)) { current.Skipped++; }
            if (cleanup != null && current.Children is { Count: >= 2 } children)
                CleanupIndex.MarkSupersededChildren(current.Path, children, f => f.Path, (f, g) => f.Group ??= g);
            cleanup?.Store(current.Path, candidates);
            var checkedFiles = Interlocked.Add(ref files, count);
            if (preview != null && current.Branch is { } branch)
                Interlocked.Add(ref branch.Measured, current.Bytes);
            long now = Environment.TickCount64;
            long next = Volatile.Read(ref nextUpdate);
            if (progress != null && now >= next && Interlocked.CompareExchange(ref nextUpdate, now + 250, next) == next)
            {
                progress.Report($"Scanning {path}   ·   {checkedFiles:N0} files checked");
                long due = Volatile.Read(ref nextPreview);
                if (preview != null && items != null && branches.Count > 0 && now >= due &&
                    Interlocked.CompareExchange(ref nextPreview, now + 1500, due) == due)
                {
                    var partial = new List<StorageEntry>(items);
                    foreach (var b in branches)
                        partial.Add(new(b.Path, Interlocked.Read(ref b.Measured), true));
                    partial.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
                    preview.Report(new(partial, partial.Sum(i => i.Bytes), 0));
                }
            }
        }

        // Every worker owns one folder. Merge children only after the entire level finishes.
        List<Folder> folders = [root];
        for (int start = 0; start < folders.Count;)
        {
            int end = folders.Count;
            if (end - start == 1) Scan(folders[start]);
            else Parallel.For(start, end, parallel, i => Scan(folders[i]));
            if (start == 0 && root.Children != null) branches = root.Children;
            for (int i = start; i < end; i++)
            {
                if (folders[i].Children is not { } children) continue;
                folders.AddRange(children);
                folders[i].Children = null;
            }
            start = end;
        }

        for (int i = folders.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders[i];
            if (totals != null) totals[folder.Path] = (folder.Bytes, folder.Skipped);
            if (folder.Parent is not { } parent) continue;
            parent.Bytes += folder.Bytes;
            parent.Skipped += folder.Skipped;
            if (folder.Last > parent.Last) parent.Last = folder.Last;
            if (parent == root) items?.Add(new(folder.Path, folder.Bytes, true));
            if (large != null && folder.Bytes >= minimum && folder.Skipped == 0)
                large.Add(new(folder.Path, true, folder.Bytes, folder.Last.ToLocalTime()));
        }
        return (root.Bytes, root.Skipped, files);
    }
}
