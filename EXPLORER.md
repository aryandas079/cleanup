# Files

Use **View** to change pane count, show or hide the sidebar and action bar, or choose a theme. Right-click a file or press Shift+F10 for actions grouped by task. **View** can also show an optional action bar when items are selected. Press **Ctrl+K** to search commands by name or description. Select an item first for commands that operate on files. Press **F1** in the Files pane for the shortcut guide.

## Everyday navigation

- Ctrl+F searches all drives by default. Type two or more characters for live filename results, or press Enter to run filters, regex, content searches and natural-language queries. Down enters results. Esc exits. The filter icon exposes scope, search history and advanced options.
- Ctrl+B focuses the sidebar. Up, Down, Home and End navigate it. Right or F6 returns to files. Shift+F6 cycles panes in reverse. Ctrl+1, Ctrl+2 and Ctrl+4 change the layout.
- Ctrl+L edits the path. Alt+Left, Alt+Right and Alt+Up navigate. Ctrl+T and Ctrl+W open and close tabs. Ctrl+Tab and Ctrl+Shift+Tab cycle tabs.
- Space opens Spotlight on the selected file. Left and Right step between files, K plays or pauses media, Page Up and Page Down turn PDF pages. Space or Esc closes Spotlight.
- In the right-click **Tags** submenu, choose a colored marker to toggle it. Ctrl+Shift+T opens the tag editor. A sidebar marker shows files and folders with that tag across locations. **Color label** is a separate per-item setting.
- Ctrl+Shift+N creates a folder. Ctrl+Shift+C copies paths. Alt+Enter opens properties. Delete recycles. Shift+Delete asks before permanent deletion.

## Filename index

Files starts indexing local volumes in the background when first opened. It attempts read-only NTFS record enumeration where available and uses parallel directory enumeration otherwise. Search checks matching paths against the live filesystem. The fallback caches compressed, unencrypted names and paths under `%LOCALAPPDATA%\CrispHaze\FileIndex` on fixed drives. It can show cached matches while refreshing. The cache excludes file contents. Use **Rebuild file index** in Tools to discard it and scan again.

The first scan, enumerating virtual or network drives, regex, content search and metadata-only filters can take longer. Inaccessible locations, links and offline providers can limit coverage. File watchers track additions and renames where supported. A disconnected volume, unsupported watcher or large burst of changes may require a rebuild.

## What you can use

| Area | Available in Files | Limits and remaining work |
| --- | --- | --- |
| File management | Tabs, one/two/four panes, batch rename, clipboard, queue, bookmarks, workspaces, tags, colors, grouping, category organization and selected undo/redo actions | Replacements, copied folders and deletions have no app undo. Canceling a multi-item job can leave completed items in place. Existing destination folders cannot be merged. |
| Assistant | Ask questions about a listing or selection, suggest names and folder structures, summarize document excerpts, or describe an image or video thumbnail with a compatible model | Requires a separately installed Ollama model. Suggestions are advisory. No autonomous AI changes, learned recommendations, embedding index, full video analysis or model-based duplicate detection. |
| Search | Ctrl+F, scopes, regex, dates, sizes, extensions, labels, text and Office content, image similarity, Windows index, saved searches and history | Regular search returns up to 1,500 hits. Windows index search returns up to 500 and opens the containing folder. OCR checks up to 100 images in the listing. No OCR of scanned PDF pages. |
| Storage | Folder insights, drive free space, physical disk status, duplicate contents, empty folders, large files, temporary-file and last-access review, link to Storage | Listing checks use the loaded entries, without recursive size totals. Access times are estimates. Only free space refreshes automatically in insights. Review results before recycling. |
| Preview and editing | Images, media playback, PDF pages, modern Office text, basic Markdown and code formatting, JSON/XML, OBJ wireframes, text and hex editing, JPEG conversion, Windows properties | Text limit 2 MB. Hex editing up to 64 KiB. Save creates a copy. Formatting is limited to short files. OBJ supports up to 3,000 edges. JPEG conversion caps the longest side at 8,192 px. Unsupported formats may need an external app. |
| Security | Password-encrypted file and folder copies, SHA-256 verification, Defender scan requests, permissions, Windows properties, session open history and review of misleading filenames | No Windows Hello gate, secure shredding, system-wide access audit or in-place folder locking. This build inherits the application's administrator manifest. |
| Cloud and network | Common local OneDrive, Dropbox, Google Drive and iCloud folders, mapped drives, SMB paths and external OpenSSH clients | Availability depends on installed clients, names and mounts. No provider sign-in, cloud quota dashboard, independent sync engine, FTP client, share hosting or peer-to-peer transfer service. |
| Developer | PowerShell, WSL, SSH, SFTP, local Git HEAD and reflog display, Windows environment editor, content comparisons, symbolic link creation, hashes, text and hex tools | Terminals open separately and inherit app privileges. No embedded terminal, Git write operations, GitHub repository management or dedicated script runner. |
| Archives and recovery | ZIP creation and extraction, ZIP listing, TAR/7Z/RAR listing through Windows tar when supported, incremental local snapshots, version selection and restore | No non-ZIP creation or extraction controls, advanced compression settings or undelete of files without snapshots. |
| Personalization | Fluent views, light/dark/system theme, collapsible sidebar and actions, list, thumbnail grid, tree picker, floating bookmarks, tab reordering, pinned tools and custom keyboard bindings | No custom color themes, separate full gallery, drag across panes, redesigned home dashboard or extension marketplace. |
| Automation | One in-app rule at a time, filename patterns, category copy/move, changed-file backups, Downloads shortcut, file change watch, file clipboard history and Windows clipboard import/export | Schedules end on exit. No background service, multistep workflow graph, system-wide clipboard capture or share-sheet integration. |
| Performance and integration | Virtualized lists, bounded thumbnail requests, parallel search, Windows indexing service queries, native file copies, pause/cancel checks and speed history | Queue jobs run serially. Pause works at checkpoints, with no restart recovery. No measured memory/transfer throughput targets, GPU profiling or Windows Explorer replacement. |

