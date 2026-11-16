# ArchiveX Architecture

Status: living document. Last updated: 2026-11-16 (Phase 2).

ArchiveX is a local-first digital asset management and archival application for Windows.
It manages two kinds of content in one library:

- **Managed archive** — bytes are copied into an ArchiveX-controlled, content-addressed blob store.
- **Referenced library** — bytes stay where they are; ArchiveX indexes and organizes them.

**Priority order for every design decision:** user data safety > correctness > performance > UI polish > feature breadth.

---

## 1. Solution layout

```
ArchiveX/
├── src/
│   ├── ArchiveX.Domain/          Entities, value objects, enums. No dependencies.
│   ├── ArchiveX.Application/     Use cases, service interfaces (ports), settings logic.
│   ├── ArchiveX.Infrastructure/  SQLite, settings file, logging, paths, clock, OS integration.
│   ├── ArchiveX.Storage/         Managed blob store, hashing, staged import, recovery journal.
│   ├── ArchiveX.Indexing/        Discovery, metadata extraction, reconciliation, FTS documents.
│   ├── ArchiveX.Preview/         Thumbnails and previews (sandboxed, read-only).
│   └── ArchiveX.App/             WinUI 3 desktop app; composition root; views + view models.
├── tests/
│   ├── ArchiveX.Domain.Tests/
│   ├── ArchiveX.Application.Tests/
│   ├── ArchiveX.Infrastructure.Tests/
│   ├── ArchiveX.Integration.Tests/   Filesystem, DI composition, architecture and localization rules.
│   └── Support/                      Shared test helpers (isolated temp dirs, fakes), linked into each test project.
├── docs/  scripts/  assets/
├── Directory.Build.props      Shared compiler/analyzer settings (warnings are errors in libraries).
├── Directory.Packages.props   Central, pinned package versions.
└── global.json                Pins .NET SDK 10.0.400 and opts tests into Microsoft.Testing.Platform.
```

## 2. Dependency rules

```
                 ┌──────────────┐
                 │ ArchiveX.App │  (composition root, WinUI 3)
                 └──────┬───────┘
     ┌──────────┬───────┼─────────┬──────────┐
     ▼          ▼       ▼         ▼          ▼
 Infrastructure Storage Indexing Preview     │
     └──────────┴───────┬─────────┴──────────┘
                        ▼
                  Application
                        ▼
                     Domain
```

- `Domain` references nothing.
- `Application` references only `Domain`. It defines the interfaces (ports) that outer layers implement.
- `Infrastructure`, `Storage`, `Indexing`, `Preview` reference only `Application` and `Domain` — never each other.
  When they must collaborate, they do so through `Application` interfaces wired by the composition root.
- Only `ArchiveX.App` references everything. No project references `ArchiveX.App`.
- These rules are **enforced by tests** (`ArchitectureTests`), as is central package pinning.

## 3. Runtime composition

- `App` builds a `Microsoft.Extensions.Hosting` host (`DisableDefaults = true`: no config-file or env scanning).
- Each layer exposes `AddArchiveX<Layer>()` on `IServiceCollection`.
- Serilog is created before the host so that startup failures are logged.
- WinUI pages need parameterless constructors for `Frame.Navigate`; pages resolve their view model
  from `App.Services`. This service-locator use is confined to page code-behind.
- Long-running work (indexing, imports, integrity scans) will run as hosted background services with
  bounded channels, never on the UI thread.

## 4. Application data locations

