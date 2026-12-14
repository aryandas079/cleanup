using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;

namespace CrispHaze;

internal record AdapterTelemetry(
    string Name,
    string Description,
    string InterfaceType,
    long LinkSpeedBps,
    string Ipv4Address,
    string Ipv6Address,
    string Gateway,
    string DnsServers,
    long TotalBytesReceived,
    long TotalBytesSent);

internal record WifiSignalInfo(
    bool Connected,
    string InterfaceName,
    string AdapterDescription,
    string Ssid,
    string Bssid,
    int SignalPercent,
    string Band,
    string Channel,
    string RadioType,
    string Authentication,
    string Cipher,
    double RxRateMbps,
    double TxRateMbps);

internal record NetworkSpeedSnapshot(
    double DownloadBytesPerSec,
    double UploadBytesPerSec,
    long SessionBytesReceived,
    long SessionBytesSent,
    AdapterTelemetry? PrimaryAdapter,
    WifiSignalInfo Wifi);

internal record DailyUsageEntry(
    DateTime Date,
    long BytesReceived,
    long BytesSent)
{
    public long TotalBytes => BytesReceived + BytesSent;
}

internal record AppNetworkUsageEntry(
    string AppName,
    string RawId,
    long BytesReceived,
    long BytesSent,
    string IconPath = "")
{
    public long TotalBytes => BytesReceived + BytesSent;
}

internal record MonthlyUsageSummary(
    string ProfileName,
    long MonthBytesReceived,
    long MonthBytesSent,
    long Last30DaysReceived,
    long Last30DaysSent,
    long TodayReceived,
    long TodaySent,
    List<DailyUsageEntry> DailyHistory)
{
    public long MonthTotal => MonthBytesReceived + MonthBytesSent;
    public long Last30DaysTotal => Last30DaysReceived + Last30DaysSent;
    public long TodayTotal => TodayReceived + TodaySent;
}

internal record ActiveConnectionEntry(
    string Protocol,
    string LocalAddress,
    int LocalPort,
    string RemoteAddress,
    int RemotePort,
    string State,
    int ProcessId,
    string ProcessName,
    string IconPath = "");

internal record SpeedTestProgress(
    string Phase,
    double ProgressPercent,
    double? PingMs,
    double? DownloadMbps,
    double? UploadMbps,
    string StatusMessage);

internal static class NetworkService
{
    private static readonly object SpeedLock = new();
    private static long _lastRxBytes = -1;
    private static long _lastTxBytes = -1;
    private static long _baselineRxBytes = -1;
    private static long _baselineTxBytes = -1;
    private static DateTime _lastTickUtc = DateTime.MinValue;
    private static WifiSignalInfo? _cachedWifi;

    private static readonly HttpClient SpeedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    static NetworkService()
    {
        SpeedHttp.DefaultRequestHeaders.UserAgent.ParseAdd("CrispHaze-NetworkMonitor/1.0");
    }

    internal static NetworkSpeedSnapshot ReadLiveSpeedAndWifi(bool refreshWifi = true)
    {
        var adapters = ReadActiveAdapters();
        long rxTotal = adapters.Sum(a => a.TotalBytesReceived);
        long txTotal = adapters.Sum(a => a.TotalBytesSent);
        DateTime now = DateTime.UtcNow;

        double rxRate = 0;
        double txRate = 0;
        long sessionRx = 0;
        long sessionTx = 0;

        lock (SpeedLock)
        {
            if (_baselineRxBytes < 0 || rxTotal < _baselineRxBytes || txTotal < _baselineTxBytes)
            {
                _baselineRxBytes = rxTotal;
                _baselineTxBytes = txTotal;
            }

            if (_lastTickUtc != DateTime.MinValue && rxTotal >= _lastRxBytes && txTotal >= _lastTxBytes)
            {
                double dt = (now - _lastTickUtc).TotalSeconds;
                if (dt >= 0.2)
                {
                    rxRate = (rxTotal - _lastRxBytes) / dt;
                    txRate = (txTotal - _lastTxBytes) / dt;
                }
            }

            _lastRxBytes = rxTotal;
            _lastTxBytes = txTotal;
            _lastTickUtc = now;

            sessionRx = Math.Max(0, rxTotal - _baselineRxBytes);
            sessionTx = Math.Max(0, txTotal - _baselineTxBytes);
        }

        var wifi = refreshWifi || _cachedWifi == null ? (_cachedWifi = ReadWifiSignal()) : _cachedWifi;
        var primary = adapters.FirstOrDefault(a => wifi.Connected && a.Name.Equals(wifi.InterfaceName, StringComparison.OrdinalIgnoreCase))
            ?? adapters.FirstOrDefault(a => !string.IsNullOrEmpty(a.Gateway))
            ?? adapters.FirstOrDefault();

        return new NetworkSpeedSnapshot(rxRate, txRate, sessionRx, sessionTx, primary, wifi);
    }

