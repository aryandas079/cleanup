using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CleanApp;

internal static class AtomIconCatalog
{
    private sealed class AssociationFile
    {
        public List<FolderRuleDto> folders { get; set; } = new();
        public List<FileRuleDto> files { get; set; } = new();
    }

    private sealed class FolderRuleDto
    {
        public string names { get; set; } = "";
        public string pattern { get; set; } = "";
        public string icon { get; set; } = "";
        public int priority { get; set; }
    }

    private sealed class FileRuleDto
    {
        public string name { get; set; } = "";
        public string pattern { get; set; } = "";
        public string icon { get; set; } = "";
        public int priority { get; set; }
    }

    private sealed record CompiledRule(Regex Regex, string RelativePath, int Priority);

    private static readonly string BaseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "AtomIcons");
    private static readonly Dictionary<string, string> ExactFolderIcons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<CompiledRule> FolderRegexRules = new();
    private static readonly Dictionary<string, string> PureExtensionIcons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<CompiledRule>> SpecialRulesByExt = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<CompiledRule> GeneralFileRules = new();
    private static readonly ConcurrentDictionary<string, string> ResolveCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, SvgImageSource> ImageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly bool Initialized = Initialize();

    internal const string DefaultFolderIcon = "folders/default.svg";
    internal const string DefaultFileIcon = "files/default.svg";
    internal const string HomeIcon = "ui/home.svg";
    internal const string BookmarkIcon = "folders/favorites.svg";
    internal const string DriveIcon = "folders/default.svg";

    private static readonly Regex PureExtRegex = new(
        @"^\^?(?:\.\*|\.\+)?\\\.([a-zA-Z0-9]+)\$?$",
        RegexOptions.Compiled);

    private static readonly Regex TrailingExtHint = new(
        @"\\\.([a-zA-Z0-9]{1,10})(?:\$|\)|$)",
        RegexOptions.Compiled);

    private static bool Initialize()
    {
        RegisterWindowsFolderOverrides();
        string assocPath = Path.Combine(BaseDir, "associations.json");
        if (!File.Exists(assocPath)) return false;

        try
        {
            var data = JsonSerializer.Deserialize<AssociationFile>(File.ReadAllText(assocPath));
            if (data == null) return false;

            foreach (var f in data.folders)
            {
                if (string.IsNullOrEmpty(f.icon)) continue;
                if (!string.IsNullOrEmpty(f.names))
                {
                    foreach (var n in f.names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        ExactFolderIcons.TryAdd(n, f.icon);
                }
                if (!string.IsNullOrEmpty(f.pattern))
                {
                    try
                    {
                        var rx = new Regex(f.pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
                        FolderRegexRules.Add(new CompiledRule(rx, f.icon, f.priority));
                    }
                    catch { }
                }
            }

            foreach (var file in data.files)
            {
                if (string.IsNullOrEmpty(file.icon) || string.IsNullOrEmpty(file.pattern)) continue;
                var pure = PureExtRegex.Match(file.pattern);
                if (pure.Success)
                {
                    string ext = "." + pure.Groups[1].Value;
                    PureExtensionIcons.TryAdd(ext, file.icon);
                    continue;
                }

                try
                {
                    var rx = new Regex(file.pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
                    var compiled = new CompiledRule(rx, file.icon, file.priority);
                    var hint = TrailingExtHint.Match(file.pattern);
                    if (hint.Success)
                    {
                        string ext = "." + hint.Groups[1].Value;
                        if (!SpecialRulesByExt.TryGetValue(ext, out var list))
                            SpecialRulesByExt[ext] = list = new List<CompiledRule>();
                        list.Add(compiled);
                    }
                    else
                    {
                        GeneralFileRules.Add(compiled);
                    }
                }
                catch { }
            }

            RegisterCommonExtensionFallbacks();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RegisterWindowsFolderOverrides()
    {
        void Map(string icon, params string[] names)
        {
            foreach (var n in names) ExactFolderIcons[n] = icon;
        }
        Map("folders/docs.svg", "Documents", "My Documents");
        Map("folders/home.svg", "Desktop");
        Map("folders/download.svg", "Downloads", "Download");
        Map("folders/images.svg", "Pictures", "My Pictures", "Photos", "Screenshots", "Camera Roll");
        Map("folders/video.svg", "Videos", "My Videos", "Movies");
        Map("folders/audio.svg", "Music", "My Music");
        Map("folders/users.svg", "Users", "User");
        Map("folders/windows.svg", "Windows");
        Map("folders/app.svg", "Program Files", "Program Files (x86)", "Programs");
        Map("folders/config.svg", "AppData", "Local", "LocalLow", "Roaming");
        Map("folders/favorites.svg", "Favorites", "Bookmarks");
        Map("folders/sync.svg", "OneDrive", "Google Drive", "Dropbox");
        Map("folders/temp.svg", "Temp", "tmp");
    }

    private static void RegisterCommonExtensionFallbacks()
    {
        void Map(string icon, params string[] exts)
        {
            foreach (var ext in exts) PureExtensionIcons.TryAdd(ext, icon);
        }
        Map("files/pdf.svg", ".pdf");
        Map("files/word.svg", ".doc", ".docx", ".rtf", ".odt");
        Map("files/powerpoint.svg", ".ppt", ".pptx", ".ppsx", ".odp", ".key");
        Map("files/excel.svg", ".xls", ".xlsx", ".xlsm", ".csv", ".tsv", ".ods");
        Map("files/image.svg", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".heic", ".tiff", ".tif", ".raw");
        Map("files/svg.svg", ".svg");
        Map("files/video.svg", ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".m4v", ".flv");
        Map("files/audio.svg", ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma");
        Map("files/archive.svg", ".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".bz2", ".tgz");
        Map("files/windows.svg", ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".bat", ".cmd");
        Map("files/dll.svg", ".dll", ".sys", ".drv");
        Map("files/csharp.svg", ".cs");
        Map("files/python.svg", ".py");
        Map("files/js.svg", ".js", ".mjs", ".cjs");
        Map("files/ts.svg", ".ts");
        Map("files/react.svg", ".jsx", ".tsx");
        Map("files/json.svg", ".json");
        Map("files/xml.svg", ".xml", ".xaml", ".csproj");
        Map("files/html.svg", ".html", ".htm");
        Map("files/css.svg", ".css", ".scss");
        Map("files/markdown.svg", ".md");
        Map("files/text.svg", ".txt", ".log");
        Map("files/yaml.svg", ".yml", ".yaml");
        Map("files/settings.svg", ".ini", ".cfg", ".conf", ".toml", ".env");
    }

    internal static string Resolve(bool isFolder, string name, string? fullPath = null)
    {
        _ = Initialized;
        if (string.IsNullOrEmpty(name)) return isFolder ? DefaultFolderIcon : DefaultFileIcon;

        string cacheKey = (isFolder ? "D:" : "F:") + name;
        if (ResolveCache.TryGetValue(cacheKey, out var cached))
            return cached;

        string resolved = isFolder
            ? ResolveFolder(name)
            : ResolveFile(name, fullPath);

        if (ResolveCache.Count < 8192)
            ResolveCache.TryAdd(cacheKey, resolved);
        return resolved;
    }

    private static string ResolveFolder(string name)
    {
        if (ExactFolderIcons.TryGetValue(name, out var exact))
            return exact;
        foreach (var rule in FolderRegexRules)
        {
            try
            {
                if (rule.Regex.IsMatch(name))
                    return rule.RelativePath;
            }
            catch { }
        }
        return DefaultFolderIcon;
    }

    private static string ResolveFile(string name, string? fullPath)
    {
        string ext = Path.GetExtension(name);
        string target = name;

        CompiledRule? bestSpecial = null;
        if (!string.IsNullOrEmpty(ext) && SpecialRulesByExt.TryGetValue(ext, out var extSpecials))
        {
            foreach (var rule in extSpecials)
            {
                try
                {
                    if (rule.Regex.IsMatch(target) || (fullPath != null && rule.Regex.IsMatch(fullPath)))
                    {
                        bestSpecial = rule;
                        break;
                    }
                }
                catch { }
            }
        }

        if (bestSpecial != null && bestSpecial.Priority >= 100)
            return bestSpecial.RelativePath;

        if (!string.IsNullOrEmpty(ext) && PureExtensionIcons.TryGetValue(ext, out var extIcon))
            return bestSpecial != null && bestSpecial.Priority > 50 ? bestSpecial.RelativePath : extIcon;

        if (bestSpecial != null)
            return bestSpecial.RelativePath;

        foreach (var rule in GeneralFileRules)
        {
            try
            {
                if (rule.Regex.IsMatch(target))
                    return rule.RelativePath;
            }
            catch { }
        }

        return DefaultFileIcon;
    }

    // Must be called on the UI thread (WinUI SvgImageSource has DispatcherQueue affinity).
    internal static ImageSource GetImageSource(string relativeIconPath)
    {
        if (ImageCache.TryGetValue(relativeIconPath, out var existing))
            return existing;

        string diskPath = Path.Combine(BaseDir, relativeIconPath.Replace('/', '\\'));
        if (!File.Exists(diskPath))
            diskPath = Path.Combine(BaseDir, DefaultFileIcon.Replace('/', '\\'));

        var svg = new SvgImageSource(new Uri(diskPath));
        ImageCache[relativeIconPath] = svg;
        return svg;
    }
}
