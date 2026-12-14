# Run with PowerShell 7.6+ after an x64 Release build.
param([string]$Output = 'bin\ExplorerRelease')
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path "$Output\CrispHaze.dll").Path)
function Invoke-ExplorerMethod([string]$class, [string]$method, [object[]]$values) {
    $type = $assembly.GetType("CrispHaze.$class", $true)
    for ($i=0; $i -lt $values.Length; $i++) {
        if ($null -ne $values[$i]) { $values[$i] = $values[$i].PSObject.BaseObject }
    }
    $type.GetMethod($method, [Reflection.BindingFlags]'NonPublic,Static').Invoke($null,$values)
}
function Assert-ExplorerResult([bool]$passed, [string]$name) {
    if (!$passed) { throw "Failed $name" }
    Write-Output "PASS $name"
}
$root = Join-Path (Resolve-Path 'obj').Path ("explorer-test-" + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$source = Join-Path $root 'input.txt'
$copy = Join-Path $root 'other.txt'
[IO.File]::WriteAllText($source,'abc')
Invoke-ExplorerMethod ExplorerTransfer Run @($source,$copy,$false,$false,$null)
Assert-ExplorerResult ((Invoke-ExplorerMethod ExplorerLibrary Digest @($copy)) -eq 'BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD') 'copy and SHA256'
Assert-ExplorerResult ((Invoke-ExplorerMethod ExplorerLibrary Compare @($source,$copy)) -eq 'Identical file contents') 'compare'
[IO.File]::WriteAllText($copy,'preserve')
try { Invoke-ExplorerMethod ExplorerTransfer Run @($source,$copy,$false,$false,$null) } catch {}
Assert-ExplorerResult ([IO.File]::ReadAllText($copy) -eq 'preserve') 'conflict preserves existing content'
try { Invoke-ExplorerMethod ExplorerTransfer Run @($root,"$root\child",$false,$false,$null) } catch {}
Assert-ExplorerResult (!(Test-Path "$root\child")) 'recursive copy rejected'
Invoke-ExplorerMethod ExplorerTransfer Run @($source,$copy,$true,$true,$null)
Assert-ExplorerResult ((!(Test-Path $source)) -and [IO.File]::ReadAllText($copy) -eq 'abc') 'explicit move replacement'
$query = [Activator]::CreateInstance($assembly.GetType('CrispHaze.ExplorerSearchQuery'))
$query.Text = 'find photos from last week'
$parsed = Invoke-ExplorerMethod ExplorerSearchEngine ResolveInlineDirectives @($query)
Assert-ExplorerResult ($parsed.Category -eq 'Images' -and $parsed.DatePreset -eq 'Last 7 days' -and !$parsed.Text) 'natural search'
$query.Text = 'tag:Work ext:.cs report'
$parsed = Invoke-ExplorerMethod ExplorerSearchEngine ResolveInlineDirectives @($query)
Assert-ExplorerResult ($parsed.Tag -eq 'Work' -and $parsed.Extension -eq '.cs' -and $parsed.Text -eq 'report') 'directive search'
# Isolate the snapshot object store in this test run.
$library = Get-Content ExplorerLibrary.cs -Raw
$library = $library.Replace('namespace CrispHaze;', 'namespace ExplorerFixture;').Replace('internal static','public static').Replace('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)', '@"' + $root + '"')
Add-Type -TypeDefinition ("#nullable enable" + [Environment]::NewLine + $library)
[ExplorerFixture.ExplorerLibrary]::Snapshot($copy)
[ExplorerFixture.ExplorerLibrary]::Snapshot($copy)
$versions = [ExplorerFixture.ExplorerLibrary]::History($copy)
Assert-ExplorerResult ($versions.Count -eq 2 -and @(Get-ChildItem (Split-Path $versions[0]) -File).Count -eq 3) 'two snapshots reuse one blob'
[IO.File]::WriteAllText($copy,'new data')
$restore = [ExplorerFixture.ExplorerLibrary]::Restore($versions[0],$root)
Assert-ExplorerResult ([IO.File]::ReadAllText("$restore\other.txt") -eq 'abc' -and [IO.File]::ReadAllText($copy) -eq 'new data') 'restore preserves original'
$vault = Invoke-ExplorerMethod ExplorerVault Protect @($copy,'test-only-password')
$rejected = $false
try { Invoke-ExplorerMethod ExplorerVault Unprotect @($vault,'incorrect-password') } catch { $rejected = $true }
Assert-ExplorerResult $rejected 'incorrect password rejected'
$unlocked = Invoke-ExplorerMethod ExplorerVault Unprotect @($vault,'test-only-password')
Assert-ExplorerResult ([IO.File]::ReadAllText("$unlocked\other.txt") -eq 'new data') 'encrypted copy round trip'
$bytes = [IO.File]::ReadAllBytes($vault)
$bytes[-1] = $bytes[-1] -bxor 1
[IO.File]::WriteAllBytes($vault,$bytes)
$rejected = $false
try { Invoke-ExplorerMethod ExplorerVault Unprotect @($vault,'test-only-password') } catch { $rejected = $true }
Assert-ExplorerResult $rejected 'tampering rejected'
$directory = Join-Path $root 'project'
$null = New-Item -ItemType Directory -Path "$directory\empty"
[IO.File]::WriteAllText("$directory\data.json",'{"ok":true}')
$folderVault = Invoke-ExplorerMethod ExplorerVault Protect @($directory,'test-only-password')
$expanded = Invoke-ExplorerMethod ExplorerVault Unprotect @($folderVault,'test-only-password')
Assert-ExplorerResult ((Test-Path "$expanded\empty") -and [IO.File]::ReadAllText("$expanded\data.json") -eq '{"ok":true}') 'encrypted folder preserves empty directories'
$folderCopy = Join-Path $root 'project-copy'
Invoke-ExplorerMethod ExplorerTransfer Run @($directory,$folderCopy,$false,$false,$null)
Assert-ExplorerResult ((Invoke-ExplorerMethod ExplorerLibrary Compare @($directory,$folderCopy)) -like '0 differences*') 'folder copy comparison'
[IO.File]::WriteAllText("$folderCopy\extra.txt",'extra')
try { Invoke-ExplorerMethod ExplorerTransfer Run @($directory,$folderCopy,$false,$true,$null) } catch {}
Assert-ExplorerResult ([IO.File]::ReadAllText("$folderCopy\extra.txt") -eq 'extra') 'existing destination folder preserved'
$format = Invoke-ExplorerMethod ExplorerLibrary Format @('sample.json','{"ok":true}')
Assert-ExplorerResult ($format.Contains([Environment]::NewLine)) 'JSON formatted'
[ExplorerFixture.ExplorerLibrary]::Snapshot($directory)
$manifest = [ExplorerFixture.ExplorerLibrary]::History($directory)[0]
$backup = [ExplorerFixture.ExplorerLibrary]::Restore($manifest,$root)
Assert-ExplorerResult ((Test-Path "$backup\empty") -and [IO.File]::ReadAllText("$backup\data.json") -eq '{"ok":true}') 'snapshot restores folder and files'
$blob = Get-ChildItem -LiteralPath (Split-Path $manifest) -File | Where-Object { $_.Name.Length -eq 64 } | Select-Object -First 1
[IO.File]::WriteAllText($blob.FullName, 'corrupted')
$rejected = $false
try { [ExplorerFixture.ExplorerLibrary]::Restore($manifest,$root) } catch { $rejected = $true }
Assert-ExplorerResult $rejected 'corrupt backup rejected'
