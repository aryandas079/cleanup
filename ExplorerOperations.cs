using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CleanApp;

internal static class FileExplorerService
{
    internal static List<ExplorerDriveInfo> GetDrives()
    {
        var drives = new List<ExplorerDriveInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network))
                    continue;
                string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Local Disk" : drive.VolumeLabel;
                string letter = drive.Name.TrimEnd('\\');
                long total = drive.TotalSize;
                long free = drive.AvailableFreeSpace;
                drives.Add(new(drive.Name, $"{label} ({letter})", drive.DriveFormat, Math.Max(0, total - free), total, free));
            }
            catch { }
        }
        return drives;
    }

    internal static (List<ExplorerEntry> Entries, int HiddenSkipped) ReadDirectory(
        string directory, bool showHidden, CancellationToken token)
    {
        var list = new List<ExplorerEntry>();
        int hiddenSkipped = 0;
        var store = ExplorerStateStore.Shared;

        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            BufferSize = 16384
        };

        var enumerator = new FileSystemEnumerable<ExplorerEntry?>(
            directory,
            (ref FileSystemEntry e) =>
            {
                token.ThrowIfCancellationRequested();
                bool hidden = (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                if (hidden && !showHidden)
                {
                    Interlocked.Increment(ref hiddenSkipped);
                    return null;
                }

                string name = e.FileName.ToString();
                string fullPath = e.ToFullPath();
                bool isDir = e.IsDirectory;
                string ext = isDir ? "" : Path.GetExtension(name);
                var meta = store.GetMeta(fullPath);
                return new ExplorerEntry
                {
                    Path = fullPath,
                    Name = name,
                    IsFolder = isDir,
                    Bytes = isDir ? 0 : e.Length,
                    ModifiedUtc = e.LastWriteTimeUtc.UtcDateTime,
                    CreatedUtc = e.CreationTimeUtc.UtcDateTime,
                    TypeLabel = isDir ? "File folder" : DescribeExtension(ext),
                    SmartCategory = ClassifySmartCategory(isDir, ext),
                    Glyph = GlyphFor(isDir, ext),
                    IconColorHex = IconColorFor(isDir, ext),
                    IconPath = AtomIconCatalog.Resolve(isDir, name, fullPath),
                    IsHidden = hidden,
                    CustomColorHex = meta?.ColorHex,
                    Tags = meta?.Tags.ToList() ?? new List<string>()
                };
            },
            options);

        foreach (var entry in enumerator)
        {
            token.ThrowIfCancellationRequested();
            if (entry != null) list.Add(entry);
        }

        return (list, hiddenSkipped);
    }

    internal static List<ExplorerEntry> Sort(
        IEnumerable<ExplorerEntry> entries,
        string filter,
        string? tagFilter,
        ExplorerSortField field,
        bool descending)
    {
        IEnumerable<ExplorerEntry> filtered = entries;
        if (!string.IsNullOrWhiteSpace(filter))
            filtered = filtered.Where(e =>
                e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                e.Tags.Any(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase)));
        if (!string.IsNullOrWhiteSpace(tagFilter))
            filtered = filtered.Where(e => e.Tags.Contains(tagFilter, StringComparer.OrdinalIgnoreCase));

        IOrderedEnumerable<ExplorerEntry> ordered = filtered.OrderByDescending(e => e.IsFolder);
        ordered = (field, descending) switch
        {
            (ExplorerSortField.Modified, false) => ordered.ThenBy(e => e.ModifiedUtc),
            (ExplorerSortField.Modified, true) => ordered.ThenByDescending(e => e.ModifiedUtc),
            (ExplorerSortField.Type, false) => ordered.ThenBy(e => e.TypeLabel, StringComparer.OrdinalIgnoreCase),
            (ExplorerSortField.Type, true) => ordered.ThenByDescending(e => e.TypeLabel, StringComparer.OrdinalIgnoreCase),
            (ExplorerSortField.Size, false) => ordered.ThenBy(e => e.Bytes),
            (ExplorerSortField.Size, true) => ordered.ThenByDescending(e => e.Bytes),
            (_, true) => ordered.ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase),
            _ => ordered.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };
        return field == ExplorerSortField.Name ? ordered.ToList() : ordered.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static List<ExplorerGroup> GroupEntries(List<ExplorerEntry> sorted, ExplorerGroupMode mode)
    {
        string KeyFor(ExplorerEntry e) => mode switch
        {
            ExplorerGroupMode.Category => e.SmartCategory,
            ExplorerGroupMode.Color => ExplorerColorPalette.NameForHex(e.CustomColorHex),
            ExplorerGroupMode.Tag => e.Tags.Count > 0 ? e.Tags[0] : "Untagged",
            ExplorerGroupMode.Size => e.IsFolder ? "Folders"
                : e.Bytes >= 100L * 1024 * 1024 ? "Large (100 MB+)"
                : e.Bytes >= 1024L * 1024 ? "Medium (1–100 MB)"
                : e.Bytes > 0 ? "Small (< 1 MB)"
                : "Empty (0 B)",
            ExplorerGroupMode.Modified => e.ModifiedUtc.Date == DateTime.UtcNow.Date ? "Today"
                : e.ModifiedUtc.Date >= DateTime.UtcNow.Date.AddDays(-7) ? "This week"
                : e.ModifiedUtc.Date >= DateTime.UtcNow.Date.AddDays(-30) ? "This month"
                : "Earlier",
            _ => "All"
        };

        return sorted
            .GroupBy(KeyFor)
            .OrderBy(g => g.Key == "Folders" ? "" : g.Key == "Untagged" || g.Key == "No color" ? "zzz" : g.Key)
            .Select(g => new ExplorerGroup(g.Key, g))
            .ToList();
    }

    internal static string ClassifySmartCategory(bool isFolder, string ext)
    {
        if (isFolder) return "Folders";
        return ext.ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" or ".heic" or ".raw" or ".psd" or ".tiff" => "Images",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" or ".m4v" or ".flv" => "Videos",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma" => "Audio",
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".rtf" or ".csv" or ".odt" => "Documents",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".bz2" or ".iso" => "Archives",
            ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".cab" => "Installers",
            ".cs" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".json" or ".xml" or ".xaml" or ".html" or ".css" or ".cpp" or ".h" or ".java" or ".go" or ".rs" or ".sql" or ".yaml" or ".yml" => "Code",
            _ => "Other"
        };
    }

    private static string DescribeExtension(string ext)
    {
        if (string.IsNullOrEmpty(ext)) return "File";
        return ext.ToLowerInvariant() switch
        {
            ".txt" or ".md" or ".log" => "Text Document",
            ".pdf" => "PDF Document",
            ".doc" or ".docx" => "Word Document",
            ".xls" or ".xlsx" or ".csv" => "Spreadsheet",
            ".ppt" or ".pptx" => "Presentation",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" => $"{ext[1..].ToUpperInvariant()} Image",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" => $"{ext[1..].ToUpperInvariant()} Video",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" => $"{ext[1..].ToUpperInvariant()} Audio",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => $"{ext[1..].ToUpperInvariant()} Archive",
            ".exe" => "Application",
            ".msi" => "Installer Package",
            ".dll" or ".sys" => "System Library",
            ".cs" or ".py" or ".js" or ".ts" or ".json" or ".xml" or ".xaml" or ".html" or ".css" => $"{ext[1..].ToUpperInvariant()} Source",
            ".lnk" => "Shortcut",
            _ => $"{ext[1..].ToUpperInvariant()} File"
        };
    }

    internal static string GlyphFor(bool isFolder, string ext)
    {
        if (isFolder) return "\uE8B7";
        return ext.ToLowerInvariant() switch
        {
            ".pdf" => "\uEA90",
            ".ppt" or ".pptx" or ".ppsx" or ".odp" or ".key" => "\uE8F1",
            ".xls" or ".xlsx" or ".xlsm" or ".csv" or ".tsv" or ".ods" => "\uE9F9",
            ".doc" or ".docx" or ".rtf" or ".odt" or ".txt" or ".md" or ".log" => "\uE8A5",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" or ".heic" or ".tiff" or ".tif" or ".psd" or ".raw" => "\uE91B",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" or ".m4v" or ".flv" => "\uE8B2",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma" => "\uE8D6",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".bz2" or ".tgz" => "\uF012",
            ".iso" or ".img" or ".vhd" or ".vhdx" => "\uE958",
            ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".bat" or ".cmd" or ".ps1" => "\uE756",
            ".html" or ".htm" or ".css" or ".scss" => "\uE774",
            ".json" or ".yaml" or ".yml" or ".toml" or ".ini" or ".cfg" or ".conf" or ".env" => "\uE713",
            ".cs" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".xml" or ".xaml" or ".cpp" or ".c" or ".h" or ".java" or ".go" or ".rs" or ".sql" => "\uE943",
            ".lnk" or ".url" => "\uE71B",
            ".dll" or ".sys" or ".drv" => "\uE950",
            _ => "\uE7C3"
        };
    }

    internal static string? IconColorFor(bool isFolder, string ext)
    {
        if (isFolder) return null;
        return ext.ToLowerInvariant() switch
        {
            ".pdf" => "#D9383A",
            ".doc" or ".docx" or ".rtf" or ".odt" => "#2B579A",
            ".ppt" or ".pptx" or ".ppsx" or ".odp" or ".key" => "#D24726",
            ".xls" or ".xlsx" or ".xlsm" or ".csv" or ".tsv" or ".ods" => "#217346",
            ".txt" or ".md" or ".log" => "#64748B",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" or ".heic" or ".tiff" or ".tif" or ".psd" or ".raw" => "#0EA5E9",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" or ".m4v" or ".flv" => "#8B5CF6",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma" => "#EC4899",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".bz2" or ".tgz" => "#D97706",
            ".iso" or ".img" or ".vhd" or ".vhdx" => "#6366F1",
            ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".bat" or ".cmd" or ".ps1" => "#0F766E",
            ".html" or ".htm" or ".css" or ".scss" => "#0284C7",
            ".json" or ".yaml" or ".yml" or ".toml" or ".ini" or ".cfg" or ".conf" or ".env" => "#78716C",
            ".cs" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".xml" or ".xaml" or ".cpp" or ".c" or ".h" or ".java" or ".go" or ".rs" or ".sql" => "#4F46E5",
            ".lnk" or ".url" or ".dll" or ".sys" or ".drv" => "#64748B",
            _ => null
        };
    }
}

