using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CrispHaze;

internal enum AutomationRuleKind
{
    CleanTemporaryFiles,
    LowStorageAlert,
    HighRamAlert,
    OrganizeFolder,
    DirectoryGrowthAlert,
    DuplicateScan,
    MonthlyHealthReport
}

internal enum AutomationFrequency
{
    Live,
    Hourly,
    Daily,
    Weekly,
    Monthly
}

internal sealed class AutomationRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public AutomationRuleKind Kind { get; set; }
    public AutomationFrequency Frequency { get; set; }
    public bool Enabled { get; set; } = true;
    public double ThresholdValue { get; set; }
    public string TargetPath { get; set; } = "";
    public DateTime? LastRunUtc { get; set; }
    public string LastStatus { get; set; } = "Ready";
    public bool IsBuiltIn { get; set; }

    public string Glyph => Kind switch
    {
        AutomationRuleKind.CleanTemporaryFiles => "\uE74D",
        AutomationRuleKind.LowStorageAlert => "\uEDA2",
        AutomationRuleKind.HighRamAlert => "\uEEA0",
        AutomationRuleKind.OrganizeFolder => "\uE8B7",
        AutomationRuleKind.DirectoryGrowthAlert => "\uE9D2",
        AutomationRuleKind.DuplicateScan => "\uE8C8",
        AutomationRuleKind.MonthlyHealthReport => "\uE9D9",
        _ => "\uE945"
    };

    public string DescribeTrigger()
    {
        string freq = Frequency switch
        {
            AutomationFrequency.Live => "Every monitor check",
            AutomationFrequency.Hourly => "Hourly",
            AutomationFrequency.Daily => "Daily",
            AutomationFrequency.Weekly => "Weekly",
            AutomationFrequency.Monthly => "Monthly",
            _ => "Scheduled"
        };

        return Kind switch
        {
            AutomationRuleKind.LowStorageAlert => $"{freq}  ·  Alert below {ThresholdValue:0.#} GB free",
            AutomationRuleKind.HighRamAlert => $"{freq}  ·  Alert above {ThresholdValue:0.#}% RAM",
            AutomationRuleKind.DirectoryGrowthAlert => $"{freq}  ·  Alert growth ≥ {ThresholdValue:0.#} MB  ·  {TargetPath}",
            AutomationRuleKind.CleanTemporaryFiles => string.IsNullOrEmpty(TargetPath) ? $"{freq}  ·  System & User Temp" : $"{freq}  ·  {TargetPath}",
            AutomationRuleKind.OrganizeFolder or AutomationRuleKind.DuplicateScan => string.IsNullOrEmpty(TargetPath) ? freq : $"{freq}  ·  {TargetPath}",
            _ => freq
        };
    }
}

internal sealed record AutomationLogEntry(
    DateTime TimestampUtc,
    string RuleId,
    string RuleName,
    string Severity,
    string Summary,
    string DetailText,
    string ArtifactPath = "");

internal sealed class AutomationPersistedState
{
    public List<AutomationRule> Rules { get; set; } = [];
    public List<AutomationLogEntry> Logs { get; set; } = [];
    public Dictionary<string, long> DirectoryBaselines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public long TotalBytesReclaimed { get; set; }
}

