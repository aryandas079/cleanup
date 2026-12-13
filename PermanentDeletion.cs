using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CleanApp;

internal static class PermanentDeletion
{
    internal static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    internal static (List<CleanupItem> Deleted, int Done, int AccessDenied) DeleteBatch(
        string directory,
        CleanupItem[] files,
        CancellationToken token,
        IProgress<(int Done, int Skipped)> progress)
    {
        var deleted = new List<CleanupItem>();
        var pruneDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootFull = Path.GetFullPath(directory).TrimEnd('\\');
        int done = 0;
        int accessDenied = 0;
        long next = Environment.TickCount64 + 150;

        foreach (var item in files)
        {
            if (token.IsCancellationRequested) break;
            try
            {
                Delete(directory, item);
                deleted.Add(item);
                if (!string.IsNullOrEmpty(item.GroupRoot))
                    CollectAncestors(Path.GetDirectoryName(item.Path), item.GroupRoot, rootFull, pruneDirs);
            }
            catch (Exception error) when (StorageReader.Unavailable(error) || error is Win32Exception)
            {
                if (error is UnauthorizedAccessException || (error is Win32Exception w && w.NativeErrorCode == 5))
                    accessDenied++;
                // Keep failed entries in the review list and continue with the next file.
            }

            done++;
            if (Environment.TickCount64 >= next || done == files.Length)
            {
                progress.Report((done, done - deleted.Count));
                next = Environment.TickCount64 + 150;
            }
        }

        if (pruneDirs.Count > 0)
        {
            foreach (var dir in pruneDirs.OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    Directory.Delete(dir, false);
                }
                catch
                {
                    // Ignore non-empty, locked, or protected directories.
                }
            }
        }

