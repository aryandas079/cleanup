using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static CrispHaze.SystemData;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _healthLoop;
    private CancellationTokenSource? _integrityRun;
    private bool _healthCompact;

    private CpuGpuSnapshot? _lastCpuGpu;
    private BatterySnapshot? _lastBattery;
    private List<DriveHealthInfo> _lastDrives = [];
    private PowerSnapshot? _lastPower;
    private List<CrashEntry> _lastCrashes = [];
    private List<Section> _lastHardware = [];
    private List<DriverEntry> _lastDrivers = [];
    private int _driverErrorCount;
    private int _driverUnsignedCount;
    private List<IntegrityItem> _lastIntegrity = [];

    private void StopHealth()
    {
        _healthLoop?.Cancel();
        _healthLoop?.Dispose();
        _healthLoop = null;
    }

    private void HealthPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 780;
        if (compact == _healthCompact) return;
        _healthCompact = compact;
        HealthOverview.ColumnSpacing = compact ? 0 : 16;
        HealthOverview.RowSpacing = compact ? 16 : 0;
        if (_lastDrives.Count > 0) RenderSsdCard(_lastDrives);
        if (_lastPower != null) RenderPowerSection(_lastPower);
        HealthRightColumn.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(HealthRightColumnPanel, compact ? 0 : 1);
        Grid.SetRow(HealthRightColumnPanel, compact ? 1 : 0);
    }

    private async void HealthShortcuts_Click(object sender, RoutedEventArgs e) => await ShowKeyboardHelp(false);

    private void RefreshHealth_Click(object sender, RoutedEventArgs e) => ShowHealth();

    private async void ShowHealth()
    {
        StopHealth();
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _healthLoop = source;
        var token = source.Token;

        HealthRefreshButton.IsEnabled = false;
        _ = RefreshDiagnosticsAsync(token);
        int tick = 0;
        while (!token.IsCancellationRequested && HealthPage.Visibility == Visibility.Visible)
        {
            await RefreshHealthLiveOnceAsync(includeDrives: tick % 5 == 0, token);
            tick++;
            try { await Task.Delay(Math.Max(1000, AppSettingsStore.Current.LiveRefreshMs), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RefreshDiagnosticsAsync(CancellationToken token)
    {
        await LoadHealthDiagnosticsAsync(token);
        if (!token.IsCancellationRequested) HealthRefreshButton.IsEnabled = true;
    }

    private static async Task LoadReading<T>(Func<T> read, Action<T> show, Action unavailable, CancellationToken token)
    {
        try
        {
            var result = await Task.Run(read, token);
            if (!token.IsCancellationRequested) show(result);
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            AppLog.Error(ex, "Health reading");
            unavailable();
        }
    }

    private async Task RefreshHealthLiveOnceAsync(bool includeDrives, CancellationToken token)
    {
        var drives = includeDrives ? LoadReading(SystemHealthService.ReadDrives,
            data => RenderSsdCard(_lastDrives = data), () => RenderSsdCard(_lastDrives = []), token) : Task.CompletedTask;
        await Task.WhenAll(
            LoadReading(SystemHealthService.ReadCpuAndGpu, data => RenderThermalCard(_lastCpuGpu = data),
                () => { _lastCpuGpu = null; HealthThermalSubtitle.Text = "Sensors unavailable";
                    HealthCpuTempText.Text = HealthGpuTempText.Text = "—";
                    HealthCpuMetaText.Text = HealthGpuMetaText.Text = ""; HealthGpuName.Text = ""; }, token),
            LoadReading(SystemHealthService.ReadBattery, data => RenderBatteryCard(_lastBattery = data),
                () => { _lastBattery = null; HealthBatteryStatus.Text = "Battery unavailable";
                    HealthBatteryPercent.Text = "—"; HealthBatteryMeta.Text = ""; HealthBatteryBar.Value = 0; }, token));
        if (token.IsCancellationRequested) return;
        var cpu = _lastCpuGpu;
        var battery = _lastBattery;
        await Task.WhenAll(drives, LoadReading(() => SystemHealthService.ReadPowerSnapshot(battery, cpu?.Gpus),
            data => RenderPowerSection(_lastPower = data), () => {
                _lastPower = null;
                HealthPowerSummary.Text = "Power readings unavailable";
                HealthPowerMetricsGrid.Children.Clear();
                HealthPowerProcessRows.Children.Clear();
            }, token));
    }

    private Task LoadHealthDiagnosticsAsync(CancellationToken token)
    {
        string[] topics = ["CPU", "GPU", "RAM", "Storage", "Display", "Motherboard", "Wi-Fi / Ethernet", "Bluetooth", "Windows"];
        return Task.WhenAll(
            LoadReading(() => SystemHealthService.ReadCrashHistory(30),
                data => { _lastCrashes = data; RenderCrashSection(); },
                () => HealthCrashSummary.Text = "Event history unavailable", token),
            LoadReading(() => topics.Select(Hardware).ToList(),
                data => { _lastHardware = data; RenderHardwareSection(); },
                () => HealthHardwareSummary.Text = "Hardware information unavailable", token),
            LoadReading(SystemHealthService.ReadDrivers,
                data => { (_lastDrivers, _driverErrorCount, _driverUnsignedCount) = data; RenderDriverSection(); },
                () => HealthDriverSummary.Text = "Driver inventory unavailable", token),
            LoadReading(SystemHealthService.ReadIntegrityChecks,
                data => { _lastIntegrity = data; RenderIntegritySection(); },
                () => HealthIntegritySummary.Text = "Windows checks unavailable", token));
    }

    private void RenderThermalCard(CpuGpuSnapshot snap)
    {
        HealthThermalSubtitle.Text = snap.CpuName.Replace("(R)", "").Replace("(TM)", "");
        HealthCpuLabel.Text = snap.CpuTempC.HasValue ? "CPU temperature" : "CPU load";
        HealthCpuTempText.Text = snap.CpuTempC.HasValue ? $"{snap.CpuTempC:0.0} °C" : $"{snap.OverallLoadPercent}%";
        HealthCpuMetaText.Text = snap.CpuTempC.HasValue
            ? $"{snap.CurrentClockMHz} MHz  ·  {snap.OverallLoadPercent}% load  ·  {snap.PhysicalCores}C/{snap.LogicalProcessors}T"
            : $"{snap.CurrentClockMHz} MHz  ·  {snap.PhysicalCores}C/{snap.LogicalProcessors}T";

        var primaryGpu = snap.Gpus.FirstOrDefault(g => g.TempC.HasValue) ?? snap.Gpus.FirstOrDefault();
        if (primaryGpu != null)
        {
            HealthGpuName.Text = primaryGpu.Name.Replace("NVIDIA GeForce ", "").Replace(" Laptop GPU", "");
            HealthGpuLabel.Text = primaryGpu.TempC.HasValue ? "GPU temperature" : "GPU load";
            HealthGpuTempText.Text = primaryGpu.TempC.HasValue ? $"{primaryGpu.TempC:0.0} °C"
                : primaryGpu.UtilizationPercent.HasValue ? $"{primaryGpu.UtilizationPercent}%" : "—";
            List<string> gpuParts = [];
            if (primaryGpu.GraphicsClockMHz.HasValue) gpuParts.Add($"{primaryGpu.GraphicsClockMHz} MHz");
            if (primaryGpu.PowerWatts.HasValue) gpuParts.Add($"{primaryGpu.PowerWatts:0.0} W");
            if (primaryGpu.TempC.HasValue && primaryGpu.UtilizationPercent.HasValue) gpuParts.Add($"{primaryGpu.UtilizationPercent}%");
            HealthGpuMetaText.Text = gpuParts.Count > 0 ? string.Join("  ·  ", gpuParts) : "Sensor data unavailable";
        }
        else
        {
            HealthGpuTempText.Text = "—";
            HealthGpuName.Text = "No GPU reported";
            HealthGpuMetaText.Text = "";
        }

        AutomationProperties.SetName(HealthThermalButton, $"{HealthCpuLabel.Text} {HealthCpuTempText.Text}, {HealthGpuLabel.Text} {HealthGpuTempText.Text}");
    }

    private void RenderBatteryCard(BatterySnapshot bat)
    {
        AutomationProperties.SetName(HealthBatteryButton, bat.HasBattery && bat.ChargePercent >= 0 ? $"Battery {bat.ChargePercent}%, {bat.StatusText}" : bat.StatusText);
        if (!bat.HasBattery)
        {
            HealthBatteryPercent.Text = "—";
            HealthBatteryStatus.Text = bat.StatusText;
            HealthBatteryMeta.Text = "";
            HealthBatteryBar.Value = 0;
            return;
        }

        HealthBatteryPercent.Text = bat.ChargePercent >= 0 ? $"{bat.ChargePercent}%" : "—";
        HealthBatteryStatus.Text = bat.StatusText;
        HealthBatteryBar.Value = Math.Clamp(bat.ChargePercent, 0, 100);

        List<string> meta = [];
        if (bat.HealthPercent.HasValue) meta.Add($"Health {bat.HealthPercent:0.#}%");
        if (bat.CycleCount > 0) meta.Add($"{bat.CycleCount} cycles");
        if (bat.PowerRateWatts.HasValue) meta.Add($"{(bat.IsCharging ? "+" : "-")}{bat.PowerRateWatts:0.0} W");
        if (bat.EstimatedMinutesRemaining > 0 && !bat.OnAcPower)
        {
            var ts = TimeSpan.FromMinutes(bat.EstimatedMinutesRemaining);
            meta.Add($"{(int)ts.TotalHours}h {ts.Minutes}m left");
        }
        HealthBatteryMeta.Text = string.Join("  ·  ", meta);
    }

    private void RenderSsdCard(List<DriveHealthInfo> drives)
    {
        AutomationProperties.SetName(HealthSsdButton, drives.Count == 0 ? "Drive information unavailable"
            : string.Join(", ", drives.Select(d => $"{d.Name} {d.HealthStatus}")));
        HealthSsdSummaryRows.Children.Clear();
        HealthSsdSummaryRows.ColumnDefinitions.Clear();
        HealthSsdSummaryRows.RowDefinitions.Clear();
        int columns = _healthCompact || drives.Count < 2 ? 1 : 2;
        for (int i = 0; i < columns; i++)
            HealthSsdSummaryRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (drives.Count == 0)
        {
            HealthSsdSummaryRows.Children.Add(Text("Drive information unavailable", secondary: true));
            return;
        }

        foreach (var drive in drives.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            List<string> parts = [];
            if (!string.IsNullOrEmpty(drive.BusType)) parts.Add(drive.BusType);
            if (!string.IsNullOrEmpty(drive.MediaType)) parts.Add(drive.MediaType);
            if (drive.SizeBytes > 0) parts.Add(Size(drive.SizeBytes));
            if (drive.TempC.HasValue) parts.Add($"{drive.TempC:0}°C");
            if (drive.WearPercent.HasValue) parts.Add($"Wear {drive.WearPercent}%");

            var row = Columns(-1, 0);
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(Text(string.IsNullOrEmpty(drive.Name) ? "Storage Drive" : drive.Name));
            left.Children.Add(Text(string.Join("  ·  ", parts), secondary: true, size: 12));

            var statusLabel = Text(drive.HealthStatus, size: 13);
            statusLabel.VerticalAlignment = VerticalAlignment.Center;
            statusLabel.Foreground = drive.HealthStatus == "Healthy"
                ? Brush("SystemFillColorSuccessBrush")
                : Brush("SystemFillColorCautionBrush");

            Place(row, left, statusLabel);
            int index = HealthSsdSummaryRows.Children.Count;
            if (index % columns == 0) HealthSsdSummaryRows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(row, index % columns);
            Grid.SetRow(row, index / columns);
            HealthSsdSummaryRows.Children.Add(row);
        }
    }

    private void RenderPowerSection(PowerSnapshot power)
    {
        HealthPowerSummary.Text = $"{power.ActivePlanName}  ·  {power.PowerSource}";

        if (HealthPowerPanel.Visibility != Visibility.Visible) return;
        HealthPowerMetricsGrid.Children.Clear();
        HealthPowerMetricsGrid.ColumnDefinitions.Clear();
        HealthPowerMetricsGrid.RowDefinitions.Clear();
        for (int i = 0; i < (_healthCompact ? 2 : 1); i++)
            HealthPowerMetricsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < (_healthCompact ? 2 : 4); i++)
            HealthPowerMetricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddPowerTile(0, "Power plan", power.ActivePlanName, power.PowerSource);
        int clock = _lastCpuGpu?.CurrentClockMHz ?? power.CpuClockMHz;
        AddPowerTile(1, "CPU frequency", clock > 0 ? $"{clock} MHz" : "—",
            _lastCpuGpu is { } cpu ? $"{cpu.OverallLoadPercent}% load" : "Load unavailable");
        AddPowerTile(2, "GPU power",
            power.GpuPowerWatts.HasValue ? $"{power.GpuPowerWatts:0.0} W" : "—",
            power.GpuPowerLimitWatts.HasValue ? $"Limit {power.GpuPowerLimitWatts:0} W" : "Limit unavailable");
        AddPowerTile(3, power.BatteryCharging ? "Charge rate" : "Battery draw",
            power.BatteryRateWatts.HasValue ? $"{power.BatteryRateWatts:0.0} W" : "—",
            power.BatteryCharging ? "Charging battery" : power.BatteryRateWatts.HasValue ? "Discharging" : power.PowerSource);

        HealthPowerProcessRows.Children.Clear();
        if (power.TopProcesses.Count == 0) HealthPowerProcessRows.Children.Add(Text("Sampling CPU usage…", true));
        foreach (var proc in power.TopProcesses)
        {
            var grid = Columns(38, -1, 0, 0);
            grid.ColumnSpacing = 12;
            var label = Text($"{proc.Name} (PID {proc.Pid})", size: 13);
            label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            Place(grid,
                CreateAppIconBadge(proc.IconPath, "\uE756"),
                label,
                Text($"{proc.CpuPercent:0.0}% CPU", secondary: true, size: 13),
                Text(Size(proc.MemoryBytes), secondary: true, size: 13));
            HealthPowerProcessRows.Children.Add(CreateSpacedCardBorder(grid));
        }
    }

    private void AddPowerTile(int col, string title, string value, string sub)
    {
        var box = new Border
        {
            Background = Brush("SubtleFillColorSecondaryBrush"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10)
        };
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(Text(title, secondary: true, size: 12));
        var valText = Text(value, size: 16);
        valText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        stack.Children.Add(valText);
        stack.Children.Add(Text(sub, secondary: true, size: 11));
        box.Child = stack;
        Grid.SetColumn(box, _healthCompact ? col % 2 : col);
        Grid.SetRow(box, _healthCompact ? col / 2 : 0);
        HealthPowerMetricsGrid.Children.Add(box);
    }

    private void RenderCrashSection()
    {
        int criticalCount = _lastCrashes.Count(c => c.EventId is 41 or 1001 or 6008);
        int appCount = _lastCrashes.Count - criticalCount;
        HealthCrashSummary.Text = _lastCrashes.Count == 0
            ? "No matching records returned"
            : $"{criticalCount} system records  ·  {appCount} application events";

        HealthCrashPanel.Children.Clear();
        if (_lastCrashes.Count == 0)
        {
            HealthCrashPanel.Children.Add(Text("No recent crash records available.", secondary: true));
            return;
        }

        foreach (var entry in _lastCrashes)
        {
            var row = Columns(0, -1, 0);
            row.ColumnSpacing = 14;
            var badge = Text(entry.Category, size: 13);
            badge.Foreground = entry.EventId is 41 or 1001 or 6008
                ? Brush("SystemFillColorCriticalBrush")
                : Brush("SystemFillColorCautionBrush");

            var msg = Text($"{entry.Source}: {entry.Summary}", secondary: true, size: 13);
            msg.TextTrimming = TextTrimming.CharacterEllipsis;
            msg.MaxLines = 1;

            Place(row, badge, msg, Text(entry.Timestamp == DateTime.MinValue ? "Unknown" : entry.Timestamp.ToString("yyyy-MM-dd HH:mm"), secondary: true, size: 12));
            var btn = RowButton(row);
            btn.Click += async (_, _) => await Details($"{entry.Category} (Event {entry.EventId})",
            [
                new Detail("Timestamp", entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                new Detail("Source", entry.Source),
                new Detail("Event ID", entry.EventId.ToString()),
                new Detail("Details", entry.FullMessage)
            ]);
            HealthCrashPanel.Children.Add(btn);
        }
    }

    private void RenderHardwareSection()
    {
        HealthHardwareSummary.Text = string.Join("  ·  ", _lastHardware.Where(h => h.Name is "CPU" or "RAM").Select(h => h.Summary));
        if (string.IsNullOrWhiteSpace(HealthHardwareSummary.Text)) HealthHardwareSummary.Text = "Processor, graphics, memory and devices";
        HealthHardwarePanel.Children.Clear();
        foreach (var sec in _lastHardware)
        {
            var row = Columns(0, -1);
            row.ColumnSpacing = 14;
            var left = Text(sec.Name, size: 14);
            left.MinWidth = 140;
            var right = Text(sec.Summary, secondary: true, size: 14);
            right.TextTrimming = TextTrimming.CharacterEllipsis;
            Place(row, left, right);
            var btn = RowButton(row);
            btn.Click += async (_, _) => await Details(sec.Name, sec.Details);
            HealthHardwarePanel.Children.Add(btn);
        }
    }

    private void RenderDriverSection()
    {
        int unknown = _lastDrivers.Count(driver => driver.IsSigned == null);
        HealthDriverSummary.Text = _lastDrivers.Count == 0 ? "Driver inventory unavailable"
            : $"{_lastDrivers.Count} drivers  ·  {_driverErrorCount} device errors  ·  {_driverUnsignedCount} unsigned" + (unknown > 0 ? $"  ·  {unknown} unknown" : "");
        ApplyDriverFilter();
    }

    private void ApplyDriverFilter()
    {
        if (HealthDriverPanel == null) return;
        HealthDriverPanel.Children.Clear();

        string query = HealthDriverSearch.Text?.Trim() ?? "";
        int mode = HealthDriverFilter.SelectedIndex;

        IEnumerable<DriverEntry> filtered = _lastDrivers;
        if (mode == 1)
            filtered = filtered.Where(d => d.ErrorCode != 0 || d.IsSigned != true);
        else if (mode == 2)
            filtered = filtered.Where(d => d.DeviceClass.Contains("Display", StringComparison.OrdinalIgnoreCase) || d.DeviceClass.Contains("MEDIA", StringComparison.OrdinalIgnoreCase) || d.DeviceClass.Contains("Audio", StringComparison.OrdinalIgnoreCase));
        else if (mode == 3)
            filtered = filtered.Where(d => d.DeviceClass.Contains("Net", StringComparison.OrdinalIgnoreCase) || d.DeviceClass.Contains("Disk", StringComparison.OrdinalIgnoreCase) || d.DeviceClass.Contains("SCSI", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(query))
            filtered = filtered.Where(d =>
                d.DeviceName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.Provider.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceClass.Contains(query, StringComparison.OrdinalIgnoreCase));

        var list = filtered.ToList();
        if (list.Count == 0)
        {
            HealthDriverPanel.Children.Add(Text("No matching drivers found.", secondary: true));
            return;
        }

        ShowPage(HealthDriverPanel, list, drv =>
        {
            var row = Columns(-1.3, -1, 0);
            row.ColumnSpacing = 12;
            string flag = drv.ErrorCode != 0 ? $"Error {drv.ErrorCode}" : drv.IsSigned == null ? "Unknown" : drv.IsSigned == false ? "Unsigned" : drv.DateText;
            var flagText = Text(flag, secondary: drv.ErrorCode == 0 && drv.IsSigned == true, size: 12);
            if (drv.ErrorCode != 0) flagText.Foreground = Brush("SystemFillColorCriticalBrush");
            else if (drv.IsSigned != true) flagText.Foreground = Brush("SystemFillColorCautionBrush");

            Place(row,
                Text(drv.DeviceName, size: 13),
                Text($"{drv.Provider}  v{drv.Version}", secondary: true, size: 12),
                flagText);

            var btn = RowButton(row);
            btn.Click += async (_, _) => await Details(drv.DeviceName,
            [
                new Detail("Device Class", drv.DeviceClass),
                new Detail("Provider", drv.Provider),
                new Detail("Version", drv.Version),
                new Detail("Driver Date", drv.DateText),
                new Detail("INF File", drv.InfName),
                new Detail("Digitally Signed", drv.IsSigned == null ? "Unknown" : drv.IsSigned.Value ? "Yes" : "No"),
                new Detail("Device Error Code", drv.ErrorCode == 0 ? "0 (OK)" : drv.ErrorCode.ToString())
            ]);
            return btn;
        }, 0);
    }

    private void RenderIntegritySection()
    {
        int unavailable = _lastIntegrity.Count(i => i.Status.Contains("Unavailable", StringComparison.OrdinalIgnoreCase));
        int passed = _lastIntegrity.Count(i => i.IsOk);
        int review = _lastIntegrity.Count - passed - unavailable;
        HealthIntegritySummary.Text = $"{passed} passed" + (review > 0 ? $"  ·  {review} need review" : "")
            + (unavailable > 0 ? $"  ·  {unavailable} unavailable" : "");

        HealthIntegrityRows.Children.Clear();
        foreach (var item in _lastIntegrity)
        {
            var row = Columns(-1, 0);
            row.ColumnSpacing = 12;
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(Text(item.Name, size: 14));
            left.Children.Add(Text(item.DetailText, secondary: true, size: 12));
            var status = Text(item.Status, size: 13);
            status.VerticalAlignment = VerticalAlignment.Center;
            status.Foreground = item.IsOk ? Brush("SystemFillColorSuccessBrush") : Brush("SystemFillColorCautionBrush");
            Place(row, left, status);
            HealthIntegrityRows.Children.Add(row);
        }
    }

    private async void ThermalCard_Click(object sender, RoutedEventArgs e)
    {
        if (_lastCpuGpu == null) { await Report("CPU & GPU", HealthThermalSubtitle.Text); return; }
        var s = _lastCpuGpu;
        List<Detail> details =
        [
            new Detail("Processor", s.CpuName),
            new Detail("CPU temperature", s.CpuTempC.HasValue ? $"{s.CpuTempC:0.0} °C" : "No CPU sensor reported"),
            new Detail("Average Clock / Max Clock", $"{s.CurrentClockMHz} MHz / {s.MaxClockMHz} MHz"),
            new Detail("Overall CPU Load", $"{s.OverallLoadPercent}% ({s.PhysicalCores} cores, {s.LogicalProcessors} logical threads)")
        ];

        foreach (var z in s.ThermalZones)
            details.Add(new Detail($"Thermal Zone ({z.Source})", $"{z.Name}: {z.Celsius:0.0} °C"));

        foreach (var g in s.Gpus)
        {
            List<string> gInfo = [];
            if (g.TempC.HasValue) gInfo.Add($"{g.TempC:0.0} °C");
            if (g.GraphicsClockMHz.HasValue) gInfo.Add($"Core {g.GraphicsClockMHz} MHz");
            if (g.MemoryClockMHz.HasValue) gInfo.Add($"Mem {g.MemoryClockMHz} MHz");
            if (g.PowerWatts.HasValue) gInfo.Add($"{g.PowerWatts:0.0}W" + (g.PowerLimitWatts.HasValue ? $"/{g.PowerLimitWatts:0}W" : ""));
            if (g.UtilizationPercent.HasValue) gInfo.Add($"Load {g.UtilizationPercent}%");
            if (g.TotalVramBytes > 0) gInfo.Add($"VRAM {Size(g.UsedVramBytes)} / {Size(g.TotalVramBytes)}");
            details.Add(new Detail($"GPU: {g.Name}", gInfo.Count > 0 ? string.Join("  ·  ", gInfo) : g.Source));
        }

        foreach (var c in s.Cores)
            details.Add(new Detail(c.Name, $"{c.FrequencyMHz} MHz  ·  Perf {c.PerfPercent}%  ·  Load {c.LoadPercent}%"));

        await Details("CPU & GPU", details);
    }

    private async void BatteryCard_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBattery == null || !_lastBattery.HasBattery) { await Report("Battery report", HealthBatteryStatus.Text); return; }
        var b = _lastBattery;
        List<Detail> rows =
        [
            new Detail("Status", b.StatusText),
            new Detail("Current Charge", b.ChargePercent >= 0 ? $"{b.ChargePercent}%" : "N/A"),
            new Detail("Design Capacity", b.DesignCapacityMWh > 0 ? $"{b.DesignCapacityMWh:N0} mWh" : "Unavailable"),
            new Detail("Full Charge Capacity", b.FullChargeCapacityMWh > 0 ? $"{b.FullChargeCapacityMWh:N0} mWh" : "Unavailable"),
            new Detail("Remaining Capacity", b.RemainingCapacityMWh > 0 ? $"{b.RemainingCapacityMWh:N0} mWh" : "Unavailable"),
            new Detail("Battery Health", b.HealthPercent.HasValue ? $"{b.HealthPercent:0.0}%" : "Unavailable"),
            new Detail("Capacity loss", b.HealthPercent.HasValue ? $"{Math.Max(0, 100 - b.HealthPercent.Value):0.0}%" : "Unavailable"),
            new Detail("Cycle Count", b.CycleCount > 0 ? b.CycleCount.ToString("N0") : "Unavailable"),
            new Detail(b.IsCharging ? "Charge rate" : b.OnAcPower ? "Battery power" : "Discharge rate", b.PowerRateWatts.HasValue ? $"{b.PowerRateWatts:0.00} W" : b.OnAcPower && !b.IsCharging ? "Idle" : "Unavailable"),
            new Detail("Voltage", b.VoltageVolts.HasValue ? $"{b.VoltageVolts:0.00} V" : "Unavailable"),
            new Detail("Manufacturer", string.IsNullOrEmpty(b.Manufacturer) ? "Unknown" : b.Manufacturer),
            new Detail("Chemistry", string.IsNullOrEmpty(b.Chemistry) ? "Unknown" : b.Chemistry),
            new Detail("Serial Number", string.IsNullOrEmpty(b.SerialNumber) ? "Unknown" : b.SerialNumber)
        ];

        var stack = new StackPanel { Spacing = 7, Padding = new Thickness(0, 0, 12, 0) };
        var highlights = Columns(-1, -1, -1);
        foreach (var item in rows.Where(r => r.Label is "Current Charge" or "Battery Health" or "Cycle Count"))
        {
            var tile = new StackPanel { Spacing = 4 };
            tile.Children.Add(Text(item.Label, true, 12));
            var number = Text(item.Value, size: item.Value == "Unavailable" ? 13 : 21);
            AutomationProperties.SetAutomationId(number, "BatteryValue" + item.Label.Replace(" ", ""));
            number.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            tile.Children.Add(number);
            var card = new Border { Background = Brush("SubtleFillColorSecondaryBrush"), Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(8), Child = tile };
            Grid.SetColumn(card, highlights.Children.Count);
            highlights.Children.Add(card);
        }
        stack.Children.Add(highlights);

        foreach (var item in rows.Where(r => r.Label is not ("Current Charge" or "Battery Health" or "Cycle Count")))
        {
            if (item.Label is "Manufacturer")
                stack.Children.Add(new Border { Height = 1, Background = Brush("DividerStrokeColorDefaultBrush"), Margin = new Thickness(0, 6, 0, 6) });
            var grid = Columns(-.45, -.55);
            var value = Text(item.Value);
            value.IsTextSelectionEnabled = true;
            value.TextAlignment = TextAlignment.Right;
            value.TextWrapping = TextWrapping.Wrap;
            value.TextTrimming = TextTrimming.None;
            AutomationProperties.SetAutomationId(value, "BatteryValue" + item.Label.Replace(" ", ""));
            var label = Text(item.Label, true, 13);
            label.TextWrapping = TextWrapping.Wrap;
            Place(grid, label, value);
            stack.Children.Add(grid);
        }

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            Title = "Battery report",
            Content = new ScrollViewer { MaxHeight = 460, Width = Math.Clamp(HealthPage.XamlRoot.Size.Width - 120, 280, 470), Content = stack },
            PrimaryButtonText = "Open Windows report",
            CloseButtonText = "Close",
            XamlRoot = HealthPage.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            string? htmlPath = await SystemHealthService.GenerateBatteryReportAsync();
            try
            {
                if (!string.IsNullOrEmpty(htmlPath) && Process.Start(new ProcessStartInfo(htmlPath) { UseShellExecute = true }) != null) return;
            }
            catch (Exception ex) { AppLog.Error(ex, "Open battery report"); }
            await Report("Battery report", "Windows could not open the battery report.");
        }
    }

    private async void SsdCard_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDrives.Count == 0)
        {
            await Details("SSD & Storage Health", [new Detail("Status", "No drives reported by WMI storage provider.")]);
            return;
        }

        List<Detail> rows = [];
        foreach (var d in _lastDrives)
        {
            string header = string.IsNullOrEmpty(d.Name) ? "Storage Drive" : d.Name;
            rows.Add(new Detail(header, $"{d.HealthStatus} ({d.OperationalStatus})"));
            rows.Add(new Detail("  Interface / Media / Size", $"{d.BusType} · {d.MediaType} · {Size(d.SizeBytes)}"));
            if (d.TempC.HasValue) rows.Add(new Detail("  Temperature", $"{d.TempC:0} °C"));
            if (d.WearPercent.HasValue) rows.Add(new Detail("  Wear Level", $"{d.WearPercent}% used ({100 - d.WearPercent.Value}% remaining life)"));
            if (d.PowerOnHours.HasValue) rows.Add(new Detail("  Power-On Hours", $"{d.PowerOnHours:N0} hrs"));
            if (d.ReadErrors.HasValue || d.WriteErrors.HasValue)
                rows.Add(new Detail("  Media Errors", $"Read: {d.ReadErrors ?? 0}  ·  Write: {d.WriteErrors ?? 0}"));
            if (!string.IsNullOrEmpty(d.Firmware)) rows.Add(new Detail("  Firmware", d.Firmware));
            if (!string.IsNullOrEmpty(d.SerialNumber)) rows.Add(new Detail("  Serial Number", d.SerialNumber));
        }
        await Details("SSD & Physical Disk SMART Report", rows);
    }

    private void PowerSection_Click(object sender, RoutedEventArgs e)
    {
        ToggleHealthBlock(HealthPowerPanel, HealthPowerArrow);
        if (_lastPower != null) RenderPowerSection(_lastPower);
    }
    private void CrashSection_Click(object sender, RoutedEventArgs e) => ToggleHealthBlock(HealthCrashPanel, HealthCrashArrow);
    private void HardwareSection_Click(object sender, RoutedEventArgs e) => ToggleHealthBlock(HealthHardwarePanel, HealthHardwareArrow);
    private void DriverSection_Click(object sender, RoutedEventArgs e) => ToggleHealthBlock(HealthDriverContainer, HealthDriverArrow);
    private void IntegritySection_Click(object sender, RoutedEventArgs e) => ToggleHealthBlock(HealthIntegrityContainer, HealthIntegrityArrow);

    private static void ToggleHealthBlock(StackPanel panel, FontIcon arrow)
    {
        bool show = panel.Visibility != Visibility.Visible;
        panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        arrow.Glyph = show ? "\uE70E" : "\uE70D";
    }

    private void HealthDriverFilter_Changed(object sender, RoutedEventArgs e) => ApplyDriverFilter();

    private async void RunSfc_Click(object sender, RoutedEventArgs e)
        => await RunIntegrityCommandAsync("sfc", "/verifyonly", "Running System File Checker (sfc /verifyonly)...");

    private async void RunDism_Click(object sender, RoutedEventArgs e)
        => await RunIntegrityCommandAsync("DISM", "/Online /Cleanup-Image /CheckHealth", "Checking component store health (DISM /CheckHealth)...");

    private async Task RunIntegrityCommandAsync(string exe, string args, string statusMessage)
    {
        _integrityRun?.Cancel();
        _integrityRun?.Dispose();
        _integrityRun = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);

        HealthSfcButton.IsEnabled = false;
        HealthDismButton.IsEnabled = false;
        HealthIntegrityOutput.Visibility = Visibility.Visible;
        HealthIntegrityOutput.Text = statusMessage;

        var (exitCode, output) = await SystemHealthService.RunIntegrityToolAsync(exe, args, _integrityRun.Token);
        HealthIntegrityOutput.Text = string.IsNullOrWhiteSpace(output)
            ? $"{exe} finished with exit code {exitCode}."
            : output;

        HealthSfcButton.IsEnabled = true;
        HealthDismButton.IsEnabled = true;
    }
}