internal interface IUndoableExplorerOp
{
    string Description { get; }
    void Undo();
    void Redo();
}

internal sealed class RenamePairsOp : IUndoableExplorerOp
{
    private readonly List<(string OldPath, string NewPath)> _pairs;
    public string Description { get; }

    public RenamePairsOp(List<(string OldPath, string NewPath)> pairs, string description)
    {
        _pairs = pairs;
        Description = description;
    }

    public void Undo()
    {
        for (int i = _pairs.Count - 1; i >= 0; i--)
        {
            var (oldPath, newPath) = _pairs[i];
            if (Directory.Exists(newPath)) Directory.Move(newPath, oldPath);
            else if (File.Exists(newPath)) File.Move(newPath, oldPath);
            ExplorerStateStore.Shared.MoveMeta(newPath, oldPath);
        }
    }

    public void Redo()
    {
        foreach (var (oldPath, newPath) in _pairs)
        {
            if (Directory.Exists(oldPath)) Directory.Move(oldPath, newPath);
            else if (File.Exists(oldPath)) File.Move(oldPath, newPath);
            ExplorerStateStore.Shared.MoveMeta(oldPath, newPath);
        }
    }
}

internal sealed class MovePairsOp : IUndoableExplorerOp
{
    private readonly List<(string SourcePath, string DestPath)> _pairs;
    private readonly List<string> _createdDirs;
    public string Description { get; }

