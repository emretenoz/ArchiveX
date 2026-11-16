# ArchiveX Architecture

Status: living document. Last updated: 2026-11-16 (Phase 0/1).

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
| Library database (Phase 2) | planned: `<root>\library\archivex.db` (SQLite, WAL) |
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

## 6. Database (Phase 2)

SQLite (`Microsoft.Data.Sqlite`, bundled `e_sqlite3` with FTS5) in WAL mode with `foreign_keys=ON`.
Versioned migrations from day one (`schema_version` table, forward-only scripts, each in one transaction,
pre-migration backup copy). Planned tables: `LibraryItems, FileLocations, ManagedBlobs, Sources, Collections,
CollectionItems, Tags, ItemTags, FileVersions, Metadata, IndexDocuments (FTS5), ImportJobs, BackgroundJobs,
IntegrityChecks, ActivityLog, Settings`. FTS sync uses explicit writes in the same transaction as source rows
(not triggers hidden from tests), plus a rebuild command.

Enum numeric values that will be persisted are pinned by `EnumContractTests`.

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