        return (deleted, done, accessDenied);
    }

    internal static (int DeletedFiles, long DeletedBytes, int Failed) DeleteFolder(string reviewedDirectory, string folderPath)
    {
        var path = Path.GetFullPath(folderPath).TrimEnd('\\');
        var root = Path.GetFullPath(reviewedDirectory);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (path.Length <= 3 || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.AsSpan(2).Contains(':'))
            throw new IOException("This folder is outside the reviewed directory.");

        if (CleanupIndex.IsProtectedPath(path))
            throw new IOException("Protected system folders cannot be removed here.");

        var attrs = File.GetAttributes(path);
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0 ||
            (attrs & FileAttributes.Directory) == 0)
            throw new IOException("Protected folders and links cannot be removed here.");

        int deletedFiles = 0, failed = 0;
        long deletedBytes = 0;
        var dirs = new Stack<string>();
        var pending = new Stack<string>();
        pending.Push(path);

        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            dirs.Push(current);
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current, "*", options))
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) { failed++; continue; }
                        pending.Push(sub);
                    }
                    catch (Exception e) when (StorageReader.Unavailable(e)) { failed++; }
                }
                foreach (var file in Directory.EnumerateFiles(current, "*", options))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.System)) != 0)
                        {
                            failed++;
                            continue;
                        }
                        var item = new CleanupItem(file, "Folder", "", info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
                        Delete(current, item);
                        deletedFiles++;
                        deletedBytes += info.Length;
                    }
                    catch (Exception e) when (StorageReader.Unavailable(e) || e is Win32Exception)
                    {
                        failed++;
                    }
                }
            }
            catch (Exception e) when (StorageReader.Unavailable(e))
            {
                failed++;
            }
        }

        while (dirs.Count > 0)
        {
            var dir = dirs.Pop();
            try
            {
                if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(dir, false);
            }
            catch
            {
                failed++;
            }
        }

        return (deletedFiles, deletedBytes, failed);
    }

    private static void CollectAncestors(string? current, string groupRoot, string reviewedRoot, HashSet<string> target)
    {
        var groupFull = Path.GetFullPath(groupRoot).TrimEnd('\\');
        while (!string.IsNullOrEmpty(current))
        {
            var dirFull = Path.GetFullPath(current).TrimEnd('\\');
            if (dirFull.Length <= 3) break;
            if (!dirFull.Equals(reviewedRoot, StringComparison.OrdinalIgnoreCase))
                target.Add(dirFull);
            if (dirFull.Equals(groupFull, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(dirFull);
        }
    }

    private const uint DeleteAccess = 0x10000, ReadAttributes = 0x80, WriteAttributes = 0x100, OpenReparsePoint = 0x00200000;
    private const int FileBasicInfoClass = 0, FileDispositionInfoClass = 4, FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1, DispositionIgnoreReadOnly = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal FileAttributes Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        internal uint FileAttributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int value, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref uint value, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref FileBasicInfo info, uint size);

    private static long Time(System.Runtime.InteropServices.ComTypes.FILETIME value) =>
        ((long)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;

    // Use one exclusive handle for verification and removal. Never recurse across folders.
    internal static void Delete(string directory, CleanupItem item)
    {
        var path = Path.GetFullPath(item.Path);
        var root = Path.GetFullPath(directory);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!path.Equals(item.Path, StringComparison.OrdinalIgnoreCase) ||
            !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.AsSpan(2).Contains(':'))
            throw new IOException("This file is outside the reviewed directory.");

        if (CleanupIndex.IsProtectedPath(path))
            throw new IOException("Protected system paths cannot be removed here.");

        var file = CreateFileW(@"\\?\" + path, DeleteAccess | ReadAttributes | WriteAttributes, FileShare.None,
            IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        if (file.IsInvalid && Marshal.GetLastWin32Error() == 5)
        {
            file.Dispose();
            file = CreateFileW(@"\\?\" + path, DeleteAccess | ReadAttributes, FileShare.None,
                IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        }

        using (file)
        {
            if (file.IsInvalid || !GetFileInformationByHandle(file, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var actual = new StringBuilder(path.Length + 5);
            uint length = GetFinalPathNameByHandleW(file, actual, (uint)actual.Capacity, 0);
            if (length == 0 || length >= actual.Capacity ||
                !actual.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
                (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory |
                                    FileAttributes.Offline | FileAttributes.System)) != 0 ||
                info.Links == 0)
                throw new IOException("Protected files, folders and links cannot be removed here.");

            if ((((long)info.SizeHigh << 32) | info.SizeLow) != item.Bytes ||
                Time(info.Written) != item.WrittenUtc.ToFileTimeUtc() ||
                Time(info.Created) != item.CreatedUtc.ToFileTimeUtc())
                throw new IOException("This file has changed since the scan. Refresh Storage and review it again.");

            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
            {
                uint exFlags = DispositionDelete | DispositionIgnoreReadOnly;
                if (SetFileInformationByHandle(file, FileDispositionInfoExClass, ref exFlags, sizeof(uint)))
                    return;

                var basic = new FileBasicInfo
                {
                    FileAttributes = (uint)(info.Attributes & ~FileAttributes.ReadOnly)
                };
                if (!SetFileInformationByHandle(file, FileBasicInfoClass, ref basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            int delete = 1;
            if (!SetFileInformationByHandle(file, FileDispositionInfoClass, ref delete, sizeof(int)))
            {
                if ((info.Attributes & FileAttributes.ReadOnly) == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                // Reopen after clearing ReadOnly on filesystems that don't support FileDispositionInfoEx.
                file.Dispose();
                using var reopened = CreateFileW(@"\\?\" + path, DeleteAccess | ReadAttributes, FileShare.None,
                    IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
                if (reopened.IsInvalid || !GetFileInformationByHandle(reopened, out var info2))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var actual2 = new StringBuilder(path.Length + 5);
                uint length2 = GetFinalPathNameByHandleW(reopened, actual2, (uint)actual2.Capacity, 0);
                if (length2 == 0 || length2 >= actual2.Capacity ||
                    !actual2.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
                    ((((long)info2.SizeHigh << 32) | info2.SizeLow) != item.Bytes) ||
                    Time(info2.Written) != item.WrittenUtc.ToFileTimeUtc() ||
                    Time(info2.Created) != item.CreatedUtc.ToFileTimeUtc())
                    throw new IOException("This file has changed since the scan. Refresh Storage and review it again.");
                if (!SetFileInformationByHandle(reopened, FileDispositionInfoClass, ref delete, sizeof(int)))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
