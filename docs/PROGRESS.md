# Progress Log

## 2026-11-16 — Milestone: Phase 0 (Foundation) + Phase 1 (Working Desktop Shell)

### Implemented
- Solution `ArchiveX.sln` with 7 source projects and 4 test projects; layered references enforced by tests.
- Build tooling: `Directory.Build.props`, `Directory.Packages.props` (central pinning), `global.json`, `.editorconfig`, `.gitignore`.
- **Domain:** `StorageKind`, `AvailabilityStatus`, `JobState` (pinned values), `ContentHash` (SHA-256 value object).
- **Application:** `IAppPaths`, `IClock`, `IContentHasher`, `AppSettings`, `ISettingsStore`, `ISettingsService`,
  `SettingsService` (persist-then-commit, serialized updates).
- **Infrastructure:** `AppPaths` (+ `ARCHIVEX_DATA_DIR` override), `JsonSettingsStore` (atomic replace, `.bak`,
  corrupt-file quarantine, backup fallback), Serilog `LoggingSetup`, `SystemClock`, DI extension.
- **Storage:** `Sha256ContentHasher` (streaming, pooled 1 MiB buffer, progress, cancellation, `FileShare.Read`).
- **App (WinUI 3):** host + DI + Serilog bootstrap, crash handlers, custom title bar, Mica, teal accent,
  NavigationView with 11 sections, back navigation + keyboard shortcuts (Alt+Left, Ctrl+,), Dashboard shell,
  Settings (theme, language, data/log folder), honest placeholder pages, en-US/tr-TR resources.
- `scripts/capture-window.ps1` for isolated visual smoke checks.
- Indexing and Preview projects exist but contain no code yet (by design; Phases 3 and 5).

### Build result
`dotnet build ArchiveX.sln --no-incremental` → **0 warnings, 0 errors**.

### Test results
`dotnet test --solution ArchiveX.sln` → **62 total, 62 passed, 0 failed, 0 skipped.**
- Domain: ContentHash parsing/normalization, persisted enum contracts.
- Application: settings service load, persist, no-op, failure rollback, concurrency.
- Infrastructure: settings round-trip, backup, corrupt quarantine (no overwrite), backup fallback, unknown enum,
  partial JSON, directory creation; app paths incl. Unicode; logging output with invariant formatting.
- Integration: DI graph validation, settings survive simulated restart, SHA-256 vectors, multi-buffer file +
  progress, source file unmodified, Unicode file names, cancellation, missing file, locked file; architecture rules;
  localization key/placeholder/x:Uid parity.

### Verified manually (app launched with isolated data dir, screenshots + UI Automation)
- App starts and renders Dashboard (dark + light), English and Turkish.
- Navigation to a placeholder section (Integrity Center) and to Settings works.
- Selecting "Dark" in Settings persisted `settings.json` and logged the update.
- Live theme switch: started in Dark, selected Light, whole UI and caption buttons switched immediately.
- Placeholder section (Tags) renders title, description and planned phase.

### Bug found and fixed during verification
- Startup crash: assigning `""` to `PrimaryLanguageOverride` throws `E_INVALIDARG` in unpackaged apps.
  Fixed by not setting the override for "System". Startup now logs construction failures before rethrowing.

### Not verified / known problems
- No automated UI tests; visual checks are manual screenshots. Keyboard-only walkthrough, high-contrast theme,
  narrow-window layout and screen-reader output not yet verified.
- Windows 10 not tested.

### Next recommended milestone
Phase 2 — SQLite connection factory (WAL), migration runner with tests, initial schema incl. FTS5, catalog
repository with paginated queries, database integrity check.

## 2026-11-16 — Repository housekeeping
- Git repository initialized on `main`; initial commit `0d6b0ae` (repo-local git identity).
- Repository moved out of OneDrive to `C:\dev\ArchiveX` (robocopy, all 1435 files SHA-256 verified identical,
  `git fsck` clean). Clean build: 0 warnings, 0 errors; tests 62/62 passed at the new location.
  After verification the old OneDrive folder was deleted (it is in the Recycle Bin).
