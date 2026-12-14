using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32.SafeHandles;
using Windows.UI.Text;
using static CleanApp.SystemData;

namespace CleanApp;

internal sealed record MemoryConsumer(string Name, int Count, long Bytes, int[] Pids, bool Protected, string IconPath = "");

internal static class MemoryManager
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "Memory Compression", "Secure System",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "cleanup"
    };

    internal static List<MemoryConsumer> TopConsumers(int limit = 25)
    {
        var grouped = new Dictionary<string, (long Bytes, List<int> Pids, string IconPath)>(StringComparer.OrdinalIgnoreCase);
        var processes = Process.GetProcesses();
        try
        {
            foreach (var proc in processes)
            {
                try
                {
                    if (proc.Id == 0) continue;
                    string name = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    long ws = proc.WorkingSet64;
                    if (ws <= 0) continue;
                    if (!grouped.TryGetValue(name, out var entry))
                    {
                        string icon = ApplicationsService.ResolveProcessIconPath(proc.Id, name, proc);
                        grouped[name] = entry = (0, [], icon);
                    }
                    else if (string.IsNullOrEmpty(entry.IconPath))
                    {
                        string icon = ApplicationsService.ResolveProcessIconPath(proc.Id, name, proc);
                        if (!string.IsNullOrEmpty(icon)) entry.IconPath = icon;
                    }
                    grouped[name] = (entry.Bytes + ws, entry.Pids, entry.IconPath);
                    entry.Pids.Add(proc.Id);
                }
                catch
                {
                    // Process exited or metadata inaccessible.
                }
            }
        }
        finally
        {
            foreach (var proc in processes) proc.Dispose();
        }

        return grouped
            .OrderByDescending(kv => kv.Value.Bytes)
            .Take(limit)
            .Select(kv => new MemoryConsumer(
                kv.Key,
                kv.Value.Pids.Count,
                kv.Value.Bytes,
                kv.Value.Pids.ToArray(),
                ProtectedProcesses.Contains(kv.Key),
                kv.Value.IconPath))
            .ToList();
    }

    internal static (int Killed, int Failed, string? Error) EndTask(int[] pids)
    {
        int killed = 0, failed = 0;
        string? error = null;
        foreach (int pid in pids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) continue;
                if (SafetyGuard.ProcessById(pid) == Risk.Critical) { failed++; error ??= "Windows needs this process"; continue; }
                proc.Kill();
                proc.WaitForExit(1500);
                killed++;
            }
            catch (ArgumentException)
            {
                // Process already exited.
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                failed++;
                error ??= ex.Message;
            }
        }
        return (killed, failed, error);
    }

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int SystemMemoryListInformation = 80;
    private const int MemoryEmptyWorkingSets = 2;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        internal uint LowPart;
        internal int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        internal uint PrivilegeCount;
        internal LUID Luid;
        internal uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle tokenHandle, bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

    private static void EnablePrivilege(string name)
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            if (!OpenProcessToken(current.Handle, TokenAdjustPrivileges | TokenQuery, out var token)) return;
            using (token)
            {
                if (!LookupPrivilegeValueW(null, name, out var luid)) return;
                var state = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SePrivilegeEnabled
                };
                AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch
        {
            // Continue best-effort if privilege adjustment fails.
        }
    }

    internal static (int TrimmedProcesses, bool SystemListsPurged) TrimAll()
    {
        EnablePrivilege("SeIncreaseQuotaPrivilege");
        EnablePrivilege("SeProfileSingleProcessPrivilege");

        int trimmed = 0;
        int selfId = Environment.ProcessId;
        var processes = Process.GetProcesses();
        try
        {
            foreach (var proc in processes)
            {
                try
                {
                    if (proc.Id <= 4 || proc.Id == selfId) continue;
                    IntPtr handle = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, proc.Id);
                    if (handle == IntPtr.Zero) continue;
                    try
                    {
                        if (K32EmptyWorkingSet(handle)) trimmed++;
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                catch
                {
                    // Skip protected or exited processes.
                }
            }
        }
        finally
        {
            foreach (var proc in processes) proc.Dispose();
        }

        bool systemPurged = false;
        try
        {
            int cmd = MemoryEmptyWorkingSets;
            if (NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int)) == 0)
                systemPurged = true;
            cmd = MemoryFlushModifiedList;
            if (NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int)) == 0)
                systemPurged = true;
            cmd = MemoryPurgeLowPriorityStandbyList;
            if (NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int)) == 0)
                systemPurged = true;
            cmd = MemoryPurgeStandbyList;
            if (NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int)) == 0)
                systemPurged = true;
        }
        catch
        {
            // Native system list purge unavailable.
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        using (var self = Process.GetCurrentProcess())
            K32EmptyWorkingSet(self.Handle);

        return (trimmed, systemPurged);
    }
}

