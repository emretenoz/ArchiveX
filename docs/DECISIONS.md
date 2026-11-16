# Architecture Decision Log

Short ADR-style entries. Newest last. Status values: Accepted, Superseded, Revisit.

---

### ADR-001 — Build WinUI 3 with the .NET CLI only (no Visual Studio required)
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** The development machine has the .NET 10 SDK but no Visual Studio and no installed Windows SDK.
**Decision:** Use `Microsoft.Windows.SDK.BuildTools` and `Microsoft.WindowsAppSDK` NuGet packages; build with `dotnet build`.
**Consequences:** Builds are reproducible from the command line. No XAML designer/Hot Reload unless VS is installed later.

### ADR-002 — Unpackaged, self-contained Windows App SDK during development
**Date:** 2026-11-16 · **Status:** Accepted (MSIX revisited in Phase 7)
**Decision:** `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `EnableMsixTooling=true` (for PRI generation).
**Consequences:** No runtime installer or package identity needed to run. APIs requiring package identity
(some notifications, `ApplicationData`) are unavailable; we use explicit paths under `%LOCALAPPDATA%` instead.

### ADR-003 — Windows App SDK 2.6.4 rather than the newest 2.6.5
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Pin packages that have been public for at least ~2 weeks. 2.6.5 was 13 days old.
Same rule applied to Microsoft.Extensions 10.0.14 (not 10.0.15) and xunit.v3 4.0.2 (not 4.0.3).
**Consequences:** Slightly older patch levels; update deliberately and record it in DEPENDENCIES.md.

### ADR-004 — Align Microsoft.Extensions / Data.Sqlite with .NET 10 (10.0.x), not 11.0.0
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Stay on the 10.0.x servicing line that matches the .NET 10 LTS runtime.

### ADR-005 — UI preferences in a JSON file; library data in SQLite
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Theme and language must be known before XAML loads and before the library database exists.
**Decision:** `settings.json` per Windows user, written atomically (temp file + `File.Replace` with `.bak`).
Corrupt files are renamed to `.corrupt-<UTC>` and never overwritten; the last good `.bak` is used if present.
Library-scoped settings will live in the SQLite `Settings` table.

### ADR-006 — Settings load is synchronous at startup
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `ISettingsStore.Load()` is synchronous; it runs once in the `App` constructor on a tiny file before
any window exists. All later writes are asynchronous. No other synchronous disk I/O on the UI thread is allowed.

### ADR-007 — Language changes apply after restart
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride` is set at startup only.
For "System", the override is left unset (assigning an empty string throws `E_INVALIDARG` in unpackaged apps —
found during Phase 1 smoke testing). The settings page shows a restart notice.
**Note:** "System" follows the Windows *user language list* (first entry), not the display-language override.

### ADR-008 — xUnit v3 on Microsoft.Testing.Platform
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** xunit.v3 4.x uses MTP; the .NET 10 SDK no longer supports MTP through the VSTest bridge.
**Decision:** `global.json` sets `"test": { "runner": "Microsoft.Testing.Platform" }`; VSTest packages removed.
Run tests with `dotnet test --solution ArchiveX.sln`.

### ADR-009 — Pages resolve view models from the service provider
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** WinUI `Frame.Navigate` requires parameterless pages, so page constructors call
`App.Services.GetRequiredService<TViewModel>()`. View models themselves use constructor injection.

### ADR-010 — SHA-256 hashing opens files with `FileShare.Read`
**Date:** 2026-11-16 · **Status:** Accepted (revisit for referenced indexing)
**Decision:** A file concurrently open for writing is rejected (IOException) because its digest would be meaningless.
Referenced indexing will treat such files as "busy, retry later" rather than failing the job.

### ADR-011 — Architecture rules are enforced by tests, not only documentation
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `ArchitectureTests` parses `.csproj` files to enforce allowed project references and that no
`PackageReference` carries its own version.

### ADR-012 — Persisted enum values are pinned
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Enums that will be stored as integers (`StorageKind`, `AvailabilityStatus`, `JobState`) have explicit
values covered by `EnumContractTests`. Settings enums are stored as names in JSON.

### ADR-013 — `synchronous=FULL` with WAL
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Durability over write throughput: every commit is fsynced. Bulk imports in Phase 3 will batch
many rows per transaction rather than relax this setting.

### ADR-014 — Explicit full-text index synchronization (no triggers)
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `SearchIndexWriter.Reindex` is called for affected items inside the same transaction as every
change to searchable text. Visible, testable, and covers derived text (tags, collections, paths) that row
triggers on one table cannot see. `RebuildIndexAsync` and the integrity check detect/repair drift.

### ADR-015 — Turkish dotless/dotted I folding for search
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Verified with SQLite 3.53.3: `unicode61 remove_diacritics 2` folds ş/ü/ö/ç/ğ but not ı/İ.
**Decision:** `SearchText.Normalize` maps ı→i and İ→I for both indexed text and queries.

### ADR-016 — Denormalized storage presence and availability on items
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `LibraryItems.storage_presence` / `availability` are recomputed from `FileLocations` in the same
transaction as any location change, so filters stay indexable on large libraries. `Availability.Combine` ensures
an offline copy never makes an item look deleted.

### ADR-017 — Keyset pagination with opaque cursors
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `(sort value, id)` keyset paging; cost does not grow with page depth (target: 1M items).
Name sorting uses an invariant upper-case key with ordinal comparison — Turkish letters (Ç, Ğ, Ö, Ş, Ü) sort after Z.
**Revisit:** culture-aware collation (needs a registered SQLite collation on every connection).

### ADR-018 — Identifiers and time
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** UUIDv7 (`Guid.CreateVersion7`) stored as text for index locality and readability; UTC Unix
milliseconds as INTEGER. Tables are `STRICT` so wrong types are rejected.

### ADR-019 — Migration safety rules
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Forward-only embedded scripts with SHA-256 checksums; online backup before migrating an existing
database; refuse (without writing) newer, edited or foreign databases. Backups are never deleted automatically.

### ADR-020 — Catalog services require an initialized database
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `SqliteExecutor` throws unless `ILibraryDatabase.State == Ready`, so a failed or skipped
initialization can never lead to writes into an unmigrated file. Startup awaits initialization before the window opens;
failures are shown on the Dashboard instead of crashing.

### ADR-021 — Domain type named `LibraryCollection`
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** The "Collection" entity is `LibraryCollection` in code to avoid confusion with .NET collection types;
CA1711 is suppressed on that single type with a justification. The table remains `Collections`.