    public MovePairsOp(List<(string SourcePath, string DestPath)> pairs, List<string> createdDirs, string description)
    {
        _pairs = pairs;
        _createdDirs = createdDirs;
        Description = description;
    }

    public void Undo()
    {
        for (int i = _pairs.Count - 1; i >= 0; i--)
        {
            var (src, dst) = _pairs[i];
            var parent = Path.GetDirectoryName(src);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            FileTransferHelper.MoveRaw(dst, src);
            ExplorerStateStore.Shared.MoveMeta(dst, src);
        }
        foreach (var dir in _createdDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, false);
            }
            catch { }
        }
    }

    public void Redo()
    {
        foreach (var dir in _createdDirs)
            Directory.CreateDirectory(dir);
        foreach (var (src, dst) in _pairs)
        {
            var parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            FileTransferHelper.MoveRaw(src, dst);
            ExplorerStateStore.Shared.MoveMeta(src, dst);
        }
    }
}

internal sealed class CopyPairsOp : IUndoableExplorerOp
{
    private readonly List<(string SourcePath, string DestPath)> _pairs;
    public string Description { get; }

    public CopyPairsOp(List<(string SourcePath, string DestPath)> pairs, string description)
    {
        _pairs = pairs;
        Description = description;
    }

    public void Undo()
    {
        for (int i = _pairs.Count - 1; i >= 0; i--)
        {
            var (src, dst) = _pairs[i];
            if (!File.Exists(dst) || !File.Exists(src) || ExplorerLibrary.Digest(src) != ExplorerLibrary.Digest(dst))
                throw new IOException("Undo stopped because a copy changed.");
            if (!FileTransferHelper.SendToRecycleBin(new[] { dst }))
                throw new IOException("Windows could not recycle the copy.");
        }
    }

