using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using static CrispHaze.SystemData;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource _lifetime = new();
    private bool _started;
    private readonly Dictionary<string, Action<Meter>> _meters = new();
    private static Brush Brush(string key) => ThemeBrushes.Get(key);
    private static TextBlock Text(string value, bool secondary = false, double size = 14)
    {
        var text = new TextBlock { Text = value, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
        if (secondary) text.Foreground = Brush("TextFillColorSecondaryBrush");
        return text;
    }
    private static FontIcon Icon(string glyph, double size = 16) => new()
    {
        Glyph = glyph, FontSize = size, Foreground = Brush("AccentTextFillColorPrimaryBrush")
    };
    private static Grid Columns(params double[] widths)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        foreach (var width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0 ? new GridLength(-width, GridUnitType.Star)
                : width == 0 ? GridLength.Auto : new GridLength(width) });
        return grid;
    }
    private static void Place(Grid grid, params FrameworkElement[] children)
    {
        for (int i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
    }
    private Button RowButton(FrameworkElement content)
    {
        return new Button { Style = (Style)PageBackground.Resources["SummaryButton"], Content = content };
    }

    private static string Percent(double value) =>
        value > 0 && value < 0.1 ? "<0.1%" : $"{value:0.#}%";

    private void Dashboard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 850;
        Grid.SetColumn(ResourcesColumn, wide ? 1 : 0);
        Grid.SetRow(ResourcesColumn, wide ? 0 : 1);
        RightColumn.Width = new GridLength(wide ? 0.92 : 0, GridUnitType.Star);
    }

    private async void Dashboard_Loaded(object sender, RoutedEventArgs args)
    {
        if (_started) return;
        _started = true;
        var items = new (string Name, string Icon)[]
        {
            ("CPU", "\uE950"), ("GPU", "\uE8B9"), ("RAM", "\uEEA0"), ("Storage", "\uEDA2"),
            ("Display", "\uE7F4"), ("Motherboard", "\uE964"), ("Wi-Fi / Ethernet", "\uE701"),
            ("Bluetooth", "\uE702"), ("Windows", "\uE782")
        };
        var readers = new List<Task>();
        using var gate = new SemaphoreSlim(3);
        foreach (var item in items)
        {
            var grid = Columns(130, -1, 12);
            grid.ColumnSpacing = 16;
            var summary = Text("Reading…", true, 13);
            summary.HorizontalAlignment = HorizontalAlignment.Left;
            var label = Text(item.Name, false, 13);
            label.FontWeight = new FontWeight { Weight = 500 };
            var arrow = Icon("\uE76C", 10);
            arrow.Foreground = Brush("TextFillColorSecondaryBrush");
            Place(grid, label, summary, arrow);
            var button = RowButton(grid);
            button.IsEnabled = false;
            button.MinHeight = 38;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetRow(button, HardwareRows.RowDefinitions.Count);
            HardwareRows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 36 });
            HardwareRows.Children.Add(button);
            readers.Add(LoadSection(item.Name, button, summary, gate));
        }
        foreach (var name in new[] { "Physical memory", "Pagefile", "System working set" })
            _meters[name] = AddMeter(MemoryRows, name, false);
        await Task.Delay(50);
        _ = RefreshReadings(_lifetime.Token);
        _ = LoadSoftware();
        await Task.WhenAll(readers);
    }

    private async Task LoadSection(string name, Button button, TextBlock summary, SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        try
        {
            if (_lifetime.IsCancellationRequested) return;
            var section = await Task.Run(() => Hardware(name));
            if (_lifetime.IsCancellationRequested) return;
            summary.Text = section.Summary;
            ToolTipService.SetToolTip(button, section.Summary);
            button.Click += async (_, _) => await Details(name, section.Details);
        }
        catch (Exception)
        {
            summary.Text = "Unavailable";
            button.Click += async (_, _) => await Details(name, []);
        }
        finally
        {
            gate.Release();
            if (!_lifetime.IsCancellationRequested) button.IsEnabled = true;
        }
    }

    private Action<Meter> AddMeter(StackPanel parent, string name, bool disk)
    {
        if (disk) return AddDisk(parent, name);
        var panel = new StackPanel { Spacing = 3, Margin = new Thickness(0, 5, 0, 5) };
        var header = Columns(145, -1, 12);
        header.ColumnSpacing = 14;
        var value = Text("Reading…", true, 13);
        var title = Text(name, false, 13);
        title.FontWeight = new FontWeight { Weight = 500 };
        var arrow = Icon("\uE76C", 10);
        arrow.Foreground = Brush("TextFillColorSecondaryBrush");
        Place(header, title, value, arrow);
        panel.Children.Add(header);
        var model = Text("", true, 12);
        model.Margin = new Thickness(159, 0, 0, 0);
        model.Visibility = Visibility.Collapsed;
        panel.Children.Add(model);
        var button = RowButton(panel);
        button.IsEnabled = false;
        parent.Children.Add(button);
        Meter? current = null;
        button.Click += async (_, _) =>
        {
            if (current == null) return;
            var m = current;
            List<Detail> details = [];
            if (m.Total > 0)
            {
                bool system = m.Name == "System working set";
                details.Add(new(system ? "Share of physical RAM" : "Usage", Percent(m.Percent)));
                details.Add(new("In use", Size(m.Used)));
                if (!system) details.Add(new("Available", Size(m.Free)));
                details.Add(new(system ? "Total physical RAM" : disk ? "Total mounted capacity" : "Total", Size(m.Total)));
            }
            details.AddRange(m.Details);
            await Details(m.Name, details);
        };
        return m =>
        {
            current = m;
            button.IsEnabled = true;
            if (disk)
            {
                var parts = m.Name.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                title.Text = parts.Length > 1 && parts[1].Contains(':')
                    ? $"{parts[0]}  ({parts[1]})" : parts[0];
                model.Text = m.Details.FirstOrDefault(d => d.Label == "Model")?.Value ?? "";
                model.Visibility = model.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            else title.Text = m.Name;
            value.Text = m.Total == 0 ? disk ? "No mounted volume" : "Unavailable"
                : disk ? $"{Size(m.Free)} free of {Size(m.Total)}"
                : $"{Size(m.Used)}   ·   {Percent(m.Percent)}";
            ToolTipService.SetToolTip(button, m.Name + "   " + value.Text);
        };
    }

    private Action<Meter> AddDisk(StackPanel parent, string name)
    {
        var layout = Columns(30, -1, 12);
        layout.ColumnSpacing = 12;
        var driveIcon = Icon("\uEDA2", 22);
        var contents = new StackPanel { Spacing = 6, Margin = new Thickness(0, 7, 0, 7) };
        var title = Text(name, false, 14);
        var progress = new ProgressBar { Maximum = 100, Height = 8, IsHitTestVisible = false };
        var value = Text("Reading…", true, 13);
        contents.Children.Add(title);
        contents.Children.Add(progress);
        contents.Children.Add(value);
        var arrow = Icon("\uE76C", 10);
        arrow.Foreground = Brush("TextFillColorSecondaryBrush");
        Place(layout, driveIcon, contents, arrow);
        var button = RowButton(layout);
        button.IsEnabled = false;
        parent.Children.Add(button);
        Meter? current = null;
        button.Click += async (_, _) =>
        {
            if (current is not Meter meter) return;
            var details = new List<Detail>();
            if (meter.Total > 0)
            {
                details.Add(new("Used", Size(meter.Used)));
                details.Add(new("Free", Size(meter.Free)));
                details.Add(new("Capacity", Size(meter.Total)));
                details.Add(new("Usage", $"{meter.Percent:0.0}%"));
            }
            details.AddRange(meter.Details);
            await Details(meter.Name, details);
        };
        return meter =>
        {
            current = meter;
            button.IsEnabled = true;
            title.Text = meter.Name;
            value.Text = meter.Total > 0 ? $"{Size(meter.Free)} free of {Size(meter.Total)}" : "No mounted volume";
            progress.Visibility = meter.Total > 0 ? Visibility.Visible : Visibility.Collapsed;
            progress.Value = Math.Clamp(meter.Percent, 0, 100);
            ToolTipService.SetToolTip(button, $"{meter.Name} · {value.Text}");
        };
    }

    private async Task RefreshReadings(CancellationToken token)
    {
        int tick = 0;
        List<(string Name, Action<Meter> Show)> disks = [];
        while (!token.IsCancellationRequested)
        {
            if (Dashboard.Visibility == Visibility.Visible && AppWindow.IsVisible)
            {
                var ram = Physical();
                _meters[ram.Name](ram);
                MemoryTotal.Text = $"{Size(ram.Free)} available";
                if (tick % 5 == 0)
                {
                    var values = await Task.Run(() => new[] { PageFile(), WorkingSet() });
                    if (token.IsCancellationRequested) return;
                    foreach (var m in values) _meters[m.Name](m);
                }
                if (tick % 15 == 0)
                {
                    try
                    {
                        var drives = await Task.Run(() => DiskData.Read());
                        if (token.IsCancellationRequested) return;
                        if (drives.Count == 0 || !disks.Select(d => d.Name).SequenceEqual(drives.Select(d => d.Name)))
                        {
                            DiskRows.Children.Clear();
                            disks.Clear();
                            foreach (var d in drives) disks.Add((d.Name, AddMeter(DiskRows, d.Name, true)));
                            if (drives.Count == 0) DiskRows.Children.Add(Text("No drives reported", true));
                        }
                        for (int i = 0; i < drives.Count; i++) disks[i].Show(drives[i]);
                        long total = drives.Sum(d => d.Total);
                        StorageTotal.Text = total > 0 ? $"{Size(drives.Sum(d => d.Free))} free" : "";
                        var low = drives.FirstOrDefault(d => d.Total > 0 && d.Percent >= 90);
                        TipsSummary.Text = low == null ? "Review large files and folders, starting with old installers and downloads."
                            : $"{low.Name} is {low.Percent:0}% full. Review older downloads and backups.";
                    }
                    catch (Exception)
                    {
                        disks.Clear();
                        DiskRows.Children.Clear();
                        DiskRows.Children.Add(Text("Disk details unavailable", true));
                    }
                }
                tick++;
            }
            else tick = 0;
            try { await Task.Delay(2000, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task Details(string title, List<Detail> details)
    {
        double dialogWidth = Math.Max(320, Math.Min(980, Dashboard.XamlRoot.Size.Width - 48));
        double contentWidth = Math.Max(240, dialogWidth - 76);
        var body = new StackPanel { Spacing = 0, Width = contentWidth, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (details.Count == 0) body.Children.Add(Text("Windows did not report this information.", true));
        foreach (var field in details)
        {
            if (field.Value.Length == 0)
            {
                var heading = Text(field.Label, false, 16);
                heading.FontWeight = new FontWeight { Weight = 600 };
                heading.Foreground = Brush("AccentTextFillColorPrimaryBrush");
                heading.Margin = new Thickness(0, 22, 0, 10);
                heading.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(heading);
                continue;
            }
            var grid = Columns(-0.34, -0.66);
            grid.HorizontalAlignment = HorizontalAlignment.Stretch;
            grid.ColumnSpacing = 24;
            grid.Padding = new Thickness(0, 7, 0, 7);
            var label = Text(field.Label, true, 14);
            var value = Text(field.Value, false, 14);
            label.VerticalAlignment = value.VerticalAlignment = VerticalAlignment.Top;
            label.TextTrimming = value.TextTrimming = TextTrimming.None;
            label.TextWrapping = value.TextWrapping = TextWrapping.Wrap;
            value.IsTextSelectionEnabled = true;
            Place(grid, label, value);
            body.Children.Add(grid);
        }
        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            XamlRoot = Dashboard.XamlRoot, Title = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 20, FontWeight = new FontWeight { Weight = 600 } }, CloseButtonText = "Close",
            Content = new ScrollViewer { Content = body, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0, 0, 12, 0),
                Height = FixedDialogHeight(), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
        };
        dialog.Loaded += (_, _) =>
        {
            Border? FindBackground(DependencyObject node)
            {
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                {
                    var child = VisualTreeHelper.GetChild(node, i);
                    if (child is Border { Name: "BackgroundElement" } border) return border;
                    var found = FindBackground(child);
                    if (found != null) return found;
                }
                return null;
            }
            if (FindBackground(dialog) is Border background)
            {
                background.MaxWidth = dialogWidth;
                background.Width = dialogWidth;
            }
        };
        await dialog.ShowAsync();
    }

    // Dialogs that update in place keep one height for their whole life, so they do not jump as values change.
    private double FixedDialogHeight() => Math.Clamp(PageBackground.ActualHeight - 208, 160, 560);

    private async void Telemetry_Click(object sender, RoutedEventArgs args)
    {
        // Fixed size: every row has a fixed height and the values never wrap, so the dialog does not resize as readings change.
        var body = new StackPanel { Spacing = 12, Width = 380, Height = 230 };
        var values = new List<TextBlock>();
        foreach (var label in new[] { "CPU", "Memory", "Disk", "Network", "GPU · busiest engine" })
        {
            var row = Columns(150, -1);
            row.Height = 26;
            var value = Text("Sampling…");
            value.TextWrapping = TextWrapping.NoWrap;
            value.TextTrimming = TextTrimming.CharacterEllipsis;
            value.HorizontalAlignment = HorizontalAlignment.Right;
            value.VerticalAlignment = VerticalAlignment.Center;
            values.Add(value);
            Place(row, Text(label, true, 13), value);
            body.Children.Add(row);
        }
        var status = Text("Reading system counters…", true, 12);
        status.TextWrapping = TextWrapping.NoWrap;
        status.Height = 20;
        body.Children.Add(status);
        var dialog = new ContentDialog { RequestedTheme = ThemeBrushes.ActualTheme, XamlRoot = Dashboard.XamlRoot, Title = "Live telemetry", Content = body, CloseButtonText = "Close", Width = 440 };
        using var token = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var sampling = Sample();
        await dialog.ShowAsync();
        token.Cancel();
        await sampling;

        async Task Sample()
        {
            var source = new PerformanceData();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var data = await Task.Run(source.Sample);
                    if (token.IsCancellationRequested) return;
                    values[0].Text = data.Cpu;
                    values[1].Text = data.Memory;
                    values[2].Text = data.Disk;
                    values[3].Text = data.Network;
                    values[4].Text = data.Gpu;
                    status.Text = $"Updated {DateTime.Now:T}";
                }
                catch (Exception) { status.Text = "Could not read counters. Retrying…"; }
                try { await Task.Delay(1000, token.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
