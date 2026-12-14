# ArchiveX Architecture

Status: living document. Last updated: 2026-11-28 (Phase 19: §19 file operations, §6 schema 12, §11.1 and §11.9; Phase 17: §1, §2, §4, §6 schema 11, §17 plugins; Phase 14: §15 automation engine, §6 schema 9, §11.1 and §11.9; Phase 15: §5.5 multi-storage, schema 8).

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
│   ├── ArchiveX.Preview/         Type detection, thumbnails, previews (read-only; decoding in the worker, see §10, §14).
│   ├── ArchiveX.MediaWorker/     Restricted decoder worker process (Phase 13.1, docs/MEDIA_WORKER.md).
│   ├── ArchiveX.Plugin.Abstractions/  Public plugin SDK (contract 1.0, no dependencies; Phase 17, docs/PLUGIN_SDK.md).
│   ├── ArchiveX.PluginHost/      Restricted plugin host process (AppContainer; Phase 17, docs/PLUGIN_SECURITY.md).
│   ├── ArchiveX.Presentation/    View models and UI interaction logic, no WinUI (Phase 11, ADR-081).
│   └── ArchiveX.App/             WinUI 3 desktop app; composition root; views (XAML) and WinUI adapters.
├── tests/
│   ├── ArchiveX.Domain.Tests/
│   ├── ArchiveX.Application.Tests/
│   ├── ArchiveX.Infrastructure.Tests/
│   ├── ArchiveX.Integration.Tests/   Filesystem, DI composition, architecture and localization rules.
│   ├── ArchiveX.Preview.Tests/       Preview engine with synthetic fixtures (Windows TFM: real Windows decoders).
│   ├── ArchiveX.Presentation.Tests/  View models on real libraries and services, WinUI seams faked (Phase 11).
│   └── Support/                      Shared test helpers (isolated temp dirs, fakes), linked into each test project.
├── samples/                  Two example plugins built against the SDK only (not part of the app or the MSIX).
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
- `ArchiveX.Plugin.Abstractions` references nothing; `ArchiveX.Application` references it (contract types and permission names). `ArchiveX.PluginHost`
  references only the SDK; the examples in `samples/` reference only the SDK (architecture test).
- `ArchiveX.Presentation` (view models) references Domain, Application, Storage, Indexing and Preview — not Infrastructure and
  no Windows App SDK package (ADR-081). Only `ArchiveX.App` references everything. No project references `ArchiveX.App`.
- These rules are **enforced by tests** (`ArchitectureTests`), as is central package pinning.

## 3. Runtime composition

- `App` builds a `Microsoft.Extensions.Hosting` host (`DisableDefaults = true`: no config-file or env scanning).
- Each layer exposes `AddArchiveX<Layer>()` on `IServiceCollection`.
- Serilog is created before the host so that startup failures are logged.
- One process per data folder (independent audit, AUD-003): before the logger, the host or the database exist, `App` takes
  `DataFolderLock` (`<data root>\archivex.lock`, held without sharing for the life of the process; Windows releases it however
  the process ends). A second launch for the same folder signals the first window to come forward (`SingleInstance`, a named
  event keyed by the resolved folder) and exits with code 0. Start-up recovery, job reconciliation and the session marker all
  assume the previous session has ended; the lock makes that assumption true. Different data folders do not block each other.
- `Application.UnhandledException` keeps the process alive for I/O, access-denied, database and cancellation errors that a page
  handler did not catch (logged as errors); any other exception type still terminates after being logged.
- WinUI pages need parameterless constructors for `Frame.Navigate`; pages resolve their view model
  from `App.Services`. This service-locator use is confined to page code-behind.
- Long-running work (scans, imports, verification, duplicate analysis, database checks) runs as persistent jobs in the
  in-process job engine (section 11), never on the UI thread.

## 4. Application data locations

| Item | Location |
|---|---|
| Root | `%LOCALAPPDATA%\ArchiveX` (override: `ARCHIVEX_DATA_DIR` env var) |
| UI preferences | `<root>\settings.json` (+ `.bak` previous version, `.corrupt-<UTC stamp>` quarantined files) |
| Logs | `<root>\logs\archivex-YYYYMMDD.log` (14 files retained, 20 MB roll) |
| Library database | `<root>\library\archivex.db` (SQLite, WAL) |
| DB backups | `<root>\library\backups\*.db` + `*.db.manifest.json` (before every migration, before a search index rebuild, before a restore, and on request; never overwritten; `*.db.partial` while being written). Catalog only — no file bytes (`docs/BACKUP_RECOVERY.md`) |
| Staged restore | `<root>\library\restore-pending.json` (scheduled, confirmed restore), `restore-journal.json` (steps of a restore in progress, Phase 10) and `restore-outcome.json` (last result + storage comparison) |
| Preserved databases | `<root>\library\preserved\before-restore-<UTC>\` (the database replaced by a restore, plus `failed-restore-archivex.db` if a restored copy did not verify) and `damaged-<UTC>\` (copy made before keeping a damaged database); never deleted by ArchiveX |
| Session and damage markers | `<root>\library\session.json` (exists while the library is open; left behind = unexpected end) and `database-health.json` (recorded damage, ADR-076) |
| Managed vault | `<root>\vault` by default (`blobs/`, `staging/`, `quarantine/`); user-configurable while empty |
| Thumbnail cache | `<root>\cache\thumbnails\ab\<key>.axt` — derived data, size-limited (setting), safe to delete |
| "Open with" copies of vault items | `<root>\cache\open\<guid>\<item name>` — read-only, removed after one day |
| Data version record | `<root>\archivex-data.json` (+ `.bak`): ArchiveX versions that opened this library, schema and data format (ADR-056) |
| Device identity (Phase 16) | `<root>\device\identity.json` (random id, label, export sequence, DPAPI binding), `lan-key.bin` and `pairings.json` (DPAPI-protected). Not part of catalog backups (ADR-119) |
| Sync working files (Phase 16) | `<root>\sync\imports\<id>.axmeta` (private copy of a package under review; deleted after apply or discard), `<root>\sync\inbox\` (packages received over the LAN, waiting for review) |
| Incoming transfers (Phase 16) | `<destination>\.archivex-incoming-<id>\<n>.part` inside the folder the receiving user chose; removed when the transfer completes or is discarded (ADR-126) |
| Plugins (Phase 17) | `<root>\plugins\registry.json` (+ `.bak`; installed plugins, grants, file hashes, failure history — not part of catalog backups, ADR-134), `packages\<id>\<version>-<hash>\` (installed code), `data\<id>\` (each plugin's own writable folder), `staging\` (inspection copies and unpacking; cleaned at start), `runtime\<hash>\` (copy of the public host binaries readable by AppContainers). Per-plugin AppContainer profiles `ArchiveX.Plugin.<hash>` (Windows user profile), deleted with the plugin's data |

`ARCHIVEX_DATA_DIR` exists so that tests, smoke checks and experiments never touch the real user profile.

The data root is the same for the unpackaged development build and the installed MSIX: the package disables file-system
write virtualization (ADR-055), so nothing ArchiveX writes lands in the package's private folder and nothing in this table is
removed by installing, upgrading or uninstalling the package. Distribution architecture: section 12.

## 5. Storage model (implemented in Phases 2 and 3)

### 5.1 Logical vs. physical identity

- **LibraryItem** — stable UUID, user-visible metadata (name, description, tags, collections, favorite).
- **FileLocation** — a physical place where an item's bytes can be found: either a referenced path
  (normalized path key, parent-directory key, size, timestamps) or a managed blob reference.
- **ManagedBlob** — immutable, content-addressed by SHA-256 (`blobs/ab/cd/abcdef…`), with ownership tracking.
  Two items with identical bytes share one blob while keeping independent metadata.
- A path is never treated as an identity. Renames/moves are matched by size + modification time + (same name or
  same folder), only when the pairing is unambiguous (see 5.3).

### 5.2 Managed import pipeline (`ManagedImporter`, Storage)

1. Validate the source (ordinary absolute path by `PathPolicy`, exists, not a symbolic link, not inside the vault as written
   or as resolved through junctions/`subst`/8.3 names); check free space (file + 64 MiB margin); read the Mark-of-the-Web
   zone number (ADR-070). Nothing is written if these fail — not even a journal entry. Phase 9: every vault folder is opened
   through `OwnedDirectory` (ADR-067); a link below the vault root stops the import (`ImportFailure.UnsafePath`), and the
   staging folder stays pinned for the whole import; the final rename and quarantine moves go through the file's handle.
2. Write a **recovery journal** entry (`ImportJobs`, state Running) *before* touching the filesystem.
3. Open the source read-only (`FileShare.Read`, so no writer can change it mid-copy) and stream it to
   `staging/<guid>.partial` while hashing (pooled 1 MiB buffer; any file size; staging file pre-allocated).
4. Flush to disk; confirm the source size and modification time did not change.
5. **Verify** by re-reading the staging file independently and comparing SHA-256; record the hash in the journal.
6. Finalize (cancellation ignored from here): if the blob exists, verify it — a valid blob deduplicates
   (staging removed), an invalid one is moved to `quarantine/` (never overwritten or deleted) and replaced.
   Otherwise atomically rename staging → `blobs/…` and mark the blob read-only.
7. One SQLite transaction registers the blob, adds the item (or a managed copy to an existing item)
   with its search document, and marks the job Completed.

Failure handling: cancellation, disk full, unreadable source, source change and verification failure all delete
only the ArchiveX staging file and end the job as Cancelled/Failed. The original is never moved, modified or deleted.

**Startup recovery** (`ImportRecovery`): every job still Running is marked Interrupted; its staging file (a
temporary duplicate) is removed; a verified blob it already produced is kept and reused by the next import of the
same content. Stray `*.partial` files in `staging/` are removed; nothing else in the vault is ever deleted.
SQLite and the filesystem cannot share a transaction, so each step is safely re-runnable.

The vault location is a library setting (`storage.vault_root`, default `<root>\vault`). It can only change while
no blob is registered — ArchiveX never moves stored data on its own — and may not overlap a referenced folder.

### 5.3 Referenced indexing (`FolderScanner`, Indexing)

- Registration (`ISourceService`) requires an existing absolute folder that does not overlap another source,
  ArchiveX's data folder or the vault — under any path form since Phase 15 (§5.5). Unregistering a source with catalogued files is an explicit "remove with items" (Phase 15, ADR-111: items go to Trash, files untouched).
- A scan is read-only: directory metadata only, files are never opened (cloud placeholders are not hydrated).
- Bounded memory: known files are loaded **per directory** (`FileLocations.dir_key`), changes are committed in
  batches of 500, and files not seen in this scan are found through `seen_scan` vs. the source's `scan_number`
  (migration 0002) — the catalog is never loaded whole. Phase 8 (ADR-066): the walk continues while a batch commits (one
  batch in flight, so at most two in memory); the first scan of a source skips the per-folder lookup; listing stays
  single-threaded.
- Links: symbolic links and junctions are never followed (no loops); cloud placeholders (also reparse points) are indexed.
- Errors are isolated: an unreadable entry is recorded (first 100 kept, all counted); files under an unreadable
  folder become **Inaccessible**, never Missing.
- Reconciliation happens only after a complete, uncancelled walk: unseen files become **Missing**; renamed/moved
  files keep their item, tags and collections when the match is unambiguous in both directions; otherwise the new
  path is a new item and the old one is Missing.
- Root unreachable: volume absent → every location **Offline**; volume present but folder gone → **Missing**. Phase 15: the root's identity is checked first (another device at the path → **IdentityMismatch**, files Offline, nothing scanned), and a storage that disappears during the walk stops the scan before reconciliation (§5.5).
  Nothing is ever marked Deleted or removed by a scan.
- Default exclusions (`$RECYCLE.BIN`, `System Volume Information`, `Thumbs.db`, `desktop.ini`, `.DS_Store`, `~$*`,
  `*.tmp`) plus per-source name patterns. Long paths and Unicode are supported (`longPathAware` manifest).
- `FileSystemWatcher` is **not implemented yet**: reconciliation is triggered by registration, the Rescan button and (Phase 15) a reconnected storage.
  It will be added as a hint source only; scans remain the source of truth.

### 5.4 Deletion

- No automatic deletion of originals. Removing an item from a collection never deletes files.
- Managed blobs are deleted only when no item/version references them, via a trash with retention,
  and never when it would destroy the final surviving copy without explicit confirmation.

### 5.5 Multi-storage (Phase 15, details: `docs/MULTI_STORAGE.md`, ADR-107 … ADR-111)

```
Sources page / StorageMonitor (5 s drive-mask tick, health checks, back-off)
        │
        ▼
