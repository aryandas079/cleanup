using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static CrispHaze.SystemData;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _networkLoop;
    private CancellationTokenSource? _speedTestCts;
    private bool _networkCompact;
    private bool _networkHistoryLoaded;

    private NetworkSpeedSnapshot? _lastNetSpeed;
    private MonthlyUsageSummary? _lastUsageSummary;
    private List<AppNetworkUsageEntry> _lastAppUsage = [];
    private List<ActiveConnectionEntry> _lastConnections = [];

    private void StopNetwork()
    {
        _networkLoop?.Cancel();
        _networkLoop?.Dispose();
        _networkLoop = null;
    }

    private void NetworkPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 800;
        if (compact == _networkCompact) return;
        _networkCompact = compact;
        NetworkRightColumn.Width = compact ? new GridLength(0) : new GridLength(0.92, GridUnitType.Star);
        Grid.SetColumn(NetworkRightColumnPanel, compact ? 0 : 1);
        Grid.SetRow(NetworkRightColumnPanel, compact ? 1 : 0);
    }

    private async void ShowNetwork()
    {
        StopNetwork();
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _networkLoop = source;
        var token = source.Token;

        if (!_networkHistoryLoaded)
        {
            _networkHistoryLoaded = true;
            _ = RefreshNetworkUsageAndAppsAsync(token);
        }

        int tick = 0;
        while (!token.IsCancellationRequested && NetworkPage.Visibility == Visibility.Visible)
        {
            bool refreshWifi = tick % 3 == 0;
            bool refreshConns = tick % 4 == 0 && (NetworkConnectionsPanel.Visibility == Visibility.Visible || _lastConnections.Count == 0);
            await RefreshNetworkLiveTickAsync(refreshWifi, refreshConns, token);
            tick++;
            try { await Task.Delay(Math.Max(1000, AppSettingsStore.Current.LiveRefreshMs), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RefreshNetworkLiveTickAsync(bool refreshWifi, bool includeConnections, CancellationToken token)
    {
        try
        {
            var result = await Task.Run(() =>
            {
                var snap = NetworkService.ReadLiveSpeedAndWifi(refreshWifi);
                var conns = includeConnections ? NetworkService.ReadActiveConnections() : _lastConnections;
                return (snap, conns);
            }, token);

            if (token.IsCancellationRequested || _lifetime.IsCancellationRequested) return;

            _lastNetSpeed = result.snap;
            RenderSpeedAndAdapterCard(result.snap);
            if (refreshWifi || tickFirstWifi())
                RenderWifiCard(result.snap.Wifi, result.snap.PrimaryAdapter);

            if (includeConnections)
            {
                _lastConnections = result.conns;
                if (NetworkConnectionsPanel.Visibility == Visibility.Visible)
                    RenderConnectionsSection();
            }
        }
        catch (OperationCanceledException) { }
        catch { }

        bool tickFirstWifi() => NetworkWifiSignalText.Text == "—";
    }

    private async Task RefreshNetworkUsageAndAppsAsync(CancellationToken token)
    {
        try
        {
            bool last24Hours = NetworkAppsRange.SelectedIndex == 1;
            // Run on the thread pool: these readers resolve icon paths (disk/registry scans) after their awaits,
            // which otherwise resumed on the UI thread and froze the window for seconds.
            var usageTask = Task.Run(NetworkService.ReadUsageHistoryAsync);
            var appsTask = Task.Run(() => NetworkService.ReadPerAppUsageAsync(last24Hours));
            await Task.WhenAll(usageTask, appsTask);

            if (token.IsCancellationRequested || _lifetime.IsCancellationRequested) return;

            _lastUsageSummary = await usageTask;
            _lastAppUsage = await appsTask;

            RenderMonthlyCard(_lastUsageSummary);
            if (NetworkHistoryPanel.Visibility == Visibility.Visible)
                RenderHistorySection(_lastUsageSummary);
            if (NetworkAppsPanel.Visibility == Visibility.Visible)
                RenderAppsSection();
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async void RefreshNetwork_Click(object sender, RoutedEventArgs e)
    {
        var token = _networkLoop?.Token ?? _lifetime.Token;
        await RefreshNetworkLiveTickAsync(refreshWifi: true, includeConnections: true, token);
        await RefreshNetworkUsageAndAppsAsync(token);
    }

    private void NetworkTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (NetworkAppsPanel == null) return;
        bool apps = sender.SelectedItem == NetworkAppsTab;
        bool history = sender.SelectedItem == NetworkHistoryTab;
        bool conns = sender.SelectedItem == NetworkConnectionsTab;

        NetworkAppsPanel.Visibility = apps ? Visibility.Visible : Visibility.Collapsed;
        NetworkHistoryPanel.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        NetworkConnectionsPanel.Visibility = conns ? Visibility.Visible : Visibility.Collapsed;

        if (apps) RenderAppsSection();
        else if (history && _lastUsageSummary != null) RenderHistorySection(_lastUsageSummary);
        else if (conns) RenderConnectionsSection();
    }

    private void RenderSpeedAndAdapterCard(NetworkSpeedSnapshot snap)
    {
        NetworkDownSpeedText.Text = NetworkService.FormatSpeed(snap.DownloadBytesPerSec);
        NetworkUpSpeedText.Text = NetworkService.FormatSpeed(snap.UploadBytesPerSec);
        NetworkSessionTotals.Text = $"Session: {Size(snap.SessionBytesReceived)} received  ·  {Size(snap.SessionBytesSent)} sent";

        if (snap.PrimaryAdapter != null)
        {
            var a = snap.PrimaryAdapter;
            string ip = string.IsNullOrEmpty(a.Ipv4Address) ? a.Description : a.Ipv4Address;
            NetworkAdapterSubtitle.Text = $"{a.Name}  ·  {ip}";
        }
        else
        {
            NetworkAdapterSubtitle.Text = "No active network adapter";
        }
    }

    private void RenderWifiCard(WifiSignalInfo wifi, AdapterTelemetry? adapter)
    {
        if (!wifi.Connected)
        {
            bool wired = adapter != null;
            NetworkWifiSignalText.Text = wired ? "LAN" : "—";
            NetworkWifiSsidText.Text = wired ? $"{adapter!.Name} (Wired)" : "Disconnected";
            NetworkWifiBar.Value = wired ? 100 : 0;
            return;
        }

        NetworkWifiSignalText.Text = $"{wifi.SignalPercent}%";
        NetworkWifiBar.Value = wifi.SignalPercent;
        NetworkWifiSsidText.Text = string.IsNullOrEmpty(wifi.Band)
            ? wifi.Ssid
            : $"{wifi.Ssid}  ·  {wifi.Band}  ·  Ch {wifi.Channel}";
    }

    private void RenderMonthlyCard(MonthlyUsageSummary summary)
    {
        NetworkMonthlyTotalText.Text = Size(summary.MonthTotal);
        NetworkMonthlySplitText.Text = $"{Size(summary.MonthBytesReceived)} down  ·  {Size(summary.MonthBytesSent)} up";

        NetworkMonthlyRatioBar.Children.Clear();
        NetworkMonthlyRatioBar.ColumnDefinitions.Clear();

        long total = Math.Max(1, summary.MonthTotal);
        double downPct = Math.Clamp((double)summary.MonthBytesReceived / total, 0.05, 0.95);
        double upPct = 1.0 - downPct;

        NetworkMonthlyRatioBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(downPct, GridUnitType.Star) });
        NetworkMonthlyRatioBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(upPct, GridUnitType.Star) });

        var downSeg = new Border { Background = Brush("AccentTextFillColorPrimaryBrush"), CornerRadius = new CornerRadius(3, 0, 0, 3) };
        var upSeg = new Border { Background = Brush("SystemFillColorSuccessBrush"), CornerRadius = new CornerRadius(0, 3, 3, 0) };
        Grid.SetColumn(upSeg, 1);
        NetworkMonthlyRatioBar.Children.Add(downSeg);
        NetworkMonthlyRatioBar.Children.Add(upSeg);
    }

    private void RenderHistorySection(MonthlyUsageSummary summary)
    {
        var days = summary.DailyHistory;
        double avgPerDay = days.Count > 0 ? summary.Last30DaysTotal / (double)days.Count : 0;
        NetworkHistorySummary.Text = days.Count == 0
            ? "No daily usage records found for this network profile."
            : $"{Size(summary.Last30DaysTotal)} in last {days.Count} days  ·  Today {Size(summary.TodayTotal)}  ·  Avg {Size((long)avgPerDay)}/day";

        NetworkHistoryChartGrid.Children.Clear();
        NetworkHistoryChartGrid.ColumnDefinitions.Clear();
        NetworkHistoryRows.Children.Clear();

        if (days.Count == 0) return;

        var ordered = days.OrderBy(d => d.Date).ToList();
        long maxDay = Math.Max(1, ordered.Max(d => d.TotalBytes));
        for (int i = 0; i < ordered.Count; i++)
        {
            var d = ordered[i];
            NetworkHistoryChartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            double h = Math.Max(6, Math.Round(80.0 * d.TotalBytes / maxDay));
            var bar = new Border
            {
                Height = h,
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new CornerRadius(3, 3, 0, 0),
                Background = Brush(d.Date == DateTime.Today ? "SystemFillColorSuccessBrush" : "AccentTextFillColorPrimaryBrush")
            };
            ToolTipService.SetToolTip(bar, $"{d.Date:MMM dd}: {Size(d.TotalBytes)}");
            Grid.SetColumn(bar, i);
            NetworkHistoryChartGrid.Children.Add(bar);
        }

        foreach (var day in days.Take(12))
        {
            var row = Columns(-1, 0, 0);
            row.ColumnSpacing = 14;
            string dateLabel = day.Date == DateTime.Today ? $"{day.Date:ddd, MMM dd} (Today)" : day.Date.ToString("ddd, MMM dd");
            Place(row,
                Text(dateLabel, size: 13),
                Text($"{Size(day.BytesReceived)} down  ·  {Size(day.BytesSent)} up", secondary: true, size: 12),
                Text(Size(day.TotalBytes), size: 13));

            var btn = CreateSpacedCardButton(row);
            btn.Click += async (_, _) => await Details(day.Date.ToString("MMMM dd, yyyy"),
            [
                new Detail("Profile", summary.ProfileName),
                new Detail("Downloaded", Size(day.BytesReceived)),
                new Detail("Uploaded", Size(day.BytesSent)),
                new Detail("Total", Size(day.TotalBytes))
            ]);
            NetworkHistoryRows.Children.Add(btn);
        }
    }

    private void RenderAppsSection()
    {
        if (NetworkAppsRows == null) return;
        NetworkAppsRows.Children.Clear();

        string filter = NetworkAppsSearch.Text?.Trim() ?? "";
        var filtered = string.IsNullOrEmpty(filter)
            ? _lastAppUsage
            : _lastAppUsage.Where(a => a.AppName.Contains(filter, StringComparison.OrdinalIgnoreCase) || a.RawId.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        var top = filtered.Take(18).ToList();
        if (top.Count == 0)
        {
            NetworkAppsRows.Children.Add(Text(_lastAppUsage.Count == 0 ? "Loading application usage…" : "No matching apps found.", secondary: true));
            return;
        }

        string rangeLabel = NetworkAppsRange.SelectedIndex == 1 ? "Last 24 hours" : "Last 30 days";
        foreach (var app in top)
        {
            var row = Columns(38, -1, 0, 0);
            row.ColumnSpacing = 12;

            var iconBadge = CreateAppIconBadge(app.IconPath);
            var title = Text(app.AppName, size: 13.5);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;

            Place(row,
                iconBadge,
                title,
                Text($"{Size(app.BytesReceived)} down  ·  {Size(app.BytesSent)} up", secondary: true, size: 12),
                Text(Size(app.TotalBytes), size: 13));

            var btn = CreateSpacedCardButton(row);
            btn.Click += async (_, _) => await Details(app.AppName,
            [
                new Detail("Window", rangeLabel),
                new Detail("Downloaded", Size(app.BytesReceived)),
                new Detail("Uploaded", Size(app.BytesSent)),
                new Detail("Total Consumed", Size(app.TotalBytes)),
                new Detail("App ID / Path", string.IsNullOrEmpty(app.RawId) ? "System Attribution" : app.RawId)
            ]);
            NetworkAppsRows.Children.Add(btn);
        }
    }

    private void RenderConnectionsSection()
    {
        if (NetworkConnectionsRows == null) return;
        NetworkConnectionsRows.Children.Clear();

        string query = NetworkConnSearch.Text?.Trim() ?? "";
        int mode = NetworkConnFilter.SelectedIndex;

        IEnumerable<ActiveConnectionEntry> items = _lastConnections;
        if (mode == 0) items = items.Where(c => c.State == "ESTABLISHED");
        else if (mode == 2) items = items.Where(c => c.State == "LISTEN");
        else if (mode == 3) items = items.Where(c => c.Protocol == "UDP");

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(c =>
                c.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.RemoteAddress.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.LocalAddress.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.LocalPort.ToString().Contains(query) ||
                c.RemotePort.ToString().Contains(query));
        }

        var visible = items.Take(35).ToList();
        if (visible.Count == 0)
        {
            NetworkConnectionsRows.Children.Add(Text("No matching active connections.", secondary: true));
            return;
        }

        foreach (var conn in visible)
        {
            var row = Columns(38, -1, -1, 0);
            row.ColumnSpacing = 12;
            string remote = conn.Protocol == "UDP" || conn.State == "LISTEN"
                ? $"{conn.Protocol} :{conn.LocalPort}"
                : $"{conn.RemoteAddress}:{conn.RemotePort}";
            var stateText = Text(conn.State, secondary: conn.State != "ESTABLISHED", size: 12);
            if (conn.State == "ESTABLISHED")
                stateText.Foreground = Brush("SystemFillColorSuccessBrush");

            var procLabel = Text($"{conn.ProcessName} ({conn.ProcessId})", size: 13);
            procLabel.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;

            Place(row,
                CreateAppIconBadge(conn.IconPath, "\uE774"),
                procLabel,
                Text(remote, secondary: true, size: 12),
                stateText);

            var btn = CreateSpacedCardButton(row);
            btn.Click += async (_, _) => await Details($"{conn.ProcessName} ({conn.Protocol})",
            [
                new Detail("Process", $"{conn.ProcessName} (PID {conn.ProcessId})"),
                new Detail("Protocol", conn.Protocol),
                new Detail("State", conn.State),
                new Detail("Local Endpoint", $"{conn.LocalAddress}:{conn.LocalPort}"),
                new Detail("Remote Endpoint", conn.Protocol == "UDP" || conn.State == "LISTEN" ? "*:*" : $"{conn.RemoteAddress}:{conn.RemotePort}")
            ]);
            NetworkConnectionsRows.Children.Add(btn);
        }
    }

    private async void RunSpeedTest_Click(object sender, RoutedEventArgs e)
    {
        if (_speedTestCts != null)
        {
            _speedTestCts.Cancel();
            return;
        }

        _speedTestCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _speedTestCts.Token;

        NetworkSpeedTestLabel.Text = "Stop";
        NetworkSpeedTestBar.Visibility = Visibility.Visible;
        NetworkSpeedTestBar.Value = 4;
        SpeedTestDownText.Text = "—";
        SpeedTestUpText.Text = "—";
        SpeedTestPingText.Text = "—";

        var progress = new Progress<SpeedTestProgress>(p =>
        {
            NetworkSpeedTestBar.Value = p.ProgressPercent;
            NetworkSpeedTestStatus.Text = p.StatusMessage;
            if (p.PingMs.HasValue) SpeedTestPingText.Text = $"{p.PingMs:0.#} ms";
            if (p.DownloadMbps.HasValue) SpeedTestDownText.Text = $"{p.DownloadMbps:0.0} Mbps";
            if (p.UploadMbps.HasValue) SpeedTestUpText.Text = $"{p.UploadMbps:0.0} Mbps";
        });

        try
        {
            await NetworkService.RunSpeedTestAsync(progress, token);
        }
        catch (OperationCanceledException)
        {
            NetworkSpeedTestStatus.Text = "Speed test cancelled.";
        }
        catch (Exception ex)
        {
            NetworkSpeedTestStatus.Text = $"Speed test failed: {ex.Message}";
        }
        finally
        {
            _speedTestCts?.Dispose();
            _speedTestCts = null;
            NetworkSpeedTestLabel.Text = "Run test";
            NetworkSpeedTestBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void NetworkAdapterCard_Click(object sender, RoutedEventArgs e)
    {
        var adapters = NetworkService.ReadActiveAdapters();
        if (adapters.Count == 0)
        {
            await Details("Network Adapters", [new Detail("Status", "No active network adapters found.")]);
            return;
        }

        List<Detail> rows = [];
        foreach (var a in adapters)
        {
            rows.Add(new Detail(a.Name, a.Description));
            rows.Add(new Detail("  Type / Link Speed", $"{a.InterfaceType} · {(a.LinkSpeedBps > 0 ? (a.LinkSpeedBps / 1_000_000) + " Mbps" : "Unknown")}"));
            if (!string.IsNullOrEmpty(a.Ipv4Address)) rows.Add(new Detail("  IPv4 Address", a.Ipv4Address));
            if (!string.IsNullOrEmpty(a.Ipv6Address)) rows.Add(new Detail("  IPv6 Address", a.Ipv6Address));
            if (!string.IsNullOrEmpty(a.Gateway)) rows.Add(new Detail("  Default Gateway", a.Gateway));
            if (!string.IsNullOrEmpty(a.DnsServers)) rows.Add(new Detail("  DNS Servers", a.DnsServers));
            rows.Add(new Detail("  Total RX / TX", $"{Size(a.TotalBytesReceived)} / {Size(a.TotalBytesSent)}"));
        }
        await Details("Active Network Adapters", rows);
    }

    private async void WifiCard_Click(object sender, RoutedEventArgs e)
    {
        var w = _lastNetSpeed?.Wifi ?? NetworkService.ReadWifiSignal();
        if (!w.Connected)
        {
            await Details("Wi-Fi", [new Detail("State", "No wireless LAN currently connected.")]);
            return;
        }

        await Details($"Wi-Fi: {w.Ssid}",
        [
            new Detail("Interface", w.InterfaceName),
            new Detail("Adapter", w.AdapterDescription),
            new Detail("SSID", w.Ssid),
            new Detail("AP BSSID", w.Bssid),
            new Detail("Signal Quality", $"{w.SignalPercent}%"),
            new Detail("Band / Channel", $"{w.Band} (Channel {w.Channel})"),
            new Detail("Radio Type", w.RadioType),
            new Detail("Link Speed (Rx / Tx)", $"{w.RxRateMbps:0.#} Mbps / {w.TxRateMbps:0.#} Mbps"),
            new Detail("Security", $"{w.Authentication} ({w.Cipher})")
        ]);
    }

    private async void MonthlyCard_Click(object sender, RoutedEventArgs e)
    {
        if (_lastUsageSummary == null) return;
        var s = _lastUsageSummary;
        await Details($"Data Usage ({s.ProfileName})",
        [
            new Detail("This Month Total", Size(s.MonthTotal)),
            new Detail("This Month Downloaded", Size(s.MonthBytesReceived)),
            new Detail("This Month Uploaded", Size(s.MonthBytesSent)),
            new Detail("Last 30 Days Total", Size(s.Last30DaysTotal)),
            new Detail("Today Total", $"{Size(s.TodayTotal)} ({Size(s.TodayReceived)} down / {Size(s.TodaySent)} up)")
        ]);
    }

    private void NetworkAppsFilter_Changed(object sender, RoutedEventArgs e) => RenderAppsSection();

    private void NetworkAppsRange_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (NetworkPage?.Visibility != Visibility.Visible) return;
        _ = RefreshNetworkUsageAndAppsAsync(_networkLoop?.Token ?? _lifetime.Token);
    }

    private void NetworkConnFilter_Changed(object sender, RoutedEventArgs e) => RenderConnectionsSection();
}