    public void Redo()
    {
        foreach (var (src, dst) in _pairs)
            FileTransferHelper.CopyRaw(src, dst);
    }
}

internal sealed class CreateFolderOp : IUndoableExplorerOp
{
    private readonly string _path;
    public string Description => $"Create folder {Path.GetFileName(_path)}";

    public CreateFolderOp(string path) => _path = path;

    public void Undo()
    {
        if (Directory.Exists(_path) && !Directory.EnumerateFileSystemEntries(_path).Any())
            Directory.Delete(_path, false);
    }

    public void Redo() => Directory.CreateDirectory(_path);
}

internal sealed class ExplorerUndoManager
{
    private readonly Stack<IUndoableExplorerOp> _undo = new();
    private readonly Stack<IUndoableExplorerOp> _redo = new();
    private readonly object _gate = new();

    internal static ExplorerUndoManager Shared { get; } = new();
    internal event Action? Changed;

    internal bool CanUndo { get { lock (_gate) return _undo.Count > 0; } }
    internal bool CanRedo { get { lock (_gate) return _redo.Count > 0; } }
    internal string UndoLabel { get { lock (_gate) return _undo.Count > 0 ? $"Undo: {_undo.Peek().Description}" : "Undo"; } }
    internal string RedoLabel { get { lock (_gate) return _redo.Count > 0 ? $"Redo: {_redo.Peek().Description}" : "Redo"; } }

    internal void Record(IUndoableExplorerOp op)
    {
        lock (_gate)
        {
            _undo.Push(op);
            _redo.Clear();
        }
        Changed?.Invoke();
    }

    internal (bool Ok, string Message) Undo()
    {
        IUndoableExplorerOp op;
        lock (_gate)
        {
            if (_undo.Count == 0) return (false, "Nothing to undo.");
            op = _undo.Pop();
        }
        try
        {
            op.Undo();
            lock (_gate) _redo.Push(op);
            Changed?.Invoke();
            return (true, $"Undid: {op.Description}");
        }
        catch (Exception ex)
        {
            Changed?.Invoke();
            return (false, $"Undo failed: {ex.Message}");
        }
    }

