using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Net.NetworkInformation;
using System.Diagnostics;
using static CrispHaze.SystemData;

namespace CrispHaze;

internal static class DiskData
{
    public static List<Meter> Read(HashSet<string>? mounted = null)
    {
        List<Meter> drives = [];
        var hardware = Query("* FROM Win32_DiskDrive").OrderBy(r => r.Number("Index"));
        var seen = mounted ?? new HashSet<string>();
        foreach (var disk in hardware)
        {
            long index = disk.Number("Index");
            var partitions = Query($"* FROM Win32_DiskPartition WHERE DiskIndex={index}");
            List<Row> volumes = [];
            foreach (var part in partitions)
            {
                var id = part.Get("DeviceID");
                if (id.Contains('\'')) continue;
                using var partition = new System.Management.ManagementObject("Win32_DiskPartition.DeviceID='" + id + "'");
                try
                {
                    using var related = partition.GetRelated("Win32_LogicalDisk");
                    foreach (System.Management.ManagementObject volume in related)
                    {
                        using (volume)
                        {
                            if (volume["DeviceID"] is not string name || name.Length != 2 || name[1] != ':' || !seen.Add(name)) continue;
                            var row = new Row();
                            foreach (System.Management.PropertyData property in volume.Properties)
                                if (property.Value != null) row[property.Name] = property.Value;
                            volumes.Add(row);
                        }
                    }
                }
                catch (Exception e) when (e is System.Management.ManagementException or COMException or UnauthorizedAccessException) { }
            }
            var details = new List<Detail> { new("Model", disk.Get("Model")), new("Disk capacity", Size(disk.Number("Size"))) };
            foreach (var volume in volumes)
            {
                details.Add(new($"{volume.Get("DeviceID")}  {volume.Get("VolumeName")}", ""));
                details.Add(new("Free space", $"{Size(volume.Number("FreeSpace"))} of {Size(volume.Number("Size"))}"));
                details.Add(new("File system", volume.Get("FileSystem")));
            }
            Append(details, "Disk properties", new[] { disk });
            Append(details, "Partition", partitions);
            Append(details, "Volume", volumes);
            foreach (var volume in volumes)
            {
                long total = volume.Number("Size");
                string label = volume.Get("VolumeName");
                if (string.IsNullOrWhiteSpace(label)) label = "Local Disk";
                string title = $"{label} ({volume.Get("DeviceID")})";
                var volumeDetails = new List<Detail>
                {
                    new("Physical disk", $"Disk {index}"),
                    new("Model", disk.Get("Model")),
                    new("File system", volume.Get("FileSystem"))
                };
                volumeDetails.AddRange(details);
                drives.Add(new(title, Math.Max(0, total - volume.Number("FreeSpace")), total, volumeDetails));
            }
            if (volumes.Count == 0)
                drives.Add(new($"Disk {index} · {disk.Get("Model")}", 0, 0, details));
        }
        return drives;
    }

    internal static string[] Roots()
    {
        var mounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Read(mounted);
        return mounted.Select(letter => letter + "\\").ToArray();
    }
}

internal class PerformanceData
{
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    private long previousIdle, previousTime, previousRx, previousTx, previousTick;
    public (string Cpu, string Memory, string Disk, string Network, string Gpu) Sample()
    {
        string cpu = "Sampling…";
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            long elapsed = kernel + user - previousTime;
            if (previousTime != 0 && elapsed > 0)
                cpu = $"{Math.Clamp(100d * (1 - (idle - previousIdle) / (double)elapsed), 0, 100):0.0}%";
            previousTime = kernel + user;
            previousIdle = idle;
        }
        var memory = Physical();
        long rx = 0, tx = 0;
        foreach (var adapter in Adapters())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                var stats = adapter.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
            catch (NetworkInformationException) { }
        }
        var tick = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(previousTick, tick).TotalSeconds;
        string Rate(long bytes) => Size(Math.Max(0, (long)(bytes / seconds))) + "/s";
        string network = previousTick == 0 ? "Sampling…" : $"↓ {Rate(rx - previousRx)}   ↑ {Rate(tx - previousTx)}";
        (previousRx, previousTx, previousTick) = (rx, tx, tick);
        var disk = Query("DiskReadBytesPersec,DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'").FirstOrDefault();
        var engines = Query("Name,UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
        var peak = engines.GroupBy(r => r.Get("Name").Split("luid_").Last()).Select(g => g.Sum(r => r.Number("UtilizationPercentage"))).DefaultIfEmpty().Max();
        return (cpu, $"{memory.Percent:0.0}%   ·   {Size(memory.Used)}",
            disk == null ? "Unavailable" : $"Read {Size(disk.Number("DiskReadBytesPersec"))}/s   Write {Size(disk.Number("DiskWriteBytesPersec"))}/s",
            network, engines.Count == 0 ? "Unavailable" : $"{Math.Min(100, peak)}%");
    }
}
