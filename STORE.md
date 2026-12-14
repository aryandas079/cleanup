# Publishing to the Microsoft Store

## Build the upload

```powershell
powershell -ExecutionPolicy Bypass -File .\build-store.ps1
```

This writes `artifacts\store\CrispHaze_<version>.msixupload` with x64 and ARM64 packages. The Store signs it, so no certificate is needed.

## Listing text

- **Name:** CrispHaze
- **Title if the name alone is taken:** CrispHaze: PC Cleaner, Search & Storage Insights
- **Short description:** See what fills your PC, find any file in seconds and clean up safely, with an undo.
- **Description:** CrispHaze shows where your disk space went, finds files across every drive as you type, and cleans up with a 7-day undo. It also shows memory, drive health, network use and what each app takes up. Critical Windows processes and files are protected. No account, no ads, no telemetry. Update checks need winget (App Installer); the optional file assistant needs Ollama.

## Before the first submission

1. Register a developer account in Partner Center and reserve the name "CrispHaze". Other products already use this name (for example CrispHaze AI), so check for a trademark conflict before you publish.
2. Product identity is already in `Package.appxmanifest` (Name aryandas.CrispHaze, Store ID 9N2S0KX4DN34). If Partner Center ever shows different values, update that file and rebuild.
3. Check that the About page link `ms-windows-store://publisher/?name=aryandas` uses your exact publisher display name.
4. Merge the branch to `main` so the privacy policy link works: https://github.com/aryandas079/crisphaze/blob/main/PRIVACY.md
5. Run the Windows App Certification Kit on the package (Partner Center also runs it).

## Submission notes

- Capability `runFullTrust` needs a short justification: "Desktop app that reads drives, processes and hardware information to show storage use and clean up files the user chooses."
- Say in the description: update checks need winget (App Installer); the optional file assistant needs Ollama.
- Describe features plainly. Do not promise that the PC will run faster.
- Age rating questionnaire, screenshots (at least one, 1366x768 or larger) and a privacy policy URL are required.