    internal (bool Ok, string Message) Redo()
    {
        IUndoableExplorerOp op;
        lock (_gate)
        {
            if (_redo.Count == 0) return (false, "Nothing to redo.");
            op = _redo.Pop();
        }
        try
        {
            op.Redo();
            lock (_gate) _undo.Push(op);
            Changed?.Invoke();
            return (true, $"Redid: {op.Description}");
        }
        catch (Exception ex)
        {
            Changed?.Invoke();
            return (false, $"Redo failed: {ex.Message}");
        }
    }
}

public enum ExplorerJobStatus { Pending, Running, Paused, Completed, Canceled, Failed }

public sealed class ExplorerJob
{
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private readonly CancellationTokenSource _cts = new();

    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; }
    public string Detail { get; set; } = "";
    public int Done { get; set; }
    public int Total { get; }
    public ExplorerJobStatus Status { get; set; } = ExplorerJobStatus.Pending;
    public bool IsPaused => Status == ExplorerJobStatus.Paused;
    public CancellationToken Token => _cts.Token;

    private long _sampleStart = Environment.TickCount64, _bytes;
    private readonly Queue<double> _rates = new();
    public string Speed { get; private set; } = "";
    internal void Sample(long bytes)
    {
        _bytes += bytes;
        long now = Environment.TickCount64;
        if (now - _sampleStart < 500) return;
        double rate = _bytes * 1000.0 / (now - _sampleStart) / 1048576;
        _rates.Enqueue(rate);
        if (_rates.Count > 22) _rates.Dequeue();
        double peak = Math.Max(0.01, _rates.Max());
        Speed = new string(_rates.Select(r => "▁▂▃▄▅▆▇█"[(int)Math.Clamp(7 * r / peak, 0, 7)]).ToArray()) + $"   {rate:N1} MB/s";
        _bytes = 0;
        _sampleStart = now;
        ExplorerOperationQueue.Shared.NotifyProgress();
    }

    internal ExplorerJob(string title, int total)
    {
        Title = title;
        Total = Math.Max(1, total);
    }

    internal void WaitIfPaused()
    {
        _pauseGate.Wait(_cts.Token);
        _cts.Token.ThrowIfCancellationRequested();
    }

    public void TogglePause()
    {
        if (Status == ExplorerJobStatus.Running)
        {
            _pauseGate.Reset();
            Status = ExplorerJobStatus.Paused;
        }
        else if (Status == ExplorerJobStatus.Paused)
        {
            Status = ExplorerJobStatus.Running;
            _pauseGate.Set();
        }
    }

    public void Cancel()
    {
        _cts.Cancel();
        _pauseGate.Set();
        if (Status is ExplorerJobStatus.Pending or ExplorerJobStatus.Running or ExplorerJobStatus.Paused)
            Status = ExplorerJobStatus.Canceled;
    }
}

internal sealed class ExplorerOperationQueue
{
    private readonly object _gate = new();
    private readonly List<ExplorerJob> _jobs = new();
    private readonly ConcurrentQueue<(ExplorerJob Job, Func<ExplorerJob, Task> Work)> _pending = new();
    private bool _running;

    internal static ExplorerOperationQueue Shared { get; } = new();
    internal event Action? Changed;

    internal List<ExplorerJob> Snapshot()
    {
        lock (_gate) return _jobs.ToList();
    }

    internal int ActiveCount
    {
        get
        {
            lock (_gate)
                return _jobs.Count(j => j.Status is ExplorerJobStatus.Pending or ExplorerJobStatus.Running or ExplorerJobStatus.Paused);
        }
    }

    internal ExplorerJob Enqueue(string title, int total, Func<ExplorerJob, Task> work)
    {
        var job = new ExplorerJob(title, total);
        lock (_gate) _jobs.Insert(0, job);
        _pending.Enqueue((job, work));
        Changed?.Invoke();
        EnsureWorker();
        return job;
    }

    internal void NotifyProgress() => Changed?.Invoke();

