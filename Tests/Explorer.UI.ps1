param([string]$Output = 'bin\ExplorerTest', [switch]$Keyboard, [switch]$Health)
$ErrorActionPreference = 'Stop'
$env:CRISPHAZE_NO_TIPS = '1' # keep the first-run administrator tip out of the way
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$folder = (Resolve-Path $Output).Path
# Use the standard-user test build.
$process = Start-Process -FilePath "$folder\CrispHaze.exe" -WorkingDirectory $folder -PassThru
try {
    $window = $null
    for ($i=0; $i -lt 140; $i++) {
        Start-Sleep -Milliseconds 300
        $process.Refresh()
        if ($process.HasExited) { throw "Test app exited with $($process.ExitCode)" }
        if ($process.MainWindowHandle -ne 0) {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
            break
        }
    }
    if (!$window) { throw 'No test app window' }
    function Find-ExplorerControl([string]$name,[string]$property='AutomationIdProperty') {
        $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::$property,$name)
        for ($i=0; $i -lt 20; $i++) {
            $control = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
            if ($control) { return $control }
            Start-Sleep -Milliseconds 200
        }
        throw "Missing $name"
    }
    if ($Health) {
        $page = Find-ExplorerControl 'System Health' NameProperty
        $page.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $battery = Find-ExplorerControl HealthBatteryButton
        for ($attempt=0; $attempt -lt 60; $attempt++) {
            Start-Sleep -Milliseconds 300
            if ($battery.Current.Name -match '%|No battery') { break }
        }
        if ($battery.Current.Name -notmatch '%|No battery') { throw 'Battery reading missing' }
        foreach ($section in 'Thermal','Ssd','Power','Crash','Hardware','Driver','Integrity') {
            $button = Find-ExplorerControl "Health${section}Button"
            for ($attempt=0; $attempt -lt 50; $attempt++) {
                $summary = if ($section -in 'Thermal','Ssd') { $button.Current.Name } else { $button.Current.HelpText }
                if ($summary -and !$summary.EndsWith([char]0x2026)) { break }
                Start-Sleep -Milliseconds 300
            }
            if (!$summary -or $summary.EndsWith([char]0x2026)) { throw "$section never loaded" }
            Write-Output "$section $summary"
            if ($section -notin 'Thermal','Ssd') {
                $invoke = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
                $invoke.Invoke()
                Start-Sleep -Milliseconds 250
                $invoke.Invoke()
            }
        }
        Write-Output $battery.Current.Name
        $battery.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        foreach ($id in 'CurrentCharge','DesignCapacity','BatteryHealth','Voltage') {
            $field = (Find-ExplorerControl "BatteryValue$id").Current
            if (!$field.Name -or $field.BoundingRectangle.Width -lt 40) { throw "Missing or clipped battery value $id" }
            Write-Output "$id $($field.Name)"
        }
        return
    }
    $files = Find-ExplorerControl Files NameProperty
    $files.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $tools = Find-ExplorerControl CommandPaletteButton
    $null = Find-ExplorerControl GlobalSearchBox
    Write-Output 'PASS Files navigation and search'
    $filters = Find-ExplorerControl SearchFiltersToggle
    $toggle = $filters.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $toggle.Toggle()
    $null = Find-ExplorerControl FilterCategoryBox
    $null = Find-ExplorerControl SearchRegexToggle
    $toggle.Toggle()
    Write-Output 'PASS expandable filters'
    if ($Keyboard) {
        Add-Type -AssemblyName System.Windows.Forms
        Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public class ExplorerWindowCheck { [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow(); [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, IntPtr e); public static void Front(IntPtr h) { keybd_event(0x12, 0, 0, IntPtr.Zero); keybd_event(0x12, 0, 2, IntPtr.Zero); SetForegroundWindow(h); } }'
        function Send-ExplorerKey([string]$keys) {
            if ($process.HasExited) { throw "App exited before $keys with $($process.ExitCode)" }
            for ($try = 0; $try -lt 10 -and [ExplorerWindowCheck]::GetForegroundWindow() -ne $process.MainWindowHandle; $try++) {
                [ExplorerWindowCheck]::Front($process.MainWindowHandle)
                Start-Sleep -Milliseconds 500
            }
            if ([ExplorerWindowCheck]::GetForegroundWindow() -ne $process.MainWindowHandle) { throw "Test window lost focus before $keys" }
            [Windows.Forms.SendKeys]::SendWait($keys)
            Start-Sleep -Milliseconds 300
        }
        $fixture = Join-Path (Resolve-Path obj).Path ('preview-' + [guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory $fixture
        [IO.File]::WriteAllText("$fixture\A.txt", 'Spotlight sample document')
        Copy-Item 'Assets\CrispHaze.png' "$fixture\B.png"
        $search = Find-ExplorerControl GlobalSearchBox
        $search.SetFocus()
        Send-ExplorerKey '%1'
        $null = Find-ExplorerControl AppsButton
        $apps = Find-ExplorerControl AppsButton
        $apps.SetFocus()
        Send-ExplorerKey '{DOWN}'
        if ($apps.Current.HasKeyboardFocus) { throw 'Dashboard arrow navigation failed' }
        Send-ExplorerKey '^{PGDN}'
        if ((Find-ExplorerControl PageTitle).Current.Name -ne "Memory") { throw "Memory navigation failed" }
        $null = Find-ExplorerControl TrimMemoryButton
        Send-ExplorerKey '^{PGDN}'
        $disk = Find-ExplorerControl DiskPicker
        if (!$disk.Current.HasKeyboardFocus) { throw 'Storage did not receive focus' }
        Send-ExplorerKey '{F6}'
        Send-ExplorerKey '{F6}'
        if (!$disk.Current.HasKeyboardFocus) { throw 'F6 did not restore content focus' }
        Send-ExplorerKey '{F1}'
        $null = Find-ExplorerControl 'Keyboard shortcuts' NameProperty
        Send-ExplorerKey '{ESC}'
        Send-ExplorerKey '%5'
        if ((Find-ExplorerControl PageTitle).Current.Name -ne 'System Health') { throw 'Health navigation failed' }
        Send-ExplorerKey '%6'
        if ((Find-ExplorerControl PageTitle).Current.Name -ne 'Network') { throw 'Network navigation failed' }
        Send-ExplorerKey '^{PGUP}'
        if ((Find-ExplorerControl PageTitle).Current.Name -ne 'System Health') { throw 'Health return failed' }
        Send-ExplorerKey '^{PGUP}'
        $search = Find-ExplorerControl GlobalSearchBox
        $search.SetFocus()
        Write-Output 'PASS app section shortcuts, menu focus, keyboard help'
        Send-ExplorerKey '^t'
        Send-ExplorerKey '^l'
        $path = Find-ExplorerControl PathBox
        $path.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($fixture)
        Send-ExplorerKey '{ENTER}'
        $null = Find-ExplorerControl 'A.txt' NameProperty
        Send-ExplorerKey '{F6}'
        Send-ExplorerKey ' '
        $null = Find-ExplorerControl SpotClose
        $null = Find-ExplorerControl 'Spotlight sample document' NameProperty
        Send-ExplorerKey '{RIGHT}'
        $close = Find-ExplorerControl SpotClose
        if ($close.Current.HelpText -ne 'B.png') { throw "Preview did not advance to image" }
        Send-ExplorerKey ' '
        Send-ExplorerKey '+{F10}'
        $null = Find-ExplorerControl 'Color label' NameProperty
        $null = Find-ExplorerControl 'Security' NameProperty
        Send-ExplorerKey '{ESC}'
        Send-ExplorerKey '^+t'
        $null = Find-ExplorerControl 'Custom tags & labels' NameProperty
        Send-ExplorerKey '{ESC}'
        Write-Output 'PASS context menu groups and keyboard tag dialog'
        Send-ExplorerKey '^w'
        Write-Output 'PASS keyboard navigation, text preview, next image and close'
        Send-ExplorerKey '^f'
        Send-ExplorerKey 'crisphaze.csproj'
        for ($wait = 0; $wait -lt 20; $wait++) {
            $queryText = $search.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($queryText -eq 'crisphaze.csproj') { break }
            Start-Sleep -Milliseconds 250
        }
        if ($queryText -ne 'crisphaze.csproj') { throw "Expected the full filename in the search box, received $($queryText.Length) characters" }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'CrispHaze.csproj')
        do {
            $hit = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
            if ($hit) { break }
            Start-Sleep -Milliseconds 250
        } while ($watch.Elapsed.TotalSeconds -lt 31)
        if (!$hit) {
            foreach ($id in 'StatusText','EmptyText','ExplorerGlobalStatus') {
                $label = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
                if ($label) { Write-Output $label.Current.Name }
            }
            throw 'Device-wide incremental search did not find CrispHaze.csproj' }
        Write-Output 'PASS device-wide search as you type'
        Send-ExplorerKey '{ESC}'
    }
    $tools.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Find-ExplorerControl 'Quick preview' NameProperty
    Write-Output 'PASS Tools palette'
} finally {
    if (!$process.HasExited) { $null = $process.CloseMainWindow() }
}
