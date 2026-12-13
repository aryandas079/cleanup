using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CleanApp;

public sealed class ExplorerEntry
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required bool IsFolder { get; init; }
    public required long Bytes { get; init; }
    public required DateTime ModifiedUtc { get; init; }
    public required DateTime CreatedUtc { get; init; }
    public required string TypeLabel { get; init; }
    public required string SmartCategory { get; init; }
    public required string Glyph { get; init; }
    public string? IconColorHex { get; init; }
    public string IconPath { get; init; } = "";
    public required bool IsHidden { get; init; }
    public string? CustomColorHex { get; init; }
    public List<string> Tags { get; init; } = new();

    public IReadOnlyList<ExplorerTag> Markers => Tags.Count == 0 ? Array.Empty<ExplorerTag>() : Tags.Select(name => new ExplorerTag(name)).ToArray();
    public string Extension => IsFolder ? "" : System.IO.Path.GetExtension(Name).ToLowerInvariant();
    public Visibility FolderIconVisibility => IsFolder ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FileIconVisibility => IsFolder ? Visibility.Collapsed : Visibility.Visible;
    public string SizeText => IsFolder ? "" : SystemData.Size(Bytes);
    public string ModifiedText => ModifiedUtc == default ? "" : ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd  HH:mm");
    public double ItemOpacity => IsHidden ? 0.62 : 1.0;

    public ImageSource IconImage => AtomIconCatalog.GetImageSource(
        string.IsNullOrEmpty(IconPath) ? AtomIconCatalog.DefaultFolderIcon : IconPath);
    public Brush IconBrush => string.IsNullOrEmpty(IconColorHex)
        ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        : ExplorerColorPalette.BrushFromHex(IconColorHex);
    public Visibility ColorVisibility => string.IsNullOrEmpty(CustomColorHex) ? Visibility.Collapsed : Visibility.Visible;
    public Brush ColorDotBrush => ExplorerColorPalette.BrushFromHex(CustomColorHex);
    public Visibility TagsVisibility => Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string TagsText => Tags.Count > 0 ? string.Join("  ·  ", Tags) : "";
}

public sealed record ExplorerTag(string Name)
{
    public Brush MarkerBrush => ExplorerColorPalette.BrushFromHex(Hex(Name));
    internal static string Hex(string name)
    {
        var key = name.ToUpperInvariant();
        int i = key switch
        {
            "ARCHIVE" => 6, "IMPORTANT" => 0, "WORK" => 5,
            "PERSONAL" => 3, "PROJECT" => 1, "REVIEW" => 2,
            _ => (int)(key.Aggregate(17u, (hash, c) => unchecked(hash * 31 + c)) % 8)
        };
        return ExplorerColorPalette.Presets[i].Hex;
    }
}

public sealed class ExplorerGroup : List<ExplorerEntry>
{
    public string Key { get; }
    public ExplorerGroup(string key, IEnumerable<ExplorerEntry> items) : base(items) => Key = key;
    public override string ToString() => $"{Key} ({Count})";
}

public sealed record ExplorerCrumb(string Label, string Path);

public sealed record ExplorerDriveInfo(string Root, string Title, string Format, long Used, long Total, long Free)
{
    public double Percent => Total > 0 ? Math.Clamp(100.0 * Used / Total, 0, 100) : 0;
}

public enum ExplorerSortField { Name, Modified, Type, Size }
public enum ExplorerGroupMode { None, Category, Color, Tag, Size, Modified }

public sealed class ExplorerTab
{
    public string Location { get; set; } = "";
    public Stack<string> Back { get; } = new();
    public Stack<string> Forward { get; } = new();

    public string Title => string.IsNullOrEmpty(Location)
        ? "This PC"
        : Path.GetFileName(Location.TrimEnd('\\')) is { Length: > 0 } name
            ? name
            : Location.TrimEnd('\\');
}

public sealed class ExplorerBookmark
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class ExplorerWorkspace
{
    public string Name { get; set; } = "";
    public int LayoutMode { get; set; } = 1; // 1 = Single, 2 = Dual, 4 = Quad
    public List<List<string>> PaneTabs { get; set; } = new();
    public List<int> ActiveTabs { get; set; } = new();
}

public sealed class ExplorerItemMeta
{
    public string? ColorHex { get; set; }
    public List<string> Tags { get; set; } = new();
}

public enum ExplorerSearchScope { CurrentFolder, CurrentDrive, AllDrives }

