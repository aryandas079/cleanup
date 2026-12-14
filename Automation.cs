using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using static CrispHaze.SystemData;

namespace CrispHaze;

public sealed partial class MainWindow
{
    private AutomationPersistedState? _automationState;
    private readonly SemaphoreSlim _automationRunLock = new(1, 1);
    private bool _automationCompact;
    private bool _automationStarted;

    private void InitializeAutomationScheduler()
    {
        if (_automationStarted) return;
        _automationStarted = true;
        _ = RunAutomationBackgroundLoopAsync(_lifetime.Token);
    }

    private async Task RunAutomationBackgroundLoopAsync(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
        catch (OperationCanceledException) { return; }

        _automationState = await EnsureAutomationStateAsync();

        while (!token.IsCancellationRequested)
        {
            if (AppSettingsStore.Current.EnableBackgroundAutomation)
                await ExecuteDueRulesAsync(onlyDue: true, token);
            try { await Task.Delay(TimeSpan.FromSeconds(45), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void AutomationPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 800;
        if (compact == _automationCompact) return;
        _automationCompact = compact;
        AutomationRightColumn.Width = compact ? new GridLength(0) : new GridLength(0.92, GridUnitType.Star);
        Grid.SetColumn(AutomationRightColumnPanel, compact ? 0 : 1);
        Grid.SetRow(AutomationRightColumnPanel, compact ? 1 : 0);
    }

    // The rules file is read and parsed off the UI thread so opening the tab never blocks on disk/JSON.
    private async Task<AutomationPersistedState> EnsureAutomationStateAsync()
    {
        if (_automationState != null) return _automationState;
        var loaded = await Task.Run(AutomationService.LoadState);
        return _automationState ??= loaded;
    }

    private async void ShowAutomation()
    {
        _automationState = await EnsureAutomationStateAsync();
        RefreshAutomationUi();
    }

    private async void RefreshAutomation_Click(object sender, RoutedEventArgs e)
        => await ExecuteDueRulesAsync(onlyDue: true, _lifetime.Token);

    private async void RunAllAutomation_Click(object sender, RoutedEventArgs e)
        => await ExecuteDueRulesAsync(onlyDue: false, _lifetime.Token);

    private async Task ExecuteDueRulesAsync(bool onlyDue, CancellationToken token)
    {
        _automationState = await EnsureAutomationStateAsync();
        if (!await _automationRunLock.WaitAsync(0, token)) return;

        bool uiAvailable = AutomationRunDueButton != null;
        if (uiAvailable && !onlyDue)
        {
            AutomationRunDueButton!.IsEnabled = false;
            AutomationRunDueButton.Content = "Running…";
        }

        try
        {
            DateTime now = DateTime.UtcNow;
            var targets = _automationState.Rules
                .Where(r => r.Enabled && (!onlyDue || AutomationService.IsDue(r, now)))
                .ToList();

            if (targets.Count == 0)
            {
                if (AutomationPage?.Visibility == Visibility.Visible) RefreshAutomationUi();
                return;
            }

            List<AutomationLogEntry> newWarnings = [];
            foreach (var rule in targets)
            {
                if (token.IsCancellationRequested) break;
                var (log, freed) = await AutomationService.ExecuteRuleAsync(rule, _automationState.DirectoryBaselines, token);
                _automationState.Logs.Insert(0, log);
                _automationState.TotalBytesReclaimed += freed;
                if (log.Severity == "Warning") newWarnings.Add(log);
            }

            var state = _automationState;
            await Task.Run(() => AutomationService.SaveState(state));

            DispatcherQueue.TryEnqueue(() =>
            {
                if (newWarnings.Count > 0 && AppSettingsStore.Current.ShowAutomationAlerts && AutomationAlertBanner != null)
                {
                    var latest = newWarnings[0];
                    AutomationAlertBanner.Title = latest.RuleName;
                    AutomationAlertBanner.Message = newWarnings.Count == 1
                        ? latest.Summary
                        : $"{latest.Summary} (+{newWarnings.Count - 1} more alert(s))";
                    AutomationAlertBanner.IsOpen = true;
                }
                RefreshAutomationUi();
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            _automationRunLock.Release();
            if (uiAvailable)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    AutomationRunDueButton!.IsEnabled = true;
                    AutomationRunDueButton.Content = "Run all enabled";
                });
            }
        }
    }

    private void RefreshAutomationUi()
    {
        if (_automationState == null || AutomationRulesRows == null) return;

        var rules = _automationState.Rules;
        int enabledCount = rules.Count(r => r.Enabled);
        int warningCount = _automationState.Logs.Take(25).Count(l => l.Severity == "Warning");

        AutomationActiveStat.Text = $"{enabledCount}/{rules.Count}";
        AutomationAlertsStat.Text = warningCount.ToString();
        AutomationReclaimedStat.Text = Size(_automationState.TotalBytesReclaimed);
        AutomationEngineSubtitle.Text = $"{enabledCount} active rule(s)  ·  Checks run every 45s while app is open";

        var latestCheck = rules.Where(r => r.LastRunUtc.HasValue).Max(r => r.LastRunUtc);
        AutomationLastCheckText.Text = latestCheck.HasValue
            ? $"Last run {latestCheck.Value.ToLocalTime():g}"
            : "No scheduled checks executed yet";

        var activeWarning = _automationState.Logs.FirstOrDefault(l => l.Severity == "Warning");
        if (activeWarning != null)
        {
            AutomationAlertBadge.Text = "Alert";
            AutomationAlertBadge.Foreground = Brush("SystemFillColorCautionBrush");
            AutomationAlertSummary.Text = $"{activeWarning.RuleName}: {activeWarning.Summary}";
        }
        else
        {
            AutomationAlertBadge.Text = "OK";
            AutomationAlertBadge.Foreground = Brush("SystemFillColorSuccessBrush");
            AutomationAlertSummary.Text = "All monitored thresholds are healthy";
        }

        var lastReport = _automationState.Logs.FirstOrDefault(l => !string.IsNullOrEmpty(l.ArtifactPath) && File.Exists(l.ArtifactPath));
        AutomationReportSubtitle.Text = lastReport != null
            ? $"Latest: {Path.GetFileName(lastReport.ArtifactPath)}"
            : "Click to generate & view HTML health report";

        if (AutomationTabs.SelectedItem == AutomationRulesTab) RenderAutomationRules();
        else RenderAutomationLogs();
    }

    private void AutomationTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (AutomationRulesPanel == null) return;
        bool rules = sender.SelectedItem == AutomationRulesTab;
        AutomationRulesPanel.Visibility = rules ? Visibility.Visible : Visibility.Collapsed;
        AutomationLogsPanel.Visibility = rules ? Visibility.Collapsed : Visibility.Visible;
        if (rules) RenderAutomationRules();
        else RenderAutomationLogs();
    }

    private void AutomationFilter_Changed(object sender, TextChangedEventArgs e) => RenderAutomationRules();

    private void RenderAutomationRules()
    {
        if (_automationState == null || AutomationRulesRows == null) return;
        AutomationRulesRows.Children.Clear();

        string filter = AutomationRulesSearch.Text?.Trim() ?? "";
        var items = string.IsNullOrEmpty(filter)
            ? _automationState.Rules
            : _automationState.Rules.Where(r =>
                r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.DescribeTrigger().Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        if (items.Count == 0)
        {
            AutomationRulesRows.Children.Add(Text("No matching automation rules.", secondary: true));
            return;
        }

        foreach (var rule in items)
        {
            var row = Columns(38, -1, 0, 0, 0);
            row.ColumnSpacing = 12;

            var iconBadge = CreateAppIconBadge("", rule.Glyph);

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var title = Text(rule.Name, size: 13.5);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            left.Children.Add(title);

            string last = rule.LastRunUtc.HasValue ? $"  ·  {rule.LastStatus}" : "  ·  Not run yet";
            var sub = Text($"{rule.DescribeTrigger()}{last}", secondary: true, size: 11.5);
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            left.Children.Add(sub);

            var runBtn = new Button { Content = "Run" };
            runBtn.Click += async (_, _) =>
            {
                runBtn.IsEnabled = false;
                runBtn.Content = "Running…";
                var (log, freed) = await AutomationService.ExecuteRuleAsync(rule, _automationState.DirectoryBaselines, _lifetime.Token);
                _automationState.Logs.Insert(0, log);
                _automationState.TotalBytesReclaimed += freed;
                AutomationService.SaveState(_automationState);
                RefreshAutomationUi();
                if (!string.IsNullOrEmpty(log.ArtifactPath) && File.Exists(log.ArtifactPath))
                    OpenPathInShell(log.ArtifactPath);
            };

            var editBtn = new Button { Content = "Edit" };
            editBtn.Click += async (_, _) => await ShowRuleEditorDialogAsync(rule);

            var toggle = new ToggleSwitch
            {
                IsOn = rule.Enabled,
                OnContent = "On",
                OffContent = "Off",
                MinWidth = 0
            };
            toggle.Toggled += (_, _) =>
            {
                rule.Enabled = toggle.IsOn;
                AutomationService.SaveState(_automationState);
                RefreshAutomationUi();
            };

            Place(row, iconBadge, left, runBtn, editBtn, toggle);
            AutomationRulesRows.Children.Add(CreateSpacedCardBorder(row));
        }
    }

    private void RenderAutomationLogs()
    {
        if (_automationState == null || AutomationLogsRows == null) return;
        AutomationLogsRows.Children.Clear();

        if (_automationState.Logs.Count == 0)
        {
            AutomationLogsRows.Children.Add(Text("No automation activity recorded yet. Run any rule to log results.", secondary: true));
            return;
        }

        foreach (var log in _automationState.Logs.Take(40))
        {
            var row = Columns(38, -1, 0, 0);
            row.ColumnSpacing = 12;

            string glyph = log.Severity == "Warning" ? "\uE7BA" : log.Severity == "Success" ? "\uE73E" : "\uE946";
            var iconBadge = CreateAppIconBadge("", glyph);

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var title = Text(log.RuleName, size: 13.5);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            left.Children.Add(title);
            var sub = Text(log.Summary, secondary: true, size: 11.5);
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            left.Children.Add(sub);

            var statusText = Text(log.Severity, size: 12);
            statusText.VerticalAlignment = VerticalAlignment.Center;
            statusText.Foreground = log.Severity switch
            {
                "Warning" => Brush("SystemFillColorCautionBrush"),
                "Success" => Brush("SystemFillColorSuccessBrush"),
                _ => Brush("TextFillColorSecondaryBrush")
            };

            var timeText = Text(log.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm"), secondary: true, size: 12);
            timeText.VerticalAlignment = VerticalAlignment.Center;

            Place(row, iconBadge, left, statusText, timeText);
            var btn = CreateSpacedCardButton(row);
            btn.Click += async (_, _) =>
            {
                if (!string.IsNullOrEmpty(log.ArtifactPath) && File.Exists(log.ArtifactPath))
                    OpenPathInShell(log.ArtifactPath);
                else
                    await Details(log.RuleName,
                    [
                        new Detail("Time", log.TimestampUtc.ToLocalTime().ToString("f")),
                        new Detail("Status", log.Severity),
                        new Detail("Summary", log.Summary),
                        new Detail("Details", log.DetailText)
                    ]);
            };
            AutomationLogsRows.Children.Add(btn);
        }
    }

    private void AutomationAlertsCard_Click(object sender, RoutedEventArgs e)
    {
        AutomationTabs.SelectedItem = AutomationLogsTab;
        RenderAutomationLogs();
    }

    private async void AutomationReportsCard_Click(object sender, RoutedEventArgs e)
    {
        _automationState ??= AutomationService.LoadState();
        var rule = _automationState.Rules.FirstOrDefault(r => r.Kind == AutomationRuleKind.MonthlyHealthReport)
            ?? new AutomationRule
            {
                Id = "report-now",
                Name = "System Health Report",
                Kind = AutomationRuleKind.MonthlyHealthReport,
                Frequency = AutomationFrequency.Monthly
            };

        var (log, _) = await AutomationService.ExecuteRuleAsync(rule, _automationState.DirectoryBaselines, _lifetime.Token);
        _automationState.Logs.Insert(0, log);
        AutomationService.SaveState(_automationState);
        RefreshAutomationUi();
        if (!string.IsNullOrEmpty(log.ArtifactPath) && File.Exists(log.ArtifactPath))
            OpenPathInShell(log.ArtifactPath);
    }

    private void ClearAutomationLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_automationState == null) return;
        _automationState.Logs.Clear();
        AutomationAlertBanner.IsOpen = false;
        AutomationService.SaveState(_automationState);
        RefreshAutomationUi();
    }

    private async void NewAutomationRule_Click(object sender, RoutedEventArgs e)
        => await ShowRuleEditorDialogAsync(null);

    private async Task ShowRuleEditorDialogAsync(AutomationRule? existing)
    {
        _automationState ??= AutomationService.LoadState();
        bool isNew = existing == null;

        var nameBox = new TextBox
        {
            Header = "Rule name",
            PlaceholderText = "e.g. Alert when D:\\ falls below 30 GB",
            Text = existing?.Name ?? ""
        };

        var kindBox = new ComboBox { Header = "Rule action", HorizontalAlignment = HorizontalAlignment.Stretch };
        (AutomationRuleKind Kind, string Label, double DefaultThreshold, string ThresholdHeader, bool NeedsFolder)[] kindDefs =
        [
            (AutomationRuleKind.CleanTemporaryFiles, "Clean temporary files", 24, "Minimum file age (hours)", true),
            (AutomationRuleKind.LowStorageAlert, "Notify on low storage", 20, "Minimum free space (GB)", true),
            (AutomationRuleKind.HighRamAlert, "Alert on high RAM usage", 90, "RAM usage threshold (%)", false),
            (AutomationRuleKind.OrganizeFolder, "Automatically organize folder", 0, "", true),
            (AutomationRuleKind.DirectoryGrowthAlert, "Notify on fast directory growth", 500, "Growth spike threshold (MB)", true),
            (AutomationRuleKind.DuplicateScan, "Schedule duplicate scan", 0, "", true),
            (AutomationRuleKind.MonthlyHealthReport, "Generate system health report", 0, "", true)
        ];
        foreach (var kd in kindDefs) kindBox.Items.Add(kd.Label);
        kindBox.SelectedIndex = existing != null ? Array.FindIndex(kindDefs, k => k.Kind == existing.Kind) : 0;
        if (kindBox.SelectedIndex < 0) kindBox.SelectedIndex = 0;

        var freqBox = new ComboBox { Header = "Schedule frequency", HorizontalAlignment = HorizontalAlignment.Stretch };
        freqBox.Items.Add("Every monitor check (live)");
        freqBox.Items.Add("Hourly");
        freqBox.Items.Add("Daily");
        freqBox.Items.Add("Weekly");
        freqBox.Items.Add("Monthly");
        freqBox.SelectedIndex = existing != null ? (int)existing.Frequency : 3;

        var thresholdBox = new NumberBox
        {
            Header = "Threshold",
            Value = existing?.ThresholdValue ?? kindDefs[kindBox.SelectedIndex].DefaultThreshold,
            Minimum = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };

        var folderBox = new TextBox
        {
            Header = "Target folder / drive (optional for storage/temp)",
            Text = existing?.TargetPath ?? ""
        };
        var browseBtn = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Bottom };
        browseBtn.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var picked = await picker.PickSingleFolderAsync();
            if (picked != null) folderBox.Text = picked.Path;
        };