SourceStorageService (Application) ── SourceStateRules (pure: probe → state + file availability, never Deleted)
        │        │                 └─ StorageIdentities.Compare (Domain: Verified / NotRecorded / Uncertain / Different / Unknown)
        │        ▼
        │   IStorageInspector = WindowsStorageInspector (Infrastructure): bounded probes per storage class, one in-flight call per
        │   folder, FILE_ID_INFO identity, capacity, volume enumeration, folder-ID chains
        ▼
ISourceStateStore = SqliteSourceService (Infrastructure): state + facts, batched availability changes, relocation path rewrite,
                    removal with items
FolderScanner (Indexing): identity check → (path rewrite) → walk (DirectoryLister: native listing with file IDs) → root re-check
                          → reconcile; checkpoints for pause/resume
```

- **Identity** (ADR-107): volume serial + the root folder's file ID (+ volume GUID, file system, resolved path); nothing is written to
  the user's storage. Only a verified identity lets ArchiveX scan or re-associate on its own; sources from schema ≤ 7 adopt theirs once.
- **States** (ADR-108): `SourceState` (Unknown, Available, Offline, Unreachable, AccessDenied, FolderMissing, IdentityMismatch,
  Removed) explains why files cannot be reached; file availability follows it (Offline / Inaccessible, Missing only on the registered
  volume). Whole-source changes: batches of 5,000 locations, set-based item refresh.
- **Monitoring and timeouts** (ADR-108): local 5 s, removable 10 s, network 15 s; drive-mask changes make local sources due; health
  checks 5 min (network 2 min); unavailable shares back off 30 s → 10 min; ≤ 4 checks at once. No storage call on the UI thread.
- **Reconnection and drive-letter changes** (ADR-109): verified storage lifts Offline files and queues a scan; a volume found under
  another mount point is re-associated when verified (otherwise offered); paths are rewritten in batches of 2,000 before the walk.
- **Overlap** (ADR-109): as written, as resolved now, against stored resolved paths of disconnected sources, and by (serial, folder
  ID) chains — subst, mapped drives, UNC aliases and mount points cannot register the same place twice.
- **Scans** (ADR-110): native directory listing with file IDs (NTFS-only use for renames), disconnect detection confirmed by a probe,
  root re-check before reconciliation, checkpoints (pausable, resumable with the same scan number).
- **Removal with items** (ADR-111): Removed state + `SourceRemoval` job (Trash in batches); re-adding the folder revives it.


## 6. Database (implemented in Phase 2)

**Engine:** SQLite 3.53 via `Microsoft.Data.Sqlite` (bundled `e_sqlite3`, FTS5 included).
File: `<root>\library\archivex.db`. Every connection sets `foreign_keys=ON`, `busy_timeout=5000`,
`synchronous=FULL` (durability over speed). WAL journal mode is persistent and enabled by the migration runner.

**Schema (migrations 0001–0012, `STRICT` tables; 0012 adds `FileOperations` and `FileOperationItems` (Phase 19 plans and per-file journals, no foreign keys to items or sources), ADR-143/146; 0010 adds the Phase 16 sync tables, ADR-121; 0011 adds `PluginLabelRuns` and `PluginLabels` (plugin-produced labels, one current run per plugin, cascade on item deletion), ADR-135; 0005 only adds `IX_LibraryItems_Presence`, ADR-064; 0006 adds `ItemNameTrigram` and `IX_FileLocations_SourceItem`, ADR-087/090; 0007 adds `MediaInfo` (Phase 13); 0008 adds the source storage columns and `IX_FileLocations_SourceAvailability`, ADR-107/108; 0009 adds the five `Automation*` tables, ADR-112…118):**

| Table | Purpose |
|---|---|
| `LibraryItems` | Logical items (UUIDv7 id, name, sort key, extension, description, favorite, size, hash, denormalized `storage_presence` + `availability`, `trashed_utc`) |
| `FileLocations` | Physical copies. `kind=1` managed → `blob_hash`; `kind=2` referenced → `path` + case-insensitive `path_key` (unique). A CHECK constraint enforces the shape. `dir_key`/`seen_scan` (migration 0002) drive scans. `volume_serial`/`file_id` are filled by scans of local NTFS folders since Phase 15 (ADR-110). |
| `ManagedBlobs` | Content-addressed blobs (`hash` PK, size, relative path). `ON DELETE RESTRICT` from locations and versions prevents removing a referenced blob. |
| `Sources` | Registered referenced folders (Phase 3 fills it). Schema 8: storage state and class, volume serial, root folder file ID, volume GUID, file system, resolved path, mount point, capacity, read-only, candidate path, relocation and removal markers (ADR-107…111). |
| `Collections`, `CollectionItems` | Nested virtual groups; memberships cascade, items never do. Smart collections (`is_smart`, `smart_query_json`) have a stored filter and no members (triggers from migration 0003). |
| `Tags`, `ItemTags` | Tags with case-insensitive unique `name_key` and `#RRGGBB` color. |
| `FileVersions`, `Metadata` | Retained versions (future) and key/value metadata (`content.text` feeds search). |
| `IndexDocuments`, `ItemSearch`, `ItemNameTrigram` | `doc_id` ↔ item map, the FTS5 table (`unicode61 remove_diacritics 2`, prefix 2/3) and (schema 6) the FTS5 trigram table over `sort_name` used as the "name contains" pre-filter once `Settings[search.trigram.state] = ready`. |
| `ImportJobs`, `BackgroundJobs`, `JobErrors`, `IntegrityChecks`, `ActivityLog`, `Settings` | Per-file import journal (linked to its batch job), persistent jobs and their structured errors, integrity runs, activity history (category/result/job), library-scoped settings. Migration 0004 also adds `ManagedBlobs.verify_*` and `FileLocations.content_hash` + the size/time it was computed for. |
| `AutomationRules`, `AutomationRuns`, `AutomationChanges`, `AutomationConflicts`, `AutomationSchedules` | Phase 14 (schema 9): rules (versioned definition, disabled by default), run records (frozen rules, cursor, counts; trigger key unique), the change journal and conflicts (no foreign keys to items or targets), scheduled scans. Counts and ids only, no paths (ADR-112…118). |
| `FileOperations`, `FileOperationItems` | Phase 19 (schema 12): approved copy/move/Recycle Bin plans and one journal row per file (action, facts the planner saw, durable step, outcome, issue); rows cascade with their operation only (ADR-143, ADR-146). |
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
  both managed and referenced), keyset-paginated queries (search text + filters, sort by name/added/size/relevance; see below),
  rename/description/favorites, trash/restore (database only, files never touched,
  recorded in `ActivityLog`), location availability, blob registration and reference counts.
- `ICatalogSearch` — FTS5 search over name, extension, path, description, tags, collections and extracted content;
  bm25 ranking with name weighted highest; `RebuildIndexAsync` for recovery.
- `ICollectionService` — nested collections with cycle prevention (recursive CTE), delete refuses while children exist;
  smart collections (create, update filter, read filter), full list and member counts for the tree.
- `ITagService` — tags with colors, assignment, per-tag item counts.
- `ICatalogStatistics` (managed bytes = sum of distinct blobs; referenced bytes reported separately).
- `ILibraryDatabase` — initialize/migrate, `integrity_check` + `foreign_key_check` + FTS integrity + unindexed items,
  online backup that never overwrites.

**Full-text index synchronization:** explicit, not trigger-based. Every write that changes an item's searchable
text (item add/rename/description, location add, tag assign/rename/delete, collection membership/rename/delete)
calls `SearchIndexWriter.Reindex` for the affected items inside the same transaction, so index and source rows
commit together. Text is normalized by `SearchText` (Turkish ı/İ folded to i/I) for both indexing and queries.

**Query safety:** all SQL is constant text with parameters. User search text is split into letter/digit terms, each
emitted as a quoted prefix phrase (`"term"*`), so FTS operators typed by users are plain text. Limits: 256 chars,
16 terms, 500 results, page size 1–500.

**Search and filtering (Phase 4):** `ILibraryCatalog.QueryItemsAsync` / `CountItemsAsync` take one `ItemQuery` that
combines free text with filters (storage kind, favorites, collection with optional subcollections, tag, referenced
folder, file kind, size range, added date as an absolute range or a rolling "last N days") and a sort (name, added,
size, relevance). `ItemQuerySql` builds a single parameterized statement: the FTS5 match is a `LEFT JOIN` subquery
(bm25 rank), OR'ed with a case-insensitive substring test on the item name (`instr(sort_name, …)`) so names the
tokenizer splits differently ("rapor" in "yillikrapor2025") are still found. Every filter is a column test
or an `EXISTS` subquery; subcollections use a recursive CTE. Keyset paging works for every sort, including relevance
(cursor = rank + id). Contradictory filters (min ≥ max, negative sizes, unknown enum values) are rejected with
`ArgumentException`. File kind is derived from the extension only (`FileKinds`, Domain); ArchiveX never opens a file
to classify it.

