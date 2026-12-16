
<div align="center">

<img src="Assets/Store/Square44x44Logo.scale-200.png" width="72" alt="CrispHaze logo">

# CrispHaze

### PC Cleaner, Search & Storage Insights

**Free up disk space safely and see what your PC is really doing.**

A clean, fast, open-source cleaner, file manager and system monitor for Windows.

[![Release](https://img.shields.io/badge/release-v1.0.0-2E6B47)](https://github.com/aryandas079/crisphaze/releases/tag/v1.0.0)
[![License](https://img.shields.io/badge/license-Apache%202.0-blue)](LICENSE)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![WinUI 3](https://img.shields.io/badge/UI-WinUI%203-2E6B47)
[![Stars](https://img.shields.io/badge/stars-give%20a%20star-yellow?logo=github)](https://github.com/aryandas079/crisphaze/stargazers)

<br>

<a href="https://apps.microsoft.com/detail/9N2S0KX4DN34">
  <img src="https://get.microsoft.com/images/en-us%20dark.svg"
       alt="Get CrispHaze from Microsoft Store"
       width="220"/>
</a>

<br><br>

<img src="docs/images/dashboard.png" width="900" alt="CrispHaze home screen with system overview, memory and storage">

</div>

## Why CrispHaze

- **Cleaning you can undo.** Cleaned files wait in **Recovery** for 7 days. **Simulate** shows what would be freed before anything is touched.
- **Guard rails.** Critical Windows processes and system files are refused. Important ones ask first.
- **Fast search.** Find files across every drive, in plain words if you like: `videos over 2GB older than 6 months`.
- **Private.** No account, no ads, no telemetry. See the [privacy policy](PRIVACY.md).

## Features

| Area | What you get |
| --- | --- |
| **Storage** | See what takes the space, compare with the last scan (**What changed?**), review and clean up |
| **Files** | Tabs, panes, instant search, and a Space-bar preview with Markdown and code highlighting ([guide](EXPLORER.md)) |
| **Memory** | Live usage, biggest consumers, safe **End task** |
| **System Health** | Drives, battery, drivers, crash history and a **Timeline** of what happened on your PC |
| **Network** | Live speeds, Wi-Fi, usage by app, speed test |
| **Applications** | Uninstall, updates through winget, startup items, leftovers, per-app disk footprint |
| **Automation** | Low-storage and high-memory alerts, optional scheduled tidy-ups |
| **Ctrl+K** | Search every section and action |

<details>
<summary>Dark theme</summary>

<img src="docs/images/dashboard-dark.png" width="900" alt="CrispHaze home screen in the dark theme">

</details>


## Get it

### Microsoft Store (Recommended)

Download CrispHaze directly from the Microsoft Store.

<a href="https://apps.microsoft.com/detail/9N2S0KX4DN34">
  <img src="https://get.microsoft.com/images/en-us%20dark.svg"
       alt="Get CrispHaze from Microsoft Store"
       width="220"/>
</a>

### Build from source

To build it yourself, you need Visual Studio 2026 (or Build Tools) with the Windows App SDK workload:


There is no prebuilt download yet, and a Microsoft Store release is being prepared. To build it yourself you need Visual Studio 2026 (or Build Tools) with the Windows App SDK workload:

```powershell
git clone https://github.com/aryandas079/crisphaze
```

```powershell
cd crisphaze; & "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" CrispHaze.csproj /restore /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64
```

Then run `CrispHaze.exe` from `bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\`. .NET is included in the output.

**Requirements:** Windows 10 version 1809 or later, x64 or ARM64. It runs without administrator rights. In the portable version, **Restart as administrator** reaches protected folders; in the Microsoft Store version, right-click CrispHaze in Start and choose **Run as administrator**.

## Tests

The UI tests use Windows UI Automation from Windows PowerShell 5.1. Build into `bin\ExplorerTest` (add `/p:OutDir=bin\ExplorerTest\` to the command above), keep the test window in the foreground, then:

```powershell
powershell -ExecutionPolicy Bypass -File Tests\Features.UI.ps1
```

```powershell
powershell -ExecutionPolicy Bypass -File Tests\Explorer.UI.ps1 -Keyboard
```

## Where your data is kept

Everything stays on your PC, under `%LOCALAPPDATA%\CrispHaze`:

| Folder | Contents |
| --- | --- |
| `History` | Scan summaries used by **What changed?** (last 8 per drive) |
| `Recovery` | Cleaned files from the system drive, deleted after 7 days. Other drives use a hidden `.crisphaze\Recovery` folder. |
| `FileIndex` | The search index (names, folders, sizes and dates) |
| `logs` | `app.log`, a local error log. Open it from **About > Logs**. |

The Store version keeps these in its package folder, and system-drive Recovery in `%USERPROFILE%\.crisphaze\Recovery`.

## Contributing

Bug reports and ideas are welcome. Start with [CONTRIBUTING.md](CONTRIBUTING.md). Report security problems as described in [SECURITY.md](SECURITY.md).

**If CrispHaze is useful to you, [give it a star](https://github.com/aryandas079/crisphaze). It helps other people find it.**

## License

[Apache 2.0](LICENSE) © Aryan Das
