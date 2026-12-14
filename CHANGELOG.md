# Changelog

## 1.0.0 - 2026-12-14

### Added
- **Ctrl+K** "Search everything" palette for sections, actions, drives and apps.
- **What changed?** on Storage compares a drive with its previous scan.
- **Recovery**: cleaned files are kept for 7 days and can be restored or deleted for good.
- **Simulate** in Clean up shows what would be freed before anything is touched.
- Dependency check: files used by running or installed programs are left out of cleanups.
- **Timeline** on System Health: installs, storage changes, cleanups, crashes and slow boots.
- **Footprint** for an installed app across every drive.
- Plain-language file search, such as `videos over 2GB older than 6 months`.
- Small "i" buttons that show explanations on click instead of long text on every page.
- Local error log in `%LOCALAPPDATA%\CrispHaze\logs`, opened from **About > Logs**. Unhandled errors are logged instead of closing the app.
- Version number on the About page.

- Microsoft Store packaging for x64 and ARM64 (`build-store.ps1`), with logos at every scale and a privacy policy.
- Space-bar preview renders Markdown and highlights code in GitHub Light and Dark colors, on a solid background.
- Warnings before ending important processes or deleting, renaming or cleaning important files; critical Windows processes and files are refused.
- "Explore other apps" on the About page.

### Changed
- The app is now called **CrispHaze**. Settings, history and cleaned files saved by earlier versions carry over.
- The app no longer requires administrator rights; it offers **Restart as administrator** instead, and a dismissible tip explains how (also under Settings and Ctrl+K).
- Device-wide file search uses a new saved index: results in milliseconds once loaded, including size, date and type searches.
- Precompiled (ReadyToRun) release builds for faster startup and tab switching.
- The .NET runtime ships with the app.
- The weekly temporary-file cleanup is off until you turn it on.
- Roomier layout: larger card padding and spacing, page margins that adapt to the window width, and content centred on very wide windows.
- The Storage header buttons move to their own row on narrow windows.
- Command palette rows are a single line; the longer description shows on hover.
- Alt+1 to Alt+9 now open the nine main sections in order.

### Fixed
- The high-RAM alert and battery health showed values such as "521%" instead of "52.0%". The network speed test had the same formatting bug.
- A crash when a search finished after the window had closed.
