# Building and Running ArchiveX

## Prerequisites
- Windows 11 x64 (Windows 10 x64 1809+ is a secondary target, not yet tested)
- .NET SDK 10.0.400 or a later 10.0 feature band
- Internet access for the first NuGet restore
- Visual Studio is **not** required

## Commands (run from the repository root, PowerShell or cmd)

Build everything:
```bash
dotnet build ArchiveX.sln
```

Run all tests:
```bash
dotnet test --solution ArchiveX.sln
```

Run the app (Debug build output):
```bash
src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe
```

Run the app with an isolated data folder (recommended while developing; never touches your real ArchiveX data):
```powershell
$env:ARCHIVEX_DATA_DIR = "$env:TEMP\ArchiveX.Dev"; & "src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe"
```

Visual smoke check (launches with an isolated data folder and saves a window screenshot):
```bash
powershell -ExecutionPolicy Bypass -File scripts\capture-window.ps1 -Output %TEMP%\archivex.png
```

## Notes
- When built through `ArchiveX.sln`, the app output goes to `bin\x64\Debug\...` (the solution maps the app to x64).
- Default data location: `%LOCALAPPDATA%\ArchiveX` (settings, logs). Override with `ARCHIVEX_DATA_DIR`.
- Keep the repository outside cloud-synced folders (OneDrive, Dropbox): sync clients can lock `bin/` and `obj/`
  files during builds. The canonical development location is `C:\dev\ArchiveX`.
- `ArchiveX.Preview`, `ArchiveX.Preview.Tests` and `ArchiveX.Integration.Tests` target `net10.0-windows10.0.19041.0`:
  they use the image, PDF and media components built into Windows, so these tests run on Windows only.
- Optional codecs (WebP, HEIF/AVIF, HEVC) come from the Microsoft Store extensions; tests that need one skip
  themselves when it is missing.

## Preview checks (Phase 5)

Generate synthetic sample files (never use personal files for checks):
```powershell
powershell -ExecutionPolicy Bypass -File scripts\new-preview-samples.ps1 -Root $env:TEMP\ArchiveX.Phase5.Samples
```

Run only the performance measurements and save the numbers:
```powershell
$env:ARCHIVEX_PERF_OUT = "$env:TEMP\archivex-perf.txt"; dotnet test --project tests\ArchiveX.Preview.Tests\ArchiveX.Preview.Tests.csproj -- --filter-class "*PerformanceMeasurements"
```
