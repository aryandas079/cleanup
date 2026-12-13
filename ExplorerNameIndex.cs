using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CleanApp;

// One in-process filename index per volume. Names are kept separately from parent
// directories so an ordinary query can scan names without building millions of paths.
internal sealed class ExplorerNameIndex : IDisposable
{
    private static readonly ConcurrentDictionary<string, Lazy<ExplorerNameIndex>> Volumes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Scanners = new(3);
    private readonly record struct Entry(string Name, long Parent);
    private readonly record struct Block(Entry[] Entries, Func<long,string?> DirectoryOf);
    private readonly List<Block> _blocks = new();
    private readonly ConcurrentDictionary<string, byte> _added = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _root;
    private FileSystemWatcher? _watch;
    private volatile bool _expired;
    private volatile bool _done;
    private long _count;
    private volatile string[]? _cached;
    private static readonly string CacheDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanApp", "FileIndex");
    internal bool Cached => _cached != null;
    internal static bool Refreshing => Volumes.Values.Any(v => v.IsValueCreated && !v.Value.Ready);
    internal long Count => Interlocked.Read(ref _count);
    internal bool Ready => _done;
    internal bool Native { get; private set; }
    internal static long Total => Volumes.Values.Where(v => v.IsValueCreated).Sum(v => v.Value.Count);

    internal Task Completion { get; }
    private ExplorerNameIndex(string root)
    {
        _root = root;
        Completion = Task.Run(Build);
    }

    internal static ExplorerNameIndex For(string root)
    {
        var lazy = Volumes.GetOrAdd(root, key => new Lazy<ExplorerNameIndex>(() => new(key)));
        if (!lazy.Value._expired) return lazy.Value;
        var next = new Lazy<ExplorerNameIndex>(() => new(root));
        if (Volumes.TryUpdate(root, next, lazy)) lazy.Value.Dispose();
        return Volumes.GetOrAdd(root, next).Value;
    }

    internal static void ClearCache()
    {
        Reset();
        if (!Directory.Exists(CacheDirectory)) return;
        foreach (string file in Directory.EnumerateFiles(CacheDirectory, "names-v1-?.gz"))
            File.Delete(file);
    }

    internal static void Reset()
    {
        foreach (var key in Volumes.Keys)
            if (Volumes.TryRemove(key, out var item) && item.IsValueCreated) item.Value.Dispose();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _watch?.Dispose();
        _done = true;
    }

    private void Publish(Entry[] batch, Func<long,string?> directory)
    {
        if (batch.Length == 0) return;
        lock (_blocks) _blocks.Add(new(batch, directory));
        Interlocked.Add(ref _count, batch.Length);
    }

