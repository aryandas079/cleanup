# CleanApp

A Windows app for freeing disk space safely and keeping an eye on the system. Built with WinUI 3 and .NET 10.

## What it does

- **Storage**: scan a drive, see what takes the space, and compare with the previous scan (**What changed?**).
- **Clean up**: review suggested files, run **Simulate** to see what would be freed, then clean up. Files that another app or an installed program depends on are left out automatically.
- **Recovery**: cleaned files are kept for 7 days and can be restored. You can choose to skip Recovery and free the space immediately; the app asks first.
- **Files**: a full file manager with tabs, panes, previews and search, including plain-language search such as `videos over 2GB older than 6 months`. See [EXPLORER.md](EXPLORER.md).
- **Memory, System Health, Network**: live readings, drive health, power and drivers, a speed test, and a **Timeline** of installs, cleanups, crashes and slow boots.
- **Applications**: installed apps, updates via winget, startup items, leftovers, and an app's **footprint** across every drive.
- **Automation**: simple rules such as low-storage and high-RAM alerts.
- **Ctrl+K** searches everything: sections, actions, drives and apps.

## Requirements

- Windows 10 version 1809 (build 17763) or later, x64 or ARM64.
- The app asks for administrator rights so it can read protected folders.

## Build

Visual Studio 2026 (or its Build Tools) with the Windows App SDK workload:

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" CleanApp.csproj /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64
```

The output in `bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\` is self-contained: copy the whole folder and run `cleanup.exe`. The app is unpackaged (`WindowsPackageType` is `None`); an MSIX package would need a `Package.appxmanifest` and a signing certificate.

The version lives in `CleanApp.csproj` (`Version`, `FileVersion`) and is shown on the About page.

## Tests

UI tests drive the app with Windows UI Automation from Windows PowerShell 5.1. They need a copy that runs without elevation, built into `bin\ExplorerTest`:

```powershell
(Get-Content app.manifest -Raw).Replace('requireAdministrator','asInvoker') | Set-Content obj\ExplorerTest.manifest
```

```powershell
& "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" CleanApp.csproj /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:IntermediateOutputPath=obj\ExplorerTestBuild\ /p:ApplicationManifest=obj\ExplorerTest.manifest /p:OutDir=bin\ExplorerTest\
```

Then run:

```powershell
powershell -ExecutionPolicy Bypass -File Tests\Features.UI.ps1
```

```powershell
powershell -ExecutionPolicy Bypass -File Tests\Explorer.UI.ps1 -Keyboard
```

## Where data is kept

Everything stays on this PC, under `%LOCALAPPDATA%\CleanApp`:

| Folder | Contents |
| --- | --- |
| `History` | Scan summaries used by **What changed?** (last 8 per drive) |
| `Recovery` | Cleaned files from the system drive, deleted after 7 days. Other drives use a hidden `.cleanup\Recovery` folder at their root. |
| `FileIndex` | The Files name index |
| `logs` | `app.log`, a local error log (rolls over at 1 MB). Open it from **About > Logs**. |

## License

Apache 2.0. See [LICENSE](LICENSE).
