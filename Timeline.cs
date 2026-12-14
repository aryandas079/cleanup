using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CrispHaze;

internal sealed record TimelineEvent(DateTime When, string Kind, string Title, string Detail);

// One chronological list built from what Windows and the app already record:
// app installs, free-space changes and scans, cleanups, crashes and slow boots.
internal static class Timeline
{
    internal static readonly string[] Kinds = ["Installs", "Storage", "Cleanup", "Crashes", "Performance"];

    internal static List<TimelineEvent> Read(int days = 60)
    {
        var since = DateTime.Now.AddDays(-days);
        var events = new List<TimelineEvent>();

        try
        {
            foreach (var app in Dependencies.InstalledApps())
                if (app.InstalledOn is { } on && on >= since)
                    events.Add(new(on.Date.AddHours(12), "Installs", $"Installed {app.Name}",
                        string.Join("  ·  ", new[] { app.Publisher, app.Version.Length > 0 ? "v" + app.Version : "" }.Where(s => s.Length > 0))));
        }
        catch { }

        // Free space: report each change of 2 GB or more between consecutive samples.
        foreach (var drive in ScanHistory.Samples().GroupBy(s => s.Root, StringComparer.OrdinalIgnoreCase))
        {
            SpaceSample? previous = null;
            foreach (var sample in drive.OrderBy(s => s.Utc))
            {
                if (previous != null && Math.Abs(sample.Free - previous.Free) >= 2L * 1024 * 1024 * 1024 && sample.Utc.ToLocalTime() >= since)
                {
                    long change = previous.Free - sample.Free;
                    events.Add(new(sample.Utc.ToLocalTime(), "Storage",
                        change > 0 ? $"{drive.Key.TrimEnd('\\')} lost {SystemData.Size(change)} of free space" : $"{drive.Key.TrimEnd('\\')} gained {SystemData.Size(-change)} of free space",
                        $"{SystemData.Size(sample.Free)} free of {SystemData.Size(sample.Total)}"));
                }
                previous = sample;
            }
        }
        foreach (var root in StorageReader.Drives())
            foreach (var (taken, _) in ScanHistory.List(root))
                if (taken.ToLocalTime() >= since)
                    events.Add(new(taken.ToLocalTime(), "Storage", $"Scanned {root.TrimEnd('\\')}", "Snapshot saved for What changed"));

        foreach (var batch in Quarantine.Batches())
            events.Add(new(batch.DeletedUtc.ToLocalTime(), "Cleanup", $"Cleaned up {SystemData.Size(batch.Bytes)}",
                $"{batch.Label}  ·  {batch.Entries.Count:N0} files in Recovery until {batch.ExpiresUtc.ToLocalTime():d MMM}"));

        try
        {
            foreach (var crash in SystemHealthService.ReadCrashHistory(40))
                if (crash.Timestamp >= since)
                    events.Add(new(crash.Timestamp, "Crashes", crash.Category, crash.Summary));
        }
        catch { }

        events.AddRange(BootEvents(since));
        return events.OrderByDescending(e => e.When).Take(300).ToList();
    }

    // Boot and shutdown times, slow-boot causes, and low-memory warnings.
    private static IEnumerable<TimelineEvent> BootEvents(DateTime since)
    {
        var list = new List<TimelineEvent>();
        void Query(string log, string xpath, int count, Func<int, Dictionary<string, string>, (string Title, string Detail)?> describe)
        {
            string xml = Run("wevtutil", $"qe \"{log}\" \"/q:{xpath}\" /c:{count} /rd:true /f:xml");
            if (string.IsNullOrWhiteSpace(xml)) return;
            try
            {
                XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
                foreach (var ev in XDocument.Parse($"<Events>{xml}</Events>").Descendants(ns + "Event"))
                {
                    var sys = ev.Element(ns + "System");
                    int id = int.TryParse(sys?.Element(ns + "EventID")?.Value, out var v) ? v : 0;
                    var raw = sys?.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value ?? "";
                    if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when)) continue;
                    when = when.ToLocalTime();
                    if (when < since) continue;
                    var data = (ev.Element(ns + "EventData")?.Elements(ns + "Data") ?? [])
                        .Where(d => d.Attribute("Name") != null)
                        .GroupBy(d => d.Attribute("Name")!.Value).ToDictionary(g => g.Key, g => g.First().Value);
                    if (describe(id, data) is { } text) list.Add(new(when, "Performance", text.Title, text.Detail));
                }
            }
            catch { }
        }

        static string Seconds(Dictionary<string, string> data, string key) =>
            data.TryGetValue(key, out var ms) && long.TryParse(ms, out var value) ? $"{value / 1000.0:0.#} s" : "";

        Query("Microsoft-Windows-Diagnostics-Performance/Operational", "*[System[(EventID=100 or EventID=200 or (EventID>=101 and EventID<=110))]]", 60,
            (id, data) => id switch
            {
                100 => ($"Boot took {Seconds(data, "BootTime")}", "Windows startup"),
                200 => ($"Shutdown took {Seconds(data, "ShutdownTime")}", "Windows shutdown"),
                _ => ($"Slowed boot: {data.GetValueOrDefault("FriendlyName") ?? data.GetValueOrDefault("Name") ?? "a component"}",
                      $"Added {Seconds(data, "DegradationTime")} to startup")
            });
        Query("System", "*[System[Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004]]", 20,
            (_, _) => ("Windows ran low on memory", "Resource Exhaustion Detector warning"));
        return list;
    }

    private static string Run(string tool, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool + ".exe"), arguments)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            });
            if (process == null) return "";
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000)) { process.Kill(true); return ""; }
            return output.GetAwaiter().GetResult();
        }
        catch { return ""; }
    }
}
