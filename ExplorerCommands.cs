using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private readonly HashSet<string> _pinnedTools = new();
    private readonly Dictionary<string,string> _shortcuts = new();
    private static string CommandsPath => Path.Combine(ExplorerLibrary.Home, "commands.json");
    private sealed record ToolSettings(string[] Pinned, Dictionary<string,string> Keys);

    private void LoadCommandSettings()
    {
        if (!File.Exists(CommandsPath)) return;
        try
        {
            var settings = JsonSerializer.Deserialize<ToolSettings>(File.ReadAllText(CommandsPath))!;
            foreach (var title in settings.Pinned) _pinnedTools.Add(title);
            foreach (var (key, title) in settings.Keys) _shortcuts[key] = title;
        }
        catch (Exception ex) { ExplorerGlobalStatus.Text = ex.Message; }
    }

    private async Task CustomizeCommands(List<ExplorerDialogs.CommandPaletteItem> tools)
    {
        var select = new ComboBox { Header = "Command", ItemsSource = tools.Select(t => t.Title).Order().ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        var pin = new CheckBox { Content = "Show in the right-click menu" };
        var keys = new ComboBox { Header = "Ctrl + Shift +", ItemsSource = new[] { "None" }.Concat("ABCDEFGHIJKLMNOPQRSTUVWXYZ".Select(c => c.ToString())).ToList() };
        select.SelectionChanged += (_, _) =>
        {
            string name = (string)select.SelectedItem;
            pin.IsChecked = _pinnedTools.Contains(name);
            keys.SelectedItem = _shortcuts.FirstOrDefault(k => k.Value == name).Key ?? "None";
        };
        select.SelectedIndex = 0;
        var panel = new StackPanel { Spacing = 10, Width = 400, Children = { select, pin, keys, new TextBlock { Text = "Assigning a key replaces its previous binding." } } };
        if (await ToolDialog("Customize commands", panel, "Save").ShowAsync() != ContentDialogResult.Primary) return;
        var selected = (string)select.SelectedItem;
        if (pin.IsChecked == true) _pinnedTools.Add(selected);
        else _pinnedTools.Remove(selected);
        foreach (string key in _shortcuts.Where(k => k.Value == selected).Select(k => k.Key).ToList()) _shortcuts.Remove(key);
        if (keys.SelectedIndex > 0) _shortcuts[(string)keys.SelectedItem] = selected;
        Directory.CreateDirectory(ExplorerLibrary.Home);
        File.WriteAllText(CommandsPath, JsonSerializer.Serialize(new ToolSettings(_pinnedTools.ToArray(), _shortcuts)));
    }
}
