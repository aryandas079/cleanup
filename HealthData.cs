using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Win32;

namespace CrispHaze;

internal record CoreTelemetry(string Name, int FrequencyMHz, int PerfPercent, int LoadPercent);
internal record ThermalZoneTelemetry(string Name, double Celsius, string Source);
internal record GpuTelemetry(
    string Name,
    double? TempC,
    int? GraphicsClockMHz,
    int? MemoryClockMHz,
    double? PowerWatts,
    double? PowerLimitWatts,
    int? FanPercent,
    int? UtilizationPercent,
    long UsedVramBytes,
    long TotalVramBytes,
    string Source);

internal record CpuGpuSnapshot(
    string CpuName,
    double? CpuTempC,
    int CurrentClockMHz,
    int MaxClockMHz,
    int OverallLoadPercent,
    int PhysicalCores,
    int LogicalProcessors,
    List<CoreTelemetry> Cores,
    List<ThermalZoneTelemetry> ThermalZones,
    List<GpuTelemetry> Gpus);

internal record BatterySnapshot(
    bool HasBattery,
    int ChargePercent,
    string StatusText,
    bool OnAcPower,
    int EstimatedMinutesRemaining,
    double? PowerRateWatts,
    bool IsCharging,
    int DesignCapacityMWh,
    int FullChargeCapacityMWh,
    int RemainingCapacityMWh,
    int CycleCount,
    double? VoltageVolts,
    string Manufacturer,
    string SerialNumber,
    string Chemistry,
    double? HealthPercent);

internal record DriveHealthInfo(
    string Name,
    string MediaType,
    string BusType,
    string HealthStatus,
    string OperationalStatus,
    long SizeBytes,
    double? TempC,
    int? WearPercent,
    long? PowerOnHours,
    long? ReadErrors,
    long? WriteErrors,
    string Firmware,
    string SerialNumber);

internal record CrashEntry(
    DateTime Timestamp,
    string Source,
    string Category,
    int EventId,
    string Summary,
    string FullMessage);

internal record DriverEntry(
    string DeviceName,
    string Provider,
    string Version,
    string DateText,
    string DeviceClass,
    string InfName,
    bool? IsSigned,
    int ErrorCode);

internal record IntegrityItem(string Name, string Status, bool IsOk, string DetailText);

internal record ProcessPowerSample(int Pid, string Name, double CpuPercent, long MemoryBytes, string IconPath = "");

internal record PowerSnapshot(
    string ActivePlanName,
    string ActivePlanGuid,
    string PowerSource,
    double? BatteryRateWatts,
    bool BatteryCharging,
    double? GpuPowerWatts,
    double? GpuPowerLimitWatts,
    int CpuPerfPercent,
    int CpuClockMHz,
    List<ProcessPowerSample> TopProcesses);

internal static class SystemHealthService
{
    private static readonly object ProcessSampleLock = new();
    private static Dictionary<int, TimeSpan> _prevCpuTimes = [];
    private static DateTime _prevSampleTime = DateTime.MinValue;

