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
- The repository currently lives under OneDrive. OneDrive sync of `bin/` and `obj/` can lock files during builds;
  moving the repository outside OneDrive (for example `C:\dev\ArchiveX`) is recommended.
