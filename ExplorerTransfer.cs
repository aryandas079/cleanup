using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace CrispHaze;

internal static class ExplorerTransfer
{
    private delegate uint Progress(long total, long copied, long streamSize, long streamCopied, uint stream, uint reason, IntPtr source, IntPtr dest, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CopyFileExW(string source, string dest, Progress callback, IntPtr data, IntPtr cancel, uint flags);

    internal static void Run(string source, string dest, bool move, bool replace = false, ExplorerJob? job = null)
    {
        job?.WaitIfPaused();
        source = Path.GetFullPath(source);
        dest = Path.GetFullPath(dest);
        var attributes = File.GetAttributes(source);
        bool folder = attributes.HasFlag(FileAttributes.Directory);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Copy the original item instead of its link.");
        if (source.Equals(dest, StringComparison.OrdinalIgnoreCase) || folder && dest.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cannot transfer a folder into itself.");
        if (Directory.Exists(dest) || File.Exists(dest) && (!replace || folder))
            throw new IOException("Destination already exists. Choose Keep both to avoid a merge.");
        if (move) SafetyGuard.ThrowIfCritical(source);
        if (replace && File.Exists(dest)) SafetyGuard.ThrowIfCritical(dest);
        if (move && string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase))
        {
            if (folder) Directory.Move(source, dest);
            else File.Move(source, dest, replace);
            return;
        }
        if (folder)
        {
            // Check destination ancestors before creating anything inside a possible alias of the source.
            for (var parent = Directory.GetParent(dest); parent != null; parent = parent.Parent)
                if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Choose a destination outside linked folders.");
            Directory.CreateDirectory(dest);
            foreach (var child in Directory.EnumerateFileSystemEntries(source))
                Run(child, Path.Combine(dest, Path.GetFileName(child)), move, false, job);
            if (move) Directory.Delete(source, false);
            return;
        }
        // Keep the source stable for the duration of a cross-volume move.
        using var guard = move ? new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null;
        long last = 0;
        uint Report(long total, long copied, long streamSize, long streamCopied, uint stream, uint reason, IntPtr src, IntPtr dst, IntPtr data)
        {
            if (job == null) return 0;
            try
            {
                job.WaitIfPaused();
                job.Sample(copied - last);
                last = copied;
                return 0;
            }
            catch { return 1; }
        }
        var temp = Path.Combine(Path.GetDirectoryName(dest)!, Guid.NewGuid().ToString("N") + ".partial");
        if (!CopyFileExW(source, temp, Report, IntPtr.Zero, IntPtr.Zero, 1))
        {
            var failure = new Win32Exception(Marshal.GetLastWin32Error());
            job?.Token.ThrowIfCancellationRequested();
            throw failure;
        }
        try
        {
            job?.WaitIfPaused();
            File.Move(temp, dest, replace);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        if (move) File.Delete(source);
    }
}
