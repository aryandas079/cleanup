using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace CleanApp;

/// <summary>How the app is running: from a Store (MSIX) package or a plain folder, elevated or not.</summary>
internal static class AppEnvironment
{
    private const int AppModelErrorNoPackage = 15700;

    public static bool IsPackaged { get; } = DetectPackage();

    public static bool IsElevated { get; } = DetectElevation();

    /// <summary>
    /// Where the app keeps its own files. A packaged app uses its package data folder: writes to
    /// %LOCALAPPDATA% are redirected there anyway, and other programs (Explorer) can only open the real path.
    /// </summary>
    public static string DataDirectory { get; } = IsPackaged
        ? Windows.Storage.ApplicationData.Current.LocalFolder.Path
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanApp");

    /// <summary>
    /// Recovery folder for the system drive. Package data is deleted on uninstall, so a packaged app
    /// keeps recoverable files in the user profile, where uninstalling cannot destroy them.
    /// </summary>
    public static string SystemRecoveryDirectory { get; } = IsPackaged
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cleanup", "Recovery")
        : Path.Combine(DataDirectory, "Recovery");

    /// <summary>Offered only outside a package: elevating a Store package needs a capability it does not declare.</summary>
    public static bool CanRestartElevated => !IsPackaged && !IsElevated;

    /// <summary>Starts an elevated copy. Returns false if the person declines the Windows prompt.</summary>
    public static bool RestartElevated(params string[] arguments)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            if (Process.Start(start) == null) return false;
            Microsoft.UI.Xaml.Application.Current.Exit();
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private static bool DetectPackage()
    {
        int length = 0;
        return GetCurrentPackageFullName(ref length, null) != AppModelErrorNoPackage;
    }

    private static bool DetectElevation()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (System.Security.SecurityException) { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);
}
