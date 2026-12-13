using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace CleanApp;

internal static class ExplorerLibrary
{
    internal static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanApp", "Files");
    internal static string Digest(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    internal static string ReadDocument(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".docx" or ".xlsx" or ".pptx" or ".odt")
        {
            using var zip = ZipFile.OpenRead(path);
            var result = new StringBuilder();
            foreach (var item in zip.Entries.Where(e => e.FullName is "word/document.xml" or "content.xml" or "xl/sharedStrings.xml"
                || e.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal) && e.Name.EndsWith(".xml")
                || e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) && e.Name.EndsWith(".xml")).Take(40))
            {
                using var stream = item.Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { MaxCharactersInDocument = 8000000, DtdProcessing = DtdProcessing.Prohibit });
                while (reader.Read() && result.Length < 200000)
                {
                    if (reader.NodeType == XmlNodeType.Text) result.Append(reader.Value).Append(' ');
                    if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName is "p" or "row" or "si") result.AppendLine();
                }
                if (result.Length >= 200000) break;
            }
            return result.ToString();
        }
        using var file = File.OpenRead(path);
        if (file.Length > 2_000_000) throw new IOException("Text preview supports up to 2 MB.");
        using var text = new StreamReader(file, new UTF8Encoding(false, true));
        var value = text.ReadToEnd();
        if (value.Contains('\0')) throw new InvalidDataException("Use hex view for binary files.");
        return value;
    }

    internal static string Format(string path, string value)
    {
        if (Path.GetExtension(path).ToLowerInvariant() == ".json")
        {
            using var json = JsonDocument.Parse(value);
            return JsonSerializer.Serialize(json.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        if (Path.GetExtension(path).ToLowerInvariant() is ".xml" or ".xaml")
        {
            using var reader = XmlReader.Create(new StringReader(value), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return XDocument.Load(reader).ToString();
        }
        return value;
    }

    internal static string Hex(string path)
    {
        using var stream = File.OpenRead(path);
        byte[] bytes = new byte[Math.Min(65536, stream.Length)];
        stream.ReadExactly(bytes);
        return string.Join(Environment.NewLine, bytes.Chunk(16).Select(row => string.Join(" ", row.Select(b => b.ToString("X2")))));
    }

    internal static string NewCopy(string path, byte[] data, string suffix, string? extension = null)
    {
        string output = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + suffix + (extension ?? Path.GetExtension(path)));
        using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        file.Write(data);
        return output;
    }

    internal static IEnumerable<FileSystemInfo> Walk(string path)
    {
        var root = new DirectoryInfo(path);
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Open the original folder first.");
        return root.EnumerateFileSystemInfos("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        });
    }

    internal static string Compare(string a, string b)
    {
        if (File.Exists(a) && File.Exists(b))
            return Digest(a) == Digest(b) ? "Identical file contents" : "File contents differ";
        Dictionary<string,string> Map(string dir) => Walk(dir).ToDictionary(f => Path.GetRelativePath(dir, f.FullName),
            f => f is DirectoryInfo ? "folder" : Digest(f.FullName), StringComparer.OrdinalIgnoreCase);
        var first = Map(a);
        var second = Map(b);
        var differences = first.Keys.Union(second.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(k => first.GetValueOrDefault(k) != second.GetValueOrDefault(k))
            .Select(k => (!first.ContainsKey(k) ? "Only in second" : !second.ContainsKey(k) ? "Only in first" : "Changed") + "    " + k).ToList();
        return $"{differences.Count:N0} differences\n{a}\n{b}\n\n" + string.Join("\n", differences.Take(2000));
    }

    private static string Versions(string path) => Path.Combine(Home, "Versions",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()))));

    internal static string Snapshot(string path)
    {
        string store = Versions(path);
        bool folder = Directory.Exists(path);
        var original = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (folder && (Home.Equals(original, StringComparison.OrdinalIgnoreCase)
            || Home.StartsWith(Path.EndsInDirectorySeparator(original) ? original : original + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || original.StartsWith(Home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Choose a folder that neither contains nor resides in the backup store.");
        Directory.CreateDirectory(store);
        var manifest = new Dictionary<string,string>();
        IEnumerable<FileSystemInfo> entries = folder ? Walk(path) : new FileSystemInfo[] { new FileInfo(path) };
        foreach (var item in entries)
        {
            string name = folder ? Path.GetRelativePath(path, item.FullName) : Path.GetFileName(path);
            if (item is DirectoryInfo) { manifest.Add(name, ""); continue; }
            using var source = File.OpenRead(item.FullName);
            string hash = Convert.ToHexString(SHA256.HashData(source));
            string blob = Path.Combine(store, hash);
            if (!File.Exists(blob))
            {
                string temp = Path.Combine(store, Guid.NewGuid().ToString("N"));
                try
                {
                    source.Position = 0;
                    using (var dest = new FileStream(temp, FileMode.CreateNew)) source.CopyTo(dest);
                    File.Move(temp, blob);
                }
                finally { File.Delete(temp); }
            }
            manifest.Add(name, hash);
        }
        var version = Path.Combine(store, DateTime.UtcNow.ToString("yyyy-MM-dd HH-mm-ss-fffffff") + ".json");
        using var stream = new FileStream(version, FileMode.CreateNew);
        JsonSerializer.Serialize(stream, manifest);
        return $"{manifest.Count:N0} entries saved locally";
    }

    internal static string[] History(string path) => Directory.Exists(Versions(path))
        ? Directory.GetFiles(Versions(path), "*.json").OrderDescending().ToArray() : [];

    internal static string Restore(string version, string parent)
    {
        string root = Path.Combine(parent, "Restored " + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(root);
        var files = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(version))!;
        foreach (var (name, hash) in files)
        {
            string dest = Path.GetFullPath(name, root);
            if (name.Contains(':') || !dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid restore path.");
            if (hash.Length == 0) { Directory.CreateDirectory(dest); continue; }
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException();
            string source = Path.Combine(Path.GetDirectoryName(version)!, hash);
            if (Digest(source) != hash) throw new InvalidDataException("Backup integrity check failed.");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source, dest);
        }
        return root;
    }
}