    internal static List<AdapterTelemetry> ReadActiveAdapters()
    {
        List<AdapterTelemetry> result = [];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                // Exclude Hyper-V / WSL virtual switches to avoid double-counting host traffic.
                if (nic.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase)) continue;

                var ipProps = nic.GetIPProperties();
                var stats = nic.GetIPv4Statistics();
                string ipv4 = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "";
                string ipv6 = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetworkV6 && !u.Address.IsIPv6LinkLocal)?.Address.ToString() ?? "";
                string gateway = string.Join(", ", ipProps.GatewayAddresses.Select(g => g.Address.ToString()).Where(s => !string.IsNullOrEmpty(s)));
                string dns = string.Join(", ", ipProps.DnsAddresses.Select(d => d.ToString()));

                result.Add(new AdapterTelemetry(
                    nic.Name,
                    nic.Description,
                    nic.NetworkInterfaceType.ToString(),
                    nic.Speed,
                    ipv4,
                    ipv6,
                    gateway,
                    dns,
                    stats.BytesReceived,
                    stats.BytesSent));
            }
        }
        catch { }

        return [.. result.OrderByDescending(a => !string.IsNullOrEmpty(a.Gateway)).ThenByDescending(a => a.TotalBytesReceived + a.TotalBytesSent)];
    }

    internal static WifiSignalInfo ReadWifiSignal()
    {
        string raw = RunNetsh("wlan show interfaces");
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains("There is no wireless interface", StringComparison.OrdinalIgnoreCase))
            return new WifiSignalInfo(false, "", "", "", "", 0, "", "", "", "", "", 0, 0);

        Dictionary<string, string> fields = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();
            fields.TryAdd(key, val);
        }

        string Get(string k) => fields.TryGetValue(k, out var v) ? v : "";
        string state = Get("State");
        bool connected = state.Equals("connected", StringComparison.OrdinalIgnoreCase);

        int signal = int.TryParse(Get("Signal").TrimEnd('%', ' '), out int sig) ? Math.Clamp(sig, 0, 100) : 0;
        double.TryParse(Get("Receive rate (Mbps)"), NumberStyles.Float, CultureInfo.InvariantCulture, out double rxMbps);
        double.TryParse(Get("Transmit rate (Mbps)"), NumberStyles.Float, CultureInfo.InvariantCulture, out double txMbps);

        // The labels above only match English Windows. Fall back to the Windows networking API elsewhere.
        if (!connected && WlanFromWindows() is { } basic) return basic;

        return new WifiSignalInfo(
            connected,
            Get("Name"),
            Get("Description"),
            Get("SSID"),
            Get("AP BSSID"),
            signal,
            Get("Band"),
            Get("Channel"),
            Get("Radio type"),
            Get("Authentication"),
            Get("Cipher"),
            rxMbps,
            txMbps);
    }

    private static WifiSignalInfo? WlanFromWindows()
    {
        try
        {
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                if (!profile.IsWlanConnectionProfile ||
                    profile.GetNetworkConnectivityLevel() == Windows.Networking.Connectivity.NetworkConnectivityLevel.None) continue;
                int bars = profile.GetSignalBars() ?? 0; // 0 to 5
                string ssid = profile.WlanConnectionProfileDetails.GetConnectedSsid();
                return new WifiSignalInfo(true, "Wi-Fi", "", ssid, "", bars * 20, "", "", "", "", "", 0, 0);
            }
        }
        catch (Exception ex) { AppLog.Error(ex, "Read Wi-Fi details"); }
        return null;
    }

    internal static async Task<MonthlyUsageSummary> ReadUsageHistoryAsync()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile()
                ?? NetworkInformation.GetConnectionProfiles().FirstOrDefault();
            if (profile == null)
                return new MonthlyUsageSummary("No Active Profile", 0, 0, 0, 0, 0, 0, []);

            DateTimeOffset now = DateTimeOffset.Now;
            DateTimeOffset monthStart = new(now.Year, now.Month, 1, 0, 0, 0, now.Offset);
            DateTimeOffset thirtyDaysAgo = now.Date.AddDays(-29);
            DateTimeOffset earliest = monthStart < thirtyDaysAgo ? monthStart : thirtyDaysAgo;

            var states = new NetworkUsageStates();
            var dailyRaw = await profile.GetNetworkUsageAsync(earliest, now, DataUsageGranularity.PerDay, states).AsTask();

            Dictionary<DateTime, (long Rx, long Tx)> byDay = [];
            DateTime dayCursor = earliest.Date;
            foreach (var entry in dailyRaw)
            {
                byDay[dayCursor] = ((long)entry.BytesReceived, (long)entry.BytesSent);
                dayCursor = dayCursor.AddDays(1);
            }

            long monthRx = 0, monthTx = 0, thirtyRx = 0, thirtyTx = 0;
            List<DailyUsageEntry> history = [];
            DateTime todayDate = now.Date;
            DateTime thirtyCutoff = now.Date.AddDays(-29);

            foreach (var kv in byDay.OrderByDescending(k => k.Key))
            {
                if (kv.Key >= monthStart.Date)
                {
                    monthRx += kv.Value.Rx;
                    monthTx += kv.Value.Tx;
                }
                if (kv.Key >= thirtyCutoff)
                {
                    thirtyRx += kv.Value.Rx;
                    thirtyTx += kv.Value.Tx;
                    history.Add(new DailyUsageEntry(kv.Key, kv.Value.Rx, kv.Value.Tx));
                }
            }

            byDay.TryGetValue(todayDate, out var todayTuple);

            return new MonthlyUsageSummary(
                profile.ProfileName,
                monthRx,
                monthTx,
                thirtyRx,
                thirtyTx,
                todayTuple.Rx,
                todayTuple.Tx,
                history);
        }
        catch
        {
            return new MonthlyUsageSummary("Unavailable", 0, 0, 0, 0, 0, 0, []);
        }
    }

    internal static async Task<List<AppNetworkUsageEntry>> ReadPerAppUsageAsync(bool last24Hours)
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile()
                ?? NetworkInformation.GetConnectionProfiles().FirstOrDefault();
            if (profile == null) return [];

            DateTimeOffset end = DateTimeOffset.Now;
            DateTimeOffset start = last24Hours ? end.AddHours(-24) : end.AddDays(-30);
            var attr = await profile.GetAttributedNetworkUsageAsync(start, end, new NetworkUsageStates()).AsTask();

            Dictionary<string, (string Display, string RawId, long Rx, long Tx)> merged = new(StringComparer.OrdinalIgnoreCase);
            foreach (var a in attr)
            {
                long rx = (long)a.BytesReceived;
                long tx = (long)a.BytesSent;
                if (rx + tx <= 0) continue;

                string raw = !string.IsNullOrWhiteSpace(a.AttributionName)
                    ? a.AttributionName.Trim()
                    : a.AttributionId?.Trim() ?? "";

                string friendly = FriendlyAppName(raw);
                if (!merged.TryGetValue(friendly, out var prev))
                    merged[friendly] = (friendly, raw, rx, tx);
                else
                    merged[friendly] = (friendly, prev.RawId.Length >= raw.Length ? prev.RawId : raw, prev.Rx + rx, prev.Tx + tx);
            }

            return [.. merged.Values
                .Select(v => new AppNetworkUsageEntry(v.Display, v.RawId, v.Rx, v.Tx, ApplicationsService.ResolveSrumIconPath(v.RawId, v.Display)))
                .OrderByDescending(e => e.TotalBytes)];
        }
        catch
        {
            return [];
        }
    }

    private static string FriendlyAppName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "System / Background Services";
        if (raw.Contains('\\') || raw.Contains('/'))
        {
            string file = Path.GetFileName(raw);
            return string.IsNullOrEmpty(file) ? raw : file;
        }
        int underscore = raw.IndexOf('_');
        if (underscore > 0 && raw.Length - underscore >= 10)
            return raw[..underscore];
        return raw;
    }

    internal static List<ActiveConnectionEntry> ReadActiveConnections()
    {
        Dictionary<int, string> procNames = [];
        foreach (var p in Process.GetProcesses())
        {
            try { procNames[p.Id] = p.ProcessName; }
            catch { }
            finally { p.Dispose(); }
        }

        string ResolveProc(int pid)
            => pid == 0 ? "System Idle"
             : pid == 4 ? "System"
             : procNames.TryGetValue(pid, out var name) ? name : $"PID {pid}";

        List<ActiveConnectionEntry> list = [];
        ReadTcpTable4(list, ResolveProc);
        ReadUdpTable4(list, ResolveProc);

        return [.. list
            .Select(c => c with { IconPath = ApplicationsService.ResolveProcessIconPath(c.ProcessId, c.ProcessName) })
            .OrderByDescending(c => c.State == "ESTABLISHED")
            .ThenBy(c => c.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.LocalPort)];
    }

    internal static async Task RunSpeedTestAsync(IProgress<SpeedTestProgress> progress, CancellationToken ct)
    {
        // Phase 1: Latency / Ping (3 probes)
        progress.Report(new SpeedTestProgress("Ping", 5, null, null, null, "Measuring latency…"));
        double? pingMs = await MeasureLatencyAsync(ct);
        progress.Report(new SpeedTestProgress("Ping", 15, pingMs, null, null,
            pingMs.HasValue ? $"Ping {pingMs:0} ms  ·  Testing download speed…" : "Testing download speed…"));

        // Phase 2: Download throughput (~20 MB stream from Cloudflare / fallback)
        double downMbps = await MeasureDownloadAsync(mbps =>
        {
            progress.Report(new SpeedTestProgress("Download", 55, pingMs, mbps, null, $"Downloading… {mbps:0.0} Mbps"));
        }, ct);

        progress.Report(new SpeedTestProgress("Download", 65, pingMs, downMbps, null, $"Download {downMbps:0.0} Mbps  ·  Testing upload speed…"));

        // Phase 3: Upload throughput (~8 MB payload)
        double upMbps = await MeasureUploadAsync(mbps =>
        {
            progress.Report(new SpeedTestProgress("Upload", 90, pingMs, downMbps, mbps, $"Uploading… {mbps:0.0} Mbps"));
        }, ct);

        progress.Report(new SpeedTestProgress("Complete", 100, pingMs, downMbps, upMbps,
            $"Last tested at {DateTime.Now:HH:mm}"));
    }

    private static async Task<double?> MeasureLatencyAsync(CancellationToken ct)
    {
        string[] urls =
        [
            "https://speed.cloudflare.com/__down?bytes=0",
            "https://www.msftconnecttest.com/connecttest.txt"
        ];

        List<double> rtts = [];
        foreach (string url in urls)
        {
            // Warm TLS/keep-alive connection before timing 3 HTTP RTT probes
            for (int i = 0; i < 4; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var sw = Stopwatch.StartNew();
                    using var resp = await SpeedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    sw.Stop();
                    if (resp.IsSuccessStatusCode && i > 0)
                        rtts.Add(sw.Elapsed.TotalMilliseconds);
                }
                catch when (i == 0) { break; }
            }
            if (rtts.Count > 0) break;
        }
        return rtts.Count > 0 ? Math.Round(rtts.Min(), 1) : null;
    }

    private static async Task<double> MeasureDownloadAsync(Action<double> onSample, CancellationToken ct)
    {
        using var resp = await SpeedHttp.GetAsync("https://speed.cloudflare.com/__down?bytes=25000000", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);

        byte[] buffer = new byte[65536];
        long totalBytes = 0;
        var sw = Stopwatch.StartNew();
        long nextUi = 250;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            totalBytes += read;

            if (sw.ElapsedMilliseconds >= nextUi)
            {
                nextUi = sw.ElapsedMilliseconds + 250;
                double mbps = totalBytes * 8.0 / (sw.Elapsed.TotalSeconds * 1_000_000);
                onSample(Math.Round(mbps, 2));
            }
            if (sw.Elapsed.TotalSeconds >= 8) break;
        }

        sw.Stop();
        double elapsed = Math.Max(0.1, sw.Elapsed.TotalSeconds);
        return Math.Round(totalBytes * 8.0 / (elapsed * 1_000_000), 2);
    }

    private static async Task<double> MeasureUploadAsync(Action<double> onSample, CancellationToken ct)
    {
        int chunkSize = 512 * 1024;
        byte[] buffer = new byte[2 * 1024 * 1024];
        Random.Shared.NextBytes(buffer);

        long totalSent = 0;
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed.TotalSeconds < 5.5)
        {
            using var content = new ByteArrayContent(buffer, 0, chunkSize);
            var reqSw = Stopwatch.StartNew();
            using var resp = await SpeedHttp.PostAsync("https://speed.cloudflare.com/__up", content, ct);
            resp.EnsureSuccessStatusCode();
            reqSw.Stop();

            totalSent += chunkSize;
            double currentMbps = totalSent * 8.0 / (Math.Max(0.05, sw.Elapsed.TotalSeconds) * 1_000_000);
            onSample(Math.Round(currentMbps, 2));

            if (reqSw.ElapsedMilliseconds < 400 && chunkSize < buffer.Length)
                chunkSize = Math.Min(buffer.Length, chunkSize * 2);
        }

        sw.Stop();
        double elapsed = Math.Max(0.1, sw.Elapsed.TotalSeconds);
        return Math.Round(totalSent * 8.0 / (elapsed * 1_000_000), 2);
    }

    internal static string FormatSpeed(double bytesPerSec)
    {
        double mbps = bytesPerSec * 8.0 / 1_000_000;
        if (mbps >= 1.0) return $"{mbps:0.00} Mbps";
        double kbps = bytesPerSec * 8.0 / 1_000;
        return kbps >= 1.0 ? $"{kbps:0.0} Kbps" : "0 Kbps";
    }

    private static string RunNetsh(string args)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = args,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2500);
            return output;
        }
        catch { return ""; }
    }

    private static void ReadTcpTable4(List<ActiveConnectionEntry> target, Func<int, string> resolveProc)
    {
        const int afInet = 2;
        const int tcpTableOwnerPidAll = 5;
        int buffSize = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref buffSize, true, afInet, tcpTableOwnerPidAll, 0);
        if (buffSize <= 0) return;

        IntPtr tcpTablePtr = Marshal.AllocHGlobal(buffSize);
        try
        {
            if (GetExtendedTcpTable(tcpTablePtr, ref buffSize, true, afInet, tcpTableOwnerPidAll, 0) != 0)
                return;

            int count = Marshal.ReadInt32(tcpTablePtr);
            IntPtr rowPtr = IntPtr.Add(tcpTablePtr, 4);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                int pid = unchecked((int)row.owningPid);
                string localIp = new IPAddress(row.localAddr).ToString();
                string remoteIp = row.state == 2 ? "0.0.0.0" : new IPAddress(row.remoteAddr).ToString();
                int localPort = DecodePort(row.localPort);
                int remotePort = row.state == 2 ? 0 : DecodePort(row.remotePort);

                target.Add(new ActiveConnectionEntry(
                    "TCP",
                    localIp,
                    localPort,
                    remoteIp,
                    remotePort,
                    DecodeTcpState(row.state),
                    pid,
                    resolveProc(pid)));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(tcpTablePtr);
        }
    }

    private static void ReadUdpTable4(List<ActiveConnectionEntry> target, Func<int, string> resolveProc)
    {
        const int afInet = 2;
        const int udpTableOwnerPid = 1;
        int buffSize = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref buffSize, true, afInet, udpTableOwnerPid, 0);
        if (buffSize <= 0) return;

        IntPtr udpTablePtr = Marshal.AllocHGlobal(buffSize);
        try
        {
            if (GetExtendedUdpTable(udpTablePtr, ref buffSize, true, afInet, udpTableOwnerPid, 0) != 0)
                return;

            int count = Marshal.ReadInt32(udpTablePtr);
            IntPtr rowPtr = IntPtr.Add(udpTablePtr, 4);
            int rowSize = Marshal.SizeOf<MibUdpRowOwnerPid>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibUdpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                int pid = unchecked((int)row.owningPid);
                target.Add(new ActiveConnectionEntry(
                    "UDP",
                    new IPAddress(row.localAddr).ToString(),
                    DecodePort(row.localPort),
                    "*",
                    0,
                    "OPEN",
                    pid,
                    resolveProc(pid)));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(udpTablePtr);
        }
    }

    private static int DecodePort(uint rawPort)
        => (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));

    private static string DecodeTcpState(uint state) => state switch
    {
        1 => "CLOSED",
        2 => "LISTEN",
        3 => "SYN_SENT",
        4 => "SYN_RCVD",
        5 => "ESTABLISHED",
        6 => "FIN_WAIT1",
        7 => "FIN_WAIT2",
        8 => "CLOSE_WAIT",
        9 => "CLOSING",
        10 => "LAST_ACK",
        11 => "TIME_WAIT",
        12 => "DELETE_TCB",
        _ => "UNKNOWN"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdpRowOwnerPid
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);
}
