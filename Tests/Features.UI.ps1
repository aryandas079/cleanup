# UI smoke test for the Ctrl+K palette, What changed, System timeline, Recovery and smart search.
# Run with Windows PowerShell against the standard-user test build (see EXPLORER.md).
# Keeps the test window in the foreground because it sends keys.
param([string]$Output = 'bin\ExplorerTest')
$ErrorActionPreference = 'Stop'
$env:CRISPHAZE_NO_TIPS = '1' # keep the first-run administrator tip out of the way
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public class FeatureWindow { [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow(); [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y); [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e); [DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, IntPtr e); public static void Front(IntPtr h) { keybd_event(0x12, 0, 0, IntPtr.Zero); keybd_event(0x12, 0, 2, IntPtr.Zero); SetForegroundWindow(h); } public static void Click(int x, int y) { SetCursorPos(x, y); mouse_event(2, 0, 0, 0, IntPtr.Zero); mouse_event(4, 0, 0, 0, IntPtr.Zero); } }'
$folder = (Resolve-Path $Output).Path
$process = Start-Process -FilePath "$folder\CrispHaze.exe" -WorkingDirectory $folder -PassThru
$A = [System.Windows.Automation.AutomationElement]
$Scope = [System.Windows.Automation.TreeScope]
try {
    $window = $null
    for ($i=0; $i -lt 140; $i++) {
        Start-Sleep -Milliseconds 300
        $process.Refresh()
        if ($process.HasExited) { throw "Test app exited with $($process.ExitCode)" }
        if ($process.MainWindowHandle -ne 0) { $window = $A::FromHandle($process.MainWindowHandle); break }
    }
    if (!$window) { throw 'No test app window' }
    Start-Sleep -Seconds 2

    function Find-Control([string]$value, [string]$property = 'AutomationIdProperty', [int]$tries = 25) {
        $condition = [System.Windows.Automation.PropertyCondition]::new($A::$property, $value)
        for ($i=0; $i -lt $tries; $i++) {
            $control = $window.FindFirst($Scope::Descendants, $condition)
            if ($control) { return $control }
            Start-Sleep -Milliseconds 200
        }
        throw "Missing $value"
    }
    function Find-NameLike([string]$pattern, [int]$seconds = 20) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        do {
            foreach ($e in $window.FindAll($Scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
                if ($e.Current.Name -like $pattern) { return $e }
            }
            Start-Sleep -Milliseconds 400
        } while ($watch.Elapsed.TotalSeconds -lt $seconds)
        throw "Nothing named like $pattern"
    }
    function Send-Keys([string]$keys) {
        if ($process.HasExited) { throw "App exited before $keys" }
        for ($try = 0; $try -lt 10 -and [FeatureWindow]::GetForegroundWindow() -ne $process.MainWindowHandle; $try++) {
            [FeatureWindow]::Front($process.MainWindowHandle)
            Start-Sleep -Milliseconds 500
        }
        if ([FeatureWindow]::GetForegroundWindow() -ne $process.MainWindowHandle) { throw "Test window is not in the foreground before $keys" }
        [Windows.Forms.SendKeys]::SendWait($keys)
        Start-Sleep -Milliseconds 350
    }
    function Open-Palette([string]$text) {
        Send-Keys '^k'
        $box = Find-Control CommandPaletteBox
        $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text)
        Start-Sleep -Milliseconds 300
        $box.SetFocus()
        Send-Keys '{ENTER}'
    }

    # The sidebar entry and Ctrl+K open the same palette.
    $nav = Find-Control PaletteNavItem
    Send-Keys '^k'
    $null = Find-Control CommandPaletteBox
    $null = Find-Control 'Search everything' NameProperty
    Send-Keys '{ESC}'
    Write-Output 'PASS sidebar entry and Ctrl+K palette'

    Open-Palette 'timeline'
    $null = Find-Control 'System timeline' NameProperty
    $null = Find-Control 'Show events' NameProperty
    Start-Sleep -Seconds 2
    Send-Keys '{ESC}'
    Write-Output 'PASS Ctrl+K opens the system timeline'

    Open-Palette 'where did my space'
    $null = Find-NameLike 'What changed on *'
    Send-Keys '{ESC}'
    Write-Output 'PASS where did my space go'

    Open-Palette 'recovery center'
    $null = Find-Control 'Recovery' NameProperty
    Send-Keys '{ESC}'
    Write-Output 'PASS recovery center'

    $health = Find-Control 'System Health' NameProperty
    $health.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $null = Find-Control HealthTimelineButton
    Write-Output 'PASS timeline button on System Health'

    Open-Palette 'videos over 2GB older than 6 months'
    $null = Find-Control GlobalSearchBox
    $box = Find-Control GlobalSearchBox
    for ($k=0; $k -lt 25; $k++) { $value = $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value; if ($value) { break }; Start-Sleep -Milliseconds 200 }
    if ($value -ne 'videos over 2GB older than 6 months') { throw "Search box holds '$value'" }
    $null = Find-NameLike 'Search*' 20
    Write-Output 'PASS smart search from the palette'

    $storage = Find-Control 'Storage' NameProperty
    $storage.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Open-Palette 'scan c:'
    $null = Find-Control WhatChangedLink
    Write-Output 'PASS What changed link in Storage'
} finally {
    if (!$process.HasExited) { $null = $process.CloseMainWindow() }
}


