# Dependencies

All versions are pinned in `Directory.Packages.props`. Update both files together.
Licenses were read from nuget.org package metadata on 2026-11-16.

| Package | Version | License | Used by | Purpose |
|---|---|---|---|---|
| Microsoft.WindowsAppSDK | 2.6.4 | Microsoft Software License Terms (embedded license file) | App | WinUI 3, windowing, MRT Core resources |
| Microsoft.Windows.SDK.BuildTools | 10.0.28000.2705 | Microsoft Windows SDK license | App (build only) | Windows SDK build tooling without a Windows SDK install |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | App | `ObservableObject`, `[ObservableProperty]`, `[RelayCommand]` |
| Microsoft.Extensions.Hosting | 10.0.14 | MIT | App, Infrastructure | Generic host, DI, logging abstractions |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.14 | MIT | Application | `IServiceCollection` registration |
| Microsoft.Extensions.Logging.Abstractions | 10.0.14 | MIT | Application | `ILogger<T>` |
| Serilog | 4.4.0 | Apache-2.0 | Infrastructure | Structured logging |
| Serilog.Sinks.File | 7.0.0 | Apache-2.0 | Infrastructure | Rolling log files |
| Serilog.Extensions.Hosting | 10.0.0 | Apache-2.0 | Infrastructure, App | `AddSerilog` integration |
| Microsoft.Data.Sqlite | 10.0.14 | MIT | Infrastructure | SQLite access; brings SQLitePCLRaw.bundle_e_sqlite3 2.1.13 (Apache-2.0) with SQLite 3.53.3 + FTS5 |
| xunit.v3 | 4.0.2 | Apache-2.0 | tests | Test framework on Microsoft.Testing.Platform |
| Axe.Windows | 2.4.2 (published 2024-11-01) | MIT | `tools/ArchiveX.AccessibilityScan` only (Phase 18, owner-approved) | Accessibility rules engine of Accessibility Insights for Windows; brings Newtonsoft.Json 13.0.3 (MIT), System.Drawing.Common 8.0.10, System.IO.Packaging 8.0.1, Microsoft.Win32.Registry 5.0.0 (MIT). Developer tool, not in `ArchiveX.sln`, never packaged

Toolchain: .NET SDK 10.0.400 (pinned in `global.json`, `rollForward: latestFeature`), .NET runtime 10.0.11.

No cloud services, paid APIs, or telemetry SDKs are used.

Phase 5 added **no NuGet packages**. Previews use components that ship with Windows (ADR-036), reached through the
Windows SDK projection of the `net10.0-windows10.0.19041.0` target framework: Windows Imaging Component
(`Windows.Graphics.Imaging`), `Windows.Data.Pdf`, Media Foundation (`Windows.Media.Core`, `Windows.Media.Playback`)
and the shell property system (`Windows.Storage`). They are part of the operating system; nothing is redistributed.

Phase 13 added **no NuGet packages** (dependency review 2026-11-18: `Directory.Packages.props` unchanged). Embedded metadata
(EXIF/TIFF, XMP, IPTC-IIM, ID3, Vorbis comments, FLAC, Ogg, MP4/QuickTime, RIFF INFO) is read by ArchiveX's own bounded readers
(ADR-092); pixels and audio/video streams are decoded only by the Windows components listed above. No AI component, model file or
inference library is present.
