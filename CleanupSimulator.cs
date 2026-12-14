using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CrispHaze;

internal sealed record CleanupSimulation(
    List<CleanupItem> Safe,
    List<(CleanupItem Item, string Reason)> Flagged,
    long FreeBytes,
    long TotalBytes)
{
    public long Reclaim => Safe.Sum(i => i.Bytes);
}

// Works out what a cleanup would do without touching any file.
internal static class CleanupSimulator
{
    internal static CleanupSimulation Run(IReadOnlyList<CleanupItem> items, CancellationToken token)
    {
        var flags = Dependencies.Check(items.Select(i => i.Path).ToList(), token);
        var safe = new List<CleanupItem>();
        var flagged = new List<(CleanupItem, string)>();
        foreach (var item in items)
        {
            if (flags.TryGetValue(item.Path, out var reason)) flagged.Add((item, reason));
            else safe.Add(item);
        }
        long free = 0, total = 0;
        if (items.Count > 0)
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(items[0].Path)!);
                free = drive.AvailableFreeSpace;
                total = drive.TotalSize;
            }
            catch (Exception e) when (StorageReader.Unavailable(e) || e is ArgumentException) { }
        }
        return new(safe, flagged, free, total);
    }

    private static TextBlock Line(string text, bool secondary = false, double size = 14, bool bold = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        if (secondary) block.Foreground = ThemeBrushes.Get("TextFillColorSecondaryBrush");
        if (bold) block.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return block;
    }

    private static Grid Pair(string left, string right, bool secondary = false)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var a = Line(left, secondary, 13);
        a.TextWrapping = TextWrapping.NoWrap;
        a.TextTrimming = TextTrimming.CharacterEllipsis;
        var b = Line(right, secondary, 13);
        Grid.SetColumn(b, 1);
        grid.Children.Add(a);
        grid.Children.Add(b);
        return grid;
    }

    internal static FrameworkElement Render(CleanupSimulation simulation)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(Line($"Cleaning up frees about {SystemData.Size(simulation.Reclaim)}", size: 20, bold: true));
        if (simulation.TotalBytes > 0)
            panel.Children.Add(Line($"Free space goes from {SystemData.Size(simulation.FreeBytes)} to {SystemData.Size(simulation.FreeBytes + simulation.Reclaim)} " +
                $"once the files leave Recovery.", secondary: true, size: 13));

        var heading = Line("By category", bold: true);
        heading.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(heading);
        foreach (var group in simulation.Safe.GroupBy(i => i.Category).OrderByDescending(g => g.Sum(i => i.Bytes)))
            panel.Children.Add(Pair($"{group.Key}  ·  {group.Count():N0} files", SystemData.Size(group.Sum(i => i.Bytes))));

        if (simulation.Flagged.Count > 0)
        {
            var warn = Line($"Left out: {simulation.Flagged.Count:N0} files other apps may need ({SystemData.Size(simulation.Flagged.Sum(f => f.Item.Bytes))})", bold: true);
            warn.Margin = new Thickness(0, 10, 0, 0);
            warn.Foreground = ThemeBrushes.Get("SystemFillColorCautionBrush");
            panel.Children.Add(warn);
            foreach (var (item, reason) in simulation.Flagged.Take(8))
                panel.Children.Add(Pair(item.Name, reason, secondary: true));
            if (simulation.Flagged.Count > 8)
                panel.Children.Add(Line($"and {simulation.Flagged.Count - 8:N0} more", secondary: true, size: 13));
        }
        var note = Line("This is an estimate. Nothing has been deleted.", secondary: true, size: 12);
        note.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(note);
        return new ScrollViewer { Content = panel, MaxHeight = 440, Padding = new Thickness(0, 0, 12, 0) };
    }
}