public sealed partial class MainWindow
{
    private CancellationTokenSource? _memoryLoop;
    private bool _trimming;

    private void StopMemory()
    {
        _memoryLoop?.Cancel();
        _memoryLoop?.Dispose();
        _memoryLoop = null;
    }

    private async void ShowMemory()
    {
        StopMemory();
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _memoryLoop = source;
        var token = source.Token;

        while (!token.IsCancellationRequested && MemoryPage.Visibility == Visibility.Visible)
        {
            await RefreshMemoryOnce(token);
            try { await Task.Delay(Math.Max(1000, AppSettingsStore.Current.LiveRefreshMs), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RefreshMemoryOnce(CancellationToken token)
    {
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var physical = Physical();
                var page = PageFile();
                var working = WorkingSet();
                var consumers = MemoryManager.TopConsumers(25);
                return (physical, page, working, consumers);
            }, token);
            if (token.IsCancellationRequested || _lifetime.IsCancellationRequested) return;

            var ram = snapshot.physical;
            var page = snapshot.page;
            var working = snapshot.working;

            MemoryConsumed.Text = $"{Size(ram.Used)} of {Size(ram.Total)} consumed";
            MemoryPercent.Text = $"{ram.Percent:0.0}%";
            MemoryBar.Value = Math.Clamp(ram.Percent, 0, 100);
            string commitInfo = ram.Details.Count > 0
                ? string.Join("   ·   ", ram.Details.Select(d => $"{d.Label}: {d.Value}"))
                : "";
            MemoryBreakdown.Text = $"{Size(ram.Free)} available" +
                (commitInfo.Length > 0 ? $"   ·   {commitInfo}" : "") +
                (page.Total > 0 ? $"   ·   Pagefile: {Size(page.Used)} / {Size(page.Total)}" : "");

            DrawMemoryConsumers(snapshot.consumers);
            DrawMemoryDetails(ram, page, working);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!token.IsCancellationRequested)
                MemoryConsumed.Text = "Unable to read memory information";
        }
    }

    private void DrawMemoryConsumers(List<MemoryConsumer> consumers)
    {
        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(MemoryPage.XamlRoot) as Button;
        var previous = focused?.Tag as MemoryConsumer;
        Button? restore = null;
        if (consumers.Count == 0)
        {
            _memoryRows.Clear();
            MemoryProcessRows.Children.Clear();
            if (previous != null) KeyboardFocus.Move(MemoryConsumersTab);
            MemoryProcessRows.Children.Add(Text("No active processes reported.", true));
            return;
        }

        // Rows are kept per process name and updated in place on each refresh. Rebuilding
        // 25 cards (each with a templated button) every tick stalled the UI thread.
        var cards = new List<UIElement>(consumers.Count);
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in consumers)
        {
            if (!_memoryRows.TryGetValue(item.Name, out var row))
                _memoryRows[item.Name] = row = CreateMemoryRow(item);
            UpdateMemoryRow(row, item);
            current.Add(item.Name);
            cards.Add(row.Card);
            if (previous != null && previous.Name == item.Name && previous.Pids.Order().SequenceEqual(item.Pids.Order()))
                restore = row.EndButton;
        }
        foreach (var stale in _memoryRows.Keys.Where(name => !current.Contains(name)).ToList())
            _memoryRows.Remove(stale);