| Item | Location |
|---|---|
| Root | `%LOCALAPPDATA%\ArchiveX` (override: `ARCHIVEX_DATA_DIR` env var) |
| UI preferences | `<root>\settings.json` (+ `.bak` previous version, `.corrupt-<UTC stamp>` quarantined files) |
| Logs | `<root>\logs\archivex-YYYYMMDD.log` (14 files retained, 20 MB roll) |
| Library database | `<root>\library\archivex.db` (SQLite, WAL) |
| Automatic DB backups | `<root>\library\backups\` (written before every migration of an existing database) |
| Managed blob store (Phase 3) | user-configurable storage root; never inside the app data root by default without user confirmation |

`ARCHIVEX_DATA_DIR` exists so that tests, smoke checks and experiments never touch the real user profile.

## 5. Storage model (target design, implemented from Phase 2/3)

### 5.1 Logical vs. physical identity

- **LibraryItem** — stable UUID, user-visible metadata (name, description, tags, collections, favorite).
- **FileLocation** — a physical place where an item's bytes can be found: either a referenced path
  (volume ID + normalized path + size + timestamps + optional hash) or a managed blob reference.
- **ManagedBlob** — immutable, content-addressed by SHA-256 (`blobs/ab/cd/abcdef…`), with ownership tracking.
  Two items with identical bytes may share one blob while keeping independent metadata.
- A path is never treated as an identity. Renames/moves are matched via volume ID, size, timestamps and hash.

### 5.2 Managed import pipeline (Phase 3)

1. Validate source readable, compute required space, check free space on destination volume.
2. Write a **recovery journal** entry (`ImportJobs`) *before* touching the filesystem.
3. Stream-copy source → `staging/<job-id>.partial` while hashing (bounded 1 MiB buffer; any file size).
4. Flush to disk; re-read and verify the staged hash.
5. If the blob already exists → discard staged copy (dedupe). Otherwise atomically move into `blobs/`.
6. Commit DB transaction (item, location, blob ownership, FTS document).
7. Mark journal entry complete. Source file is **never** moved or deleted by default.

On startup, recovery inspects incomplete journal entries: orphaned staging files are removed only after
verifying they are not referenced; blobs without DB records are adopted or quarantined — never deleted blindly.
SQLite and the filesystem cannot share one transaction, so every step is designed to be safely re-runnable.

### 5.3 Referenced indexing (Phase 3)

- Non-destructive scans; `FileSystemWatcher` is a hint source only — periodic reconciliation scans are the truth.
- Availability states are distinct: `Available`, `Missing`, `Offline` (volume absent), `Inaccessible`, `Deleted`.
  An offline drive is never treated as deleted content.
- Junctions/symlinks are not followed recursively by default; visited volume+file IDs prevent loops.
- User-configurable exclusions; long paths and Unicode supported (`longPathAware` manifest).

### 5.4 Deletion

- No automatic deletion of originals. Removing an item from a collection never deletes files.
- Managed blobs are deleted only when no item/version references them, via a trash with retention,
  and never when it would destroy the final surviving copy without explicit confirmation.

## 6. Database (implemented in Phase 2)

**Engine:** SQLite 3.53 via `Microsoft.Data.Sqlite` (bundled `e_sqlite3`, FTS5 included).
File: `<root>\library\archivex.db`. Every connection sets `foreign_keys=ON`, `busy_timeout=5000`,
`synchronous=FULL` (durability over speed). WAL journal mode is persistent and enabled by the migration runner.

**Schema (migration 0001, `STRICT` tables):**

| Table | Purpose |
|---|---|
| `LibraryItems` | Logical items (UUIDv7 id, name, sort key, extension, description, favorite, size, hash, denormalized `storage_presence` + `availability`, `trashed_utc`) |
| `FileLocations` | Physical copies. `kind=1` managed → `blob_hash`; `kind=2` referenced → `path` + case-insensitive `path_key` (unique). A CHECK constraint enforces the shape. File identity columns for rename detection (Phase 3). |
| `ManagedBlobs` | Content-addressed blobs (`hash` PK, size, relative path). `ON DELETE RESTRICT` from locations and versions prevents removing a referenced blob. |
| `Sources` | Registered referenced folders (Phase 3 fills it). |
| `Collections`, `CollectionItems` | Nested virtual groups; memberships cascade, items never do. |
| `Tags`, `ItemTags` | Tags with case-insensitive unique `name_key` and `#RRGGBB` color. |
| `FileVersions`, `Metadata` | Retained versions (future) and key/value metadata (`content.text` feeds search). |
| `IndexDocuments`, `ItemSearch` | `doc_id` ↔ item map and the FTS5 table (`unicode61 remove_diacritics 2`, prefix 2/3). |
| `ImportJobs`, `BackgroundJobs`, `IntegrityChecks`, `ActivityLog`, `Settings` | Recovery journal, job engine, integrity history, activity, library-scoped settings. |
| `schema_migrations` | Applied migrations with SHA-256 checksums. |

