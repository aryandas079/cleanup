using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace CrispHaze;

internal static class ExplorerSearchEngine
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tiff", ".tif", ".ico"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".csv", ".tsv", ".json", ".xml", ".xaml", ".html", ".htm",
        ".css", ".scss", ".js", ".jsx", ".ts", ".tsx", ".cs", ".csproj", ".sln", ".py",
        ".java", ".go", ".rs", ".c", ".cpp", ".h", ".hpp", ".sql", ".yaml", ".yml",
        ".ini", ".cfg", ".conf", ".toml", ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".env",
        ".gitignore", ".editorconfig", ".manifest"
    };

    internal static bool IsImageFile(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path));

    internal static ExplorerSearchQuery ResolveInlineDirectives(ExplorerSearchQuery input)
    {
        var clone = new ExplorerSearchQuery
        {
            Name = input.Name,
            Text = input.Text,
            Scope = input.Scope,
            Category = input.Category,
            SizePreset = input.SizePreset,
            DatePreset = input.DatePreset,
            Extension = input.Extension,
            UseRegex = input.UseRegex,
            SearchContent = input.SearchContent,
            ColorHex = input.ColorHex,
            Tag = input.Tag,
            MinBytes = input.MinBytes,
            MaxBytes = input.MaxBytes,
            ModifiedBeforeUtc = input.ModifiedBeforeUtc,
            ModifiedAfterUtc = input.ModifiedAfterUtc,
            TimestampUtc = DateTime.UtcNow
        };

        if (string.IsNullOrWhiteSpace(clone.Text) || clone.UseRegex) return clone;

        var spoken = Regex.Match(clone.Text.Trim(),
            @"^(?:find|show)(?: me)? (?:my )?(?:(large|huge) )?(photos|pictures|images|videos|documents|music|audio|archives|code|folders|files|pdfs)(?: (?:from |modified )?(today|last week|last month|last year))?(?: (?:named|about|containing) (.+))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (spoken.Success)
        {
            var type = spoken.Groups[2].Value.ToLowerInvariant();
            if (type == "pdfs") clone.Extension = ".pdf";
            clone.Category = type switch
            {
                "pictures" or "photos" => "Images",
                "music" => "Audio",
                "files" or "pdfs" => clone.Category,
                _ => char.ToUpperInvariant(type[0]) + type[1..]
            };
            if (spoken.Groups[1].Success) clone.SizePreset = spoken.Groups[1].Value.Equals("large", StringComparison.OrdinalIgnoreCase) ? "100 MB+" : "1 GB+";
            clone.DatePreset = spoken.Groups[3].Value.ToLowerInvariant() switch
            {
                "today" => "Today", "last week" => "Last 7 days", "last month" => "Last 30 days", "last year" => "Last year", _ => clone.DatePreset
            };
            if (clone.Text.Contains(" containing ", StringComparison.OrdinalIgnoreCase)) clone.SearchContent = true;
            clone.Text = spoken.Groups[4].Value;
            return clone;
        }
        if (!clone.Text.Contains(':') && SmartQuery.Apply(clone)) return clone;
        var remaining = new List<string>();
        foreach (var token in clone.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = token.IndexOf(':');
            if (colon > 0 && colon < token.Length - 1)
            {
                string key = token[..colon].ToLowerInvariant();
                string val = token[(colon + 1)..];
                switch (key)
                {
                    case "tag":
                        clone.Tag = val;
                        continue;
                    case "ext":
                        clone.Extension = val;
                        continue;
                    case "color":
                        foreach (var (name, hex) in ExplorerColorPalette.Presets)
                            if (name.Equals(val, StringComparison.OrdinalIgnoreCase))
                                clone.ColorHex = hex;
                        continue;
                    case "content":
                        clone.SearchContent = true;
                        remaining.Add(val);
                        continue;
                    case "regex":
                        clone.UseRegex = true;
                        remaining.Add(val);
                        continue;
                }
            }
            remaining.Add(token);
        }
        clone.Text = string.Join(' ', remaining);
        return clone;
    }

    internal static async Task<List<ExplorerEntry>> SearchAsync(
        ExplorerSearchQuery rawQuery,
        string currentLocation,
        Action<List<ExplorerEntry>>? onBatch,
        CancellationToken token)
    {
        var query = ResolveInlineDirectives(rawQuery);
        Regex? regex = null;
        if (query.UseRegex && !string.IsNullOrEmpty(query.Text))
            regex = new Regex(query.Text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        var extensions = ParseExtensions(query.Extension);
        var (minSize, maxSize) = ParseSizeRange(query.SizePreset);
        if (query.MinBytes is { } smallest) minSize = Math.Max(minSize ?? 0, smallest);
        if (query.MaxBytes is { } largest) maxSize = Math.Min(maxSize ?? long.MaxValue, largest);
        DateTime? minDateUtc = ParseDateCutoff(query.DatePreset);
        if (query.ModifiedAfterUtc is { } after && (minDateUtc == null || after > minDateUtc)) minDateUtc = after;
        DateTime? maxDateUtc = query.ModifiedBeforeUtc;
        var roots = await Task.Run(() => ResolveRoots(query.Scope, currentLocation), token);
        var store = ExplorerStateStore.Shared;

        const int maxResults = 1500;
        var results = new ConcurrentBag<ExplorerEntry>();
        int count = 0;
        long nextReport = Environment.TickCount64 + 250;

        bool MatchText(string candidate)
        {
            if (string.IsNullOrWhiteSpace(query.Text)) return true;
            if (regex != null)
            {
                try { return regex.IsMatch(candidate); }
                catch (RegexMatchTimeoutException) { return false; }
            }
            return candidate.Contains(query.Text, StringComparison.OrdinalIgnoreCase);
        }

        bool MatchContent(string filePath, long bytes)
        {
            if (string.IsNullOrWhiteSpace(query.Text)) return true;
            if (bytes <= 0 || bytes > 10L * 1024 * 1024) return false;
            string ext = Path.GetExtension(filePath);
            if (ext.ToLowerInvariant() is ".docx" or ".xlsx" or ".pptx" or ".odt")
            {
                try { return MatchText(ExplorerLibrary.ReadDocument(filePath)); }
                catch { return false; }
            }
            if (!TextExtensions.Contains(ext) && bytes > 512 * 1024) return false;

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Span<byte> probe = stackalloc byte[512];
                int read = fs.Read(probe);
                if (!TextExtensions.Contains(ext))
                {
                    for (int i = 0; i < read; i++)
                        if (probe[i] == 0) return false;
                }
                fs.Position = 0;
                using var reader = new StreamReader(fs);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    token.ThrowIfCancellationRequested();
                    if (MatchText(line)) return true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            return false;
        }

        bool marked = !string.IsNullOrEmpty(query.Tag) || !string.IsNullOrEmpty(query.ColorHex);
        // Everything except content search and "this folder" is answered from the name index.
        if (marked || (!query.SearchContent &&
            (query.Scope != ExplorerSearchScope.CurrentFolder || string.IsNullOrEmpty(currentLocation))))
        {
            var seen = new ConcurrentDictionary<string,byte>(StringComparer.OrdinalIgnoreCase);
            bool Accept(string path)
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref count) >= maxResults) return false;
                string name = Path.GetFileName(path);
                if ((marked || regex != null) && !query.SearchContent && !MatchText(name)) return true;
                string ext = Path.GetExtension(name);
                if (extensions != null && !extensions.Contains(ext)) return true;
                try
                {
                    FileSystemInfo info = new FileInfo(path);
                    var attrs = info.Attributes;
                    if ((int)attrs == -1) return true;
                    bool folder = (attrs & FileAttributes.Directory) != 0;
                    string category = FileExplorerService.ClassifySmartCategory(folder, ext);
                    if (query.Category != "Any" && query.Category != category ||
                        folder && (extensions != null || minSize.HasValue || maxSize.HasValue || query.SearchContent)) return true;
                    long bytes = folder ? 0 : ((FileInfo)info).Length;
                    if (bytes < minSize || bytes > maxSize || info.LastWriteTimeUtc < minDateUtc ||
                        maxDateUtc.HasValue && (folder || info.LastWriteTimeUtc > maxDateUtc) ||
                        query.SearchContent && !MatchContent(path, bytes) || !seen.TryAdd(path, 0)) return true;
                    var meta = store.GetMeta(path);
                    if (Interlocked.Increment(ref count) > maxResults) return false;
                    results.Add(new ExplorerEntry
                    {
                        Name = name, Path = path, IsFolder = folder, Bytes = bytes, ModifiedUtc = info.LastWriteTimeUtc,
                        CreatedUtc = info.CreationTimeUtc, SmartCategory = category, TypeLabel = Path.GetDirectoryName(path) ?? "",
                        IsHidden = (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0,
                        Glyph = FileExplorerService.GlyphFor(folder, ext),
                        IconColorHex = FileExplorerService.IconColorFor(folder, ext),
                        CustomColorHex = meta?.ColorHex, Tags = meta?.Tags.ToList() ?? []
                    });
                    long now = Environment.TickCount64, due = Volatile.Read(ref nextReport);
                    if (onBatch != null && (count == 1 || now >= due) && Interlocked.CompareExchange(ref nextReport, now + 220, due) == due)
                        onBatch(results.ToList());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                return true;
            }
            if (marked)
            {
                await Task.Run(() =>
                {
                    foreach (var path in store.MarkedPaths(query.Tag, query.ColorHex))
                    {
                        if (query.Scope != ExplorerSearchScope.AllDrives && !roots.Any(r =>
                            path.StartsWith(Path.TrimEndingDirectorySeparator(r).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                        if (!Accept(path)) break;
                    }
                }, token);
            }
            else
            {
                var filtered = extensions != null || minSize.HasValue || maxSize.HasValue;
                var indexQuery = new IndexQuery
                {
                    Term = regex == null ? query.Text.Trim() : "",
                    Pattern = regex,
                    Extensions = extensions,
                    MinBytes = minSize,
                    MaxBytes = maxSize,
                    ModifiedAfterUtc = minDateUtc,
                    ModifiedBeforeUtc = maxDateUtc,
                    FilesOnly = filtered || maxDateUtc.HasValue,
                    Kind = query.Category == "Any" ? null : (name, isFolder) =>
                        query.Category == FileExplorerService.ClassifySmartCategory(isFolder, Path.GetExtension(name))
                };
                await Task.WhenAll(roots.Select(root => Task.Run(() =>
                    ExplorerNameIndex.For(root).Find(indexQuery, Accept, token), token)));
            }
            return results.ToList();
        }

        await Task.Run(() =>
        {
            var parallel = new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            };
            var enumOptions = new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
                BufferSize = 16384
            };

            var dirs = new List<string>(roots);
            for (int start = 0; start < dirs.Count && Volatile.Read(ref count) < maxResults;)
            {
                int end = dirs.Count;
                var nextLevel = new ConcurrentBag<string>();

                Parallel.For(start, end, parallel, i =>
                {
                    if (Volatile.Read(ref count) >= maxResults) return;
                    string dir = dirs[i];
                    if (dir.Contains(@"\Windows\WinSxS", StringComparison.OrdinalIgnoreCase)) return;

                    try
                    {
                        var entries = new FileSystemEnumerable<string?>(
                            dir,
                            (ref FileSystemEntry e) =>
                            {
                                token.ThrowIfCancellationRequested();
                                if (Volatile.Read(ref count) >= maxResults) return null;
                                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) return null;

                                bool isDir = e.IsDirectory;
                                string fullPath = e.ToFullPath();
                                if (isDir) nextLevel.Add(fullPath);

                                string name = e.FileName.ToString();
                                string ext = isDir ? "" : Path.GetExtension(name);
                                long bytes = isDir ? 0 : e.Length;
                                var writeUtc = e.LastWriteTimeUtc.UtcDateTime;
                                var createdUtc = e.CreationTimeUtc.UtcDateTime;
                                var meta = store.GetMeta(fullPath);
                                string category = FileExplorerService.ClassifySmartCategory(isDir, ext);

                                // Metadata & attribute filters
                                if (query.Category != "Any" && !category.Equals(query.Category, StringComparison.OrdinalIgnoreCase))
                                    return null;
                                if (extensions != null && (isDir || !extensions.Contains(ext)))
                                    return null;
                                if (minSize.HasValue && (isDir || bytes < minSize.Value))
                                    return null;
                                if (maxSize.HasValue && (isDir || bytes > maxSize.Value))
                                    return null;
                                if (minDateUtc.HasValue && writeUtc < minDateUtc.Value)
                                    return null;
                                if (maxDateUtc.HasValue && (isDir || writeUtc > maxDateUtc.Value))
                                    return null;
                                if (!string.IsNullOrEmpty(query.ColorHex) &&
                                    !string.Equals(meta?.ColorHex, query.ColorHex, StringComparison.OrdinalIgnoreCase))
                                    return null;
                                if (!string.IsNullOrWhiteSpace(query.Tag) &&
                                    !(meta?.Tags.Contains(query.Tag, StringComparer.OrdinalIgnoreCase) ?? false))
                                    return null;

                                // Name or content match
                                if (query.SearchContent)
                                {
                                    if (isDir || !MatchContent(fullPath, bytes)) return null;
                                }
                                else if (!MatchText(name))
                                {
                                    return null;
                                }

                                if (Interlocked.Increment(ref count) > maxResults) return null;
                                results.Add(new ExplorerEntry
                                {
                                    Path = fullPath,
                                    Name = name,
                                    IsFolder = isDir,
                                    Bytes = bytes,
                                    ModifiedUtc = writeUtc,
                                    CreatedUtc = createdUtc,
                                    TypeLabel = isDir ? "File folder" : Path.GetDirectoryName(fullPath) ?? "File",
                                    SmartCategory = category,
                                    Glyph = FileExplorerService.GlyphFor(isDir, ext),
                                    IconColorHex = FileExplorerService.IconColorFor(isDir, ext),
                                    IsHidden = (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0,
                                    CustomColorHex = meta?.ColorHex,
                                    Tags = meta?.Tags.ToList() ?? new List<string>()
                                });

                                long now = Environment.TickCount64;
                                long due = Volatile.Read(ref nextReport);
                                if (onBatch != null && now >= due && Interlocked.CompareExchange(ref nextReport, now + 300, due) == due)
                                    onBatch(results.ToList());

                                return null;
                            },
                            enumOptions);

                        foreach (var _ in entries)
                        {
                            if (Volatile.Read(ref count) >= maxResults) break;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                });

                dirs.AddRange(nextLevel);
                start = end;
            }
        }, token);

        return results
            .OrderByDescending(r => r.IsFolder)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static async Task<List<ExplorerEntry>> FindVisuallySimilarImagesAsync(
        string referenceImagePath,
        string scopeFolder,
        CancellationToken token)
    {
        ulong? refHash = await ComputeDHashAsync(referenceImagePath, token);
        if (refHash == null) return new List<ExplorerEntry>();

        string targetRoot = string.IsNullOrEmpty(scopeFolder)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            : scopeFolder;
        if (string.IsNullOrEmpty(targetRoot) || !Directory.Exists(targetRoot))
            return new List<ExplorerEntry>();

        var store = ExplorerStateStore.Shared;
        var candidates = new List<string>();
        var enumOptions = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true
        };

        await Task.Run(() =>
        {
            foreach (var file in Directory.EnumerateFiles(targetRoot, "*", enumOptions))
            {
                token.ThrowIfCancellationRequested();
                if (!IsImageFile(file)) continue;
                candidates.Add(file);
                if (candidates.Count >= 1200) break;
            }
        }, token);

        var matches = new List<(double Similarity, ExplorerEntry Entry)>();
        foreach (var file in candidates)
        {
            token.ThrowIfCancellationRequested();
            ulong? hash = await ComputeDHashAsync(file, token);
            if (hash == null) continue;

            int distance = BitOperations.PopCount(refHash.Value ^ hash.Value);
            double similarity = (64 - distance) * 100.0 / 64.0;
            if (similarity < 70.0) continue;

            try
            {
                var fi = new FileInfo(file);
                var meta = store.GetMeta(file);
                var tags = meta?.Tags.ToList() ?? new List<string>();
                string badge = file.Equals(referenceImagePath, StringComparison.OrdinalIgnoreCase)
                    ? "Reference (100%)"
                    : $"{similarity:0}% similar";
                tags.Insert(0, badge);

                matches.Add((similarity, new ExplorerEntry
                {
                    Path = file,
                    Name = fi.Name,
                    IsFolder = false,
                    Bytes = fi.Length,
                    ModifiedUtc = fi.LastWriteTimeUtc,
                    CreatedUtc = fi.CreationTimeUtc,
                    TypeLabel = Path.GetDirectoryName(file) ?? "Image",
                    SmartCategory = "Images",
                    Glyph = FileExplorerService.GlyphFor(false, fi.Extension),
                    IconColorHex = FileExplorerService.IconColorFor(false, fi.Extension),
                    IsHidden = (fi.Attributes & FileAttributes.Hidden) != 0,
                    CustomColorHex = meta?.ColorHex,
                    Tags = tags
                }));
            }
            catch { }
        }

        return matches
            .OrderByDescending(m => m.Similarity)
            .Select(m => m.Entry)
            .ToList();
    }

    private static async Task<ulong?> ComputeDHashAsync(string path, CancellationToken token)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ras = fs.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras);
            token.ThrowIfCancellationRequested();

            var transform = new BitmapTransform
            {
                ScaledWidth = 9,
                ScaledHeight = 8,
                InterpolationMode = BitmapInterpolationMode.Linear
            };
            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Gray8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] pixels = pixelProvider.DetachPixelData();
            if (pixels.Length < 72) return null;

            ulong hash = 0;
            int bit = 0;
            for (int y = 0; y < 8; y++)
            {
                int row = y * 9;
                for (int x = 0; x < 8; x++)
                {
                    if (pixels[row + x] > pixels[row + x + 1])
                        hash |= 1UL << bit;
                    bit++;
                }
            }
            return hash;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static List<string> ResolveRoots(ExplorerSearchScope scope, string currentLocation)
    {
        if (scope == ExplorerSearchScope.CurrentFolder && !string.IsNullOrEmpty(currentLocation) && Directory.Exists(currentLocation))
            return new List<string> { currentLocation };
        if (scope == ExplorerSearchScope.CurrentDrive && !string.IsNullOrEmpty(currentLocation))
        {
            var root = Path.GetPathRoot(currentLocation);
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                return new List<string> { root };
        }
        return DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
            .Select(d => d.Name).ToList();
    }

    private static HashSet<string>? ParseExtensions(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string ext = part.Trim();
            if (!ext.StartsWith('.')) ext = "." + ext;
            set.Add(ext);
        }
        return set.Count > 0 ? set : null;
    }

    private static (long? Min, long? Max) ParseSizeRange(string preset) => preset switch
    {
        "< 1 MB" => (null, 1024L * 1024 - 1),
        "1–100 MB" => (1024L * 1024, 100L * 1024 * 1024),
        "100 MB+" => (100L * 1024 * 1024, null),
        "1 GB+" => (1024L * 1024 * 1024, null),
        _ => (null, null)
    };

    private static DateTime? ParseDateCutoff(string preset) => preset switch
    {
        "Today" => DateTime.UtcNow.Date,
        "Last 7 days" => DateTime.UtcNow.AddDays(-7),
        "Last 30 days" => DateTime.UtcNow.AddDays(-30),
        "Last year" => DateTime.UtcNow.AddDays(-365),
        _ => null
    };
}