    internal void ClearCompleted()
    {
        lock (_gate)
            _jobs.RemoveAll(j => j.Status is ExplorerJobStatus.Completed or ExplorerJobStatus.Canceled or ExplorerJobStatus.Failed);
        Changed?.Invoke();
    }

    private void EnsureWorker()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                while (_pending.TryDequeue(out var item))
                {
                    var (job, work) = item;
                    if (job.Token.IsCancellationRequested)
                    {
                        job.Status = ExplorerJobStatus.Canceled;
                        Changed?.Invoke();
                        continue;
                    }
                    job.Status = ExplorerJobStatus.Running;
                    Changed?.Invoke();
                    try
                    {
                        await work(job);
                        if (job.Status is ExplorerJobStatus.Running or ExplorerJobStatus.Paused)
                            job.Status = job.Token.IsCancellationRequested ? ExplorerJobStatus.Canceled : ExplorerJobStatus.Completed;
                    }
                    catch (OperationCanceledException)
                    {
                        job.Status = ExplorerJobStatus.Canceled;
                    }
                    catch (Exception ex)
                    {
                        job.Status = ExplorerJobStatus.Failed;
                        job.Detail = ex.Message;
                    }
                    Changed?.Invoke();
                }
            }
            finally
            {
                lock (_gate) _running = false;
                if (!_pending.IsEmpty) EnsureWorker();
            }
        });
    }
}

internal enum ConflictResolution { Replace, Skip, KeepBoth }

internal enum RenameCaseMode { Keep, Lower, Upper, Title }

internal sealed record BulkRenameRule(
    string Find,
    string Replace,
    bool UseRegex,
    string Prefix,
    string Suffix,
    bool UseNumbering,
    int StartNumber,
    int Step,
    int Padding,
    RenameCaseMode CaseMode);

internal sealed record BulkRenamePreview(
    ExplorerEntry Entry,
    string OldName,
    string NewName,
    string OldPath,
    string NewPath,
    bool HasConflict);

internal sealed record SmartOrganizeMove(string SourcePath, string TargetFolder, string Category);

