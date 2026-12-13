using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CleanApp;

internal static class PermanentDeletion
{
    internal static (List<CleanupItem> Deleted, int Done) DeleteBatch(string directory, CleanupItem[] files,
        CancellationToken token, IProgress<(int Done, int Skipped)> progress)
    {
        var deleted = new List<CleanupItem>();
        int done = 0;
        long next = Environment.TickCount64 + 150;
        foreach (var item in files)
        {
            if (token.IsCancellationRequested) break;
            try
            {
                Delete(directory, item);
                deleted.Add(item);
            }
            catch (Exception error) when (StorageReader.Unavailable(error) || error is Win32Exception)
            {
                // Keep failed entries in the review list and continue with the next file.
            }
            done++;
            if (Environment.TickCount64 >= next || done == files.Length)
            {
                progress.Report((done, done - deleted.Count));
                next = Environment.TickCount64 + 150;
            }
        }
        return (deleted, done);
    }

    private const uint DeleteAccess = 0x10000, ReadAttributes = 0x80, OpenReparsePoint = 0x00200000;
    private const int FileDispositionInfo = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal FileAttributes Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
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

    private static long Time(System.Runtime.InteropServices.ComTypes.FILETIME value) =>
        ((long)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;

    // Use one exclusive handle for verification and removal. Never recurse or clear attributes.
    internal static void Delete(string directory, CleanupItem item)
    {
        var path = Path.GetFullPath(item.Path);
        var root = Path.GetFullPath(directory);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (path != item.Path || !path.StartsWith(prefix, StringComparison.Ordinal) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.AsSpan(2).Contains(':'))
            throw new IOException("This file is outside the reviewed directory.");

        using var file = CreateFileW(@"\\?\" + path, DeleteAccess | ReadAttributes, FileShare.None,
            IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        if (file.IsInvalid || !GetFileInformationByHandle(file, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var actual = new StringBuilder(path.Length + 5);
        uint length = GetFinalPathNameByHandleW(file, actual, (uint)actual.Capacity, 0);
        if (length == 0 || length >= actual.Capacity || actual.ToString() != @"\\?\" + path ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Offline |
                                FileAttributes.ReadOnly | FileAttributes.System)) != 0 || info.Links != 1)
            throw new IOException("Protected files, folders and linked files cannot be removed here.");

        if ((((long)info.SizeHigh << 32) | info.SizeLow) != item.Bytes ||
            Time(info.Written) != item.WrittenUtc.ToFileTimeUtc() || Time(info.Created) != item.CreatedUtc.ToFileTimeUtc())
            throw new IOException("This file has changed since the scan. Refresh Storage and review it again.");

        int delete = 1;
        if (!SetFileInformationByHandle(file, FileDispositionInfo, ref delete, sizeof(int)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
