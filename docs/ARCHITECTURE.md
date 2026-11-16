# ArchiveX Architecture

Status: living document. Last updated: 2026-11-16 (Phase 3).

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
| Managed vault | `<root>\vault` by default (`blobs/`, `staging/`, `quarantine/`); user-configurable while empty |

`ARCHIVEX_DATA_DIR` exists so that tests, smoke checks and experiments never touch the real user profile.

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

1. Validate the source (absolute path, exists, not inside the vault); check free space (file + 64 MiB margin).
   Nothing is written if these fail — not even a journal entry.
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
  ArchiveX's data folder or the vault. Unregistering is refused while catalogued files belong to the source.
- A scan is read-only: directory metadata only, files are never opened (cloud placeholders are not hydrated).
- Bounded memory: known files are loaded **per directory** (`FileLocations.dir_key`), changes are committed in
  batches of 500, and files not seen in this scan are found through `seen_scan` vs. the source's `scan_number`
  (migration 0002) — the catalog is never loaded whole.
- Links: symbolic links and junctions are never followed (no loops); cloud placeholders (also reparse points) are indexed.
- Errors are isolated: an unreadable entry is recorded (first 100 kept, all counted); files under an unreadable
  folder become **Inaccessible**, never Missing.
- Reconciliation happens only after a complete, uncancelled walk: unseen files become **Missing**; renamed/moved
  files keep their item, tags and collections when the match is unambiguous in both directions; otherwise the new
  path is a new item and the old one is Missing.
- Root unreachable: volume absent → every location **Offline**; volume present but folder gone → **Missing**.
  Nothing is ever marked Deleted or removed by a scan.
- Default exclusions (`$RECYCLE.BIN`, `System Volume Information`, `Thumbs.db`, `desktop.ini`, `.DS_Store`, `~$*`,
  `*.tmp`) plus per-source name patterns. Long paths and Unicode are supported (`longPathAware` manifest).
- `FileSystemWatcher` is **not implemented yet**: reconciliation is triggered by registration and the Rescan button.
  It will be added as a hint source only; scans remain the source of truth.

### 5.4 Deletion

- No automatic deletion of originals. Removing an item from a collection never deletes files.
- Managed blobs are deleted only when no item/version references them, via a trash with retention,
  and never when it would destroy the final surviving copy without explicit confirmation.

## 6. Database (implemented in Phase 2)

**Engine:** SQLite 3.53 via `Microsoft.Data.Sqlite` (bundled `e_sqlite3`, FTS5 included).
File: `<root>\library\archivex.db`. Every connection sets `foreign_keys=ON`, `busy_timeout=5000`,
`synchronous=FULL` (durability over speed). WAL journal mode is persistent and enabled by the migration runner.

**Schema (migrations 0001–0003, `STRICT` tables):**

| Table | Purpose |
|---|---|
| `LibraryItems` | Logical items (UUIDv7 id, name, sort key, extension, description, favorite, size, hash, denormalized `storage_presence` + `availability`, `trashed_utc`) |
| `FileLocations` | Physical copies. `kind=1` managed → `blob_hash`; `kind=2` referenced → `path` + case-insensitive `path_key` (unique). A CHECK constraint enforces the shape. `dir_key`/`seen_scan` (migration 0002) drive scans. `volume_serial`/`file_id` are reserved and not filled yet. |
| `ManagedBlobs` | Content-addressed blobs (`hash` PK, size, relative path). `ON DELETE RESTRICT` from locations and versions prevents removing a referenced blob. |
| `Sources` | Registered referenced folders (Phase 3 fills it). |
| `Collections`, `CollectionItems` | Nested virtual groups; memberships cascade, items never do. Smart collections (`is_smart`, `smart_query_json`) have a stored filter and no members (triggers from migration 0003). |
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
and wraps writes in `BEGIN IMMEDIATE` transactions.

Enum numeric values that are persisted are pinned by `EnumContractTests`.

## 7. UI

- WinUI 3 (Windows App SDK 2.6), unpackaged during development, self-contained WinAppSDK runtime.
- Custom title bar, Mica backdrop, `NavigationView` with the 11 required sections plus Favorites.
- Teal accent via `SystemAccentColor*` overrides in `Styles/Theme.xaml`; light/dark/system theme persisted.
- All strings in `Strings/<lang>/Resources.resw` (en-US, tr-TR); XAML uses `x:Uid`, code uses `ILocalizer`.
  Tests verify key parity, non-empty values, placeholder parity and that every `x:Uid` has resources.
- Unimplemented sections show an honest placeholder naming the planned phase. No fake data anywhere.
- All Files / Managed Archive use a virtualized `ListView` with keyset pages loaded on demand (`IncrementalCollection`);
  the details pane lists every physical copy ("where the bytes are stored").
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
