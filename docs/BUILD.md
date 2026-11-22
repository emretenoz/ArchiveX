# Building and Running ArchiveX

## Prerequisites
- Windows 11 x64 (Windows 10 x64 2004+ is a secondary target, not yet tested; the MSIX requires 2004 / build 19041)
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

## Reliability checks (Phase 6)

Release build and the full suite (the 1,000,000-item stress test skips itself unless asked for):
```bash
dotnet build ArchiveX.sln -c Release --no-incremental
```
```bash
dotnet test --solution ArchiveX.sln -c Release
```

Measurements, including the 1,000,000-item stress run (several minutes, about 1 GB of temporary disk under `%TEMP%\ArchiveX.Tests`):
```powershell
$env:ARCHIVEX_PERF_OUT = "$env:TEMP\archivex-perf6.txt"; $env:ARCHIVEX_STRESS = "1"; dotnet test --project tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj -- --filter-class "*ReliabilityPerformanceMeasurements"
```

Manual checks always use an isolated data folder (`ARCHIVEX_DATA_DIR`) and generated files. Forced-termination checks
(`Stop-Process -Force` while a verification runs) are safe there: the next start reconciles the job as interrupted and resumes it.
A scheduled database restore is applied at the next start; the replaced database is kept in `library\preserved\`.

## Performance benchmarks and stress tests (Phase 8)

Opt-in; ordinary test runs skip them. Synthetic data only (see `docs/PERFORMANCE.md` for methodology and results):
```powershell
.\scripts\perf\Invoke-ArchiveXBenchmarks.ps1
```
```powershell
.\scripts\perf\Invoke-ArchiveXBenchmarks.ps1 -Stress -Suites Catalog,Plans,Scan,Thumbnails,Stress
```
The report goes to `artifacts\perf\` (ignored by git). Catalog templates are cached in `%TEMP%\ArchiveX.Bench` (synthetic,
up to ~4 GB with `-Stress`; delete the folder to regenerate or reclaim space).

## Packaging and release (Phase 7)

Details: `docs/PACKAGING.md` (MSIX, signing), `docs/RELEASE.md` (versions, pipeline, updates), `docs/INSTALLATION.md`
(install, data, uninstall), `docs/RELEASE_CHECKLIST.md`. Extra prerequisites: Windows PowerShell 5.1 (built in) and `git`
on PATH. `makeappx`/`signtool` come from the pinned `Microsoft.Windows.SDK.BuildTools` NuGet package (restore first).

Full release pipeline (clean Release build with warnings as errors, all tests, MSIX, verification, checksums, manifest):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1
```

Development-signed package (after creating and trusting the development certificate, `docs/PACKAGING.md` §3):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1 -SigningThumbprint <thumbprint>
```

Only the MSIX (unsigned, not installable):
```powershell
dotnet publish src\ArchiveX.App\ArchiveX.App.csproj -c Release -p:Platform=x64 -p:ArchiveXPackage=true "-p:AppxPackageDir=$env:TEMP\ArchiveX.Package\"
```

Verify a package or an artifact folder:
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Test-ArchiveXPackage.ps1 -Path <file.msix>
```
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Test-ArchiveXReleaseArtifacts.ps1 -Directory artifacts\0.1.0-preview
```

Run the installed package against an isolated data folder (the installed executable keeps its package identity when
started directly, and honours `ARCHIVEX_DATA_DIR`):
```powershell
$env:ARCHIVEX_DATA_DIR = "$env:TEMP\ArchiveX.Packaged"; & ((Get-AppxPackage ArchiveX).InstallLocation + '\ArchiveX.exe')
```

Packaged upgrade fixture (synthetic data under `%TEMP%` only; steps in `docs/PROGRESS.md`, Phase 7):
```powershell
$env:ARCHIVEX_FIXTURE_DIR = "$env:TEMP\ArchiveX.Phase7\upgrade"; $env:ARCHIVEX_FIXTURE_STEP = "seed"; dotnet test --project tests\ArchiveX.Integration.Tests\ArchiveX.Integration.Tests.csproj -c Release -- --filter-class "*InstalledUpgradeFixture"
```

Provisional brand assets are generated by `scripts\new-brand-assets.ps1` (output committed under `src\ArchiveX.App\Assets`).

## Plugins (Phase 17)

`dotnet build ArchiveX.sln` also builds the plugin SDK, the plugin host, the two example plugins (each writes its `.axplugin` next to its
assembly) and the test-only fault plugin. The examples and the fault plugin are never part of the app output or the MSIX.

```powershell
dotnet build samples\ArchiveX.Sample.MetadataClassifier\ArchiveX.Sample.MetadataClassifier.csproj
```

```powershell
dotnet test --project tests\ArchiveX.Plugins.Tests\ArchiveX.Plugins.Tests.csproj
```

The plugin tests start real host processes in AppContainers and remove the AppContainer profiles they create. Benchmarks are opt-in
(`$env:ARCHIVEX_BENCH = "1"`, filter `*PluginBenchmarks`; PERFORMANCE §22). Writing your own plugin: `docs/PLUGIN_SDK.md`.

## Accessibility and localization checks (Phase 18)

Headless (also in CI):
```bash
dotnet test --project tests\ArchiveX.Integration.Tests -- --filter-class "*XamlAccessibilityTests" --filter-class "*Localization*"
dotnet test --project tests\ArchiveX.Presentation.Tests -- --filter-namespace "*Accessibility*"
dotnet test --project tests\ArchiveX.Infrastructure.Tests -- --filter-class "*SettingsUpgradeTests"
```

Desktop only (interactive, unlocked session; isolated data under `%TEMP%\ArchiveX.Tests`; never in CI):
```powershell
dotnet build tools\ArchiveX.AccessibilityScan
powershell -ExecutionPolicy Bypass -File scripts\accessibility\Invoke-ArchiveXAccessibilityScan.ps1 -DataDir $env:TEMP\ArchiveX.Tests\Scan\A
```
Pseudo-localization build and walk: `docs/LOCALIZATION.md` §5. Keyboard, Narrator, high-contrast and scaling procedures and results:
`docs/ACCESSIBILITY.md`. `tools\ArchiveX.AccessibilityScan` is not part of `ArchiveX.sln` and never goes into a package.