## Examples

- Search for `find photos from last week`, `show large videos` or `find documents containing invoice`. The date phrases use rolling windows of 7, 30 or 365 days. Large starts at 100 MiB and huge at 1 GiB. Other queries use the regular matcher.
- Use `tag:Work ext:.cs report` or enable **In files** under **Filters**.
- Choose **Customize commands** to pin a tool to right-click or bind Ctrl+Shift plus a letter.
- Choose **File automation** to review an immediate or recurring rule. A rule includes existing matches older than one minute. Links, system files and hidden files are skipped.
- To recover a deleted item with a snapshot, open the desired destination folder, choose **Version history and recovery**, and provide the original full path.

## Data handling

- **Local assistant** sends up to 100 names, tags, dates, categories and sizes to the Ollama endpoint at `127.0.0.1:11434` when you press **Ask**. The optional checkbox includes up to 16,000 characters or one media thumbnail. Use a trusted local installation and model. Replies can be inaccurate.
- **Password vault** writes a separate `.clvault` file alongside the original. The original stays readable. Unlocking creates a new plaintext folder. The format uses AES-GCM with a PBKDF2-derived key. The input limit is 32 MiB. Keep the password and a verified backup. The format has no recovery key or independent security audit.
- **Create snapshot** stores unencrypted content and manifests under `%LOCALAPPDATA%\CrispHaze\Files\Versions`. Identical content is reused across versions of the same source path. There is no automatic pruning. Snapshots omit links, ACLs, alternate data streams and file timestamps. Restore writes into a new folder. These local copies do not protect against loss of the device.
- Bookmarks, paths, metadata, search history, view settings and command preferences are stored under `%LOCALAPPDATA%\CrispHaze`. Open and clipboard histories are session-only.
- Scan snapshots for What changed live in `%LOCALAPPDATA%\CrispHaze\History` (the last 8 per drive). Cleanup moves files to `%LOCALAPPDATA%\CrispHaze\Recovery` on the system drive and to a hidden `.crisphaze\Recovery` folder at the root of other drives. Recovery keeps them for 7 days, then deletes them at the next launch. Shift+Delete in Files is still a permanent delete.

## Verification

Run the included PowerShell tests from the repository root. The file tests need PowerShell 7.6 or newer and an x64 Release build. Set the output folder explicitly if using the default MSBuild layout.

```powershell
.\Tests\Explorer.Tests.ps1 -Output bin\x64\Release\net10.0-windows10.0.19041.0\win-x64
```

For the UI smoke test, build a separate standard-user executable. Keep the production manifest unchanged.

```powershell
(Get-Content app.manifest -Raw).Replace('requireAdministrator','asInvoker') | Set-Content obj\ExplorerTest.manifest
MSBuild.exe CrispHaze.csproj /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:IntermediateOutputPath=obj\ExplorerTestBuild\ /p:ApplicationManifest=obj\ExplorerTest.manifest /p:OutDir=bin\ExplorerTest\
powershell.exe -NoProfile -File .\Tests\Explorer.UI.ps1 -Keyboard
```

`Tests\Features.UI.ps1` uses the same test build to check the Ctrl+K palette, System timeline, What changed, Recovery and smart search. It sends keys, so it brings the test window to the front.

```powershell
powershell.exe -NoProfile -File .\Tests\Features.UI.ps1
```

Keep the test intermediate path separate so an incremental Release build cannot reuse the test manifest. The optional keyboard test uses a temporary folder in obj, a new tab, and the test window in the foreground. Run `Tests\Explorer.Index.ps1` with PowerShell 7.6+ to time the project directory and check name updates and cancellation. It does not exercise privileged actions, external services, hardware-dependent features or all preview formats.