        var children = MemoryProcessRows.Children;
        bool unchanged = children.Count == cards.Count;
        for (int i = 0; unchanged && i < cards.Count; i++)
            unchanged = ReferenceEquals(children[i], cards[i]);
        if (!unchanged)
        {
            children.Clear();
            foreach (var card in cards) children.Add(card);
        }

        if (previous == null || (unchanged && restore != null && ReferenceEquals(restore, focused))) return;
        if (!KeyboardFocus.Move(restore)) KeyboardFocus.Move(MemoryConsumersTab);
    }

    private sealed class MemoryRow(Border card, Grid grid, Border icon, TextBlock name, TextBlock count, TextBlock size, Button endButton, string iconPath)
    {
        public Border Card { get; } = card;
        public Grid Grid { get; } = grid;
        public Border Icon { get; set; } = icon;
        public TextBlock Name { get; } = name;
        public TextBlock Count { get; } = count;
        public TextBlock Size { get; } = size;
        public Button EndButton { get; } = endButton;
        public string IconPath { get; set; } = iconPath;
    }

    private readonly Dictionary<string, MemoryRow> _memoryRows = new(StringComparer.OrdinalIgnoreCase);

    private MemoryRow CreateMemoryRow(MemoryConsumer item)
    {
        var grid = Columns(38, -1, 0, 0);
        grid.ColumnSpacing = 12;

        var iconBadge = CreateAppIconBadge(item.IconPath, "\uE756");

        var namePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var nameText = Text(item.Name);
        nameText.FontWeight = new FontWeight { Weight = 600 };
        namePanel.Children.Add(nameText);
        var countText = Text("", true, 12);
        namePanel.Children.Add(countText);

        var sizeText = Text("");
        sizeText.FontWeight = new FontWeight { Weight = 600 };
        sizeText.VerticalAlignment = VerticalAlignment.Center;
        sizeText.Margin = new Thickness(0, 0, 6, 0);

        var endButton = new Button
        {
            Content = "End task",
            Padding = new Thickness(12, 4, 12, 4)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(endButton, $"End task for {item.Name}");
        if (item.Protected)
            ToolTipService.SetToolTip(endButton, "Protected system process");
        else
            ToolTipService.SetToolTip(endButton, $"End {item.Name}");

        endButton.Click += async (_, _) =>
        {
            if (endButton.Tag is not MemoryConsumer target) return;
            var risk = await Task.Run(() => SafetyGuard.Process(target.Name, target.Pids));
            if (risk == Risk.Critical)
            {
                await SafetyGuard.Tell(Navigation.XamlRoot, "Blocked to protect Windows",
                    $"{target.Name} is a critical system process. Ending it can crash Windows with a blue screen, so CleanApp does not allow it.");
                return;
            }
            if (risk == Risk.Important && !await SafetyGuard.Ask(Navigation.XamlRoot, $"End {target.Name}?",
                    "This is an important system process. Ending it can make Windows unstable, sign you out or lose unsaved work. Do you wish to continue?"))
                return;
            endButton.IsEnabled = false;
            var outcome = await Task.Run(() => MemoryManager.EndTask(target.Pids));
            if (_lifetime.IsCancellationRequested) return;
            if (outcome.Failed > 0 && outcome.Killed == 0)
                TrimStatus.Text = $"Could not end {target.Name}: {outcome.Error ?? "Access denied"}";
            else if (outcome.Killed > 0)
                TrimStatus.Text = $"Ended {target.Name}" + (outcome.Failed > 0 ? $" ({outcome.Failed} process could not be closed)" : "");
            await RefreshMemoryOnce(_memoryLoop?.Token ?? _lifetime.Token);
        };

        Place(grid, iconBadge, namePanel, sizeText, endButton);
        return new MemoryRow(CreateSpacedCardBorder(grid), grid, iconBadge, nameText, countText, sizeText, endButton, item.IconPath);
    }

    private void UpdateMemoryRow(MemoryRow row, MemoryConsumer item)
    {
        row.Name.Text = item.Name;
        row.Count.Text = item.Count > 1 ? $"({item.Count})" : "";
        row.Count.Visibility = item.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        row.Size.Text = Size(item.Bytes);
        row.EndButton.Tag = item;
        // Critical processes stay clickable so the button can explain why they are not ended.
        row.EndButton.IsEnabled = !_trimming;
        if (row.IconPath != item.IconPath)
        {
            var badge = CreateAppIconBadge(item.IconPath, "\uE756");
            row.Grid.Children.Remove(row.Icon);
            Grid.SetColumn(badge, 0);
            row.Grid.Children.Insert(0, badge);
            row.Icon = badge;
            row.IconPath = item.IconPath;
        }
    }

    private void DrawMemoryDetails(Meter ram, Meter page, Meter working)
    {
        MemoryDetailsPanel.Children.Clear();
        void AddGroup(string title, Meter meter)
        {
            var heading = Text(title, false, 15);
            heading.FontWeight = new FontWeight { Weight = 600 };
            heading.Foreground = Brush("AccentTextFillColorPrimaryBrush");
            heading.Margin = new Thickness(0, 8, 0, 2);
            MemoryDetailsPanel.Children.Add(heading);

            void AddRow(string label, string value)
            {
                var row = Columns(-0.4, -0.6);
                row.Padding = new Thickness(0, 3, 0, 3);
                Place(row, Text(label, true, 13), Text(value, false, 13));
                MemoryDetailsPanel.Children.Add(row);
            }

            if (meter.Total > 0)
            {
                AddRow("Usage", $"{meter.Percent:0.0}%");
                AddRow("In use", Size(meter.Used));
                AddRow("Total", Size(meter.Total));
            }
            foreach (var d in meter.Details)
                if (d.Value.Length > 0) AddRow(d.Label, d.Value);
        }

        AddGroup("Physical memory", ram);
        AddGroup("Pagefile", page);
        AddGroup("System working set", working);
    }

    private void MemoryTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (MemoryConsumersPanel == null || MemoryDetailsPanel == null) return;
        bool showConsumers = sender.SelectedItem == MemoryConsumersTab;
        MemoryConsumersPanel.Visibility = showConsumers ? Visibility.Visible : Visibility.Collapsed;
        MemoryDetailsPanel.Visibility = showConsumers ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void TrimMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_trimming) return;
        _trimming = true;
        TrimMemoryButton.IsEnabled = false;
        TrimMemoryLabel.Text = "Trimming…";
        // Purging the standby list needs administrator rights; without them only your own programs are trimmed.
        TrimStatus.Text = AppEnvironment.IsElevated ? "Trimming working sets and purging standby memory…" : "Trimming your programs' memory…";

        try
        {
            var before = Physical();
            var result = await Task.Run(() =>
            {
                var outcome = MemoryManager.TrimAll();
                Thread.Sleep(200);
                var after = Physical();
                return (outcome, after);
            });
            if (_lifetime.IsCancellationRequested) return;

            long freed = Math.Max(0, before.Used - result.after.Used);
            TrimStatus.Text = freed > 0
                ? $"Trimmed memory   ·   Freed {Size(freed)} ({Size(result.after.Used)} of {Size(result.after.Total)} consumed)"
                : $"Memory trimmed to maximum extent ({Size(result.after.Used)} of {Size(result.after.Total)} consumed)";

            await RefreshMemoryOnce(_memoryLoop?.Token ?? _lifetime.Token);
        }
        finally
        {
            _trimming = false;
            if (!_lifetime.IsCancellationRequested)
            {
                TrimMemoryLabel.Text = "Trim memory";
                TrimMemoryButton.IsEnabled = true;
            }
        }
    }
}
