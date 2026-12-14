# Publishing to the Microsoft Store

## Build the upload

```powershell
powershell -ExecutionPolicy Bypass -File .\build-store.ps1
```

This writes `artifacts\store\CleanApp_<version>.msixupload` with x64 and ARM64 packages. The Store signs it, so no certificate is needed.

## Before the first submission

1. Register a developer account in Partner Center and reserve the app name ("CleanApp" may be taken).
2. Copy **Product identity** values into `Package.appxmanifest`: `Identity Name`, `Identity Publisher`, `PublisherDisplayName`. Rebuild.
3. Check that the About page link `ms-windows-store://publisher/?name=aryandas` uses your exact publisher display name.
4. Merge the branch to `main` so the privacy policy link works: https://github.com/aryandas079/cleanup/blob/main/PRIVACY.md
5. Run the Windows App Certification Kit on the package (Partner Center also runs it).

## Submission notes

- Capability `runFullTrust` needs a short justification: "Desktop app that reads drives, processes and hardware information to show storage use and clean up files the user chooses."
- Say in the description: update checks need winget (App Installer); the optional file assistant needs Ollama.
- Describe features plainly. Do not promise that the PC will run faster.
- Age rating questionnaire, screenshots (at least one, 1366x768 or larger) and a privacy policy URL are required.
