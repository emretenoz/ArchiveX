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

Toolchain: .NET SDK 10.0.400 (pinned in `global.json`, `rollForward: latestFeature`), .NET runtime 10.0.11.

No cloud services, paid APIs, or telemetry SDKs are used.
