using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32.SafeHandles;

namespace CrispHaze;

/// <summary>Critical items are never touched. Important items need a clear "Continue" from the person.</summary>
internal enum Risk { Normal, Important, Critical }

internal static class SafetyGuard
{
    // Ending any of these can stop Windows with a blue screen or end the session.
    private static readonly HashSet<string> CriticalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "Memory Compression", "Secure System", "smss", "csrss",
        "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost"
    };

    private static readonly HashSet<string> ImportantProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "explorer", "sihost", "fontdrvhost", "LogonUI", "ctfmon", "taskhostw", "RuntimeBroker",
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "MsMpEng", "NisSrv",
        "SecurityHealthService", "spoolsv", "audiodg", "WmiPrvSE", "dllhost", "conhost"
    };

    private static readonly string Windows = Folder(Environment.SpecialFolder.Windows);
    private static readonly string Profile = Folder(Environment.SpecialFolder.UserProfile);

    private static string Folder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder).TrimEnd('\\');

    // ---- Processes ----

    public static Risk Process(string name, IEnumerable<int> pids)
    {
        if (CriticalProcesses.Contains(name)) return Risk.Critical;
        var risk = ImportantProcesses.Contains(name) ? Risk.Important : Risk.Normal;
        foreach (int pid in pids)
        {
            var one = ProcessById(pid);
            if (one == Risk.Critical) return one;
            if (one > risk) risk = one;
        }
        return risk;
    }

    /// <summary>What Windows itself says about one process.</summary>
    public static Risk ProcessById(int pid)
    {
        if (pid <= 4) return Risk.Critical;
        using var handle = OpenProcess(0x1000 /* query limited information */, false, pid);
        if (handle.IsInvalid) return Risk.Important; // owned by the system or another account
        if (IsProcessCritical(handle, out bool critical) && critical) return Risk.Critical;
        var path = new StringBuilder(1024);
        int length = path.Capacity;
        if (QueryFullProcessImageNameW(handle, 0, path, ref length) &&
            Under(path.ToString(), Windows)) return Risk.Important;
        return ProcessIdToSessionId(pid, out uint session) && session == 0 ? Risk.Important : Risk.Normal;
    }

    // ---- Files and folders ----

    /// <summary>How dangerous it is to delete, move or rename this path.</summary>
    public static Risk Path(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return Risk.Important; }
        if (full.Length <= 2 || System.IO.Path.GetPathRoot(full + "\\") is { } root && root.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase))
            return Risk.Critical; // a whole drive

        var relative = full.Length > 3 && full[1] == ':' ? full[3..] : "";
        var first = relative.Split('\\')[0];
        var name = System.IO.Path.GetFileName(full);
        bool atRoot = relative.Length > 0 && !relative.Contains('\\');

        // Boot files, paging files, NTFS records and restore points on any drive.
        if (atRoot && (name.StartsWith('$') && !name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            name.ToLowerInvariant() is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys" or "bootmgr" or "bootnxt" or "boot" or "efi" or "recovery" or "system volume information"))
            return Risk.Critical;
        if (first.Equals("Boot", StringComparison.OrdinalIgnoreCase) || first.Equals("EFI", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)) return Risk.Critical;

        // Registry files of a user account.
        if (name.StartsWith("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) || name.StartsWith("UsrClass.dat", StringComparison.OrdinalIgnoreCase))
            return Risk.Critical;

        // The Windows folder: its core is off limits, the rest (temp files, logs) needs a yes.
        if (Under(full, Windows))
        {
            if (full.Equals(Windows, StringComparison.OrdinalIgnoreCase)) return Risk.Critical;
            var inside = full[(Windows.Length + 1)..].Split('\\')[0].ToLowerInvariant();
            if (inside is "temp" or "prefetch" or "logs" or "softwaredistribution" or "minidump" || inside.EndsWith(".dmp"))
                return Risk.Important;
            return Risk.Critical;
        }

        // Whole system containers: losing one breaks Windows or every installed program.
        foreach (var container in new[]
        {
            Folder(Environment.SpecialFolder.ProgramFiles), Folder(Environment.SpecialFolder.ProgramFilesX86),
            Folder(Environment.SpecialFolder.CommonApplicationData), System.IO.Path.GetDirectoryName(Profile) ?? "",
            Profile, System.IO.Path.Combine(Profile, "AppData"), Folder(Environment.SpecialFolder.LocalApplicationData),
            Folder(Environment.SpecialFolder.ApplicationData)
        })
            if (container.Length > 0 && full.Equals(container, StringComparison.OrdinalIgnoreCase)) return Risk.Critical;

        if (first.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase) || first.Equals("ProgramData", StringComparison.OrdinalIgnoreCase))
            return Risk.Important; // installed programs and their settings

        if (Under(full, Profile))
        {
            var parts = full.Length > Profile.Length ? full[(Profile.Length + 1)..].Split('\\') : [];
            // A personal folder itself (Documents, Desktop, ...) or an application's whole settings folder.
            if (parts.Length == 1 && Directory.Exists(full)) return Risk.Important;
            if (parts.Length == 3 && parts[0].Equals("AppData", StringComparison.OrdinalIgnoreCase) && Directory.Exists(full)) return Risk.Important;
            if (full.Contains(@"\AppData\Roaming\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) ||
                full.Contains(@"\AppData\Local\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase) && !full.Contains("Cache", StringComparison.OrdinalIgnoreCase) &&
                !full.Contains(@"\Temp", StringComparison.OrdinalIgnoreCase)) return Risk.Important;
        }

        if (System.IO.Path.GetExtension(name).ToLowerInvariant() is ".sys" or ".drv" or ".efi" or ".reg") return Risk.Important;
        try
        {
            if ((File.Exists(full) || Directory.Exists(full)) && (File.GetAttributes(full) & FileAttributes.System) != 0 &&
                !name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) && !name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
                return Risk.Important;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Risk.Important; }
        return Risk.Normal;
    }

    private static bool Under(string path, string folder) =>
        folder.Length > 0 && (path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>Last line of defence, called by the code that actually removes or moves things.</summary>
    public static void ThrowIfCritical(string path)
    {
        if (Path(path) == Risk.Critical)
            throw new IOException($"Windows needs this item, so CrispHaze will not change it: {path}");
    }

    // ---- Dialogs ----

    /// <summary>Checks the paths, explains a refusal, or asks before touching important ones.</summary>
    /// <returns>True when it is fine to go ahead.</returns>
    public static async Task<bool> ConfirmPaths(XamlRoot root, IReadOnlyList<string> paths, string action)
    {
        var (blocked, important) = await Task.Run(() =>
            (paths.FirstOrDefault(p => Path(p) == Risk.Critical), paths.Where(p => Path(p) == Risk.Important).Take(4).ToList()));
        if (blocked != null)
        {
            await Tell(root, "Blocked to protect Windows", $"{blocked}\n\nThis is a critical system file or folder. {action} it can stop Windows from working, so CrispHaze does not allow it.");
            return false;
        }
        if (important.Count == 0) return true;
        return await Ask(root, "Important file or folder",
            string.Join("\n", important) + $"\n\nThis is an important system, program or configuration item. {action} it can break Windows or an app. Do you wish to continue?");
    }

    public static Task<bool> Ask(XamlRoot root, string title, string message) => Show(root, title, message, "Continue");

    public static Task Tell(XamlRoot root, string title, string message) => Show(root, title, message, null);

    private static async Task<bool> Show(XamlRoot root, string title, string message, string? proceed)
    {
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = proceed ?? "",
            CloseButtonText = proceed == null ? "OK" : "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (COMException) { return false; } // another dialog is open: do nothing
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out uint session);
}
