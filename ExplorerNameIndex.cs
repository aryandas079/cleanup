using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CrispHaze;

/// <summary>What the index can decide without touching the disk. Every hit is still checked on disk afterwards.</summary>
internal sealed class IndexQuery
{
    public string Term = "";
    public Regex? Pattern;
    public HashSet<string>? Extensions;
    public Func<string, bool, bool>? Kind; // (file name, is folder)
    public long? MinBytes, MaxBytes;
    public DateTime? ModifiedAfterUtc, ModifiedBeforeUtc;
    public bool FilesOnly;
}

// One filename index per volume, held in compact blocks so millions of names can be scanned in milliseconds.
// The index is saved to disk and loaded in about a second next time, then refreshed in the background.
internal sealed class ExplorerNameIndex : IDisposable
{
    private const int BlockSize = 8192;
    private const uint CacheMagic = 0x32584943; // "CIX2"

    private sealed class Block
    {
        public required char[] Names;      // all names, each followed by '/', so one search covers the block
        public required int[] Ends;        // exclusive end of each name
        public required int[] Folder;      // index into Folders
        public required long[] Size;       // -1 when unknown
        public required uint[] Modified;   // seconds since 1970, 0 when unknown
        public required bool[] IsFolder;
        public required string[] Folders;
    }

    private sealed class Builder(Action<Block> publish)
    {
        private readonly List<char> _names = new(BlockSize * 24);
        private readonly List<int> _ends = new(BlockSize), _folder = new(BlockSize);
        private readonly List<long> _size = new(BlockSize);
        private readonly List<uint> _modified = new(BlockSize);
        private readonly List<bool> _isFolder = new(BlockSize);
        private readonly List<string> _folders = [];

        public void Add(string folder, ReadOnlySpan<char> name, long size, uint modified, bool isFolder)
        {
            if (_folders.Count == 0 || !ReferenceEquals(_folders[^1], folder)) _folders.Add(folder);
            foreach (var c in name) _names.Add(c);
            _ends.Add(_names.Count);
            _names.Add('/');
            _folder.Add(_folders.Count - 1);
            _size.Add(size);
            _modified.Add(modified);
            _isFolder.Add(isFolder);
            if (_ends.Count == BlockSize) Flush();
        }

        public void Flush()
        {
            if (_ends.Count == 0) return;
            publish(new Block
            {
                Names = [.. _names], Ends = [.. _ends], Folder = [.. _folder], Size = [.. _size],
                Modified = [.. _modified], IsFolder = [.. _isFolder], Folders = [.. _folders]
            });
            _names.Clear(); _ends.Clear(); _folder.Clear(); _size.Clear(); _modified.Clear(); _isFolder.Clear(); _folders.Clear();
        }
    }

    private static readonly ConcurrentDictionary<string, Lazy<ExplorerNameIndex>> Volumes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Scanners = new(3);
    private static readonly string CacheDirectory = Path.Combine(AppEnvironment.DataDirectory, "FileIndex");

    private readonly List<Block> _building = [];
    private volatile Block[]? _snapshot; // a complete view of the volume
    private readonly ConcurrentDictionary<string, byte> _added = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _root;
    private FileSystemWatcher? _watch;
    private volatile bool _expired;
    private volatile bool _done;
    private long _count;

    internal bool Cached { get; private set; }
    internal bool Ready => _done || _snapshot != null;
    internal bool Native { get; private set; }
    internal long Count => Interlocked.Read(ref _count);
    internal static bool Refreshing => Volumes.Values.Any(v => v.IsValueCreated && !v.Value.Ready);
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
        foreach (var pattern in new[] { "names-v1-?.gz", "index-v2-?.bin" })
            foreach (string file in Directory.EnumerateFiles(CacheDirectory, pattern))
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