    internal static CpuGpuSnapshot ReadCpuAndGpu()
    {
        var proc = SystemData.Query("Name, CurrentClockSpeed, MaxClockSpeed, NumberOfCores, NumberOfLogicalProcessors, LoadPercentage FROM Win32_Processor").FirstOrDefault();
        string cpuName = proc?.Get("Name") ?? "CPU";
        int currentClock = (int)(proc?.Number("CurrentClockSpeed") ?? 0);
        int maxClock = (int)(proc?.Number("MaxClockSpeed") ?? 0);
        int physicalCores = (int)(proc?.Number("NumberOfCores") ?? Environment.ProcessorCount);
        int logicalCores = (int)(proc?.Number("NumberOfLogicalProcessors") ?? Environment.ProcessorCount);
        int wmiLoad = (int)(proc?.Number("LoadPercentage") ?? 0);

        List<CoreTelemetry> cores = [];
        int totalLoadFromPerf = -1;
        int totalPerfRatio = 0;

        foreach (var row in SystemData.Query("Name, ProcessorFrequency, PercentProcessorPerformance, PercentProcessorUtility, PercentProcessorTime FROM Win32_PerfFormattedData_Counters_ProcessorInformation"))
        {
            string name = row.Get("Name");
            if (string.IsNullOrEmpty(name)) continue;

            int freq = (int)row.Number("ProcessorFrequency");
            int perfPct = (int)row.Number("PercentProcessorPerformance");
            int util = (int)Math.Clamp(row.Number("PercentProcessorTime"), 0, 100);

            if (name == "_Total")
            {
                totalLoadFromPerf = util;
                totalPerfRatio = perfPct;
                if (freq > 0) currentClock = freq;
                continue;
            }
            if (name.EndsWith(",_Total", StringComparison.OrdinalIgnoreCase)) continue;

            cores.Add(new CoreTelemetry($"Thread {name.Replace(',', ':')}", freq, perfPct, util));
        }

        if (totalPerfRatio > 0 && maxClock > 0 && cores.Count > 0)
            currentClock = (int)Math.Round(cores.Average(c => c.FrequencyMHz));

        int overallLoad = totalLoadFromPerf >= 0 ? totalLoadFromPerf : wmiLoad;
        cores.Sort((a, b) =>
        {
            static (int Socket, int Index) Key(string label)
            {
                var parts = label.Replace("Thread ", "").Split(':');
                int s = parts.Length > 0 && int.TryParse(parts[0], out int sv) ? sv : 0;
                int c = parts.Length > 1 && int.TryParse(parts[1], out int cv) ? cv : 0;
                return (s, c);
            }
            return Key(a.Name).CompareTo(Key(b.Name));
        });

        List<ThermalZoneTelemetry> zones = ReadThermalZones();
        // Generic ACPI zones do not identify a processor package.
        double? cpuTemp = zones.Where(z => z.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase))
            .Select(z => (double?)z.Celsius).Max();

