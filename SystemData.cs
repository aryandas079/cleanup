using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace CrispHaze;

internal record Detail(string Label, string Value);
internal record Section(string Name, string Summary, List<Detail> Details);
internal record Meter(string Name, long Used, long Total, List<Detail> Details)
{
    public double Percent => Total > 0 ? 100.0 * Used / Total : 0;
    public long Free => Math.Max(0, Total - Used);
}

internal static class SystemData
{
    internal const long MiB = 1024 * 1024;
    internal static string Size(long value)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        int unit = 0;
        double scaled = value;
        while (scaled >= 1024 && unit < units.Length - 1) { scaled /= 1024; unit++; }
        return $"{scaled:0.##} {units[unit]}";
    }

    internal class Row : Dictionary<string, object>
    {
        public string Get(string key) => TryGetValue(key, out var value) ? value.ToString()?.Trim() ?? "" : "";
        public long Number(string key) => long.TryParse(Get(key), out var n) ? n : 0;
    }

    internal static List<Row> Query(string query, string scope = @"root\cimv2")
    {
        List<Row> rows = [];
        try
        {
            using var search = new ManagementObjectSearcher(scope, "SELECT " + query);
            search.Options.Timeout = TimeSpan.FromSeconds(8);
            using var results = search.Get();
            foreach (ManagementObject result in results)
            {
                using (result)
                {
                    Row row = new();
                    foreach (PropertyData field in result.Properties)
                        if (field.Value != null) row[field.Name] = field.Value;
                    rows.Add(row);
                }
            }
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.ExternalException) { }
        return rows;
    }

    private static string Format(string key, object value)
    {
        if (value is Array entries)
        {
            if (value is ushort[] chars && key is "UserFriendlyName" or "SerialNumberID" or "ManufacturerName" or "ProductCodeID")
                return new string(chars.Where(c => c != 0).Select(c => (char)c).ToArray());
            return string.Join(", ", entries.Cast<object>());
        }
        if (value is bool flag) return flag ? "Yes" : "No";
        var text = value.ToString()?.Trim() ?? "";
        if (text.Length == 25 && text[14] == '.' && (key.Contains("Date") || key == "LastBootUpTime"))
        {
            try { return ManagementDateTimeConverter.ToDateTime(text).ToString("g"); }
            catch (ArgumentException) { }
        }
        if (!long.TryParse(text, out var n)) return text;
        return key switch
        {
            "Capacity" or "Size" or "AdapterRAM" or "FreeSpace" or "TotalPhysicalMemory" or "CacheSize" => Size(n),
            "L2CacheSize" or "L3CacheSize" or "FreePhysicalMemory" or "TotalVisibleMemorySize" or
                "FreeVirtualMemory" or "TotalVirtualMemorySize" or "TotalSwapSpaceSize" or "SizeStoredInPagingFiles" => Size(n * 1024),
            "CurrentClockSpeed" or "MaxClockSpeed" or "ExtClock" => $"{n} MHz",
            "CurrentRefreshRate" or "MaxRefreshRate" or "MinRefreshRate" => $"{n} Hz",
            "ConfiguredClockSpeed" => $"{n} MT/s",
            "ConfiguredVoltage" or "MinVoltage" or "MaxVoltage" => $"{n} mV",
            "DataWidth" or "TotalWidth" or "AddressWidth" => $"{n} bit",
            "LoadPercentage" => $"{n}%",
            "CurrentVoltage" when (n & 128) != 0 => $"{(n & 127) / 10.0:0.0} V",
            "SMBIOSMemoryType" => RamType(n),
            "FormFactor" when n == 12 => "SO-DIMM",
            "FormFactor" when n == 8 => "DIMM",
            "Architecture" => n switch { 9 => "x64", 12 => "ARM64", 0 => "x86", _ => text },
            "Speed" when n > 100000 => $"{n / 1e6:N0} Mbps",
            "Speed" => $"{n} MT/s",
            _ => text
        };
    }

    private static string RamType(long n) => n switch
    {
        24 => "DDR3", 26 => "DDR4", 30 => "LPDDR4", 34 => "DDR5", 35 => "LPDDR5", _ => $"Type {n}"
    };

    private static string Label(string key) => Regex.Replace(key, @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
    internal static void Append(List<Detail> details, string title, IEnumerable<Row> rows)
    {
        int index = 0;
        foreach (var row in rows)
        {
            index++;
            details.Add(new(index == 1 ? title : $"{title} {index}", ""));
            foreach (var (key, value) in row.OrderBy(p => p.Key == "Name" ? "" : p.Key))
            {
                if (key is "CreationClassName" or "SystemCreationClassName" or "SystemName" or "CSCreationClassName" or "OSCreationClassName") continue;
                var text = Format(key, value);
                if (text.Length > 0) details.Add(new(Label(key), text));
            }
        }
    }

    internal static IEnumerable<NetworkInterface> Adapters() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n =>
            (n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
            && !n.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase)
            && !n.Name.StartsWith("vSwitch", StringComparison.OrdinalIgnoreCase)
            && !n.Name.StartsWith("Local Area Connection*", StringComparison.OrdinalIgnoreCase)
            && !n.Name.EndsWith("-0000", StringComparison.Ordinal)
            && !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase));

    internal static Section Hardware(string name)
    {
        List<Detail> details = [];
        string summary = "";
        List<Row> Read(string title, string query, string scope = @"root\cimv2")
        {
            var data = Query(query, scope);
            Append(details, title, data);
            return data;
        }
        static string Names(List<Row> rows, string key = "Name") =>
            string.Join(" · ", rows.Select(r => r.Get(key)).Where(v => v.Length > 0).Distinct());
        switch (name)
        {
            case "CPU":
                var cpus = Read("Processor", "* FROM Win32_Processor");
                summary = Names(cpus).Replace("(R)", "").Replace("(TM)", "");
                if (cpus.Count > 0)
                {
                    details.Insert(0, new("Logical processors", cpus.Sum(c => c.Number("NumberOfLogicalProcessors")).ToString()));
                    details.Insert(0, new("Physical cores", cpus.Sum(c => c.Number("NumberOfCores")).ToString()));
                    details.Insert(0, new("Model", summary));
                }
                break;
            case "GPU":
                var gpus = Read("Graphics adapter", "* FROM Win32_VideoController");
                summary = Names(gpus).Replace("(R)", "").Replace("NVIDIA GeForce ", "").Replace(" Laptop GPU", "");
                // The legacy WMI AdapterRAM field cannot represent more than 4 GB.
                details.RemoveAll(d => d.Label == "Adapter RAM");
                using (var adapters = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    foreach (var key in adapters?.GetSubKeyNames() ?? [])
                    {
                        if (!int.TryParse(key, out _)) continue;
                        using var device = adapters!.OpenSubKey(key);
                        if (device?.GetValue("HardwareInformation.qwMemorySize") is long bytes && bytes > 0)
                            details.Add(new($"{device.GetValue("DriverDesc")} · video memory", Size(bytes)));
                    }
                }
                break;
            case "RAM":
                var sticks = Read("Memory module", "* FROM Win32_PhysicalMemory");
                if (sticks.Count > 0)
                    summary = $"{Size(sticks.Sum(r => r.Number("Capacity")))} {RamType(sticks[0].Number("SMBIOSMemoryType"))} · {sticks.Count} module{(sticks.Count == 1 ? "" : "s")}";
                Read("Memory array", "MemoryDevices,MaxCapacityEx,Location,MemoryErrorCorrection FROM Win32_PhysicalMemoryArray");
                break;
            case "Storage":
                var disks = Read("Physical disk", "* FROM Win32_DiskDrive");
                if (disks.Count > 0)
                    summary = $"{Size(disks.Sum(r => r.Number("Size")))} · {disks.Count} physical disk{(disks.Count == 1 ? "" : "s")}";
                Read("Partition", "* FROM Win32_DiskPartition");
                break;
            case "Display":
                var monitors = Read("Monitor", "* FROM WmiMonitorID WHERE Active=True", @"root\wmi");
                var modes = Read("Active display mode", "Name,CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate,CurrentBitsPerPixel,VideoModeDescription FROM Win32_VideoController WHERE CurrentHorizontalResolution IS NOT NULL");
                summary = string.Join(" · ", modes.Select(m => $"{m.Get("CurrentHorizontalResolution")} × {m.Get("CurrentVerticalResolution")}  {m.Get("CurrentRefreshRate")} Hz"));
                if (summary == "") summary = Names(monitors, "InstanceName");
                Read("Panel dimensions (cm)", "MaxHorizontalImageSize,MaxVerticalImageSize,InstanceName FROM WmiMonitorBasicDisplayParams WHERE Active=True", @"root\wmi");
                break;
            case "Motherboard":
                var boards = Read("Baseboard", "* FROM Win32_BaseBoard");
                summary = $"{Names(boards, "Manufacturer")} {Names(boards, "Product")}".Trim();
                Read("BIOS", "* FROM Win32_BIOS");
                Read("Computer", "* FROM Win32_ComputerSystem");
                break;
            case "Wi-Fi / Ethernet":
                var interfaces = Adapters()
                    .OrderByDescending(n => n.OperationalStatus == OperationalStatus.Up).ToList();
                summary = string.Join(" · ", interfaces.Where(i => i.OperationalStatus == OperationalStatus.Up).Select(i => i.Name + " connected"));
                if (summary == "" && interfaces.Count > 0) summary = "Disconnected";
                foreach (var net in interfaces)
                {
                    details.Add(new(net.Name, ""));
                    details.Add(new("Adapter", net.Description));
                    details.Add(new("Status", net.OperationalStatus.ToString()));
                    if (net.Speed > 0) details.Add(new("Link speed", $"{net.Speed / 1e6:N0} Mbps"));
                    details.Add(new("MAC address", net.GetPhysicalAddress().ToString()));
                    var ip = net.GetIPProperties();
                    details.Add(new("Addresses", string.Join(", ", ip.UnicastAddresses.Select(a => a.Address))));
                    details.Add(new("Gateway", string.Join(", ", ip.GatewayAddresses.Select(a => a.Address))));
                    details.Add(new("DNS", string.Join(", ", ip.DnsAddresses)));
                }
                Read("Network hardware", "* FROM Win32_NetworkAdapter WHERE PhysicalAdapter=True");
                break;
            case "Bluetooth":
                var radios = Read("Bluetooth device", "Name,Manufacturer,Status,Service,DeviceID,HardwareID,ConfigManagerErrorCode,Present FROM Win32_PnPEntity WHERE PNPClass='Bluetooth'");
                summary = radios.FirstOrDefault(r => r.Get("DeviceID").StartsWith("USB", StringComparison.OrdinalIgnoreCase))?.Get("Name")
                    ?? radios.FirstOrDefault()?.Get("Name") ?? "No adapter reported";
                break;
            case "Windows":
                var os = Read("Operating system", "* FROM Win32_OperatingSystem");
                using (var version = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    summary = $"{Names(os, "Caption").Replace("Microsoft ", "")} {version?.GetValue("DisplayVersion")}".Trim();
                    foreach (var key in new[] { "DisplayVersion", "EditionID", "BuildLabEx", "UBR", "InstallationType" })
                        if (version?.GetValue(key) is object value) details.Add(new(Label(key), value.ToString()!));
                }
                break;
        }
        return new(name, summary.Length > 0 ? summary : "Unavailable", details);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public long Total, Available, CommitLimit, CommitAvailable, Virtual, VirtualFree, Extended;
    }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    internal static Meter Physical()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) return new("Physical memory", 0, 0, []);
        return new("Physical memory", status.Total - status.Available, status.Total,
            [new("Commit limit", Size(status.CommitLimit)), new("Committed", Size(status.CommitLimit - status.CommitAvailable))]);
    }

    internal static Meter PageFile()
    {
        var pages = Query("* FROM Win32_PageFileUsage");
        List<Detail> details = [];
        foreach (var page in pages)
        {
            details.Add(new(page.Get("Name"), ""));
            details.Add(new("Allocated", Size(page.Number("AllocatedBaseSize") * MiB)));
            details.Add(new("In use", Size(page.Number("CurrentUsage") * MiB)));
            details.Add(new("Peak usage", Size(page.Number("PeakUsage") * MiB)));
        }
        return new("Pagefile", pages.Sum(r => r.Number("CurrentUsage")) * MiB, pages.Sum(r => r.Number("AllocatedBaseSize")) * MiB, details);
    }

    internal static Meter WorkingSet()
    {
        var system = Query("WorkingSet,WorkingSetPeak,WorkingSetPrivate FROM Win32_PerfRawData_PerfProc_Process WHERE IDProcess=4").FirstOrDefault();
        if (system == null) return new("System working set", 0, 0, []);
        var memory = Physical();
        return new("System working set", system.Number("WorkingSet"), memory.Total,
            [new("Peak working set", Size(system.Number("WorkingSetPeak"))), new("Private working set", Size(system.Number("WorkingSetPrivate"))),
             new("Available physical memory", Size(memory.Free))]);
    }
}