public sealed class ExplorerSearchQuery
{
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
    public ExplorerSearchScope Scope { get; set; } = ExplorerSearchScope.CurrentFolder;
    public string Category { get; set; } = "Any";
    public string SizePreset { get; set; } = "Any";
    public string DatePreset { get; set; } = "Any";
    public string Extension { get; set; } = "";
    public bool UseRegex { get; set; }
    public bool SearchContent { get; set; }
    public string? ColorHex { get; set; }
    public string? Tag { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    public string SummaryText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Text)) parts.Add($"\"{Text}\"");
            if (UseRegex) parts.Add("Regex");
            if (SearchContent) parts.Add("Content");
            if (Category != "Any") parts.Add(Category);
            if (!string.IsNullOrWhiteSpace(Extension)) parts.Add(Extension);
            if (SizePreset != "Any") parts.Add(SizePreset);
            if (DatePreset != "Any") parts.Add(DatePreset);
            if (!string.IsNullOrEmpty(ColorHex)) parts.Add(ExplorerColorPalette.NameForHex(ColorHex));
            if (!string.IsNullOrWhiteSpace(Tag)) parts.Add($"#{Tag}");
            parts.Add(Scope switch
            {
                ExplorerSearchScope.CurrentDrive => "Current drive",
                ExplorerSearchScope.AllDrives => "All drives",
                _ => "Current folder"
            });
            return string.Join("  ·  ", parts);
        }
    }
}

public sealed class ExplorerPersistedState
{
    public List<ExplorerBookmark> Bookmarks { get; set; } = new();
    public List<ExplorerWorkspace> Workspaces { get; set; } = new();
    public ExplorerWorkspace? LastSession { get; set; }
    public List<ExplorerSearchQuery> SearchHistory { get; set; } = new();
    public List<ExplorerSearchQuery> SavedQueries { get; set; } = new();
}

internal static class ExplorerColorPalette
{
    internal static readonly (string Name, string Hex)[] Presets =
    [
        ("Red", "#E04F5F"),
        ("Orange", "#EB7D34"),
        ("Amber", "#EBA834"),
        ("Green", "#27AE60"),
        ("Teal", "#13AE96"),
        ("Blue", "#3984E5"),
        ("Purple", "#9B6CE3"),
        ("Pink", "#E5669A")
    ];

    internal static string NameForHex(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return "No color";
        foreach (var (name, h) in Presets)
            if (h.Equals(hex, StringComparison.OrdinalIgnoreCase)) return name;
        return hex;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SolidColorBrush> BrushCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static Brush BrushFromHex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#')
            return new SolidColorBrush(Colors.Transparent);
        return BrushCache.GetOrAdd(hex, static h =>
        {
            try
            {
                byte r = Convert.ToByte(h.Substring(1, 2), 16);
                byte g = Convert.ToByte(h.Substring(3, 2), 16);
                byte b = Convert.ToByte(h.Substring(5, 2), 16);
                return new SolidColorBrush(Color.FromArgb(255, r, g, b));
            }
            catch
            {
                return new SolidColorBrush(Colors.Transparent);
            }
        });
    }
}

internal sealed class ExplorerStateStore
{
    private readonly object _gate = new();
    private readonly string _statePath;
    private readonly string _metaPath;
    private ExplorerPersistedState _state = new();
    private Dictionary<string, ExplorerItemMeta> _metadata = new(StringComparer.OrdinalIgnoreCase);

    internal static ExplorerStateStore Shared { get; } = new();