Conventions: ids are UUID text, times are Unix milliseconds (UTC), enums store pinned numeric values.
Rows describing user content use `ON DELETE RESTRICT`; only join rows cascade.

**Migration runner** (`MigrationRunner`): forward-only embedded scripts `NNNN_name.sql`, numbered without gaps.
Each migration + its bookkeeping row + `PRAGMA user_version` commit in one transaction. Before migrating an
existing database it writes an online backup to `<root>\library\backups\`. It refuses — without writing anything —
when the database is newer than the app, when an applied script's checksum changed, or when the file is a
non-ArchiveX SQLite database. `LibraryDatabase.InitializeAsync` never throws: it reports `State = Failed` with a reason,
and every catalog service refuses to run until the state is `Ready`.

**Catalog services** (Infrastructure, behind Application interfaces):
- `ILibraryCatalog` — add items with their first location in one transaction, add further copies (an item can be
  both managed and referenced), keyset-paginated queries (sort by name/added/size, filters for storage kind,
  favorites, trash, collection, tag), rename/description/favorites, trash/restore (database only, files never touched,
  recorded in `ActivityLog`), location availability, blob registration and reference counts.
- `ICatalogSearch` — FTS5 search over name, extension, path, description, tags, collections and extracted content;
  bm25 ranking with name weighted highest; `RebuildIndexAsync` for recovery.
- `ICollectionService` — nested collections with cycle prevention (recursive CTE), delete refuses while children exist.
- `ITagService`, `ICatalogStatistics` (managed bytes = sum of distinct blobs; referenced bytes reported separately).
- `ILibraryDatabase` — initialize/migrate, `integrity_check` + `foreign_key_check` + FTS integrity + unindexed items,
  online backup that never overwrites.

**Full-text index synchronization:** explicit, not trigger-based. Every write that changes an item's searchable
text (item add/rename/description, location add, tag assign/rename/delete, collection membership/rename/delete)
calls `SearchIndexWriter.Reindex` for the affected items inside the same transaction, so index and source rows
commit together. Text is normalized by `SearchText` (Turkish ı/İ folded to i/I) for both indexing and queries.

**Query safety:** all SQL is constant text with parameters. User search text is split into letter/digit terms, each
emitted as a quoted prefix phrase (`"term"*`), so FTS operators typed by users are plain text. Limits: 256 chars,
16 terms, 500 results, page size 1–500.

**Threading:** `SqliteExecutor` runs every query on the thread pool (Microsoft.Data.Sqlite's async API is synchronous)
and wraps writes in `BEGIN IMMEDIATE` transactions.

Enum numeric values that are persisted are pinned by `EnumContractTests`.

## 7. UI

- WinUI 3 (Windows App SDK 2.6), unpackaged during development, self-contained WinAppSDK runtime.
- Custom title bar, Mica backdrop, `NavigationView` with the 11 required sections.
- Teal accent via `SystemAccentColor*` overrides in `Styles/Theme.xaml`; light/dark/system theme persisted.
- All strings in `Strings/<lang>/Resources.resw` (en-US, tr-TR); XAML uses `x:Uid`, code uses `ILocalizer`.
  Tests verify key parity, non-empty values, placeholder parity and that every `x:Uid` has resources.
- Unimplemented sections show an honest placeholder naming the planned phase. No fake data anywhere.
- Language change takes effect after restart (MRT resolves resources at startup).

## 8. Logging and privacy

- Serilog, file sink, invariant culture formatting. Logs contain operational metadata only:
  never file contents, never secrets. File paths may appear in logs and are treated as sensitive local data.
- No telemetry, no network calls, no account. Any future AI integration is optional and behind interfaces.
- Runs `asInvoker`; administrator rights are never requested.

## 9. Testing strategy

- xUnit v3 on Microsoft.Testing.Platform. Run with `dotnet test --solution ArchiveX.sln`.
- Filesystem tests use `TestDirectory` (isolated under `%TEMP%\ArchiveX.Tests\<guid>`, refuses to delete outside it).
- Destructive pathways are only ever tested inside disposable directories.
- UI: no automated UI test suite yet; smoke checks via `scripts/capture-window.ps1` (isolated data dir).
