using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace CrispHaze;

internal static class ExplorerVault
{
    private const int MaxSize = 32 * 1024 * 1024;

    internal static string Protect(string path, string password)
    {
        if (password.Length < 12) throw new ArgumentException("Use at least 12 characters.");
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            long total = 0;
            void Add(string source, string name)
            {
                using var file = File.OpenRead(source);
                total += file.Length;
                if (total > MaxSize) throw new IOException("Choose up to 32 MiB of files.");
                using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                file.CopyTo(entry);
            }
            if (Directory.Exists(path))
            {
                foreach (var item in ExplorerLibrary.Walk(path))
                {
                    string rel = Path.GetRelativePath(path, item.FullName).Replace('\\', '/');
                    if (item is DirectoryInfo) archive.CreateEntry(rel + "/");
                    else Add(item.FullName, rel);
                    if (buffer.Length > MaxSize + 1048576) throw new IOException("Too many entries.");
                }
            }
            else Add(path, Path.GetFileName(path));
        }
        if (buffer.Length > MaxSize + 2097152) throw new IOException("Archive is too large.");
        var data = new byte[48 + buffer.Length];
        "CLV1"u8.CopyTo(data);
        RandomNumberGenerator.Fill(data.AsSpan(4, 28));
        using var aes = Cipher(password, data);
        aes.Encrypt(data.AsSpan(20, 12), buffer.GetBuffer().AsSpan(0, (int)buffer.Length), data.AsSpan(48), data.AsSpan(32, 16), data.AsSpan(0, 32));
        CryptographicOperations.ZeroMemory(buffer.GetBuffer());
        string output = path + ".clvault";
        using var dest = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        dest.Write(data);
        return output;
    }

    private static AesGcm Cipher(string password, byte[] data)
    {
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, data.AsSpan(4, 16), 600000, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static string Unprotect(string path, string password)
    {
        using var file = File.OpenRead(path);
        if (file.Length < 48 || file.Length > MaxSize + 2097152 + 48) throw new InvalidDataException("Invalid vault length.");
        var data = new byte[file.Length];
        file.ReadExactly(data);
        if (!data.AsSpan(0, 4).SequenceEqual("CLV1"u8)) throw new InvalidDataException("Unknown vault format.");
        using var aes = Cipher(password, data);
        var bytes = new byte[data.Length - 48];
        try
        {
            aes.Decrypt(data.AsSpan(20, 12), data.AsSpan(48), data.AsSpan(32, 16), bytes, data.AsSpan(0, 32));
            string output = Path.Combine(Path.GetDirectoryName(path)!, "Unlocked " + Guid.NewGuid().ToString("N")[..10]);
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            long total = 0;
            foreach (var entry in archive.Entries)
                if (entry.FullName.Contains(':') || checked(total += entry.Length) > MaxSize) throw new InvalidDataException();
            archive.ExtractToDirectory(output, false);
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