    private ExplorerStateStore()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanApp");
        _statePath = Path.Combine(dir, "explorer_state.json");
        _metaPath = Path.Combine(dir, "explorer_metadata.json");
        Load();
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_statePath))
                {
                    var loaded = JsonSerializer.Deserialize<ExplorerPersistedState>(File.ReadAllText(_statePath));
                    if (loaded != null) _state = loaded;
                }
            }
            catch { _state = new(); }

            try
            {
                if (File.Exists(_metaPath))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, ExplorerItemMeta>>(File.ReadAllText(_metaPath));
                    if (loaded != null)
                        _metadata = new Dictionary<string, ExplorerItemMeta>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { _metadata = new(StringComparer.OrdinalIgnoreCase); }
        }
    }

    private void SaveStateLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            File.WriteAllText(_statePath, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void SaveMetaLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_metaPath)!);
            File.WriteAllText(_metaPath, JsonSerializer.Serialize(_metadata, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    internal ExplorerItemMeta? GetMeta(string path)
    {
        lock (_gate)
            return _metadata.TryGetValue(path, out var meta) ? meta : null;
    }

    internal void SetColor(IEnumerable<string> paths, string? hex)
    {
        lock (_gate)
        {
            foreach (var p in paths)
            {
                if (!_metadata.TryGetValue(p, out var meta))
                    _metadata[p] = meta = new();
                meta.ColorHex = hex;
                if (string.IsNullOrEmpty(meta.ColorHex) && meta.Tags.Count == 0)
                    _metadata.Remove(p);
            }
            SaveMetaLocked();
        }
    }

    internal void UpdateTags(IEnumerable<string> paths, IEnumerable<string> add, IEnumerable<string> remove)
    {
        var toAdd = add.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        var toRemove = remove.Select(t => t.Trim()).Where(t => t.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var p in paths)
            {
                if (!_metadata.TryGetValue(p, out var meta))
                    _metadata[p] = meta = new();
                meta.Tags.RemoveAll(t => toRemove.Contains(t));
                foreach (var t in toAdd)
                    if (!meta.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)) meta.Tags.Add(t);
                if (string.IsNullOrEmpty(meta.ColorHex) && meta.Tags.Count == 0)
                    _metadata.Remove(p);
            }
            SaveMetaLocked();
        }
    }

    internal void MoveMeta(string oldPath, string newPath)
    {
        lock (_gate)
        {
            if (_metadata.Remove(oldPath, out var meta))
            {
                _metadata[newPath] = meta;
                SaveMetaLocked();
            }
        }
    }

    internal string[] MarkedPaths(string? tag, string? color)
    {
        lock (_gate) return _metadata.Where(p =>
            (string.IsNullOrEmpty(tag) || p.Value.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) &&
            (string.IsNullOrEmpty(color) || string.Equals(p.Value.ColorHex, color, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Key).ToArray();
    }

    internal List<string> AllKnownTags()
    {
        var defaults = new[] { "Important", "Work", "Personal", "Project", "Review", "Archive" };
        lock (_gate)
        {
            return defaults
                .Concat(_metadata.Values.SelectMany(m => m.Tags))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    internal List<ExplorerBookmark> GetBookmarks()
    {
        lock (_gate) return _state.Bookmarks.ToList();
    }

    internal bool IsBookmarked(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        lock (_gate)
            return _state.Bookmarks.Any(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    internal bool ToggleBookmark(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        lock (_gate)
        {
            int idx = _state.Bookmarks.FindIndex(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            bool added;
            if (idx >= 0)
            {
                _state.Bookmarks.RemoveAt(idx);
                added = false;
            }
            else
            {
                string name = Path.GetFileName(path.TrimEnd('\\'));
                if (string.IsNullOrEmpty(name)) name = path.TrimEnd('\\');
                _state.Bookmarks.Add(new ExplorerBookmark { Name = name, Path = path });
                added = true;
            }
            SaveStateLocked();
            return added;
        }
    }

    internal void RemoveBookmark(string path)
    {
        lock (_gate)
        {
            if (_state.Bookmarks.RemoveAll(b => b.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) > 0)
                SaveStateLocked();
        }
    }

    internal List<ExplorerWorkspace> GetWorkspaces()
    {
        lock (_gate) return _state.Workspaces.ToList();
    }

    internal ExplorerWorkspace? GetLastSession()
    {
        lock (_gate) return _state.LastSession;
    }

    internal void SaveLastSession(ExplorerWorkspace session)
    {
        lock (_gate)
        {
            _state.LastSession = session;
            SaveStateLocked();
        }
    }

    internal void SaveWorkspace(ExplorerWorkspace workspace)
    {
        lock (_gate)
        {
            _state.Workspaces.RemoveAll(w => w.Name.Equals(workspace.Name, StringComparison.OrdinalIgnoreCase));
            _state.Workspaces.Add(workspace);
            SaveStateLocked();
        }
    }

    internal void DeleteWorkspace(string name)
    {
        lock (_gate)
        {
            if (_state.Workspaces.RemoveAll(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0)
                SaveStateLocked();
        }
    }

    internal List<ExplorerSearchQuery> GetSearchHistory()
    {
        lock (_gate) return _state.SearchHistory.ToList();
    }

    internal void AddSearchHistory(ExplorerSearchQuery query)
    {
        lock (_gate)
        {
            _state.SearchHistory.RemoveAll(q => q.SummaryText.Equals(query.SummaryText, StringComparison.OrdinalIgnoreCase));
            _state.SearchHistory.Insert(0, query);
            if (_state.SearchHistory.Count > 20)
                _state.SearchHistory.RemoveRange(20, _state.SearchHistory.Count - 20);
            SaveStateLocked();
        }
    }

    internal void ClearSearchHistory()
    {
        lock (_gate)
        {
            _state.SearchHistory.Clear();
            SaveStateLocked();
        }
    }

    internal List<ExplorerSearchQuery> GetSavedQueries()
    {
        lock (_gate) return _state.SavedQueries.ToList();
    }

    internal void SaveQuery(ExplorerSearchQuery query)
    {
        lock (_gate)
        {
            _state.SavedQueries.RemoveAll(q => q.Name.Equals(query.Name, StringComparison.OrdinalIgnoreCase));
            _state.SavedQueries.Insert(0, query);
            SaveStateLocked();
        }
    }

    internal void DeleteSavedQuery(string name)
    {
        lock (_gate)
        {
            if (_state.SavedQueries.RemoveAll(q => q.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0)
                SaveStateLocked();
        }
    }
}