internal static class AutomationService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly object StoreLock = new();

    private static string StateDirectory => AppEnvironment.DataDirectory;

    private static string StateFile => Path.Combine(StateDirectory, "automation-state.json");

    internal static string ReportsDirectory { get; } = AppEnvironment.Migrated(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "CleanApp Health Reports", "CrispHaze Health Reports");

    internal static AutomationPersistedState LoadState()
    {
        lock (StoreLock)
        {
            try
            {
                if (File.Exists(StateFile))
                {
                    var loaded = JsonSerializer.Deserialize<AutomationPersistedState>(File.ReadAllText(StateFile), JsonOpts);
                    if (loaded is { Rules.Count: > 0 })
                    {
                        loaded.DirectoryBaselines ??= new(StringComparer.OrdinalIgnoreCase);
                        loaded.Logs ??= [];
                        return loaded;
                    }
                }
            }
            catch { }

            var initial = CreateDefaultState();
            SaveState(initial);
            return initial;
        }
    }

    internal static void SaveState(AutomationPersistedState state)
    {
        lock (StoreLock)
        {
            try
            {
                Directory.CreateDirectory(StateDirectory);
                if (state.Logs.Count > 50)
                    state.Logs = state.Logs.Take(50).ToList();
                for (int i = 0; i < state.Logs.Count; i++)
                {
                    if (state.Logs[i].DetailText.Length > 700)
                        state.Logs[i] = state.Logs[i] with { DetailText = state.Logs[i].DetailText[..700] + "\n…" };
                }
                File.WriteAllText(StateFile, JsonSerializer.Serialize(state, JsonOpts));
            }
            catch { }
        }
    }

    private static AutomationPersistedState CreateDefaultState()
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        return new AutomationPersistedState
        {
            Rules =
            [
                new AutomationRule
                {
                    Id = "temp-weekly",
                    Name = "Clean temporary files every week",
                    Kind = AutomationRuleKind.CleanTemporaryFiles,
                    Frequency = AutomationFrequency.Weekly,
                    // Off until the person turns it on: it deletes files without asking each time.
                    Enabled = false,
                    ThresholdValue = 24,
                    IsBuiltIn = true
                },
                new AutomationRule
                {
                    Id = "low-storage",
                    Name = "Notify when storage falls below 20 GB",
                    Kind = AutomationRuleKind.LowStorageAlert,
                    Frequency = AutomationFrequency.Live,
                    Enabled = true,
                    ThresholdValue = 20,
                    IsBuiltIn = true
                },
                new AutomationRule
                {
                    Id = "high-ram",
                    Name = "Alert when RAM usage exceeds 90%",
                    Kind = AutomationRuleKind.HighRamAlert,
                    Frequency = AutomationFrequency.Live,
                    Enabled = true,
                    ThresholdValue = 90,
                    IsBuiltIn = true
                },
                new AutomationRule
                {
                    Id = "organize-downloads",
                    Name = "Automatically organize Downloads",
                    Kind = AutomationRuleKind.OrganizeFolder,
                    Frequency = AutomationFrequency.Daily,
                    Enabled = false,
                    TargetPath = Directory.Exists(downloads) ? downloads : docs,
                    IsBuiltIn = true
                },
                new AutomationRule
                {
                    Id = "dir-growth",
                    Name = "Notify when a directory grows unusually fast",
                    Kind = AutomationRuleKind.DirectoryGrowthAlert,
                    Frequency = AutomationFrequency.Hourly,
                    Enabled = true,
                    ThresholdValue = 500, // 500 MB spike threshold
                    TargetPath = Directory.Exists(downloads) ? downloads : localAppData,
                    IsBuiltIn = true
                },
                new AutomationRule
                {
                    Id = "dup-scan",
                    Name = "Schedule duplicate scans",
                    Kind = AutomationRuleKind.DuplicateScan,
                    Frequency = AutomationFrequency.Weekly,
                    Enabled = false,
                    TargetPath = Directory.Exists(downloads) ? downloads : docs,
                    IsBuiltIn = true
                },
                new AutomationRule
                {
                    Id = "monthly-report",
                    Name = "Generate monthly system health reports",
                    Kind = AutomationRuleKind.MonthlyHealthReport,
                    Frequency = AutomationFrequency.Monthly,
                    Enabled = true,
                    TargetPath = ReportsDirectory,
                    IsBuiltIn = true
                }
            ]
        };
    }

    internal static bool IsDue(AutomationRule rule, DateTime nowUtc)
    {
        if (!rule.Enabled) return false;
        if (!rule.LastRunUtc.HasValue) return true;

        TimeSpan age = nowUtc - rule.LastRunUtc.Value;
        return rule.Frequency switch
        {
            AutomationFrequency.Live => age.TotalMinutes >= 2,
            AutomationFrequency.Hourly => age.TotalHours >= 1,
            AutomationFrequency.Daily => age.TotalDays >= 1,
            AutomationFrequency.Weekly => age.TotalDays >= 7,
            AutomationFrequency.Monthly => age.TotalDays >= 30,
            _ => false
        };
    }

    internal static async Task<(AutomationLogEntry Log, long BytesReclaimed)> ExecuteRuleAsync(
        AutomationRule rule,
        Dictionary<string, long> growthBaselines,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            DateTime now = DateTime.UtcNow;
            rule.LastRunUtc = now;

            return rule.Kind switch
            {
                AutomationRuleKind.CleanTemporaryFiles => RunTempCleanup(rule, now, ct),
                AutomationRuleKind.LowStorageAlert => RunLowStorageCheck(rule, now),
                AutomationRuleKind.HighRamAlert => RunHighRamCheck(rule, now),
                AutomationRuleKind.OrganizeFolder => RunOrganizeFolder(rule, now, ct),
                AutomationRuleKind.DirectoryGrowthAlert => RunDirectoryGrowthCheck(rule, growthBaselines, now, ct),
                AutomationRuleKind.DuplicateScan => RunDuplicateScan(rule, now, ct),
                AutomationRuleKind.MonthlyHealthReport => RunMonthlyHealthReport(rule, now),
                _ => (new AutomationLogEntry(now, rule.Id, rule.Name, "Info", "No action", ""), 0L)
            };
        }, ct);
    }

    private static (AutomationLogEntry, long) RunTempCleanup(AutomationRule rule, DateTime now, CancellationToken ct)
    {
        List<string> roots = [];
        if (!string.IsNullOrWhiteSpace(rule.TargetPath) && Directory.Exists(rule.TargetPath))
            roots.Add(rule.TargetPath);
        else
        {
            roots.Add(Path.GetTempPath());
            string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            if (Directory.Exists(winTemp)) roots.Add(winTemp);
        }

        double minAgeHours = rule.ThresholdValue > 0 ? rule.ThresholdValue : 24;
        DateTime cutoff = DateTime.UtcNow.AddHours(-minAgeHours);
        long freed = 0;
        int deleted = 0;

        foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*", opts))
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    if (fi.LastWriteTimeUtc > cutoff) continue;
                    long len = fi.Length;
                    fi.Attributes = FileAttributes.Normal;
                    fi.Delete();
                    freed += len;
                    deleted++;
                }
                catch { }
            }
        }

        string summary = deleted == 0
            ? "Temporary folders are already clean."
            : $"Deleted {deleted} expired temp file(s), freed {SystemData.Size(freed)}.";
        rule.LastStatus = summary;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, "Success", summary, $"Scanned: {string.Join(", ", roots)}\nFreed: {SystemData.Size(freed)} ({deleted} files)"), freed);
    }

    private static (AutomationLogEntry, long) RunLowStorageCheck(AutomationRule rule, DateTime now)
    {
        double thresholdGb = rule.ThresholdValue > 0 ? rule.ThresholdValue : 20;
        long thresholdBytes = (long)(thresholdGb * 1024 * 1024 * 1024);

        List<string> low = [];
        List<string> all = [];
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            if (!string.IsNullOrWhiteSpace(rule.TargetPath) &&
                !drive.Name.StartsWith(rule.TargetPath[..Math.Min(2, rule.TargetPath.Length)], StringComparison.OrdinalIgnoreCase))
                continue;

            string freeStr = SystemData.Size(drive.AvailableFreeSpace);
            all.Add($"{drive.Name.TrimEnd('\\')} {freeStr} free / {SystemData.Size(drive.TotalSize)}");
            if (drive.AvailableFreeSpace < thresholdBytes)
                low.Add($"{drive.Name.TrimEnd('\\')} ({freeStr} free)");
        }

        bool triggered = low.Count > 0;
        string summary = triggered
            ? $"Low disk space (< {thresholdGb:0.#} GB): {string.Join(", ", low)}"
            : $"Storage healthy across {all.Count} drive(s).";
        rule.LastStatus = summary;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, triggered ? "Warning" : "Success", summary, string.Join("\n", all)), 0);
    }

    private static (AutomationLogEntry, long) RunHighRamCheck(AutomationRule rule, DateTime now)
    {
        double thresholdPct = rule.ThresholdValue > 0 ? rule.ThresholdValue : 90;
        var ram = SystemData.Physical();
        bool triggered = ram.Percent >= thresholdPct;
        string summary = triggered
            ? $"High RAM alert: {ram.Percent:0.0}% used ({SystemData.Size(ram.Used)} / {SystemData.Size(ram.Total)})"
            : $"RAM usage normal: {ram.Percent:0.0}% ({SystemData.Size(ram.Free)} free)";
        rule.LastStatus = summary;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, triggered ? "Warning" : "Success", summary,
            $"Consumed: {SystemData.Size(ram.Used)}\nAvailable: {SystemData.Size(ram.Free)}\nTotal: {SystemData.Size(ram.Total)}"), 0);
    }

    private static (AutomationLogEntry, long) RunOrganizeFolder(AutomationRule rule, DateTime now, CancellationToken ct)
    {
        string folder = string.IsNullOrWhiteSpace(rule.TargetPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : rule.TargetPath;

        if (!Directory.Exists(folder))
        {
            rule.LastStatus = "Target folder not found.";
            return (new AutomationLogEntry(now, rule.Id, rule.Name, "Warning", rule.LastStatus, folder), 0);
        }

        int moved = 0;
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);

        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            if (ct.IsCancellationRequested) break;
            if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
            string ext = file.Extension.ToLowerInvariant();
            if (ext is ".tmp" or ".crdownload" or ".part" or ".opdownload" or ".ini" or ".lnk") continue;

            string category = FileExplorerService.ClassifySmartCategory(false, ext);
            string targetDir = Path.Combine(folder, category);
            Directory.CreateDirectory(targetDir);

            string dest = Path.Combine(targetDir, file.Name);
            int copyIdx = 1;
            string stem = Path.GetFileNameWithoutExtension(file.Name);
            while (File.Exists(dest))
            {
                dest = Path.Combine(targetDir, $"{stem} ({copyIdx}){file.Extension}");
                copyIdx++;
            }

            try
            {
                file.MoveTo(dest);
                moved++;
                counts[category] = counts.GetValueOrDefault(category) + 1;
            }
            catch { }
        }

        string breakdown = counts.Count > 0 ? string.Join(", ", counts.Select(kv => $"{kv.Value} → {kv.Key}")) : "Folder already organized";
        string summary = moved > 0 ? $"Organized {moved} file(s): {breakdown}" : "No loose files needed organizing.";
        rule.LastStatus = summary;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, moved > 0 ? "Success" : "Info", summary, $"Folder: {folder}\n{breakdown}", folder), 0);
    }

    private static (AutomationLogEntry, long) RunDirectoryGrowthCheck(
        AutomationRule rule,
        Dictionary<string, long> growthBaselines,
        DateTime now,
        CancellationToken ct)
    {
        string folder = string.IsNullOrWhiteSpace(rule.TargetPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : rule.TargetPath;

        if (!Directory.Exists(folder))
        {
            rule.LastStatus = "Target folder not found.";
            return (new AutomationLogEntry(now, rule.Id, rule.Name, "Warning", rule.LastStatus, folder), 0);
        }

        long currentBytes = ApplicationsService.MeasureDirectoryBytes(folder, ct);
        double thresholdMb = rule.ThresholdValue > 0 ? rule.ThresholdValue : 500;
        long thresholdBytes = (long)(thresholdMb * 1024 * 1024);

        if (!growthBaselines.TryGetValue(folder, out long previousBytes))
        {
            growthBaselines[folder] = currentBytes;
            string initMsg = $"Baseline set for {Path.GetFileName(folder)}: {SystemData.Size(currentBytes)}";
            rule.LastStatus = initMsg;
            return (new AutomationLogEntry(now, rule.Id, rule.Name, "Info", initMsg, $"Monitoring {folder}", folder), 0);
        }

        long delta = currentBytes - previousBytes;
        growthBaselines[folder] = currentBytes;

        if (delta >= thresholdBytes)
        {
            string alert = $"Rapid growth in {Path.GetFileName(folder)}: +{SystemData.Size(delta)} (now {SystemData.Size(currentBytes)})";
            rule.LastStatus = alert;
            return (new AutomationLogEntry(now, rule.Id, rule.Name, "Warning", alert,
                $"Folder: {folder}\nPrevious: {SystemData.Size(previousBytes)}\nCurrent: {SystemData.Size(currentBytes)}\nGrowth: +{SystemData.Size(delta)}", folder), 0);
        }

        string deltaText = delta >= 0 ? $"+{SystemData.Size(delta)}" : $"-{SystemData.Size(-delta)}";
        string okMsg = $"{Path.GetFileName(folder)} steady ({SystemData.Size(currentBytes)}, {deltaText})";
        rule.LastStatus = okMsg;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, "Success", okMsg, $"Folder: {folder}\nCurrent size: {SystemData.Size(currentBytes)}", folder), 0);
    }

    private static (AutomationLogEntry, long) RunDuplicateScan(AutomationRule rule, DateTime now, CancellationToken ct)
    {
        string folder = string.IsNullOrWhiteSpace(rule.TargetPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : rule.TargetPath;

        if (!Directory.Exists(folder))
        {
            rule.LastStatus = "Scan folder not found.";
            return (new AutomationLogEntry(now, rule.Id, rule.Name, "Warning", rule.LastStatus, folder), 0);
        }

        Dictionary<long, List<string>> bySize = [];
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        int inspected = 0;

        foreach (var fi in new DirectoryInfo(folder).EnumerateFiles("*", opts))
        {
            if (ct.IsCancellationRequested || inspected >= 15_000) break;
            inspected++;
            try
            {
                if (fi.Length < 64 * 1024) continue;
                if (!bySize.TryGetValue(fi.Length, out var paths))
                    bySize[fi.Length] = paths = [];
                paths.Add(fi.FullName);
            }
            catch { }
        }

        List<(long Size, List<string> Files)> dupGroups = [];
        long wasted = 0;

        foreach (var kv in bySize.Where(k => k.Value.Count >= 2))
        {
            if (ct.IsCancellationRequested) break;
            Dictionary<string, List<string>> byHash = new(StringComparer.OrdinalIgnoreCase);
            foreach (string path in kv.Value)
            {
                try
                {
                    using var stream = File.OpenRead(path);
                    string hash = Convert.ToHexString(SHA256.HashData(stream));
                    if (!byHash.TryGetValue(hash, out var list))
                        byHash[hash] = list = [];
                    list.Add(path);
                }
                catch { }
            }
            foreach (var group in byHash.Values.Where(v => v.Count >= 2))
            {
                dupGroups.Add((kv.Key, group));
                wasted += kv.Key * (group.Count - 1);
            }
        }

        Directory.CreateDirectory(ReportsDirectory);
        string reportPath = Path.Combine(ReportsDirectory, $"duplicates-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        var sb = new StringBuilder();
        sb.AppendLine($"Duplicate Scan Report ({DateTime.Now:f})");
        sb.AppendLine($"Target: {folder} ({inspected} files checked)");
        sb.AppendLine($"Duplicate Groups: {dupGroups.Count}, Reclaimable: {SystemData.Size(wasted)}");
        sb.AppendLine();
        foreach (var g in dupGroups.OrderByDescending(x => x.Size * (x.Files.Count - 1)))
        {
            sb.AppendLine($"[{SystemData.Size(g.Size)} each × {g.Files.Count}]");
            foreach (var p in g.Files) sb.AppendLine($"  {p}");
            sb.AppendLine();
        }
        File.WriteAllText(reportPath, sb.ToString());

        string summary = dupGroups.Count == 0
            ? $"No duplicates found in {Path.GetFileName(folder)} ({inspected} files checked)."
            : $"Found {dupGroups.Count} duplicate group(s) ({SystemData.Size(wasted)} reclaimable).";
        rule.LastStatus = summary;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, dupGroups.Count > 0 ? "Warning" : "Success", summary, sb.ToString(), reportPath), 0);
    }

    private static (AutomationLogEntry, long) RunMonthlyHealthReport(AutomationRule rule, DateTime now)
    {
        var cpuGpu = SystemHealthService.ReadCpuAndGpu();
        var bat = SystemHealthService.ReadBattery();
        var drives = SystemHealthService.ReadDrives();
        var checks = SystemHealthService.ReadIntegrityChecks();
        var crashes = SystemHealthService.ReadCrashHistory(10);
        var ram = SystemData.Physical();

        string outDir = string.IsNullOrWhiteSpace(rule.TargetPath) ? ReportsDirectory : rule.TargetPath;
        Directory.CreateDirectory(outDir);
        string filePath = Path.Combine(outDir, $"system-health-report-{DateTime.Now:yyyy-MM-dd}.html");

        static string Enc(string s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Monthly System Health Report</title>");
        sb.AppendLine("<style>body{font-family:Segoe UI,sans-serif;max-width:900px;margin:32px auto;padding:0 20px;color:#1f2937;background:#f8fafc}h1{margin-bottom:4px}.meta{color:#64748b;margin-bottom:24px}.card{background:#fff;border:1px solid #e2e8f0;border-radius:12px;padding:18px;margin-bottom:16px}table{width:100%;border-collapse:collapse}th,td{text-align:left;padding:8px 6px;border-bottom:1px solid #f1f5f9;font-size:14px}.ok{color:#15803d;font-weight:600}.warn{color:#b45309;font-weight:600}</style></head><body>");
        sb.AppendLine($"<h1>Monthly System Health Report</h1><div class=\"meta\">Generated {Enc(DateTime.Now.ToString("f"))} · {Enc(Environment.MachineName)}</div>");

        sb.AppendLine("<div class=\"card\"><h2>CPU, GPU & Memory</h2><table>");
        sb.AppendLine($"<tr><td>Processor</td><td>{Enc(cpuGpu.CpuName)} ({cpuGpu.PhysicalCores}C/{cpuGpu.LogicalProcessors}T, {(cpuGpu.CpuTempC.HasValue ? $"{cpuGpu.CpuTempC:0.0} °C" : "Sensor N/A")})</td></tr>");
        foreach (var g in cpuGpu.Gpus)
            sb.AppendLine($"<tr><td>GPU</td><td>{Enc(g.Name)} ({(g.TempC.HasValue ? $"{g.TempC:0.0} °C" : "Active")})</td></tr>");
        sb.AppendLine($"<tr><td>Memory</td><td>{SystemData.Size(ram.Used)} / {SystemData.Size(ram.Total)} ({ram.Percent:0.0}%)</td></tr>");
        if (bat.HasBattery)
            sb.AppendLine($"<tr><td>Battery</td><td>{bat.ChargePercent}% ({Enc(bat.StatusText)}, Health {(bat.HealthPercent.HasValue ? $"{bat.HealthPercent:0.0}%" : "N/A")}, {bat.CycleCount} cycles)</td></tr>");
        sb.AppendLine("</table></div>");

        sb.AppendLine("<div class=\"card\"><h2>Storage Drives</h2><table><tr><th>Drive</th><th>Interface</th><th>Size</th><th>Health</th></tr>");
        foreach (var d in drives)
            sb.AppendLine($"<tr><td>{Enc(d.Name)}</td><td>{Enc(d.BusType)} {Enc(d.MediaType)}</td><td>{SystemData.Size(d.SizeBytes)}</td><td class=\"{(d.HealthStatus == "Healthy" ? "ok" : "warn")}\">{Enc(d.HealthStatus)}</td></tr>");
        sb.AppendLine("</table></div>");

        sb.AppendLine("<div class=\"card\"><h2>Windows Integrity & Security</h2><table>");
        foreach (var c in checks)
            sb.AppendLine($"<tr><td>{Enc(c.Name)}</td><td class=\"{(c.IsOk ? "ok" : "warn")}\">{Enc(c.Status)}</td><td>{Enc(c.DetailText)}</td></tr>");
        sb.AppendLine("</table></div>");

        sb.AppendLine($"<div class=\"card\"><h2>Recent Critical / Crash Events ({crashes.Count})</h2><table>");
        foreach (var cr in crashes)
            sb.AppendLine($"<tr><td>{cr.Timestamp:yyyy-MM-dd HH:mm}</td><td>{Enc(cr.Category)}</td><td>{Enc(cr.Summary)}</td></tr>");
        sb.AppendLine("</table></div></body></html>");

        File.WriteAllText(filePath, sb.ToString());
        string summary = $"Saved health report: {Path.GetFileName(filePath)}";
        rule.LastStatus = summary;
        return (new AutomationLogEntry(now, rule.Id, rule.Name, "Success", summary, $"Saved to {filePath}", filePath), 0);
    }
}
