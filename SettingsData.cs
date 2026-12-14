using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace CrispHaze;

internal enum AppThemeChoice
{
    System = 0,
    Light = 1,
    Dark = 2
}

internal enum AppBackdropChoice
{
    AccentTint = 0,
    Mica = 1,
    MicaAlt = 2,
    Acrylic = 3
}

internal sealed class AppSettingsData
{
    public AppThemeChoice Theme { get; set; } = AppThemeChoice.System;
    public AppBackdropChoice Backdrop { get; set; } = AppBackdropChoice.AccentTint;
    public bool UseAccentTint { get; set; } = true;
    public bool ExpandSidebarOnLaunch { get; set; } = false;
    public string DefaultTab { get; set; } = "Dashboard";
    public int LiveRefreshMs { get; set; } = 2000;
    public bool ShowHiddenFiles { get; set; } = false;
    public bool EnableBackgroundAutomation { get; set; } = true;
    public bool ShowAutomationAlerts { get; set; } = true;
    public bool HideAdminTip { get; set; }
}

internal static class AppSettingsStore
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "CrispHaze";
    private static readonly string[] OldRunValueNames = ["CleanApp", "Clearview"];

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static AppSettingsData? _cached;

    internal static string DataDirectory => AppEnvironment.DataDirectory;

    private static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    internal static AppSettingsData Current
    {
        get
        {
            if (_cached != null) return _cached;
            lock (Gate)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(SettingsPath))
                    {
                        var loaded = JsonSerializer.Deserialize<AppSettingsData>(File.ReadAllText(SettingsPath), JsonOpts);
                        if (loaded != null)
                        {
                            _cached = loaded;
                            return _cached;
                        }
                    }
                }
                catch { }
                _cached = new AppSettingsData();
                return _cached;
            }
        }
    }

    internal static void Save()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Current, JsonOpts));
            }
            catch { }
        }
    }

    internal static void ResetToDefaults()
    {
        lock (Gate)
        {
            _cached = new AppSettingsData();
            Save();
        }
    }

    // Declared in Package.appxmanifest for the Store build.
    private const string StartupTaskId = "CrispHazeStartup";

    internal static async Task<bool> IsLaunchAtStartupEnabledAsync()
    {
        try
        {
            if (AppEnvironment.IsPackaged)
            {
                var task = await Windows.ApplicationModel.StartupTask.GetAsync(StartupTaskId);
                return task.State is Windows.ApplicationModel.StartupTaskState.Enabled or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
            }
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey);
            return new[] { RunValueName }.Concat(OldRunValueNames).Any(name => key?.GetValue(name) is string s && !string.IsNullOrWhiteSpace(s));
        }
        catch (Exception ex) { AppLog.Error(ex, "Read startup setting"); return false; }
    }

    /// <summary>Returns null on success, otherwise a sentence that says why Windows did not apply the change.</summary>
    internal static async Task<string?> SetLaunchAtStartupAsync(bool enable)
    {
        try
        {
            if (AppEnvironment.IsPackaged)
            {
                var task = await Windows.ApplicationModel.StartupTask.GetAsync(StartupTaskId);
                if (!enable)
                {
                    task.Disable();
                    return null;
                }
                var state = await task.RequestEnableAsync();
                return state is Windows.ApplicationModel.StartupTaskState.Enabled or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy
                    ? null
                    : "Windows is blocking this. Turn it on in Settings > Apps > Startup.";
            }

            using var key = Registry.CurrentUser.CreateSubKey(RunSubKey);
            if (key == null) return "Could not update Windows startup.";
            if (enable)
            {
                string exe = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(exe)) return "Could not update Windows startup.";
                key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else key.DeleteValue(RunValueName, throwOnMissingValue: false);
            foreach (var old in OldRunValueNames) key.DeleteValue(old, throwOnMissingValue: false);
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "Change startup setting");
            return "Could not update Windows startup.";
        }
    }
}