    private async Task Build()
    {
        var token = _stop.Token;
        try
        {
            await Scanners.WaitAsync(token);
            try
            {
                try
                {
                    _watch = new FileSystemWatcher(_root)
                    {
                        IncludeSubdirectories = true, InternalBufferSize = 65536,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    };
                    _watch.Created += (_, e) => Record(e.FullPath);
                    _watch.Renamed += (sender, e) => { _added.TryRemove(e.OldFullPath, out _); Record(e.FullPath); };
                    _watch.Deleted += (sender, e) => _added.TryRemove(e.FullPath, out _);
                    _watch.Error += (_, _) => _expired = true;
                    _watch.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                Native = TryNtfs(token);
                if (!Native)
                {
                    string? cache = _root.Length == 3 && new DriveInfo(_root).DriveType == DriveType.Fixed
                        ? Path.Combine(CacheDirectory, $"names-v1-{_root[0]}.gz") : null;
                    if (cache != null) ReadCache(cache, token);
                    Walk(token);
                    _cached = null;
                    _done = true;
                    if (cache != null && !_expired) WriteCache(cache, token);
                }
            }
            finally { Scanners.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { _expired = true; }
        finally { _done = true; if (token.IsCancellationRequested) _watch?.Dispose(); }
    }

    private void Record(string path)
    {
        if (_added.Count >= 25000) { _expired = true; return; }
        _added[path] = 0;
        // A directory moved in may contain an entire subtree with no child events.
        if (Directory.Exists(path))
            _ = Task.Run(() =>
            {
                try
                {
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
                    foreach (var child in Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions
                        { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    {
                        if (_stop.IsCancellationRequested || _expired) return;
                        if (_added.Count >= 25000) { _expired = true; return; }
                        _added[child] = 0;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
    }

    // The cache contains names and parent paths only. Check each candidate against
    // the live filesystem in ExplorerSearch before returning a row to the user.
    private void ReadCache(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var input = new BinaryReader(gzip);
            var chunks = new List<string>();
            int size = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int chars = input.ReadInt32();
                if (chars == 0) break;
                if (chars < 0 || chars > 8000000 || (size += chars) > 180000000) return;
                var data = input.ReadChars(chars);
                if (data.Length != chars) return;
                chunks.Add(new string(data));
            }
            _cached = chunks.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
    }

    private void WriteCache(string path, CancellationToken token)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var output = new BinaryWriter(gzip))
            {
                var buffer = new StringBuilder();
                foreach (var block in _blocks)
                {
                    token.ThrowIfCancellationRequested();
                    long parent = -1;
                    buffer.Clear();
                    foreach (var entry in block.Entries)
                    {
                        if (entry.Parent != parent)
                        {
                            parent = entry.Parent;
                            buffer.Append(':').Append(block.DirectoryOf(parent)).Append('\n');
                        }
                        buffer.Append(entry.Name).Append('\n');
                    }
                    output.Write(buffer.Length);
                    output.Write(buffer.ToString().AsSpan());
                }
                output.Write(0);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private bool SearchCache(string[] chunks, string term, Func<string,bool> accept, CancellationToken token)
    {
        foreach (string data in chunks)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                token.ThrowIfCancellationRequested();
                int match = data.IndexOf(term, pos, StringComparison.OrdinalIgnoreCase);
                if (match < 0) break;
                int start = data.LastIndexOf('\n', match) + 1;
                int end = data.IndexOf('\n', match);
                if (end < 0) break;
                pos = end + 1;
                if (data[start] == ':' || start == 0) continue;
                int dirStart = data.LastIndexOf("\n:", start - 1, StringComparison.Ordinal) + 1;
                int dirEnd = data.IndexOf('\n', dirStart);
                if (dirEnd <= dirStart + 1 || data[dirStart] != ':') continue;
                string folder = data[(dirStart + 1)..dirEnd];
                string name = data[start..end];
                if (!folder.StartsWith(_root, StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..") continue;
                if (!accept(Path.Combine(folder, name))) return false;
            }
        }
        return true;
    }

    // Process several directories concurrently, then discard the previous level.
    private void Walk(CancellationToken token)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, BufferSize = 16384 };
        var parallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = _root.Length == 3 &&
            new DriveInfo(_root).DriveType == DriveType.Fixed ? Math.Clamp(Environment.ProcessorCount / 2, 2, 6) : 2 };
        string[] pending = [_root];
        while (pending.Length > 0)
        {
            var next = new ConcurrentQueue<string>();
            Parallel.ForEach(Partitioner.Create(0, pending.Length, 128), parallel, range =>
            {
                var parents = new List<string>();
                var names = new List<Entry>();
                void Flush()
                {
                    var folders = parents.ToArray();
                    Publish(names.ToArray(), index => folders[(int)index]);
                    names.Clear();
                    parents.Clear();
                }
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    token.ThrowIfCancellationRequested();
                    string folder = pending[i];
                    try
                    {
                        var children = new FileSystemEnumerable<(string Name, bool Traverse)>(folder,
                            (ref FileSystemEntry e) => (e.FileName.ToString(), e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0), options);
                        int id = parents.Count;
                        parents.Add(folder);
                        foreach (var (name, traverse) in children)
                        {
                            token.ThrowIfCancellationRequested();
                            names.Add(new(name, id));
                            if (traverse) next.Enqueue(Path.Combine(folder, name));
                            if (names.Count == 8192)
                            {
                                Flush();
                                parents.Add(folder);
                                id = 0;
                            }
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                Flush();
            });
            pending = next.ToArray();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumData { public long Start, Low, High; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string file, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref EnumData input, int size,
        [Out] byte[] output, int capacity, out int returned, IntPtr overlapped);

    // FSCTL_ENUM_USN_DATA enumerates existing NTFS records without opening every
    // directory. Never create or modify a journal. Fall back on unsupported volumes.
    private bool TryNtfs(CancellationToken token)
    {
        if (_root.Length != 3 || !OperatingSystem.IsWindows()) return false;
        var drive = new DriveInfo(_root);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") return false;
        using var volume = CreateFileW(@"\\.\" + _root[..2], 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (volume.IsInvalid) return false;
        var request = new EnumData { High = long.MaxValue };
        var buffer = new byte[1024 * 1024];
        var dirs = new Dictionary<long,Entry>();
        var names = new List<Entry>(8192);
        var blocks = new List<Entry[]>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!DeviceIoControl(volume, 0x000900b3, ref request, 24, buffer, buffer.Length, out int length, IntPtr.Zero))
            {
                if (Marshal.GetLastWin32Error() != 38 || dirs.Count == 0) return false;
                break;
            }
            if (length < 8 || BitConverter.ToInt64(buffer) == request.Start) return false;
            request.Start = BitConverter.ToInt64(buffer);
            for (int pos = 8; pos < length;)
            {
                if (length - pos < 60 || BitConverter.ToUInt16(buffer, pos + 4) != 2) return false;
                int bytes = BitConverter.ToInt32(buffer, pos);
                int offset = BitConverter.ToUInt16(buffer, pos + 58);
                int size = BitConverter.ToUInt16(buffer, pos + 56);
                if (bytes < 60 || bytes > length - pos || offset + size > bytes) return false;
                var item = new Entry(Encoding.Unicode.GetString(buffer, pos + offset, size), BitConverter.ToInt64(buffer, pos + 16));
                long id = BitConverter.ToInt64(buffer, pos + 8);
                if ((BitConverter.ToUInt32(buffer, pos + 52) & 16) != 0) dirs[id] = item;
                if (id != item.Parent && item.Name.Length > 0) names.Add(item);
                if (names.Count == 8192) { blocks.Add(names.ToArray()); names.Clear(); }
                pos += bytes;
            }
        }
        string? Resolve(long id)
        {
            var parts = new Stack<string>();
            while ((id & 0x0000FFFFFFFFFFFFL) != 5)
            {
                if (parts.Count >= 512 || !dirs.TryGetValue(id, out var item)) return null;
                parts.Push(item.Name);
                id = item.Parent;
            }
            return _root + string.Join('\\', parts);
        }
        blocks.Add(names.ToArray());
        foreach (var block in blocks) Publish(block, Resolve);
        return true;
    }

    internal async Task Find(string term, Func<string,bool> accept, CancellationToken token)
    {
        bool cached = false;
        int index = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!cached && _cached is { } snapshot && term.Length > 0)
            {
                cached = true;
                if (!SearchCache(snapshot, term, accept, token)) return;
            }
            Block block;
            lock (_blocks)
            {
                if (index < _blocks.Count) block = _blocks[index++];
                else if (_done) break;
                else block = default;
            }
            if (block.Entries == null) { await Task.Delay(65, token); continue; }
            foreach (var item in block.Entries)
            {
                if (!item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                token.ThrowIfCancellationRequested();
                if (block.DirectoryOf(item.Parent) is { } parent && !accept(Path.Combine(parent, item.Name))) return;
            }
        }
        foreach (var pair in _added)
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetFileName(pair.Key).Contains(term, StringComparison.OrdinalIgnoreCase) && !accept(pair.Key)) return;
        }
    }
}