**Smart collections (Phase 4):** a smart collection is a `Collections` row with `is_smart = 1` and the filter part of
an `ItemQuery` in `smart_query_json` (versioned JSON written by `SmartFilterJson`; paging and trash state are never
stored; "last N days" stays relative). Its contents are computed by running the stored filter, so it has no
`CollectionItems` rows. A filter may only narrow to a manual collection (no smart-to-smart references, so no cycles).
Migration 0003 adds triggers that enforce "smart ⇒ filter present" and "smart ⇒ no manual members" at the schema
level, plus an `(trashed_utc, extension)` index for the file-kind filter. A stored filter that cannot be read is
reported (`FormatException`), never guessed.

**Threading:** `SqliteExecutor` runs every query on the thread pool (Microsoft.Data.Sqlite's async API is synchronous)
and wraps writes in `BEGIN IMMEDIATE` transactions. Since Phase 8 a cancelled read is interrupted inside SQLite
(`sqlite3_interrupt`, registration released before the pooled connection is), and the `Execute`/`Scalar` helpers reuse
prepared statements for the duration of one write body (`StatementCache`, ADR-065).

**Query shapes (Phase 8, ADR-062):** statements state their access path instead of relying on planner statistics (no
`ANALYZE`): text search = `m` (FTS hits ∪ name-index scan) `CROSS JOIN` items, bm25 only for relevance pages; counts without
text start from the membership rows of a tag/collection/folder filter; pages keep walking the sort index with `EXISTS`
tests; the folder filter uses `+fl.source_id` (the source index made it quadratic); storage filters are value lists served
by `IX_LibraryItems_Presence`; dashboard and tag/collection counts are totals from covering indexes minus the trashed set.
`QueryEquivalenceTests` compare every statement with its Phase 7 form; `QueryPlanReport` prints the plans. A new item gets its
derived state and search document computed directly (`SearchIndexWriter.IndexNewItem`, proven equal to `Reindex`).
Measurements: `docs/PERFORMANCE.md`.

**Advanced search and discovery (Phase 12, details: `docs/SEARCH_DISCOVERY.md`):**
- `ItemQuery.Where` holds a `SearchExpression` (Domain: All/Any/Not/Term, pinned values, limits). `SearchSyntax` (Domain) parses the
  typed language into it; `SearchReferenceResolver` (Application) turns tag/collection/folder names into ids; `SearchExpressionSql`
  (Infrastructure) compiles it into one parameterized predicate appended to the Phase 8 statement, so flat filters keep their plans.
  `ItemQueryContext` (loaded on the reading connection) tells the compiler whether the trigram table may be used and resolves
  references to smart collections (evaluated in place, ≤ 4 levels, cycles match nothing). Smart filter JSON v2 stores the tree.
- Name substring: trigram phrase match when `search.trigram.state = ready` and the needle has ≥ 3 characters, otherwise the
  name-index scan (same rows). A folder-only count is "folder items minus trashed items" from `IX_FileLocations_SourceItem`.
- `ISearchIndexMaintenance` (implemented by `SqliteCatalogSearch`): begin/batch/complete rebuild and trigram backfill in short
  transactions, driven by the `SearchIndexRebuild` job (ADR-090); the maintenance planner queues the backfill after the upgrade
  and requeues an unfinished rebuild.
- Content indexing (ADR-088): `ContentIndexService`/`ContentIndexCoordinator` (Application: opt-in, queueing after scans and
  imports), `SqliteContentIndexStore` (Infrastructure: `Metadata` rows + reindex), `ContentIndexJobHandler` and
  `TextContentExtractor` (Preview: reuse the preview source resolver, `SafeFile` and text decoding).
- Discovery (ADR-089): `ISimilarItemsService` (`SqliteSimilarItemsService`) and `IMatchExplainer` (`SqliteMatchExplainer`); the
  library view model calls them for the selected item only, with generation checks against stale results.

Enum numeric values that are persisted are pinned by `EnumContractTests`.

## 7. UI

- WinUI 3 (Windows App SDK 2.6), unpackaged during development, self-contained WinAppSDK runtime.
- Custom title bar, Mica backdrop, `NavigationView` with the 11 required sections plus Favorites.
- Teal accent via `SystemAccentColor*` overrides in `Styles/Tokens.xaml` (V1 UI Redesign: tokens, shared styles in `Styles/Components.xaml`, ADR-155); light/dark/system theme persisted.
- All strings in `Strings/<lang>/Resources.resw` (en-US, tr-TR); XAML uses `x:Uid`, code uses `ILocalizer`.
  Tests verify key parity, non-empty values, placeholder parity and that every `x:Uid` has resources.
- Every sidebar section is implemented (Phase 6 replaced the last placeholders). No fake data anywhere.
- All Files / Managed Archive use a virtualized `ListView` with keyset pages loaded on demand (`IncrementalCollection`);
  the details pane lists every physical copy ("where the bytes are stored"). Phase 8: a refresh cancels the previous one
  (its statements are interrupted), shows the first page without waiting for the total ("Counting…" until the count
  arrives), shows an indeterminate progress bar while the first page loads, and re-selects rows that were selected and
  are still in the first page. The list never holds more than the pages scrolled through.
- One `LibraryPage` serves All Files, Managed Archive, Favorites, Recent and the view of one collection or tag. The
  navigation parameter is the scope (`AllFiles`, `Managed`, `Favorites`, `Recent`, `Collection:{id}`, `Tag:{id}`);
  scoped views highlight their owning sidebar section, and clicking the selected sidebar item returns to it.
- The search box is always visible (Ctrl+F; 250 ms debounce; Enter searches immediately; Esc clears). Searching
  switches the sort to "Best match" unless the user chose an order. Advanced filters live in a panel opened by the
  Filters button, which shows the number of active filters; the panel fades/slides in with implicit composition
  animations. Filters can be saved as a smart collection, and a smart collection's view can save changes back.
- The list supports multi-selection: one item shows details (favorite toggle, tag chips, collection memberships,
  every physical copy); several items show bulk actions (favorite, tag, add to collection, remove from this collection).
- Collections page: `TreeView` of manual and smart collections with counts; create, create subcollection, rename,
  move (targets exclude the collection's own subtree), delete with confirmation. Tags page: list with color and count;
  create, edit (name + color), delete with confirmation. Neither ever touches files.
- File and folder dialogs use the Windows App SDK pickers (`Microsoft.Windows.Storage.Pickers`); picker failures are
  reported in the page instead of escaping an `async void` handler.
- Language change takes effect after restart (MRT resolves resources at startup).
- Library rows show a 44 px thumbnail (generic kind icon until/unless one exists; a clock badge marks a cached,
  unverified thumbnail). Rows request thumbnails in container phase 1 and cancel + drop the bitmap when recycled.
- Details pane (single selection): large thumbnail, Preview / Open buttons, content facts with their source
  ("read just now", "recorded on …"), created/modified (from the file now, or "last scan"), added, SHA-256 (or
  "not computed yet"), preview capability.
- Full preview (`PreviewOverlay`, not a dialog) covers the library page: Enter, double-click or the Preview button
  opens it; Esc closes and returns focus to the row; ←/→ move through the list (the list selection follows);
  Ctrl +/−/0 zoom; Page Up/Down change PDF pages; Ctrl+F finds in text. Images: fit, 100 %, zoom around the centre,
  drag to pan, Ctrl+wheel. PDF: page box, zoom re-renders sharply. Text: line numbers, coloring, find with highlights,
  word wrap, "Show more". Media: facts, poster, Play (playback never starts by itself). Unsupported/failed/offline/
  online-only/password states explain what happened and what can be done.
- Settings: thumbnail cache size (128 MB–8 GB), usage, "Clear thumbnail cache".
- Phase 6 pages (section 11): **Background Tasks** (filter active / needs attention / finished / all; per-row pause, resume,
  retry, cancel, dismiss, details with the error history — only the actions valid for the state are shown), **Integrity
  Center** (database, managed storage and operations cards with "not checked yet"/"unknown" states, recommendations, blob
  problems, running checks), **Duplicates**, **Activity** (filters, keyset "show older"), **Recovery**, **Diagnostics**.
  Pages subscribe to scheduler events while visible and coalesce bursts into one refresh (400 ms). Library imports and folder
  scans are durable jobs: the page observes them and they keep running if the page is left. Consequential confirmations
  (cancel, restore, clear cache) default to "Cancel".

### 7.1 Phase 11 — interaction layer (details: `docs/UI_UX.md`)
- **Split** (ADR-081): `ArchiveX.Presentation` holds view models, rows, `IncrementalCollection<T>` (framework-free core; the app's
  factory adds `ISupportIncrementalLoading`), `NavigationKeys`/`LibraryScope`, `ErrorText`, `DialogGate`, `DropImportPlanner`,
  `NavigationStateStore` and the seams in `Services/UiSeams.cs`. `ArchiveX.App` keeps XAML pages, `XamlAdapters` (dispatcher,
  bitmaps, incremental loading, `Ui.Severity`/`Ui.Image` x:Bind functions), pickers, dialogs, theme, `ShellNavigator`.
- **Navigation**: adaptive `NavigationView` (Auto), sidebar selection and window title follow the page, Alt+Left / mouse back,
  `ILeaveGuard` for pages whose work would be cancelled, `INavigationService` for page-to-page links. View state per
  destination in `NavigationStateStore` (ADR-084).
- **Library**: list and grid over one incremental collection and one selection; selection bar; selection restored as pages load;
  batch confirmations with the count (ADR-085); context menu by capability; shortcuts (`docs/UI_UX.md` §5); edit name and
  description (catalog only); drag and drop from File Explorer into the import job / source service (ADR-085); narrow layout via
  `AdaptiveTrigger` (< 1100 px hides the details pane).
- **Dashboard**: tasks, integrity (blob counts, last database check), latest verified backup, Get started card.
- **Errors and dialogs**: `ErrorText` (ADR-082), one dialog at a time (`DialogGate`), Recovery and Dashboard read the backup
  folder off the UI thread, overlapping loads keep only the newest result, `UiThreadGuard` (ADR-083).

## 8. Logging and privacy

- Serilog, file sink, invariant culture formatting. Logs contain operational metadata only:
  never file contents, never secrets. File paths may appear in logs and are treated as sensitive local data.
  Logs are local operational records; shareable diagnostics are the redacted report (§11.7, ADR-068).
- No telemetry, no account, no network calls except the opt-in LAN transport of Phase 16. Any future AI integration is optional
  and behind interfaces. Exceptions each need an ADR and an update of this section and of `docs/PRIVACY.md`:
  - **Phase 16 — LAN transfer (ADR-124 … ADR-126), implemented.** Off by default (`settings.json` `LanTransferEnabled`); while off,
    and while on but not receiving, ArchiveX has no listening socket and makes no connection (tested against the OS socket table).
    A receiving session is started by the user, listens on one Windows-chosen port (all interfaces or loopback), allows at most 4
    connections and ends by itself (≤ 60 min), on stop, disable, identity reset and shutdown. Outgoing connections go only to an
    address the user typed, for a pairing or a send. No discovery, relay, cloud, port forwarding or firewall rule. Every connection is
    TLS 1.2/1.3 with mutual authentication by pinned device keys (paired after a six-digit code was confirmed on both devices); a
    paired device can only *offer* a metadata package (→ inbox, reviewed like a file import) or a file transfer (→ receiving user's
    approval). Only `ArchiveX.Infrastructure.Sync.Lan` uses sockets. Threat model: `docs/SECURITY.md` §18.
  - Phase 21 — user-approved model downloads (planned).
- Runs `asInvoker`; administrator rights are never requested. MSIX `runFullTrust` is install integrity, not a sandbox.
- Threat model, trust boundaries, filesystem entry points and residual risks: `docs/SECURITY.md`. What is stored where and
  for how long: `docs/PRIVACY.md`.
- One validation component (`ArchiveX.Application.Security`, ADR-067): `PathPolicy` (lexical rules for every externally
  supplied path), `SafeFileSystem` (inspection and resolved overlap by handle), `OwnedDirectory` (writes and deletes inside
  ArchiveX's folders: no reparse points below the anchor, pinned folder chain, delete/rename by handle), `LaunchPolicy`
  ("open with", ADR-069), `ZoneIdentifier` (Mark-of-the-Web, ADR-070). Display of untrusted names: `UntrustedText`
  (Domain, ADR-071).

## 9. Testing strategy

- xUnit v3 on Microsoft.Testing.Platform. Run with `dotnet test --solution ArchiveX.sln`.
- Filesystem tests use `TestDirectory` (isolated under `%TEMP%\ArchiveX.Tests\<guid>`, refuses to delete outside it).
- Destructive pathways are only ever tested inside disposable directories.
- UI (Phase 11, ADR-081): `ArchiveX.Presentation.Tests` runs every view model on real libraries and services with the real
  `.resw` strings; only the WinUI seams are faked. `UiThreadDisciplineTests` enforce "no database call on the UI thread"
  (ADR-083). XAML, input routing and rendering are checked in the real app (UI Automation, `scripts/capture-window.ps1`,
  frame-time probe `ARCHIVEX_FRAME_PROBE`); see `docs/UI_UX.md` §9 for exactly what is and is not covered.
- Preview tests (`ArchiveX.Preview.Tests`, Windows TFM) generate every fixture in code: images through WIC, PDFs byte
  by byte (including RC4-encrypted ones), WAV, text in several encodings, corrupt and mislabelled files. No personal or
  downloaded files are used. `scripts/new-preview-samples.ps1` creates the same kinds of files for manual checks.
- `PerformanceMeasurements` writes measured timings to the file named by `ARCHIVEX_PERF_OUT`.
- Phase 8 benchmark and stress suites (`ArchiveX.Integration.Tests/Performance`, `ThumbnailCacheBenchmarks`) are opt-in
  (`ARCHIVEX_BENCH=1`, `ARCHIVEX_STRESS=1`), use synthetic catalogs (fixed seed, cached templates in `%TEMP%\ArchiveX.Bench`)
  and generated files in isolated directories, and check their results against direct SQL (ADR-061). `QueryEquivalenceTests`
  and `NewItemIndexingTests` run on every build. Methodology and results: `docs/PERFORMANCE.md`.
- Phase 6 failure injection (`ArchiveX.Integration.Tests/Reliability`, `ArchiveX.Infrastructure.Tests/Jobs`): process
  termination is simulated by tearing the service provider down without a graceful stop (`JobScheduler.Dispose` cancels
  handlers and records nothing, like a killed process); a stuck copy has its handle closed as the OS would. Disk full and
  mid-copy blocking use `ImporterHooks`; locked files use `FileShare.None`; permission changes use a deny ACL; an unplugged
  vault drive is simulated by moving the vault folder away; database corruption overwrites pages of a disposable copy.
  `ReliabilityPerformanceMeasurements` covers verification, duplicates, queue/cancel latency, checks at 100k items, and a
  1,000,000-item run when `ARCHIVEX_STRESS=1`.
- Phase 10 (ADR-080): deterministic fault injection at every commit point of §11.9 — hooks that throw an exception no cleanup
  code catches (a "kill"), failing streams (disk full, device not ready, failed flush), `PRAGMA max_page_count` through
  `SqliteConnectionFactory.OnOpen` (a real `SQLITE_FULL`), a delegating journal, tampered marker/journal files, junctions — plus
  real process termination: `ProcessKillTests` start `tests\Helpers\ArchiveX.CrashHelper` (refuses folders outside
  `%TEMP%\ArchiveX.Tests`) and `Process.Kill` it at announced points. `RecoveryEnduranceTests` (opt-in, `ARCHIVEX_STRESS=1`,
  `ARCHIVEX_RECOVERY_CYCLES`) repeat backup/restore cycles, interrupted imports, real kills and backups during scans.

## 10. Preview and media (Phase 5)

### 10.1 Components

```
App (LibraryPage, PreviewOverlay, ItemDetailsPreview)
        │  IPreviewService · IThumbnailService · IThumbnailCache          (ports in Application/Preview)
        ▼
PreviewService ── IPreviewSourceResolver ── ILibraryCatalog + IManagedStorageLocation
      │      └─── IFileTypeDetector (content signatures)
      ├── IPreviewProvider[] (first match wins):  Image (WIC) · PDF (Windows.Data.Pdf) · Media (Media Foundation + shell) · Text
      └── IItemMetadataStore (Metadata table, media.* keys)
ThumbnailService ── same resolver/detector, IThumbnailProvider (Image, PDF, Media) ── ThumbnailCache (disk)
```

- `ArchiveX.Preview` targets `net10.0-windows10.0.19041.0` and uses only decoders that ship with Windows (ADR-036).
  The ports stay platform-neutral (`RasterImage` = BGRA pixels; sessions; facts).
- Managed and referenced items go through exactly the same path; only source resolution differs.

### 10.2 Source resolution (`PreviewSourceResolver`)
Managed copies first (verified, immutable), then referenced copies the catalog believes available, then the rest.
Each candidate is checked on disk *now* (metadata only): volume present → else **Offline**; file present → else
**Missing**; access errors → **Inaccessible**; symbolic links/junctions → **Link** (never followed); cloud
placeholders (`RECALL_ON_DATA_ACCESS`, `RECALL_ON_OPEN`, `OFFLINE`) → **OnlineOnly** (never read without consent,
ADR-040). The result carries the live size/time, `ChangedSinceScan`, and a **content identity**: `blob:<sha256>` for
managed copies, `ref:<path key>|<size>|<mtime ms>` for referenced ones. When nothing is readable, the identity the
catalog last recorded is returned so a previously cached thumbnail can be shown, marked as unverified.

### 10.3 Type detection (`FileTypeDetector`)
Reads the first 8 KiB (read-only, sharing read/write/delete). Binary signatures decide (JPEG, PNG, GIF, BMP with a
valid DIB header, RIFF WebP/WAV/AVI, TIFF, ISO-BMFF brands → HEIF/AVIF, M4A, MOV, MP4/3GP; Matroska, ASF, FLAC, Ogg,
ID3, PDF within the first KiB, ZIP, RAR, 7z, gzip, PE executables with a valid `PE\0\0` header, ICO). Then
byte-order marks, then a weak MPEG audio frame-sync test, then text sniffing (UTF-16 by zero-byte parity, no NULs,
≤ 2 % control characters, strict UTF-8 or "legacy"). The extension is used only to flag mismatches (shown to the
user) and to tell audio from video in containers that hold either. Unknown content is never treated as text.

### 10.4 Providers and limits

| Provider | Formats | Full preview | Thumbnail |
|---|---|---|---|
| Image (WIC) | JPEG, PNG, GIF, BMP, TIFF, ICO; WebP and HEIF/AVIF when the Windows codec is installed | decoded once, downsampled to ≤ 4096 px and ≤ 16.7 MP, EXIF orientation applied, sRGB; animated GIFs ≤ 32 MiB play | 96 / 512 px |
| PDF (`Windows.Data.Pdf`) | PDF | page by page at the current zoom (≤ 16.7 MP per page), password prompt | first page |
| Media | MP3, WAV, FLAC, Ogg, MP4/MOV/M4A, MKV/WebM, AVI, WMV/WMA | facts (duration, size, frame rate, codecs, channels, sample rate, bit rate; tags for referenced files) + explicit playback | embedded audio cover for every copy (Phase 13); shell frame/cover for referenced files |
| Text | any content that decodes as text (incl. empty files) | read-only, chunked (1 MiB, ≤ 16 MiB in memory), long lines split at 8000 chars, syntax coloring for C-like, JS/TS, JSON, XML/HTML, CSS, Python, Markdown, INI/TOML, YAML, PowerShell, shell, SQL, CSV | — |

Resource limits (`PreviewLimits`): image files > 512 MiB and images declaring > 300 MP are refused before decoding;
30 s per decode/render/metadata read, 15 s per thumbnail; 1–4 thumbnail workers (half the logical CPUs). Every file
open is read-only with `FileShare.ReadWrite | Delete` (`SafeFile`), so ArchiveX never stops another program from
saving or deleting a previewed file. Image and media sessions release the handle before returning; PDF and text
sessions hold one shared handle until disposed (or, for text, until the end/limit is reached). After decoding, the
file's size and time are compared with the resolved source; a change yields `ChangedDuringRead` and nothing is shown
or cached.

### 10.5 Thumbnails and cache
`ThumbnailService` resolves → looks up the cache by `SHA-256("v{generator}|{size}|{identity}")` → on a miss joins
(or starts) the single generation for that key. Generations run on a bounded semaphore and re-check the cache before
decoding; a generation is cancelled only when every requester has cancelled (list rows cancel when recycled).
Failures are cached as small negative entries for that identity (transient failures — unreadable, changed, timed
out — are not). `ThumbnailCache` stores self-validating entries (`AXTC` header, kind, size, SHA-256 prefix of the
payload) written via temp file + atomic rename; damaged entries are misses and are deleted; LRU by last-use time
(file write time, refreshed at most once a minute) with eviction to 90 % of the limit; stray temp files are removed
at start. The usage index (size and time per entry, taken from the directory listing) is built in the background on the
first request; reads never wait for it (Phase 8), stores, usage and trimming do. All deletions pass one gate: the full path must be inside the cache folder and the name must be a valid
entry/temp name. Clearing the cache never touches the vault or user files. No thumbnail data is stored in SQLite.

### 10.6 Recorded facts
`IItemMetadataStore` keeps the last facts read for an item (`media.*` keys in the existing `Metadata` table, plus the
content identity and time they were read). The details pane labels facts as "read just now", "recorded for an earlier
version" or "recorded on … — not reachable now". `content.text` (search) is never written by previews.

### 10.7 Security boundaries (what is and is not promised)
- Every file is treated as untrusted. Previews decode, they never execute: no scripts, macros, HTML rendering,
  PDF JavaScript/forms, or shell verbs. HTML and Markdown are shown as source.
- **Since Phase 13.1 decoders run in the restricted decoder worker** (WIC, Windows.Data.Pdf, Media Foundation, shell property
  handlers; ADR-099, §14, docs/MEDIA_WORKER.md); only user-started playback parses an original file inside ArchiveX (ADR-102).
  Before Phase 13.1 they ran in-process (ADR-037, ADR-097). Inside the worker the Phase 5 mitigations still apply: signature checks, header-based size limits, downsampled decoding, timeouts and
  cancellation. A decoder bug in Windows ends a worker, not ArchiveX. Phase 9 adds a malformed-input corpus test and clips
  text facts from file tags to 1024 characters. Phase 13 checks every frame of an animation before XAML gets it (AUD-017, ADR-096).
- Shell thumbnails (video frames, album art) may populate Windows' own thumbnail cache; nothing else is written.
- "Open with the default app" needs a click. Programs and scripts (by extension or by content) are never launched; since
  Phase 9 the decision is made at launch time on the launched path, the shown name and the bytes, plus `AssocIsDangerous`
  (ADR-069). Vault blobs are never handed out: a read-only, named temporary copy is opened instead, created in an owned
  folder and marked with the original's Mark-of-the-Web zone when one was recorded (ADR-070).
- Names, tags and facts are displayed through `UntrustedText.ForDisplay`: bidi overrides and control characters are shown
  as U+FFFD, never applied (ADR-071).
- PDF passwords are passed to the renderer for one attempt and are not stored, logged or kept in the control.

## 11. Reliability, integrity and diagnostics (Phase 6)

### 11.1 Persistent job engine
```
UI (Background Tasks, Integrity, Duplicates, Recovery, Library import, Sources scan)
        │  IJobScheduler (Application/Jobs)                  JobChanged events → UI dispatcher
        ▼
JobScheduler ── one dispatcher loop + bounded workers ── IJobHandler[] (one per JobKind, from every layer)
        │                                                  FolderScan (Indexing) · ManagedImport, BlobVerification,
        ▼                                                  DuplicateAnalysis (Storage) · DatabaseCheck, SearchIndexRebuild
IJobStore = SqliteJobStore (BackgroundJobs, JobErrors)     (Infrastructure) · CacheMaintenance (Preview)
```
- **SQLite is the source of truth.** Every state change is one conditional `UPDATE … WHERE id = $id AND state = $from` in a
  short `BEGIN IMMEDIATE` transaction; no transaction is ever held open during file work. A cancel racing with completion
  therefore ends in exactly one final state.
- **Bounded concurrency:** `DiskSlots` (default 1: HDD friendly) and `CpuSlots` (default min(2, cores/4)) plus exclusive
  lock keys (`database`, `source:{id}`, `cache`). No thread per job: handlers run on the thread pool inside the slots.
- **Priorities:** User (2) > Normal (1) > Maintenance (0); within a priority, oldest first. A pausable maintenance job
  yields its slot to a waiting user job and is re-queued (it continues from its checkpoint).
- **Per-blob gate** (`BlobGate`, Storage): an import finalizing a blob and a verification reading it never overlap.
- **Deduplication:** `dedup_key` with a partial unique index over active states (Pending/Running/Paused/Interrupted).
  Asking again for a paused or interrupted user job resumes it. Imports are never deduplicated (importing twice is a choice).
- **Checkpoints:** handlers save a small JSON checkpoint at most every 2 s (results first, then the checkpoint: a crash
  repeats a little work, never skips any). Progress is published live (throttled to 250 ms) and persisted with checkpoints.

**State transitions** (`Domain/Jobs/JobTransitions`; anything else is rejected):

| From | To | When |
|---|---|---|
| Pending | Running | claimed by the dispatcher (attempt + 1) |
| Pending | Paused / Cancelled | user |
| Running | Completed | handler returned after verifying its effects |
| Running | Pending | transient failure with attempts left (retry at `next_attempt_utc`), or yield to a user job |
| Running | Failed | permanent failure, or transient failure after the last attempt |
| Running | Paused / Cancelled | user (pause only for kinds that can pause; takes effect at the next checkpoint/await) |
| Running | Interrupted | graceful shutdown, or startup reconciliation after a crash |
| Paused / Interrupted | Pending | user resume, or automatic resume at start (kinds with `ResumePolicy.Automatic`) |
| Interrupted | Cancelled / Failed | user cancel / no handler for the kind |
| Failed / Cancelled | Pending | user retry (attempt counter reset, checkpoint kept) |

**Retry:** transient = sharing/lock violation, device not ready, busy database, timeout, vault drive unavailable;
permanent = disk full, access denied, not found, invalid data, programming errors. Backoff `2 s · 2^(attempt−1)`, capped at
5 min; default 3 attempts (scan, import, checks: 2). Each failed attempt is a `JobErrors` row (severity transient /
permanent / item, code, message, target). Item-level failures (one file) never fail the whole job.

**Shutdown vs. termination:** closing the window calls `StopAsync` (5 s budget): running handlers stop at the next await and
are recorded as "Interrupted — ArchiveX was closed". A forced termination records nothing; at the next start
`ReconcileAfterRestartAsync` turns every `Running` row into "Interrupted — stopped unexpectedly" (or Paused/Cancelled when
that was requested before the stop), records `job.interrupted` activity, and re-queues kinds that resume automatically.
Imports resume only when the user says so (Recovery page): the source drive may be gone, and copying is the user's call.

| Kind | Resource | Pause | After a crash | Lock | Notes |
|---|---|---|---|---|---|
| FolderScan | Disk | yes (Phase 15: walk checkpoint, same scan number) | automatic | `source:{id}` | idempotent reconciliation; identity check first; stops before reconciliation when the storage disappears |
| ManagedImport | Disk | between files | user decision | — | journal rows link to the job: committed files are never imported twice |
| BlobVerification | Disk | yes | automatic | — | keyset by hash; optional throttle (maintenance: 64 MiB/s) |
| DuplicateAnalysis | Disk | yes | automatic | — | keyset by (size, location id) |
| DatabaseCheck | CPU | no | automatic | `database` | quick / full |
| SearchIndexRebuild | CPU | yes (Phase 12) | automatic | `database` | full: verified backup first, tables recreated, 1,000 items per transaction, full check after; names: trigram backfill in batches of 5,000 |
| ContentIndex (Phase 12) | Disk | yes | automatic | `content-index` | opt-in text extraction or clearing; 25 files per save; stops when indexing is turned off |
| CacheMaintenance | CPU | no | automatic | `cache` | thumbnail trim + old "open with" copies |
| BlobRestore (Phase 10) | Disk | no | user decision | — | from a user-picked copy, SHA-256 verified (ADR-079); one attempt |
| SourceRemoval (Phase 15) | CPU | yes | automatic | `source:{id}` | items of a removed folder without other copies → Trash, 1,000 per transaction (ADR-111) |
| AutomationRun (Phase 14) | CPU | yes | automatic | `automation` | dry run or real run of rules, 500 items per transaction, cursor moved with each batch (ADR-114, ADR-117) |
| AutomationRevert (Phase 14) | CPU | yes | automatic | `automation` | undo of a real run, 500 journal rows per transaction, never overwrites newer values (ADR-115) |
| FileOperation (Phase 19) | Disk | yes (between rows) | user decision | `file-operations` + `source:{id}` of every folder it touches | approved copy/move/Recycle Bin plan; one attempt; per-row journal steps; group commits of ≤ 64 rows (ADR-143 … ADR-146) |

Thumbnail generation stays on demand (the cache is disposable and generations are already deduplicated and cancellable);
text/metadata extraction into `content.text` has no extractor yet. Neither is a durable job.

**Maintenance planner** (at start, maintenance priority): quick database check if the last is older than 1 day; incremental
vault verification (skips blobs verified in the last 30 days) if the last run is older than 7 days; cache maintenance at most
once a day. Nothing is repaired or deleted automatically.

### 11.2 Managed blob verification
For each blob (keyset pages of 100): canonical path (`relative_path` must equal the content address) → presence → size →
streamed SHA-256 (one pooled 1 MiB buffer, `FileShare.Read`, cancellable between reads) → result stored in
`ManagedBlobs.verify_status / last_checked_utc / verify_detail` (`last_verified_utc` only moves on success). Statuses:
Verified, Missing, Inaccessible (locked, access denied, read error), HashMismatch, SizeMismatch, PathMismatch.
A missing file is only reported as Missing while the vault folder itself is reachable; a disconnected vault drive stops the
run (`vault.unavailable`, transient, progress kept) and, after the last attempt, records an "Unknown" run — no blob is ever
marked missing because its drive is absent. After the blob pass the `blobs/` folder is listed to count files the catalog does
not describe (reported with up to 20 relative names; never deleted), plus quarantine and staging file counts.
Verification never writes to the vault: damaged blobs are left exactly where they are. **A successful scan is not a backup.**
`verify_status` reflects integrity scans only; the import-time re-read is recorded as `last_verified_utc`.

### 11.3 Database checks, backups and restore
- **Quick** (`PRAGMA quick_check(100)`, `foreign_key_check`, migration history vs. embedded scripts incl. checksums,
  `user_version`, journal mode) and **Full** (`integrity_check(100)` instead of quick_check, plus FTS5 `integrity-check`,
  unindexed items, items without any physical copy). Checks open their own connection and work even when the library failed
  to initialize; SQLite errors such as `SQLITE_CORRUPT`/`NOTADB` become findings. Results go to `IntegrityChecks` (JSON report).
- **Backups** use SQLite's online backup into `library/backups/` (never overwriting), are converted to rollback-journal mode
  (one self-contained file) and are **validated** by opening them read-only: `integrity_check`, ArchiveX migration history and
  checksums, schema not newer than the app, row counts, SHA-256 of the file. Only a validated backup is offered for restore.
- **Restore is staged:** the user validates and confirms → `library/restore-pending.json` (path + SHA-256) → at the next
  start, before anything opens the database, `DatabaseRestorer` re-checks the hash and `integrity_check`, **moves** the current
  `.db/-wal/-shm` to `library/preserved/before-restore-<UTC>/`, copies the backup in under a temporary name, verifies it and
  renames it into place. Any failure puts the preserved files back; the marker is removed either way (no restore loop).
  The outcome is shown on the Recovery page and recorded as activity. Vault files imported after the backup stay in the vault
  and are reported as unregistered by the next verification.
- Repairs never run on their own. The only repair (search index rebuild) writes a verified backup first.
- Phase 10 (ADR-074 … ADR-078, `docs/BACKUP_RECOVERY.md`): backups are copied page by page into `*.db.partial` (cancellable,
  progress), validated, then renamed and described by a manifest; the inventory shows origin, status and the protected newest
  verified backup. Restore gets a preview against the current catalog, a verified safety backup when scheduled, a re-check of
  the migration history at apply time, and `restore-journal.json` so a kill at any step is finished or rolled back at the next
  start (never an empty library in place of a moved one). After a restore the catalog is compared with storage (presence only).
  A start-up probe that cannot write (deep check only after an unexpected end or recorded damage) keeps a damaged database
  closed and offers a restore. `SQLITE_FULL` is a classified disk-full error. Retention is opt-in and confirmed. Damaged or
  missing vault blobs can be restored from a user copy (SHA-256 verified job).

### 11.4 Duplicate detection
Candidates: referenced locations of non-trashed items, available, size > 0, whose size equals another live referenced copy or
a managed blob, and whose stored hash is missing or stale (walked by `(size, id)` keyset on `IX_FileLocations_RefSize`). Each
candidate is re-checked on disk (exists, size and write time equal the catalog, not online-only, not a link), hashed
read-only, and the hash is kept only if the file did not change while it was read and the row still has the same size/time
(conditional update). A stored hash counts only while `hashed_size`/`hashed_write_utc` match the location. Groups = equal
SHA-256 with ≥ 2 **physical** copies; a managed blob is one copy however many items share it (blobs shared by several items are
reported separately, never as duplicates). "Extra bytes" = (copies − 1) × size, an estimate. Scans never hash. Offline,
online-only, locked, changed and missing files are skipped and listed as item errors. The page only offers non-destructive
actions: collect the items into a collection, copy paths.

### 11.5 Activity history
`ActivityLog` rows carry category, result, kind, optional item/job ids, an English fallback message, up to 8 arguments
(≤ 400 chars each) for the localized text, and optional error details (≤ 2000 chars). Never file contents, credentials or
tokens. History rows are written in the same transaction as the change they describe where possible (imports, trash,
sources). Keyset pagination (`id < $before`), filters by category, result, time range and job.

### 11.6 Recovery
Interrupted/paused/failed jobs (resume, retry, cancel, dismiss — dismiss only hides from the attention list), file imports
that did not finish (import again, only if the original still exists; the original is only read), storage inconsistencies
(link to the Integrity Center), abandoned temporary data and backups. Temporary data = `vault/staging/*.partial` not owned by a
running journal row while no import runs, and "open with" copies older than an hour. Deletion is two-step: the page lists
every path, the user confirms the exact list, each source re-validates the path against its own gate before deleting, the
result is verified (file gone) and recorded. Originals, blobs and quarantine are never candidates.

### 11.7 Diagnostics
Snapshot: versions, OS/runtime, database state and schema, data/vault/log folders, database + WAL size, thumbnail cache,
vault free space, job counts, recent failures, sources. Export (`archivex-diagnostics` JSON, format version 1) is written where
the user chooses (temp file + rename) and never uploaded. **Redaction by default:** known roots become `<data>`, `<vault>`,
`<source-N>`, `%USERPROFILE%`; any other absolute or UNC path becomes `<path>`; the Windows user name becomes `<user>`;
secret-looking values (password, token, API key, authorization/bearer, cookie) are always masked, even in detailed exports.
File names, hashes, job payloads/subjects and activity messages are omitted unless the user opts in to the detailed export
(a warning is shown). Phase 9 (ADR-068): nothing the user named survives below a placeholder (below `<source-N>` everything
becomes `<path>`; below `%USERPROFILE%` only standard folder names; below `<data>`/`<vault>` only ArchiveX's own names);
64-hex values become `<hash>`; forward-slash and `file:` paths are removed. The export destination passes `PathPolicy`.

### 11.8 Resource limits
| Resource | Limit |
|---|---|
| Worker slots | Disk 1, CPU min(2, logical CPUs / 4); one dispatcher loop |
| Read buffer per verification/hash | 1 MiB (pooled) |
| Pages | blobs 100, hash candidates 200, activity ≤ 500, jobs ≤ 1000 |
| Checkpoint / progress | ≤ every 2 s / 250 ms |
| Retries | ≤ 20 attempts (default 2–3), backoff ≤ 5 min |
| Error text | job error 2000 chars, activity 1000 / 2000 chars |
| Completed jobs | pruned after 90 days (failed/cancelled are kept) |
| Shutdown | 5 s for jobs, then 5 s for the host |
| Backup copy (Phase 10) | 1024 pages per `sqlite3_backup_step` (≈ 4 MiB), busy retries ≤ 200 × 25 ms |
| Blob restore (Phase 10) | ≤ 2,000,000 files examined in the copy folder; each candidate hashed once |
| Marker / manifest files | ≤ 256 KiB / 64 KiB read; larger files are ignored |

### 11.9 Commit-point inventory (Phase 10)
SQLite and the file system cannot share a transaction, so every multi-step write is a sequence of durable states; each row says
what is on disk after the step and what the next start does when the process is killed there. "Tested" names the test that
kills (or fails) at that point: in-process (I) or real process kill (P).

| Operation | Step (durable after) | If killed / failing here | Tested |
|---|---|---|---|
| **Managed import** | 0. validation (nothing written) | nothing to do | `StorageFailureTests` (journal start fails: no row written) |
| | 1. journal row `Running` | row → Interrupted; nothing else exists | I `StorageFailureTests` |
| | 2. `staging\<guid>.partial` written + flushed | staging removed, row → Interrupted | P `ProcessKillTests` (import), I `TerminationRecoveryTests` |
| | 3. hash recorded (verified) | staging removed, row → Interrupted | I `StorageFailureTests` (verified mark fails) |
| | 4. rename staging → `blobs\ab\cd\<hash>` (or dedup / quarantine) | blob kept (re-used by the next import, reported unregistered meanwhile), row → Interrupted | P `ProcessKillTests` (finalize), I `StorageFailureTests` |
| | 5. one transaction: blob row, item, location, search document, journal `Completed`, activity | complete; a disk-full error rolls the whole transaction back | P commit loop; I `StorageFailureTests` (real `SQLITE_FULL`) |
| | 6. batch checkpoint | journal shows the file committed: resume skips it | I `TerminationRecoveryTests` |
| **Scan batch** | each batch of ≤ 500 changes is one transaction; reconciliation only after a complete walk | scan re-runs automatically and converges | Phase 8 `StressTests` (random cancellation) |
| **Scan checkpoint** (Phase 15) | pending batches committed → checkpoint (folders to list, rename candidates) saved with the job | resumed with the same scan number; work after the checkpoint is redone idempotently | P `ScanProcessKillTests`, I `MultiStorageTests` (pause/resume) |
| **Source check** (Phase 15) | one transaction: state, facts, identity, activity → location availability in batches of 5,000 | the next check repeats it (idempotent) | I `MultiStorageTests` |
| **Relocation** (Phase 15) | one transaction: new root + old root recorded → path rewrite in batches of 2,000 (paths, keys, search documents) → marker cleared | the next scan finishes the rewrite (rows still under the old root are found by key range) | I `MultiStorageTests` (restart mid-rewrite) |
| **Removal with items** (Phase 15) | Removed state → Trash in batches of 1,000 | the job resumes automatically | I `MultiStorageTests` |
| **Rule run batch** (Phase 14) | one transaction: metadata changes (or planned rows) + journal rows + conflicts + counts + run cursor | the run resumes after the last committed batch; a batch is never applied twice | P + I `AutomationRecoveryTests` (after a batch, before a commit, after the last batch; injected failure inside a batch) |
| **Undo batch** (Phase 14) | one transaction: restored values + journal row states + counts | the undo resumes with the rows still marked applied | P + I `AutomationRecoveryTests` |
| **Triggered run** (Phase 14) | run row keyed by the completed job (unique) → job queued | a run without a job is queued at start; a missed event is caught up (24 h) | I `AutomationRecoveryTests`, `AutomationTriggerTests` |
| **File operation row** (Phase 19) | Pending → staging copy flushed + re-read → `Prepared` (hash, staging id) → rename → (`Committed`) → (Recycle Bin, `SourceRemoved`) → one transaction: catalog change + `Done` | resume re-verifies and continues; roll-back removes only ArchiveX's own verified copy or renames back; never neither (FILE_OPERATIONS §9) | P `FileOperationProcessKillTests` (copying, prepared, committed, source-removed × resume/roll back), I `FileOperationRecoveryTests` |
| **Job state** | each transition is one conditional `UPDATE` | `Running` → Interrupted at start, re-queued per kind | Phase 6 job tests |
| **Migration** | backup (staged, manifest) → each migration + bookkeeping in one transaction | rolled back by SQLite; re-run at the next start | `MigrationRunnerTests`, `UpgradeSafetyTests` |
| **Catalog backup** | 1. `*.db.partial` pages copied → 2. journal mode → 3. flush → 4. validation | only a partial: never listed, removed by the next backup | P `ProcessKillTests` (backup), I cancel / disk full |
| | 5. rename to `*.db` → 6. manifest | between 5 and 6: a `.db` without manifest = "not verified yet", validated on demand | analysis |
| **Schedule restore** | safety backup (as above) → `restore-pending.json` (temp + rename) | no marker: nothing scheduled (the safety backup is just another backup) | analysis |
| **Apply restore** | journal `Preserving` → current files moved to `preserved\…` → journal `Copying` → `.restoring` copied, flushed, verified → renamed into place → journal `Committed` → outcome → journal removed | resolved from evidence (`docs/BACKUP_RECOVERY.md` §4.1); an I/O error before the rename rolls back and removes `.restoring`, after it the restore stands (audit AUD-001/002) | P + I at every step (`ProcessKillTests`, `BackupRestoreTests`, `RestoreFailureAfterRenameTests`) |
| **Blob restore** | staging copy → re-read hash → finalize (quarantine damaged) → verification status | stray staging removed at start; blob old or new, never partial; status corrected by the next verification | I `BlobRestoreTests`, `StorageFailureTests` |
| **Retention** | per backup: `.db` deleted by handle, then its manifest | an orphan manifest is ignored (it no longer names an existing file) | analysis |
| **Damage acceptance** | copy of `.db/-wal/-shm` to `preserved\damaged-<UTC>` → record accepted | record not accepted: the library stays closed; the copy is kept | analysis |
| **Thumbnail entry** | temp file → rename | stray temp files removed at start; damaged entries are misses | Phase 5 `ThumbnailCacheTests` |
| **Marker / settings files** | temp file (flushed) → rename | old version kept | analysis |

## 12. Distribution and release (Phase 7)

### 12.1 Separation of concerns

| Concern | Where | Lifecycle |
|---|---|---|
| Source code | Git repository | Versioned; no binaries, packages, certificates or user data (`.gitignore` + `ReleaseConfigurationTests`) |
| Build output | `bin/`, `obj/` (incl. `obj/package/Package.generated.appxmanifest`) | Disposable |
| Release artifacts | `artifacts/<version>/` (`.msix`, `SHA256SUMS.txt`, `release-manifest.json`, `RELEASE_NOTES.md`) | Produced by `scripts/release/Build-ArchiveXRelease.ps1`; ignored by git; published only with approval |
| Installed program | `C:\Program Files\WindowsApps\ArchiveX_<ver>_x64__b9jdka5tj480g\` | Owned by Windows; replaced on upgrade, removed on uninstall |
| Package state | `%LOCALAPPDATA%\Packages\ArchiveX_b9jdka5tj480g\` | Windows-owned (package settings, e.g. language override); removed on uninstall; holds no library data |
| Settings, database, backups, logs, caches, data record | Data root (section 4) | User-owned; never removed by install/upgrade/uninstall |
| Managed vault | Data root or user-chosen folder | User-owned; never removed by ArchiveX or Windows |
| Signing material | Developer's certificate store (non-exportable key); future: protected CI environment | Never in the repository or packages |

### 12.2 Packaging
Single-project MSIX produced only with `-p:ArchiveXPackage=true` (ADR-054); development builds stay unpackaged (ADR-002).
Self-contained Windows App SDK; x64; minimum Windows 10 2004. Capabilities: `runFullTrust` and `unvirtualizedResources` with
file-system write virtualization disabled (ADR-055). Details: `docs/PACKAGING.md`.

### 12.3 Versioning and compatibility
`Directory.Build.props` is the only version source (ADR-058); `AppVersion` (Application) parses and orders versions (SemVer
precedence) and maps them to four-part MSIX versions. At startup, before the database or a scheduled restore is touched,
`DataCompatibilityService` evaluates `archivex-data.json` with `DataCompatibilityPolicy` (ADR-056):

```
App.OnLaunched → host start → DataCompatibilityService.Check(version, supported schema)
      ├─ BlockedNewerData → LibraryDatabase.RefuseToOpen(explanation)  (no restore, no migration, no writes)
      └─ otherwise        → interrupted/scheduled restore (journal, ADR-075; may keep the library closed)
                             → LibraryDatabase.InitializeAsync: probe (deep after an unexpected end / recorded damage, ADR-076)
                               → backup → migrations → session.json
                             → RecordOpened(version, schema)  → archivex-data.json
```
Closing the window stops the jobs, then removes `session.json` (clean end).
`MigrationRunner` remains the final guard (never modifies a newer or altered schema).

### 12.4 Release pipeline and CI
`Build-ArchiveXRelease.ps1`: version validation → clean Release build (`-warnaserror`) → full tests → MSIX → verification
(`Test-ArchiveXPackage.ps1`: unpack, manifest policy, required files, forbidden content, signature when signed) → optional
signing (`Sign-ArchiveXPackage.ps1`, certificate store by thumbprint) → checksums + release manifest → artifact verification
(`Test-ArchiveXReleaseArtifacts.ps1`). `.github/workflows/build.yml` runs the same script on `windows-2025` with a read-only
token and re-verifies the uploaded artifacts in a second job (ADR-060). It runs on pull requests (not for documentation-only
changes) and on demand, not on every push to `main` (ADR-142). No updater exists (ADR-059).

### 12.5 About section
Settings → About shows version, file version/configuration/commit, .NET and Windows App SDK runtime, OS, package identity and
signature kind (or "development build"), database schema version, the data-compatibility outcome, an honest "updates are not
checked" line, license notes and a link to the installation guide (`AppInfo`, `SettingsViewModel`).

## 13. Media intelligence (Phase 13, non-AI)
Details, formats and measurements: `docs/MEDIA_INTELLIGENCE.md`; decisions ADR-091…098.

```
MediaAnalysisCoordinator (scan/import completed) ─┐   App start-up ─┐   Settings (analyse now / clear)
                                                   ▼                 ▼
                         MediaAnalysisService ──► JobScheduler ──► MediaAnalysisJobHandler (JobKind 10, Preview)
                                                                     │ IPreviewSourceResolver (managed first, never opens links,
                                                                     │   offline or cloud-only copies) · IFileTypeDetector
                                                                     │ IMediaAnalyzer = IsolatedMediaAnalyzer → worker (ADR-099)
                                                                     │   ├ Metadata/* bounded readers (EXIF, XMP, IPTC, ID3, FLAC, Ogg, MP4, RIFF)
                                                                     │   ├ WIC: size, frames, 32×32 luma → PerceptualHash (Application)
                                                                     │   └ Media Foundation: stream facts
                                                                     ▼
                                       IMediaCatalog = SqliteMediaCatalog (MediaInfo, schema 7) ──► MediaGrouping (Application)
Search: SearchExpressionSql.WriteMedia · Discovery: SqliteSimilarItemsService (VisuallySimilar, SameBurst)
UI: MediaAnalysisSettingsViewModel · ItemDetailsPreview + MediaText · thumbnails: EmbeddedCover (MediaPreviewProvider)
```

- Layering is unchanged: Domain (enums, search fields), Application (contracts, fingerprints, grouping, service), Infrastructure
  (catalog, SQL), Preview (readers, analyzer, job), Presentation (view models). No new project and no new package.
- The analyzer is a port; since Phase 13.1 `IsolatedMediaAnalyzer` runs `MediaAnalyzer` inside the decoder worker (§14) without
  changes to the job, catalog or UI.
- Writes: only `MediaInfo` rows and two library settings, in short transactions (one page of ≤ 48 results, groups in batches of
  2,000). Files are never written.

## 14. Decoder worker (Phase 13.1)

```
ArchiveX (UI process)                                       ArchiveX.MediaWorker.exe (Low IL, job, no children)
 PreviewService / ThumbnailService / MediaAnalysisJob
   └ IsolatedImageProvider · IsolatedMediaProvider ·
     IsolatedPdfProvider · IsolatedMediaAnalyzer
        └ MediaWorkerPool ── SafeFileSystem.OpenFileForReading (no links, no offline/recall)
             │  DuplicateHandle (read-only) ───────────────────────► MediaWorkerServer
             │  anonymous pipes: framed protocol v1  ◄────────────►   ImagePreviewProvider / MediaPreviewProvider /
             │  (closed ops, limits, request ids)                      PdfPreviewProvider / MediaAnalyzer / GifAnimation
             └ WorkerResults.Clean + pixel checks + EnsureUnchanged   (WIC, Media Foundation, shell, Windows.Data.Pdf)
```

- The providers in `ArchiveX.Preview` are unchanged and run in the worker; the `Isolated*` classes are thin parent-side adapters
  that send requests and check answers. `MediaDecoding.InProcess` keeps the direct path for tests and benchmarks only.
- `ArchiveX.MediaWorker` references only `ArchiveX.Preview` (and through it Domain/Application); it has no database, storage,
  indexing, settings or UI (architecture test).
- Lifetime: workers start on demand, exit after 60 s idle, die with ArchiveX (job). Failure handling, limits and packaging:
  docs/MEDIA_WORKER.md.

## 15. Automation engine (Phase 14, details: `docs/AUTOMATION_ENGINE.md`, ADR-112 … ADR-118)

```
Automation page (AutomationViewModel) ── AutomationService (Application): rules, dry run, run, cancel, undo, triggers, reconciliation
        │                                   │ jobs
        │                                   ▼
        │                       AutomationRunJobHandler / AutomationRevertJobHandler (Application, lock "automation")
        │                                   │  ReadBatch → AutomationPlanner.Plan (Domain, pure) → CommitBatch
        ▼                                   ▼
AutomationMonitor (Application)     IAutomationStore = SqliteAutomationStore (Infrastructure): rules (AutomationJson v1 + Phase 12 filter
  schedules: ScheduleCalculator       format), runs, journal, conflicts, schedules; the six allowlisted metadata writes and their undo;
  watcher: IDirectoryWatcherFactory   conditions compiled by SearchExpressionSql
    = FileSystemDirectoryWatcherFactory (Infrastructure)
AutomationCoordinator: JobChanged (scan/import completed → triggered run; automation job cancelled/failed → close its run)
```

- **Model** (ADR-112): `AutomationRule` (Domain) = Phase 12 `SearchExpression` + up to 8 `AutomationAction`s of six pinned kinds (tag,
  manual collection, favorite); disabled when created; invalid stored definitions are listed, never run.
- **Evaluation** (ADR-113): items in id order, batches of 500 read in one transaction; rules by order then id; each condition sees the
  pre-run state; first claim per slot wins, the opposite value is a recorded conflict.
- **Dry run = real run** (ADR-114): one job, one planner; the commit writes planned rows or applies each change conditionally (stale if
  the value moved); real runs from a dry run require the same rule versions and are compared with it.
- **Journal and undo** (ADR-115): change + journal row + counts + cursor in one transaction; undo newest first, conditional on the value
  still being the run's, `KeptChanged` / `KeptGone` otherwise; no foreign keys from the journal, no automatic pruning.
- **Triggers, schedules, watcher** (ADR-116, ADR-118): durable per-event run keys (`scan:`/`import:` + job id), 24 h catch-up, no runs
  from runs; schedules from persisted last run + current zone, missed once; watcher = counted hints on verified Available fixed folders,
  overflow/error/restart → scan; both only enqueue Normal-priority `FolderScan` jobs (never for offline sources, never resuming a paused
  scan), so Phase 15's identity and offline rules decide everything.
- **Recovery** (ADR-117): automatic resume; a commit whose expected cursor no longer matches is ignored; start-up reconciliation closes,
  re-queues or cancels open runs.
- **Boundaries:** no automation code uses file, directory, process, shell or network APIs other than the watcher factory
  (`AutomationSecurityTests` scans the sources); nothing runs while ArchiveX is closed; no Windows service or scheduled task exists.

## 16. Device sync and portability (Phase 16, details: `docs/DEVICE_SYNC.md`, `docs/PORTABLE_FORMAT.md`, ADR-119 … ADR-127)

- **Layers:** `ArchiveX.Application.Sync` holds the format (`PortablePackageWriter`/`Reader`/`Validator`), the sync model (`ThreeWay`,
  `ImportPlanner`), `MetadataExportService`, `MetadataImportService` and the contracts (`ISyncCatalog`, `IDeviceIdentityStore`,
  `ILanSyncService`, `ITransferPlanner`). `ArchiveX.Infrastructure` implements them: `SqliteSyncCatalog` and `SqliteTransferStore`
  (schema 10), `DeviceIdentityStore` and `Dpapi` (device folder), `Sync.Lan` (`LanSyncService`, `LanFrames`, `LanKeyStore`,
  `PairingStore`, `TransferPlanner`). `DeviceSyncViewModel` (Presentation) and `DeviceSyncPage` (App) are the only UI.
- **Schema 10** (`0010_device_sync.sql`, additive): sync bases (`SyncItemState`, `SyncObjectState`), tombstones written by triggers on
  every deletion of items, tags and collections (and cleared when a record with the same id comes back), `SyncPeers`, `SyncIdMap`,
  `SyncSourceMap`, `SyncForeignLocations`, `SyncImports` + `SyncImportConflicts`, `SyncTransfers` + `SyncTransferFiles`.
- **Export:** two bounded passes over the primary-key index (references, then records), temporary file, read-back validation, rename.
- **Import:** private copy → validation → analysis (`ImportPlanner`, no writes) → review and decisions → apply in batches of 500, each a
  transaction with its cursor; the same planner re-derives every decision during apply.
- **Metadata-only items:** imported records without a local copy have no `FileLocations` (presence None, availability Unknown); their
  foreign locations are separate. Content indexing keeps their imported text; media analysis skips them (no readable copy); the
  database check lists them as metadata-only.
- **LAN:** off by default; listener only during a receiving session; TLS with pinned keys; two offer types; see §8.
- **Transfers:** plan (hash) → approvals → staging inside the destination → SHA-256 → rename without replacing → register as a
  referenced copy; per-file journal; start-up recovery in `App.StartJobsAsync` together with the import recovery.
- **Boundaries:** no sync code scans or registers folders, follows links, deletes files permanently or runs content; the receiving side
  never reads files for a peer.

## 17. Plugins (Phase 17, details: `docs/PLUGIN_SDK.md`, `docs/PLUGIN_SECURITY.md`, ADR-128 … ADR-135)

```
Plugins page (PluginsViewModel) ── PluginService (Application): previews, install/update, enable (trial start), disable, revoke, remove,
        │                            recovery, failure history + quarantine, OpenSessionAsync ── PluginGate (every session and call)
        │                                │                      │
        │                                │                      └ IPluginHostLauncher = PluginHostLauncher (Infrastructure)
        │                                │                          AppContainer (no capabilities) + job + no children, pipes, protocol v1
        │                                │                             └──► ArchiveX.PluginHost.exe ── plugin assembly (own load context)
        │                                ├ IPluginRegistryStore = JsonPluginRegistryStore (plugins\registry.json)
        │                                ├ IPluginSandbox = AppContainerPluginSandbox (profiles, folder grants)
        │                                └ IPluginCatalog = SqlitePluginCatalog (item pages, label runs; schema 11)
        ├ PluginClassificationJobHandler (job PluginClassification, lock plugin:<id>) ── PluginSessionHandle.ClassifyAsync ── PluginOutputValidator
        └ PluginExportService (user-picked file, temp file + replace) ── PluginSessionHandle.Export*Async ── PluginOutputValidator
```

- **SDK:** `ArchiveX.Plugin.Abstractions` (contract 1.0): `IArchiveXPlugin`, `IPluginContext`, `IMetadataClassifier`, `IMetadataExporter`,
  `CatalogItem`, `ItemLabels`, `ExportInfo`, permission and extension-type names, limits. No dependencies.
- **Packages:** `.axplugin` ZIP with `archivex-plugin.json` (manifest v1, strict parser). Inspection copies the picked file into
  `plugins\staging`, checks entries while decompressing and hashes every file; nothing is loaded.
- **Lifecycle:** install (disabled, no grants) → enable with explicit grants after a trial start → run/export on a user-chosen scope →
  disable/revoke (host ended) → update (newer version, no permission growth) → remove (code; data on request). Start-up recovery runs in
  `App.StartJobsAsync` **before** the job engine starts (a resumed classifier run starts over). No plugin code runs at start-up.
- **Isolation:** one host process per session, per-plugin AppContainer SID, read/execute on its package folder, modify on its data folder,
  no network, Low integrity, job object (512 MiB, kill on close), child processes blocked; deadlines 15/10/30 s; failures recorded
  (redacted) and three within 10 minutes quarantine the plugin. Not the media worker (different purpose and restrictions).
- **Extension points:** metadata classifier (labels in `PluginLabelRuns`/`PluginLabels`, replaced only by a complete run) and metadata
  exporter (text written by ArchiveX to the user's file). No plugin writes core catalog data or files.
- **Boundaries:** the catalog works without plugins; plugin state is outside the catalog and its backups; the MSIX ships the host and the
  SDK but no plugin (package verification forbids `ArchiveX.Sample.*`, the fault plugin and `*.axplugin`).

## 18. Accessibility and localization (Phase 18, details: `docs/ACCESSIBILITY.md`, `docs/LOCALIZATION.md`, ADR-136 … ADR-141)

```
View models (Presentation) ── IAnnouncer ──► UiaAnnouncer (App): AnnouncementThrottle → UIA NotificationEvent on the window content
        │                                         └ watches InfoBar.Message on every loaded page
        ├ row records expose AccessibleName (ItemRow, SyncConflictRow, TagChip/CollectionChip.RemoveLabel, PluginRow …)
        └ AdaptiveLayout (pure): sidebar width and library layout from page width + Windows text size
MainWindow: focus after in-page navigation (first control of the new page) · Alt+Left in PreviewKeyDown · OpenPaneLength from text size
WindowContext: every picker gives focus back to the control that opened it (deferred while that control is disabled)
Motion: page / drill-in transitions only when Windows animation effects are on
Theme.xaml (since the V1 UI Redesign: Components.xaml): implicit ItemsControl style (no tab stop); ThemeService: caption buttons in system colours under high contrast
```

- No WinUI type in Presentation (ArchitectureTests unchanged): announcements, names and layout arithmetic are plain .NET and tested there;
  the App only maps them onto WinUI.
- Localization: one MRT `.resw` per language (en-US default), `x:Uid` in XAML, `ILocalizer` in code; language applied before XAML loads,
  changes need a restart; a pseudo-localized build (`-p:ArchiveXPseudoLocalization=true`) replaces the Turkish resources in development
  only (ADR-140).
- Tooling outside the product: `tools/ArchiveX.AccessibilityScan` (Axe.Windows rules; `pseudo` command), not in `ArchiveX.sln`, never
  packaged; `scripts/accessibility/Invoke-ArchiveXAccessibilityScan.ps1`.
- No schema change, no catalog query change, no change to confirmations, permission prompts or file-safety rules.

## 19. File operations (Phase 19, details: `docs/FILE_OPERATIONS.md`, ADR-143 … ADR-148)

```
Library / Duplicates page ──▶ FileOperationLauncher (Presentation) ──▶ IFileOperationService
                                                                         │ PlanAsync: FileOperationPlanner (Application) — catalog + disk probes,
                                                                         │            one row per file with action or issue; nothing changes
                                                                         ▼
                                               IFileOperationStore = SqliteFileOperationStore (Infrastructure): Planned rows (schema 12)
preview dialog (FileOperationDialogs) ◀── stored rows                    │ ApproveAsync: Approved + FileOperation job
                                                                         ▼
JobScheduler ──▶ FileOperationJobHandler ──▶ FileOperationExecutor (Storage) ──▶ IFileOperationFileSystem = WindowsFileOperationFileSystem
                 locks: file-operations,     rows in order, group commits,       handle-based probe/open/rename/delete-own, staging,
                 source:{id} of each folder   re-checks, steps, roll-back          Recycle Bin (SHFileOperation, STA thread)
Operations page ◀── FileOperationsViewModel (list, counts, per-file results, Resume / Roll back / Pause / Cancel)
```

- **Operations** (ADR-144): Copy (referenced or vault files; a copy inside a registered folder is a further location of the same item),
  Move (referenced files into a registered folder; location keeps its id), Recycle Bin clean-up of marked duplicate copies (both re-hashed,
  last copy never), Compare (read-only, SHA-256 of both files). No rename, no undo of finished operations, no Replace, no permanent delete.
- **Commit** (ADR-145): staging `.axop-<op>-<row>.tmp` in the destination folder, SHA-256 while streaming + flush + independent re-read,
  rename without replace; same volume = one identity-checked rename; cross volume = copy, verify, commit, re-check, Recycle Bin (local fixed
  drives only; otherwise the original is kept). Write time and Mark-of-the-Web zone travel with the content.
- **Recovery** (ADR-146): per-row durable steps; resume re-verifies; roll-back removes only ArchiveX's own verified copies and renames back;
  rows whose original is in the Recycle Bin finish forward; disagreements are Blocked for review.
- **Boundaries** (ADR-147, ADR-148): destination links refused, source links skipped, placeholders not recalled; plugins, automation and
  sync cannot reach these types (architecture test); the planner and service are registered with the Storage layer only.
- **Background hashing** (carried over from Phase 6): `IBackgroundHashingSettings` (library setting `integrity.background_hashing`, off by
  default); `MaintenancePlanner` queues the read-only duplicate analysis at maintenance priority at most daily when it is on.

## 20. Power tools (Phase 20, details: `docs/FILE_OPERATIONS.md` §16–§19, ADR-151 … ADR-154)

Phase 20 adds no second file-operation system. Bulk rename and undo are two new `FileOperationKind` values whose rows are the Phase 19
`Rename` action, so planning → stored rows → preview → approval → `FileOperation` job → journal → recovery → catalog reconciliation is
the code of §19, unchanged in its guarantees.

| Layer | Phase 20 parts |
|---|---|
| Domain | `FileOperationKind.Rename` (4), `Undo` (5); new `OperationIssue` values; `Reversibility` and `OperationCommands` (the command model: which kinds and rows are reversible) |
| Application | `RenameTemplate` (closed token set, validation, application), `FileOperationPlanner.Rename.cs` (related files, ordering, collisions, chains, cycles), `FileOperationPlanner.Undo.cs` (identity-checked reversal rows); `Workflows/WorkflowConfiguration.cs` (presets, strict reader, built-in templates, `WorkflowPresetService`) |
| Infrastructure | schema 13 (`0013_power_tools.sql`: journal tables rebuilt for the new kinds, `reverses_operation_id` with a unique live index, per-row `destination_source_id`); `SqliteFileOperationStore` (reversal counts, related-file and media lookups, display name following the file name); `JsonWorkflowPresetStore` (`workflows.json`) |
| Storage | `FileOperationExecutor`: per-row destination folder, case-only renames, chains inside a group commit |
| Presentation | `FileOperationPreview` (reversibility, acknowledgement), `FileOperationLauncher` (rename, undo), `FileOperationsViewModel` (undo/redo, undo state), `RenameDialogViewModel`, `PowerToolsSettingsViewModel` — no WinUI types |
| App | rename dialog and acknowledgement in `FileOperationDialogs.cs`; Library, Operations and Settings pages wire commands only |

Progressive disclosure: `AppSettings.AdvancedFeaturesEnabled` (off by default) decides whether any of the above is visible. Boundaries
unchanged: plugins, automation and sync reference none of the Phase 20 types (`FileOperationBoundaryTests`). Portability: the new Domain
and Application code uses no Windows API (only `System.Globalization` and `System.Text.Json`); the Windows-specific parts stay in
Storage (handle-based rename) and App (WinUI dialogs). A future macOS port would need its own `IFileOperationFileSystem` (rename by
file descriptor, `renameatx_np` with `RENAME_EXCL`) and would inherit the planner, journal and command model.

## Check #2 remediation (2026-11-28)
Library schema **14** (`0014_sync_export_ledger.sql`, additive: `SyncExportLedger`, `SyncExportStaging`; ADR-159 update). New UI
destination ArchiveX Trash (ADR-156). Package builds are self-contained (ADR-157). Isolated processes fail closed (ADR-160). Version
0.2.0-preview (development bump, CHECK2-018). See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).