    private async Task Build()
    {
        var token = _stop.Token;
        try
        {
            var drive = new DriveInfo(_root);
            bool fixedDrive = _root.Length == 3 && drive.DriveType == DriveType.Fixed;
            string? cache = fixedDrive ? Path.Combine(CacheDirectory, $"index-v2-{_root[0]}.bin") : null;
            // Loading the saved index does not wait for other volumes to finish scanning.
            if (cache != null && ReadCache(cache, token)) Cached = true;

            await Scanners.WaitAsync(token);
            try
            {
                Watch();
                void Show(Block block)
                {
                    lock (_building) _building.Add(block);
                    Interlocked.Add(ref _count, block.Ends.Length);
                }

                // With administrator rights NTFS can list every name in seconds, before the folder walk.
                if (_snapshot == null && AppEnvironment.IsElevated && fixedDrive && drive.DriveFormat == "NTFS" && TryNtfs(Show, token))
                {
                    Native = true;
                    lock (_building) _snapshot = [.. _building];
                }

                var fresh = new ConcurrentQueue<Block>();
                bool visible = _snapshot == null;
                Walk(block => { fresh.Enqueue(block); if (visible) Show(block); }, fixedDrive, token);
                token.ThrowIfCancellationRequested();
                var blocks = fresh.ToArray();
                _snapshot = blocks;
                Interlocked.Exchange(ref _count, blocks.Sum(b => (long)b.Ends.Length));
                lock (_building) _building.Clear();
                _done = true;
                if (cache != null && !_expired) WriteCache(cache, blocks, token);
                // The previous index and the walk's scratch data are large objects. Ask for a background
                // collection: a blocking one would freeze the window for about a second.
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
            }
            finally { Scanners.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _expired = true; AppLog.Error(ex, "File index " + _root); }
        finally { _done = true; if (token.IsCancellationRequested) _watch?.Dispose(); }
    }

    private void Watch()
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

    // Workers share one stack of folders, so none sits idle while another walks a deep tree.
    private void Walk(Action<Block> publish, bool fixedDrive, CancellationToken token)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, BufferSize = 65536 };
        var pending = new ConcurrentStack<string>();
        pending.Push(_root);
        int outstanding = 1;
        int workers = fixedDrive ? Math.Clamp(Environment.ProcessorCount, 4, 16) : 2;

        void Work()
        {
            var builder = new Builder(publish);
            var idle = new SpinWait();
            while (Volatile.Read(ref outstanding) > 0 && !token.IsCancellationRequested)
            {
                if (!pending.TryPop(out var folder)) { idle.SpinOnce(); continue; }
                idle.Reset();
                try
                {
                    var children = new FileSystemEnumerable<bool>(folder, (ref FileSystemEntry e) =>
                    {
                        bool isFolder = e.IsDirectory;
                        long seconds = e.LastWriteTimeUtc.ToUnixTimeSeconds();
                        builder.Add(folder, e.FileName, isFolder ? 0 : e.Length, (uint)Math.Clamp(seconds, 0, uint.MaxValue), isFolder);
                        if (isFolder && (e.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            Interlocked.Increment(ref outstanding);
                            pending.Push(e.ToFullPath());
                        }
                        return true;
                    }, options);
                    foreach (var _ in children)
                        if (token.IsCancellationRequested) break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
                finally { Interlocked.Decrement(ref outstanding); }
            }
            builder.Flush();
        }

        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Factory.StartNew(Work, TaskCreationOptions.LongRunning)).ToArray();
        Task.WaitAll(tasks);
    }

    // ---- Saved index: independently compressed blocks, decompressed on all cores ----