        var folderGrid = Columns(-1, 0);
        Place(folderGrid, folderBox, browseBtn);

        void SyncKindFields()
        {
            var def = kindDefs[Math.Clamp(kindBox.SelectedIndex, 0, kindDefs.Length - 1)];
            bool showThreshold = !string.IsNullOrEmpty(def.ThresholdHeader);
            thresholdBox.Visibility = showThreshold ? Visibility.Visible : Visibility.Collapsed;
            if (showThreshold)
            {
                thresholdBox.Header = def.ThresholdHeader;
                if (isNew) thresholdBox.Value = def.DefaultThreshold;
            }
            folderGrid.Visibility = def.NeedsFolder ? Visibility.Visible : Visibility.Collapsed;
        }
        kindBox.SelectionChanged += (_, _) => SyncKindFields();
        SyncKindFields();

        var form = new StackPanel { Spacing = 12, MinWidth = 420 };
        form.Children.Add(nameBox);
        form.Children.Add(kindBox);
        form.Children.Add(freqBox);
        form.Children.Add(thresholdBox);
        form.Children.Add(folderGrid);

        var dialog = new ContentDialog
        {
            RequestedTheme = ThemeBrushes.ActualTheme,
            Title = isNew ? "Create Maintenance Rule" : "Edit Rule",
            Content = form,
            PrimaryButtonText = isNew ? "Create rule" : "Save changes",
            SecondaryButtonText = !isNew && !existing!.IsBuiltIn ? "Delete rule" : "",
            CloseButtonText = "Cancel",
            XamlRoot = AutomationPage.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var chosen = kindDefs[kindBox.SelectedIndex];
            string ruleName = string.IsNullOrWhiteSpace(nameBox.Text) ? chosen.Label : nameBox.Text.Trim();
            double threshold = double.IsNaN(thresholdBox.Value) ? chosen.DefaultThreshold : thresholdBox.Value;
            var freq = (AutomationFrequency)Math.Clamp(freqBox.SelectedIndex, 0, 4);

            if (isNew)
            {
                _automationState.Rules.Add(new AutomationRule
                {
                    Name = ruleName,
                    Kind = chosen.Kind,
                    Frequency = freq,
                    Enabled = true,
                    ThresholdValue = threshold,
                    TargetPath = folderBox.Text.Trim(),
                    IsBuiltIn = false
                });
            }
            else
            {
                existing!.Name = ruleName;
                existing.Kind = chosen.Kind;
                existing.Frequency = freq;
                existing.ThresholdValue = threshold;
                existing.TargetPath = folderBox.Text.Trim();
            }

            AutomationService.SaveState(_automationState);
            RefreshAutomationUi();
        }
        else if (result == ContentDialogResult.Secondary && !isNew && !existing!.IsBuiltIn)
        {
            _automationState.Rules.Remove(existing);
            AutomationService.SaveState(_automationState);
            RefreshAutomationUi();
        }
    }
}
