using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace CleanApp;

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
}

internal static class AppSettingsStore
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "CleanApp";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static AppSettingsData? _cached;

    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CleanApp");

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

    internal static bool IsLaunchAtStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKey);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    internal static bool SetLaunchAtStartup(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunSubKey);
            if (key == null) return false;
            if (enable)
            {
                string exe = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(exe)) return false;
                key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch { return false; }
    }
}