        List<GpuTelemetry> gpus = ReadGpus();
        return new CpuGpuSnapshot(cpuName, cpuTemp, currentClock, maxClock, overallLoad, physicalCores, logicalCores, cores, zones, gpus);
    }

    private static List<ThermalZoneTelemetry> ReadThermalZones()
    {
        List<ThermalZoneTelemetry> zones = [];

        foreach (var row in SystemData.Query("Name, HighPrecisionTemperature, Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
        {
            string name = row.Get("Name");
            long hi = row.Number("HighPrecisionTemperature");
            long std = row.Number("Temperature");
            double? celsius = hi > 1000 ? (hi / 10.0) - 273.15
                : std > 200 ? std - 273.15
                : null;
            if (celsius is > -20 and < 140)
                zones.Add(new ThermalZoneTelemetry(string.IsNullOrEmpty(name) ? "Thermal Zone" : name, Math.Round(celsius.Value, 1), "ACPI Counter"));
        }

        foreach (var row in SystemData.Query("InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature", @"root\wmi"))
        {
            long raw = row.Number("CurrentTemperature");
            if (raw <= 0) continue;
            double celsius = (raw / 10.0) - 273.15;
            if (celsius is > -20 and < 140)
            {
                string name = row.Get("InstanceName");
                if (!zones.Any(z => Math.Abs(z.Celsius - celsius) < 0.3 && z.Name.Contains(name.Split('\\').FirstOrDefault() ?? "", StringComparison.OrdinalIgnoreCase)))
                    zones.Add(new ThermalZoneTelemetry(string.IsNullOrEmpty(name) ? "ACPI Zone" : name, Math.Round(celsius, 1), "MSAcpi"));
            }
        }

        return zones;
    }

    private static List<GpuTelemetry> ReadGpus()
    {
        List<GpuTelemetry> list = [];

        string nvidiaOut = RunTool("nvidia-smi", "--query-gpu=name,temperature.gpu,clocks.current.graphics,clocks.current.memory,power.draw,power.limit,fan.speed,utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits", 2500);
        if (!string.IsNullOrWhiteSpace(nvidiaOut))
        {
            foreach (string rawLine in nvidiaOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] cols = rawLine.Split(',', StringSplitOptions.TrimEntries);
                if (cols.Length < 10) continue;
                list.Add(new GpuTelemetry(
                    cols[0],
                    ParseNullableDouble(cols[1]),
                    ParseNullableInt(cols[2]),
                    ParseNullableInt(cols[3]),
                    ParseNullableDouble(cols[4]),
                    ParseNullableDouble(cols[5]),
                    ParseNullableInt(cols[6]),
                    ParseNullableInt(cols[7]),
                    (long)(ParseNullableDouble(cols[8]) ?? 0) * SystemData.MiB,
                    (long)(ParseNullableDouble(cols[9]) ?? 0) * SystemData.MiB,
                    "NVIDIA NVML"));
            }
        }

        foreach (var row in SystemData.Query("Name, AdapterRAM, DriverVersion, CurrentRefreshRate, VideoProcessor FROM Win32_VideoController"))
        {
            string name = row.Get("Name");
            if (string.IsNullOrEmpty(name)) continue;
            if (list.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && g.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
                continue;

            long ram = row.Number("AdapterRAM");
            list.Add(new GpuTelemetry(name, null, null, null, null, null, null, null, 0, ram > 0 ? ram : 0, "WMI Display"));
        }

        return list;
    }

    private static readonly object BatteryGate = new();
    private static XElement? _batteryInfo;
    private static DateTime _nextBatteryRead;

    private static XElement? BatteryReportInfo()
    {
        lock (BatteryGate)
        {
            if (DateTime.UtcNow < _nextBatteryRead) return _batteryInfo;
            _nextBatteryRead = DateTime.UtcNow.AddMinutes(10);
            string path = Path.Combine(Path.GetTempPath(), $"crisphaze-{Guid.NewGuid():N}.xml");
            try
            {
                RunTool("powercfg", $"/batteryreport /duration 1 /xml /output \"{path}\"", 8000);
                var battery = XDocument.Load(path).Descendants().FirstOrDefault(e => e.Name.LocalName == "Battery");
                return _batteryInfo = battery == null ? null : new XElement(battery);
            }
            catch { return _batteryInfo = null; }
            finally { try { File.Delete(path); } catch (IOException) { } }
        }
    }

    internal static BatterySnapshot ReadBattery()
    {
        var bat = SystemData.Query("BatteryStatus, EstimatedChargeRemaining, EstimatedRunTime, Chemistry FROM Win32_Battery").FirstOrDefault();
        var staticData = SystemData.Query("* FROM BatteryStaticData", @"root\wmi").FirstOrDefault();
        var fullData = SystemData.Query("FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi").FirstOrDefault();
        var cycleData = SystemData.Query("CycleCount FROM BatteryCycleCount", @"root\wmi").FirstOrDefault();
        var statusWmi = SystemData.Query("RemainingCapacity, ChargeRate, DischargeRate, Voltage, PowerOnline, Charging, Discharging FROM BatteryStatus", @"root\wmi").FirstOrDefault();

        if (bat == null && staticData == null && statusWmi == null)
        {
            return new BatterySnapshot(false, 0, "No battery detected (Desktop / AC)", true, 0, null, false, 0, 0, 0, 0, null, "", "", "", null);
        }

        var report = BatteryReportInfo();
        string Field(string key) => report?.Elements().FirstOrDefault(e => e.Name.LocalName == key)?.Value.Trim() ?? "";
        int Capacity(string key) => int.TryParse(Field(key), out int n) && Field("RelativeCapacity") != "1" ? n : 0;
        int pct = int.TryParse(bat?.Get("EstimatedChargeRemaining"), out int percent) && percent is >= 0 and <= 100 ? percent : -1;
        int statusCode = (int)(bat?.Number("BatteryStatus") ?? 0);
        int estMinutes = (int)(bat?.Number("EstimatedRunTime") ?? 0);
        if (estMinutes > 100_000) estMinutes = 0;

        bool powerOnline = GetBool(statusWmi, "PowerOnline") || statusCode is 2 or 6 or 7 or 8 or 9;
        bool isCharging = GetBool(statusWmi, "Charging") || statusCode is 6 or 7 or 8 or 9;

        int designMWh = (int)(staticData?.Number("DesignedCapacity") ?? 0);
        int fullMWh = (int)(fullData?.Number("FullChargedCapacity") ?? 0);
        int remainMWh = (int)(statusWmi?.Number("RemainingCapacity") ?? 0);
        if (designMWh <= 0) designMWh = Capacity("DesignCapacity");
        if (fullMWh <= 0) fullMWh = Capacity("FullChargeCapacity");
        if (pct < 0 && fullMWh > 0 && remainMWh > 0)
            pct = (int)Math.Clamp(Math.Round(100.0 * remainMWh / fullMWh), 0, 100);

        int cycles = (int)(cycleData?.Number("CycleCount") ?? 0);
        if (cycles <= 0 && int.TryParse(Field("CycleCount"), out int reportedCycles)) cycles = reportedCycles;
        long chargeMw = statusWmi?.Number("ChargeRate") ?? 0;
        long dischargeMw = statusWmi?.Number("DischargeRate") ?? 0;
        double? rateW = chargeMw is > 0 and < 1000000 ? chargeMw / 1000.0 : dischargeMw is > 0 and < 1000000 ? dischargeMw / 1000.0 : null;

        long voltMv = statusWmi?.Number("Voltage") ?? 0;
        double? volts = voltMv is > 0 and < 100000 ? Math.Round(voltMv / 1000.0, 2) : null;

        double? healthPct = designMWh > 0 && fullMWh > 0 ? Math.Round(100.0 * fullMWh / designMWh, 1) : null;

        string statusText = isCharging ? "Charging"
            : powerOnline ? (pct >= 99 ? "Fully Charged (AC)" : "Plugged in (Idle)")
            : "Discharging on Battery";

        return new BatterySnapshot(
            true,
            pct,
            statusText,
            powerOnline,
            estMinutes,
            rateW,
            isCharging,
            designMWh,
            fullMWh,
            remainMWh,
            cycles,
            volts,
            Field("Manufacturer") is { Length: > 0 } make ? make : staticData?.Get("ManufactureName") ?? "",
            Field("SerialNumber") is { Length: > 0 } serial ? serial : staticData?.Get("SerialNumber") ?? "",
            DecodeChemistry(Field("Chemistry") is { Length: > 0 } chemistry ? chemistry : bat?.Get("Chemistry") ?? ""),
            healthPct);
    }

    internal static async Task<string?> GenerateBatteryReportAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), $"battery-report-{Guid.NewGuid():N}.html");
        await Task.Run(() => RunTool("powercfg", $"/batteryreport /output \"{path}\"", 8000));
        return File.Exists(path) ? path : null;
    }

    internal static List<DriveHealthInfo> ReadDrives()
    {
        List<DriveHealthInfo> drives = [];
        Dictionary<string, SystemData.Row> reliabilityById = new(StringComparer.OrdinalIgnoreCase);

        foreach (var rel in SystemData.Query("DeviceId, Temperature, Wear, PowerOnHours, ReadErrorsTotal, WriteErrorsTotal FROM MSFT_StorageReliabilityCounter", @"root\Microsoft\Windows\Storage"))
        {
            string id = rel.Get("DeviceId");
            if (!string.IsNullOrEmpty(id))
                reliabilityById[id] = rel;
        }

        foreach (var disk in SystemData.Query("DeviceId, FriendlyName, MediaType, BusType, HealthStatus, OperationalStatus, Size, FirmwareVersion, SerialNumber FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage"))
        {
            string id = disk.Get("DeviceId");
            reliabilityById.TryGetValue(id, out var rel);

            int mediaCode = (int)disk.Number("MediaType");
            int busCode = (int)disk.Number("BusType");
            int healthCode = int.TryParse(disk.Get("HealthStatus"), out int status) ? status : -1;

            string media = mediaCode switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Disk" };
            string bus = busCode switch { 17 => "NVMe", 11 => "SATA", 7 => "USB", 8 => "RAID", 10 => "SAS", _ => "Storage" };
            string health = healthCode switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" };

            double? temp = rel != null && rel.TryGetValue("Temperature", out var tObj) && int.TryParse(tObj?.ToString(), out int tVal) && tVal > 0 && tVal < 120 ? tVal : null;
            int? wear = rel != null && rel.TryGetValue("Wear", out var wObj) && int.TryParse(wObj?.ToString(), out int wVal) && wVal >= 0 && wVal <= 100 ? wVal : null;
            long? hours = rel != null && rel.TryGetValue("PowerOnHours", out var hObj) && long.TryParse(hObj?.ToString(), out long hVal) && hVal > 0 ? hVal : null;
            long? rErr = rel != null && rel.TryGetValue("ReadErrorsTotal", out var rObj) && long.TryParse(rObj?.ToString(), out long rVal) ? rVal : null;
            long? wErr = rel != null && rel.TryGetValue("WriteErrorsTotal", out var weObj) && long.TryParse(weObj?.ToString(), out long weVal) ? weVal : null;

            drives.Add(new DriveHealthInfo(
                disk.Get("FriendlyName"),
                media,
                bus,
                health,
                disk.TryGetValue("OperationalStatus", out var op) && op is ushort[] codes
                    ? string.Join(", ", codes.Select(code => code switch { 2 => "OK", 3 => "Degraded", 6 => "Error", 10 => "Stopped", _ => $"Status {code}" })) : "Unknown",
                disk.Number("Size"),
                temp,
                wear,
                hours,
                rErr,
                wErr,
                disk.Get("FirmwareVersion"),
                disk.Get("SerialNumber")));
        }

        if (drives.Count == 0)
        {
            foreach (var d in SystemData.Query("Model, InterfaceType, MediaType, Status, Size, FirmwareRevision, SerialNumber FROM Win32_DiskDrive"))
            {
                drives.Add(new DriveHealthInfo(
                    d.Get("Model"),
                    d.Get("MediaType"),
                    d.Get("InterfaceType"),
                    d.Get("Status"),
                    d.Get("Status"),
                    d.Number("Size"),
                    null,
                    null,
                    null,
                    null,
                    null,
                    d.Get("FirmwareRevision"),
                    d.Get("SerialNumber")));
            }
        }

        return drives;
    }

    internal static List<CrashEntry> ReadCrashHistory(int maxEntries = 30)
    {
        List<CrashEntry> items = [];

        // Check Minidump and MEMORY.DMP files first
        string minidumpDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
        if (Directory.Exists(minidumpDir))
        {
            try
            {
                foreach (var fi in new DirectoryInfo(minidumpDir).GetFiles("*.dmp").OrderByDescending(f => f.LastWriteTime).Take(10))
                    items.Add(new CrashEntry(fi.LastWriteTime, "Kernel Minidump", "BSOD Dump", 1001, $"{fi.Name} ({SystemData.Size(fi.Length)})", $"Memory dump file created at {fi.FullName}\nSize: {SystemData.Size(fi.Length)}"));
            }
            catch { }
        }

        string memDmp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "MEMORY.DMP");
        if (File.Exists(memDmp))
        {
            try
            {
                var fi = new FileInfo(memDmp);
                items.Add(new CrashEntry(fi.LastWriteTime, "Full Memory Dump", "BSOD Dump", 1001, $"MEMORY.DMP ({SystemData.Size(fi.Length)})", $"Full kernel dump at {fi.FullName}\nSize: {SystemData.Size(fi.Length)}"));
            }
            catch { }
        }

        ReadEventLogCrashes("System", "*[System[(EventID=41 or EventID=1001 or EventID=6008)]]", "System", items, maxEntries / 2);
        ReadEventLogCrashes("Application", "*[System[(EventID=1000 or EventID=1002)]]", "Application", items, maxEntries / 2);

        return [.. items.OrderByDescending(e => e.Timestamp).Take(maxEntries)];
    }

    private static void ReadEventLogCrashes(string logName, string xPath, string category, List<CrashEntry> target, int limit)
    {
        try
        {
            string xml = RunTool("wevtutil", $"qe {logName} \"/q:{xPath}\" /c:{limit} /rd:true /f:xml", 4000);
            if (string.IsNullOrWhiteSpace(xml)) return;

            var doc = XDocument.Parse($"<Events>{xml}</Events>");
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            foreach (var ev in doc.Descendants(ns + "Event"))
            {
                var sys = ev.Element(ns + "System");
                if (sys == null) continue;

                int eventId = int.TryParse(sys.Element(ns + "EventID")?.Value, out int idVal) ? idVal : 0;
                string provider = sys.Element(ns + "Provider")?.Attribute("Name")?.Value ?? logName;
                string timeRaw = sys.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value ?? "";
                DateTime ts = DateTime.TryParse(timeRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                    ? parsed.ToLocalTime()
                    : DateTime.MinValue;

                var dataItems = ev.Element(ns + "EventData")?.Elements(ns + "Data")
                    .Select(d =>
                    {
                        string? name = d.Attribute("Name")?.Value;
                        string val = d.Value.Trim();
                        return string.IsNullOrEmpty(val) ? "" : (string.IsNullOrEmpty(name) ? val : $"{name}: {val}");
                    })
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList() ?? [];

                string full = dataItems.Count > 0 ? string.Join("\n", dataItems) : $"{provider} Event {eventId}";
                string summary = dataItems.FirstOrDefault() ?? $"Event {eventId}";
                string catLabel = eventId switch
                {
                    41 => "Kernel-Power Critical",
                    6008 => "Unexpected Shutdown",
                    1001 => "BugCheck / WER",
                    1000 => "Application Crash",
                    1002 => "Application Hang",
                    _ => category
                };

                target.Add(new CrashEntry(ts, provider, catLabel, eventId, summary, full));
            }
        }
        catch { }
    }

    internal static (List<DriverEntry> Drivers, int ErrorDeviceCount, int UnsignedCount) ReadDrivers()
    {
        Dictionary<string, int> errorDevices = new(StringComparer.OrdinalIgnoreCase);
        foreach (var err in SystemData.Query("DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0"))
        {
            string id = err.Get("DeviceID");
            if (!string.IsNullOrEmpty(id))
                errorDevices[id] = (int)err.Number("ConfigManagerErrorCode");
        }

        List<DriverEntry> drivers = [];
        int unsigned = 0;
        foreach (var row in SystemData.Query("DeviceID, DeviceName, DriverProviderName, DriverVersion, DriverDate, DeviceClass, InfName, IsSigned FROM Win32_PnPSignedDriver"))
        {
            string name = row.Get("DeviceName");
            if (string.IsNullOrEmpty(name)) continue;

            bool? signed = row.TryGetValue("IsSigned", out var sVal) && sVal is bool b ? b : null;
            if (signed == false) unsigned++;

            string devId = row.Get("DeviceID");
            errorDevices.TryGetValue(devId, out int errCode);

            drivers.Add(new DriverEntry(
                name,
                row.Get("DriverProviderName"),
                row.Get("DriverVersion"),
                FormatWmiDate(row.Get("DriverDate")),
                row.Get("DeviceClass"),
                row.Get("InfName"),
                signed,
                errCode));
        }

        drivers = [.. drivers
            .OrderByDescending(d => d.ErrorCode != 0)
            .ThenBy(d => d.IsSigned)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)];

        return (drivers, errorDevices.Count, unsigned);
    }

    internal static List<IntegrityItem> ReadIntegrityChecks()
    {
        List<IntegrityItem> checks = [];

        // Secure Boot
        bool? secureBoot = ReadDwordBool(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled");
        checks.Add(new IntegrityItem(
            "Secure Boot",
            secureBoot == true ? "Enabled" : secureBoot == false ? "Disabled" : "Unavailable (Legacy / Unknown)",
            secureBoot == true,
            "UEFI firmware Secure Boot protection state."));

        // Windows Defender
        var def = SystemData.Query("AntivirusEnabled, RealTimeProtectionEnabled, AntispywareSignatureAge FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender").FirstOrDefault();
        bool rtp = GetBool(def, "RealTimeProtectionEnabled");
        bool av = GetBool(def, "AntivirusEnabled");
        string sigAge = def?.Get("AntispywareSignatureAge") ?? "";
        checks.Add(new IntegrityItem(
            "Windows Defender Real-Time Protection",
            def == null ? "Status Unavailable" : (rtp && av ? "Active" : "Attention Needed"),
            rtp && av,
            def == null ? "Could not query MSFT_MpComputerStatus." : $"Antivirus: {(av ? "On" : "Off")} • Real-time: {(rtp ? "On" : "Off")} • Signature age: {(string.IsNullOrEmpty(sigAge) ? "?" : sigAge + "d")}"));

        // Pending Reboot
        bool pendingReboot = HasRegistryKey(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")
            || HasRegistryKey(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        checks.Add(new IntegrityItem(
            "Pending System Reboot",
            pendingReboot ? "Reboot Pending" : "Clear",
            !pendingReboot,
            pendingReboot ? "Servicing or Windows Update requires a restart to finalize updates." : "No pending servicing or Windows Update restarts detected."));

        // BitLocker / Device Encryption
        var vols = SystemData.Query("DriveLetter, ProtectionStatus FROM Win32_EncryptableVolume", @"root\cimv2\Security\MicrosoftVolumeEncryption");
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
        var sysVol = vols.FirstOrDefault(v => v.Get("DriveLetter").Equals(systemDrive, StringComparison.OrdinalIgnoreCase));
        if (sysVol != null && int.TryParse(sysVol.Get("ProtectionStatus"), out int pStat))
        {
            string bLabel = pStat switch { 1 => "Protected (Encrypted)", 0 => "Not protected", _ => "Unavailable" };
            checks.Add(new IntegrityItem($"BitLocker ({sysVol.Get("DriveLetter")})", bLabel, pStat == 1, $"Operating system drive protection."));
        }
        else
        {
            checks.Add(new IntegrityItem("BitLocker Encryption", "Unavailable", false, "BitLocker WMI provider unavailable or unsupported edition."));
        }

        // UAC
        bool? uac = ReadDwordBool(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA");
        checks.Add(new IntegrityItem("User Account Control (UAC)", uac == true ? "Enabled" : uac == false ? "Disabled" : "Unavailable", uac == true, "Windows privilege elevation guard."));

        // Recent Update / Hotfix
        var lastFix = SystemData.Query("HotFixID, InstalledOn, Description FROM Win32_QuickFixEngineering")
            .OrderByDescending(r => DateTime.TryParse(r.Get("InstalledOn"), out var dt) ? dt : DateTime.MinValue)
            .FirstOrDefault();
        if (lastFix != null)
        {
            checks.Add(new IntegrityItem("Latest Windows Update", lastFix.Get("HotFixID"), true, $"{lastFix.Get("Description")} installed {lastFix.Get("InstalledOn")}"));
        }

        return checks;
    }

    internal static async Task<(int ExitCode, string Output)> RunIntegrityToolAsync(string exe, string args, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = Path.Combine(Environment.SystemDirectory, exe + ".exe"),
                        Arguments = args,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    }
                };
                proc.Start();
                using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
                var errors = proc.StandardError.ReadToEndAsync();
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = errors.GetAwaiter().GetResult();
                proc.WaitForExit();
                string cleaned = CleanControlOutput(string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
                return (proc.ExitCode, cleaned);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }, ct);
    }

    internal static PowerSnapshot ReadPowerSnapshot(BatterySnapshot? cachedBattery = null, List<GpuTelemetry>? cachedGpus = null)
    {
        string planOut = RunTool("powercfg", "/getactivescheme", 2000);
        string planGuid = "";
        string planName = "Unknown";
        var match = Regex.Match(planOut, @"([0-9a-fA-F\-]{36})\s*\(([^)]+)\)");
        if (match.Success)
        {
            planGuid = match.Groups[1].Value;
            planName = match.Groups[2].Value.Trim();
        }

        var battery = cachedBattery ?? ReadBattery();
        var gpus = cachedGpus ?? ReadGpus();
        var topGpu = gpus.FirstOrDefault(g => g.PowerWatts.HasValue) ?? gpus.FirstOrDefault();

        var perfTotal = SystemData.Query("PercentProcessorPerformance, ProcessorFrequency FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name = '_Total'").FirstOrDefault();
        int cpuPerf = (int)(perfTotal?.Number("PercentProcessorPerformance") ?? 0);
        int cpuFreq = (int)(perfTotal?.Number("ProcessorFrequency") ?? 0);

        List<ProcessPowerSample> topProcs = SampleTopProcesses(8);

        return new PowerSnapshot(
            planName,
            planGuid,
            battery.OnAcPower ? "Plugged in" : "On battery",
            battery.PowerRateWatts,
            battery.IsCharging,
            topGpu?.PowerWatts,
            topGpu?.PowerLimitWatts,
            cpuPerf,
            cpuFreq,
            topProcs);
    }

    private static List<ProcessPowerSample> SampleTopProcesses(int count)
    {
        DateTime now = DateTime.UtcNow;
        Dictionary<int, TimeSpan> currentTimes = [];
        List<(int Pid, string Name, TimeSpan CpuTime, long WorkingSet)> procs = [];

        Dictionary<int, string> iconByPid = [];
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id is 0 or 4) continue;
                TimeSpan cpu = p.TotalProcessorTime;
                currentTimes[p.Id] = cpu;
                iconByPid[p.Id] = ApplicationsService.ResolveProcessIconPath(p.Id, p.ProcessName, p);
                procs.Add((p.Id, p.ProcessName, cpu, p.WorkingSet64));
            }
            catch { }
            finally { p.Dispose(); }
        }

        List<ProcessPowerSample> ranked = [];
        lock (ProcessSampleLock)
        {
            double elapsedMs = (now - _prevSampleTime).TotalMilliseconds;
            if (_prevSampleTime != DateTime.MinValue && elapsedMs is >= 250 and <= 15_000)
            {
                int logicalCount = Math.Max(1, Environment.ProcessorCount);
                foreach (var p in procs)
                {
                    double cpuPct = 0;
                    if (_prevCpuTimes.TryGetValue(p.Pid, out var prev))
                    {
                        double deltaMs = Math.Max(0, (p.CpuTime - prev).TotalMilliseconds);
                        cpuPct = Math.Clamp(100.0 * deltaMs / (elapsedMs * logicalCount), 0, 100);
                    }
                    ranked.Add(new ProcessPowerSample(p.Pid, p.Name, Math.Round(cpuPct, 1), p.WorkingSet, iconByPid.GetValueOrDefault(p.Pid, "")));
                }
            }


            _prevCpuTimes = currentTimes;
            _prevSampleTime = now;
        }

        return [.. ranked.OrderByDescending(r => r.CpuPercent).ThenByDescending(r => r.MemoryBytes).Take(count)];
    }

    private static string RunTool(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, fileName + ".exe"),
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs)) { proc.Kill(true); return ""; }
            stderr.GetAwaiter().GetResult();
            return stdout.GetAwaiter().GetResult().Trim();
        }
        catch { return ""; }
    }

    private static string CleanControlOutput(string raw)
    {
        // sfc/dism may emit null bytes when UTF-16 output is captured without BOM
        return raw.Replace("\0", "").Trim();
    }

    private static double? ParseNullableDouble(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ? val : null;

    private static int? ParseNullableInt(string text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) ? val : null;

    private static bool GetBool(SystemData.Row? row, string key)
        => row != null && row.TryGetValue(key, out var val) && val is bool b && b;

    private static bool? ReadDwordBool(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey);
            if (key?.GetValue(valueName) is int i) return i != 0;
        }
        catch { }
        return null;
    }

    private static bool HasRegistryKey(RegistryHive hive, string subKey)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey);
            return key != null;
        }
        catch { return false; }
    }

    private static string FormatWmiDate(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (raw.Length >= 8 && DateTime.TryParseExact(raw[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt.ToString("yyyy-MM-dd");
        return raw;
    }

    private static string DecodeChemistry(string code) => code switch
    {
        "1" => "Other",
        "2" => "Unknown",
        "3" => "Lead Acid",
        "4" => "Nickel Cadmium",
        "5" => "Nickel Metal Hydride",
        "6" => "Lithium-Ion",
        "7" => "Zinc Air",
        "8" or "LiP" or "LIPO" => "Lithium Polymer",
        "LION" => "Lithium-Ion",
        _ => code
    };
}
