using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace CrispHaze;

// Theme brushes for elements built in code. Application.Current.Resources[key] always
// returns the brush for the *Windows* app theme, so with the in-app theme set to Dark on
// a Light Windows (or the reverse) code-built text came out dark-on-dark / light-on-light.
// This resolves the brush for the theme the window is actually showing.
internal static class ThemeBrushes
{
    private static readonly Dictionary<(ElementTheme, string), Brush> Cache = new();

    internal static FrameworkElement? Root { get; set; }

    internal static ElementTheme ActualTheme =>
        Root?.RequestedTheme is ElementTheme.Light or ElementTheme.Dark ? Root.RequestedTheme
        : Root?.ActualTheme is ElementTheme.Light or ElementTheme.Dark ? Root.ActualTheme
        : Application.Current.RequestedTheme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light;

    private static readonly Windows.UI.ViewManagement.AccessibilitySettings Accessibility = new();

    internal static bool HighContrast => Accessibility.HighContrast;

    internal static Brush Get(string key)
    {
        // Never cached: the high-contrast palette can change while the app runs.
        if (HighContrast)
            return Find(Application.Current.Resources, ["HighContrast"], key) ?? (Brush)Application.Current.Resources[key];

        var theme = ActualTheme;
        if (Cache.TryGetValue((theme, key), out var cached)) return cached;
        var resources = Application.Current.Resources;
        var brush = Find(resources, theme == ElementTheme.Dark ? ["Dark", "Default"] : ["Light"], key)
            ?? (Brush)resources[key];
        Cache[(theme, key)] = brush;
        return brush;
    }

    private static Brush? Find(ResourceDictionary dictionary, string[] themeKeys, string key)
    {
        foreach (var themeKey in themeKeys)
            if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themed) &&
                themed is ResourceDictionary themedDictionary &&
                themedDictionary.TryGetValue(key, out var value) && value is Brush brush)
                return brush;
        foreach (var merged in dictionary.MergedDictionaries)
            if (Find(merged, themeKeys, key) is { } found) return found;
        return null;
    }
}