internal static class FileTransferHelper
{
    internal static string UniquePath(string desiredPath)
    {
        if (!File.Exists(desiredPath) && !Directory.Exists(desiredPath)) return desiredPath;
        string dir = Path.GetDirectoryName(desiredPath) ?? "";
        bool isDir = Directory.Exists(desiredPath);
        string stem = isDir ? Path.GetFileName(desiredPath) : Path.GetFileNameWithoutExtension(desiredPath);
        string ext = isDir ? "" : Path.GetExtension(desiredPath);
        for (int n = 2; n < 10000; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    internal static void CopyRaw(string source, string dest) => ExplorerTransfer.Run(source, dest, false);
    internal static void MoveRaw(string source, string dest) => ExplorerTransfer.Run(source, dest, true);

    internal static string? ResolveDestinationPath(string source, string targetFolder, ConflictResolution? resolution)
    {
        string baseName = Path.GetFileName(source.TrimEnd('\\'));
        string dest = Path.Combine(targetFolder, baseName);
        if (string.Equals(Path.GetFullPath(source).TrimEnd('\\'), Path.GetFullPath(dest).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return resolution == ConflictResolution.KeepBoth ? UniquePath(dest) : null;

        if (!File.Exists(dest) && !Directory.Exists(dest))
            return dest;

        return resolution switch
        {
            ConflictResolution.Replace => dest,
            ConflictResolution.KeepBoth => UniquePath(dest),
            _ => null
        };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT FileOp);

    internal static bool SendToRecycleBin(IEnumerable<string> paths)
    {
        var valid = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
        if (valid.Length == 0) return true;
        string doubleNull = string.Join('\0', valid) + "\0\0";
        var op = new SHFILEOPSTRUCT
        {
            wFunc = 3, // FO_DELETE
            pFrom = doubleNull,
            fFlags = 0x0040 | 0x0010 | 0x0004 // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    internal static List<BulkRenamePreview> PreviewBulkRename(IReadOnlyList<ExplorerEntry> entries, BulkRenameRule rule)
    {
        var results = new List<BulkRenamePreview>(entries.Count);
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            string dir = Path.GetDirectoryName(entry.Path) ?? "";
            string stem = entry.IsFolder ? entry.Name : Path.GetFileNameWithoutExtension(entry.Name);
            string ext = entry.IsFolder ? "" : Path.GetExtension(entry.Name);

            string updatedStem = stem;
            if (!string.IsNullOrEmpty(rule.Find))
            {
                if (rule.UseRegex)
                {
                    try { updatedStem = Regex.Replace(updatedStem, rule.Find, rule.Replace ?? "", RegexOptions.None, TimeSpan.FromMilliseconds(150)); }
                    catch { }
                }
                else
                {
                    updatedStem = updatedStem.Replace(rule.Find, rule.Replace ?? "", StringComparison.OrdinalIgnoreCase);
                }
            }

            updatedStem = (rule.Prefix ?? "") + updatedStem + (rule.Suffix ?? "");
            if (rule.UseNumbering)
            {
                int num = rule.StartNumber + i * Math.Max(1, rule.Step);
                string token = num.ToString().PadLeft(Math.Clamp(rule.Padding, 1, 8), '0');
                updatedStem = updatedStem.Contains("{n}", StringComparison.Ordinal)
                    ? updatedStem.Replace("{n}", token, StringComparison.Ordinal)
                    : $"{updatedStem}_{token}";
            }

            updatedStem = rule.CaseMode switch
            {
                RenameCaseMode.Lower => updatedStem.ToLowerInvariant(),
                RenameCaseMode.Upper => updatedStem.ToUpperInvariant(),
                RenameCaseMode.Title => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(updatedStem.ToLower()),
                _ => updatedStem
            };

            string newName = updatedStem + ext;
            string newPath = Path.Combine(dir, newName);
            bool same = newName.Equals(entry.Name, StringComparison.Ordinal);
            bool existsOnDisk = !same && !newPath.Equals(entry.Path, StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(newPath) || Directory.Exists(newPath));
            bool duplicateTarget = !seenTargets.Add(newPath);
            bool invalid = string.IsNullOrWhiteSpace(updatedStem) || newName.EndsWith('.') || newName.EndsWith(' ') || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;

            results.Add(new BulkRenamePreview(entry, entry.Name, newName, entry.Path, newPath, existsOnDisk || duplicateTarget || invalid));
        }

        return results;
    }

    internal static List<SmartOrganizeMove> PlanSmartOrganize(string folder, IEnumerable<ExplorerEntry> entries)
    {
        var moves = new List<SmartOrganizeMove>();
        foreach (var entry in entries)
        {
            if (entry.IsFolder) continue;
            string category = entry.SmartCategory;
            string targetDir = Path.Combine(folder, category);
            moves.Add(new SmartOrganizeMove(entry.Path, targetDir, category));
        }
        return moves;
    }

    internal static void CompressToZip(IEnumerable<ExplorerEntry> entries, string zipPath)
    {
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            if (entry.IsFolder)
            {
                string rootPrefix = entry.Name + "/";
                foreach (var file in ExplorerLibrary.Walk(entry.Path).OfType<FileInfo>().Select(f => f.FullName))
                {
                    string rel = Path.GetRelativePath(entry.Path, file).Replace('\\', '/');
                    archive.CreateEntryFromFile(file, rootPrefix + rel, CompressionLevel.Optimal);
                }
            }
            else if (File.Exists(entry.Path))
            {
                archive.CreateEntryFromFile(entry.Path, entry.Name, CompressionLevel.Optimal);
            }
        }
    }

    internal static void ExtractZip(string zipPath, string targetFolder)
    {
        Directory.CreateDirectory(targetFolder);
        ZipFile.ExtractToDirectory(zipPath, targetFolder, overwriteFiles: false);
    }
}