    // The saved index holds names, folders, sizes and dates, never file contents. Every hit is
    // checked against the live filesystem in ExplorerSearch before it is shown.
    private bool ReadCache(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var chunks = new List<byte[]>();
            using (var input = new BinaryReader(File.OpenRead(path)))
            {
                if (input.ReadUInt32() != CacheMagic) return false;
                for (int length = input.ReadInt32(); length != 0; length = input.ReadInt32())
                {
                    token.ThrowIfCancellationRequested();
                    if (length < 0 || length > 64 * 1024 * 1024 || chunks.Count > 20000) return false;
                    var data = input.ReadBytes(length);
                    if (data.Length != length) return false;
                    chunks.Add(data);
                }
            }
            // Leave cores free for the window while the saved index loads.
            var blocks = chunks.AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Max(2, Environment.ProcessorCount / 3))
                .WithCancellation(token).Select(Unpack).ToArray();
            _snapshot = blocks;
            Interlocked.Exchange(ref _count, blocks.Sum(b => (long)b.Ends.Length));
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or AggregateException or ArgumentException)
        {
            return false; // A damaged index is simply rebuilt.
        }
    }

    private Block Unpack(byte[] compressed)
    {
        using var input = new BinaryReader(new BufferedStream(new DeflateStream(new MemoryStream(compressed), CompressionMode.Decompress), 65536), Encoding.UTF8);
        int count = input.ReadInt32(), folderCount = input.ReadInt32();
        if (count is < 0 or > BlockSize || folderCount < 0 || folderCount > count) throw new InvalidDataException();
        var folders = new string[folderCount];
        for (int i = 0; i < folderCount; i++)
        {
            folders[i] = input.ReadString();
            if (!folders[i].StartsWith(_root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        }
        T[] ReadArray<T>(int length) where T : unmanaged
        {
            var values = new T[length];
            input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
            return values;
        }
        var ends = ReadArray<int>(count);
        var folder = ReadArray<int>(count);
        var size = ReadArray<long>(count);
        var modified = ReadArray<uint>(count);
        var isFolder = ReadArray<bool>(count);
        int chars = input.ReadInt32();
        if (chars < 0 || chars > BlockSize * 300) throw new InvalidDataException();
        var names = ReadArray<char>(chars);
        int previous = -1;
        for (int i = 0; i < count; i++)
        {
            if (ends[i] <= previous || ends[i] >= chars || (uint)folder[i] >= (uint)folderCount) throw new InvalidDataException();
            previous = ends[i];
        }
        return new Block { Names = names, Ends = ends, Folder = folder, Size = size, Modified = modified, IsFolder = isFolder, Folders = folders };
    }

    private static byte[] Pack(Block block)
    {
        var buffer = new MemoryStream();
        using (var output = new BinaryWriter(new DeflateStream(buffer, CompressionLevel.Fastest, leaveOpen: true), Encoding.UTF8))
        {
            output.Write(block.Ends.Length);
            output.Write(block.Folders.Length);
            foreach (var folder in block.Folders) output.Write(folder);
            output.Write(MemoryMarshal.AsBytes(block.Ends.AsSpan()));
            output.Write(MemoryMarshal.AsBytes(block.Folder.AsSpan()));
            output.Write(MemoryMarshal.AsBytes(block.Size.AsSpan()));
            output.Write(MemoryMarshal.AsBytes(block.Modified.AsSpan()));
            output.Write(MemoryMarshal.AsBytes(block.IsFolder.AsSpan()));
            output.Write(block.Names.Length);
            output.Write(MemoryMarshal.AsBytes(block.Names.AsSpan()));
        }
        return buffer.ToArray();
    }

    private static void WriteCache(string path, Block[] blocks, CancellationToken token)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            // Left behind if the app was closed while saving.
            foreach (var stale in Directory.EnumerateFiles(CacheDirectory, Path.GetFileName(path) + ".*.tmp")) File.Delete(stale);
            using (var output = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write)))
            {
                output.Write(CacheMagic);
                foreach (var chunk in blocks.AsParallel().AsOrdered().WithCancellation(token).Select(Pack))
                {
                    output.Write(chunk.Length);
                    output.Write(chunk);
                }
                output.Write(0);
            }
            File.Move(temp, path, true);
            File.Delete(Path.Combine(CacheDirectory, $"names-v1-{Path.GetFileNameWithoutExtension(path)[^1]}.gz"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // ---- NTFS record enumeration (administrator only) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumData { public long Start, Low, High; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string file, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref EnumData input, int size,
        [Out] byte[] output, int capacity, out int returned, IntPtr overlapped);

    // FSCTL_ENUM_USN_DATA enumerates existing NTFS records without opening every
    // directory. Never create or modify a journal. Fall back on unsupported volumes.
    private bool TryNtfs(Action<Block> publish, CancellationToken token)
    {
        using var volume = CreateFileW(@"\\.\" + _root[..2], 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (volume.IsInvalid) return false;
        var request = new EnumData { High = long.MaxValue };
        var buffer = new byte[1024 * 1024];
        var dirs = new Dictionary<long, (string Name, long Parent)>();
        var names = new List<(string Name, long Parent, bool IsFolder)>();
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
                string name = Encoding.Unicode.GetString(buffer, pos + offset, size);
                long parent = BitConverter.ToInt64(buffer, pos + 16);
                long id = BitConverter.ToInt64(buffer, pos + 8);
                bool isFolder = (BitConverter.ToUInt32(buffer, pos + 52) & 16) != 0;
                if (isFolder) dirs[id] = (name, parent);
                if (id != parent && name.Length > 0) names.Add((name, parent, isFolder));
                pos += bytes;
            }
        }

        var resolved = new Dictionary<long, string?>();
        string? Resolve(long id)
        {
            if (resolved.TryGetValue(id, out var known)) return known;
            var parts = new Stack<string>();
            for (long at = id; (at & 0x0000FFFFFFFFFFFFL) != 5;)
            {
                if (parts.Count >= 512 || !dirs.TryGetValue(at, out var item)) return resolved[id] = null;
                parts.Push(item.Name);
                at = item.Parent;
            }
            return resolved[id] = _root + string.Join('\\', parts);
        }

        var builder = new Builder(publish);
        foreach (var (name, parent, isFolder) in names)
        {
            token.ThrowIfCancellationRequested();
            if (Resolve(parent) is { } folder) builder.Add(folder, name, -1, 0, isFolder);
        }
        builder.Flush();
        return true;
    }

    // ---- Searching ----

    internal Task Find(string term, Func<string, bool> accept, CancellationToken token) =>
        Find(new IndexQuery { Term = term }, accept, token);

    internal async Task Find(IndexQuery query, Func<string, bool> accept, CancellationToken token)
    {
        if (_snapshot is { } complete)
        {
            foreach (var block in complete)
                if (!Scan(block, query, accept, token)) return;
        }
        else
        {
            // First scan of this volume: follow the blocks as they arrive.
            int index = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Block? block = null;
                bool done = _done;
                lock (_building)
                    if (index < _building.Count) block = _building[index++];
                if (block != null)
                {
                    if (!Scan(block, query, accept, token)) return;
                }
                else if (_snapshot is { } finished)
                {
                    // The walk completed and the building list was cleared; accept() ignores repeats.
                    foreach (var rest in finished)
                        if (!Scan(rest, query, accept, token)) return;
                    break;
                }
                else if (done) break;
                else await Task.Delay(40, token);
            }
        }

        foreach (var pair in _added)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(pair.Key);
            if (!name.Contains(query.Term, StringComparison.OrdinalIgnoreCase)) continue;
            if (query.Pattern != null && !query.Pattern.IsMatch(name)) continue;
            if (!accept(pair.Key)) return;
        }
    }

    private static bool Scan(Block block, IndexQuery query, Func<string, bool> accept, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (query.Term.Length == 0)
        {
            for (int i = 0; i < block.Ends.Length; i++)
                if (!Consider(block, i, query, accept)) return false;
            return true;
        }

        var names = block.Names.AsSpan();
        int position = 0;
        while (position < names.Length)
        {
            int match = names[position..].IndexOf(query.Term, StringComparison.OrdinalIgnoreCase);
            if (match < 0) break;
            int index = Array.BinarySearch(block.Ends, position + match);
            if (index < 0) index = ~index;
            if (index >= block.Ends.Length) break;
            if (!Consider(block, index, query, accept)) return false;
            position = block.Ends[index] + 1;
        }
        return true;
    }

    private static bool Consider(Block block, int i, IndexQuery query, Func<string, bool> accept)
    {
        bool isFolder = block.IsFolder[i];
        if (query.FilesOnly && isFolder) return true;
        long size = block.Size[i];
        if (size >= 0 && (size < query.MinBytes || size > query.MaxBytes)) return true;
        if (block.Modified[i] is var seconds and > 0 && (query.ModifiedAfterUtc != null || query.ModifiedBeforeUtc != null))
        {
            var modified = DateTime.UnixEpoch.AddSeconds(seconds);
            // One second of slack: the index keeps whole seconds.
            if (modified < query.ModifiedAfterUtc?.AddSeconds(-1) || modified > query.ModifiedBeforeUtc?.AddSeconds(1)) return true;
        }

        int start = i == 0 ? 0 : block.Ends[i - 1] + 1;
        var name = block.Names.AsSpan(start, block.Ends[i] - start);
        if (query.Extensions is { } wanted && !wanted.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetExtension(name))) return true;
        if (query.Pattern != null)
        {
            try { if (!query.Pattern.IsMatch(name)) return true; }
            catch (RegexMatchTimeoutException) { return true; }
        }
        var text = new string(name);
        if (query.Kind != null && !query.Kind(text, isFolder)) return true;
        if (text.AsSpan().ContainsAny('\\', ':') || text is "." or "..") return true;
        return accept(Path.Combine(block.Folders[block.Folder[i]], text));
    }
}
