# Architecture Decision Log

Short ADR-style entries. Newest last. Status values: Accepted, Superseded, Revisit.

---

### ADR-001 — Build WinUI 3 with the .NET CLI only (no Visual Studio required)
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** The development machine has the .NET 10 SDK but no Visual Studio and no installed Windows SDK.
**Decision:** Use `Microsoft.Windows.SDK.BuildTools` and `Microsoft.WindowsAppSDK` NuGet packages; build with `dotnet build`.
**Consequences:** Builds are reproducible from the command line. No XAML designer/Hot Reload unless VS is installed later.

### ADR-002 — Unpackaged, self-contained Windows App SDK during development
**Date:** 2026-11-16 · **Status:** Accepted for development builds; release packaging in ADR-054 (Phase 7)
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

### ADR-022 — Database-driven scan reconciliation (migration 0002)
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Known files are loaded per directory via `FileLocations.dir_key`; each scan increments
`Sources.scan_number` and stamps `seen_scan` on every file it sees. Unseen files are paged out of SQLite at the end.
**Consequences:** Memory stays bounded by one directory plus one batch, independent of library size
(designed for 1M items). One query per directory; measured ~0.74 s for 3,000 files in 60 folders on the dev machine.

### ADR-023 — Missing only after a complete walk; unreachable roots never imply deletion
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Cancelled scans mark nothing missing. Files under unreadable folders become Inaccessible.
Volume absent → Offline; folder absent on a present volume → Missing. Scans never set Deleted or remove rows.

### ADR-024 — Conservative rename/move detection
**Date:** 2026-11-16 · **Status:** Accepted (revisit with file IDs)
**Decision:** A new file inherits a missing item only when size and modification time match, it keeps its name or
its folder, and the pairing is unique in both directions. Ambiguity creates a new item instead of guessing.
`file_id`/`volume_serial` columns are reserved for a future file-ID based matcher.

### ADR-025 — Import commit is one transaction; finalize ignores cancellation
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Blob registration, catalog rows and journal completion commit together (`IImportJournal.CommitAsync`).
Once the verified blob is moved into place, cancellation is ignored so a blob is never half-committed.
A crash between finalize and commit leaves a verified, unreferenced blob that recovery keeps and the next import reuses.

### ADR-026 — Blobs are read-only; mismatching blobs are quarantined
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Finalized blobs get the ReadOnly attribute. Deduplication re-verifies the existing blob by hash;
a mismatching file is moved to `quarantine/` (kept, never deleted) and replaced by the verified copy.

### ADR-027 — Import source opened with FileShare.Read; copy then verify by independent re-read
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** No other process can write the source during the copy; size and modification time are checked again
afterwards. Verification re-reads the staging file from disk instead of trusting the in-memory hash of written bytes
(a corrupted write is caught — covered by a fault-injection test).

### ADR-028 — Vault relocation only while empty
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** The vault root is a library setting. Changing it is refused once any blob is registered; moving
stored data will be an explicit, verified operation in a later phase.

### ADR-029 — Sources must not overlap each other or ArchiveX's own data
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Registration rejects nested/duplicate folders and folders containing or inside the app data root or
vault (prevents indexing our own blobs). Unregistering is refused while catalogued files belong to the source.

### ADR-030 — Windows App SDK pickers instead of Windows.Storage.Pickers
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** During end-to-end verification `Windows.Storage.Pickers.FolderPicker.PickSingleFolderAsync` threw
COMException 0x80004005 in this unpackaged app (process not elevated); the exception escaped an `async void` click
handler and crashed the app.
**Decision:** Use `Microsoft.Windows.Storage.Pickers` (window-id based, returns paths). Picker failures are caught
and shown in the page.

### ADR-031 — FileSystemWatcher deferred
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Phase 3 of the master prompt does not require live watching; reconciliation runs on registration and
on Rescan. A watcher will be added as a hint source only (scans remain the source of truth).
### ADR-032 — One query model for search, filters and sorting
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Phase 4 needs text search combined with type, size, date, folder, storage, tag and collection filters,
sorting and paging, and smart collections that store "a search".
**Decision:** Extend `ItemQuery` (text, filters, sort incl. relevance) and serve it from one parameterized SQL
statement (`ItemQuerySql`). The FTS5 match is a `LEFT JOIN` subquery OR'ed with a name-substring test, so a name the
tokenizer splits differently is still found. Keyset paging for every sort, relevance included (cursor carries the
bm25 rank). `ICatalogSearch.SearchAsync` stays for ranked top-N lookups.
**Consequences:** one place to validate and test filters; smart collections reuse the same model. The substring
test scans names (no index); measured acceptable for the expected catalog sizes and bounded by a test on 2,000 items.

### ADR-033 — Smart collections reuse the Collections table
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Migration 0001 already reserved `Collections.is_smart` and `smart_query_json`. A separate
saved-searches table would duplicate naming, nesting and deletion rules.
**Decision:** A smart collection is a collection row with a stored filter (versioned JSON, only the filter part of
`ItemQuery`; relative dates stay relative). It never has manual members, and its filter may only narrow to a manual
collection. Migration 0003 (additive: one index, four triggers) enforces both rules in the schema.
**Consequences:** saved searches and smart collections are the same feature, shown in the collection tree.
A filter that names a deleted tag, folder or collection matches nothing and is shown as "(deleted)" in the UI.

### ADR-034 — File kind from the extension only
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** The type filter maps lowercase extensions to six kinds (`FileKinds`, Domain; values pinned because
smart collections store them). ArchiveX never opens a file to classify it (read-only and fast for referenced files).
Content sniffing can be added in Phase 5 (preview) without changing stored filters.

### ADR-035 — Duplicates section moved to Phase 6
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** The Duplicates placeholder pointed at Phase 4, but referenced files are not hashed yet, so a duplicate
view would only see managed items, which are already deduplicated by content.
**Decision:** The placeholder now names Phase 6, when the job engine hashes referenced files.
**Update (Phase 6):** Implemented; see ADR-049.

### ADR-036 — Previews use the decoders that ship with Windows
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Phase 5 needs image, PDF and media decoding. Third-party options (PDFium/Pdfium bindings, ImageSharp,
FFmpeg) add size, native binaries to patch and license review; ImageSharp's license is not permissive for all uses.
**Decision:** `ArchiveX.Preview` targets `net10.0-windows10.0.19041.0` and uses WIC (`Windows.Graphics.Imaging`),
`Windows.Data.Pdf`, Media Foundation (`Windows.Media.Core.MediaSource`) and the shell property system
(`Windows.Storage`). No new NuGet package. Application ports remain platform-neutral.
**Consequences:** codecs are maintained and patched by Windows Update; WebP/HEIF/AV1/HEVC depend on the optional
Store codecs (reported as "not supported" when missing). The Integration test project moved to the Windows TFM
because it references Preview.

### ADR-037 — No separate decoder process in Phase 5
**Date:** 2026-11-16 · **Status:** Accepted (re-decided in ADR-073)
**Context:** Isolating decoders in a restricted worker process (job object, memory limit, AppContainer) is the
strongest defence against malicious files, but needs an IPC protocol, process lifetime management and packaging work.
**Decision:** Decoders run in-process. Mitigations: content-signature detection, refusal of oversized files and of
declared pixel counts above the limit before decoding, downsampled decoding, per-operation timeouts, cancellation,
read-only shared opens, changed-during-read detection. Documentation does not call previews sandboxed.
**Consequences:** a crash inside a Windows codec can still terminate ArchiveX (the catalog is unaffected: previews
never write to it except the small facts record). A worker-process sandbox is a candidate for Phase 6/7.

### ADR-038 — File type from content; extension only for mismatch warnings and dialects
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Previews select providers by `FileTypeDetector` (signatures, BOMs, text sniffing on 8 KiB). The
filter kind of ADR-034 stays extension-based (fast, no I/O). A name that contradicts the content is shown as a note.

### ADR-039 — Thumbnail cache on disk only, keyed by content identity
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Thumbnails are disposable derived data; SQLite rows per thumbnail would add write load and a second
source of truth that can disagree with the files on disk.
**Decision:** Self-validating entry files under `<root>\cache\thumbnails`, keyed by SHA-256 of generator version,
size variant and content identity (blob hash, or path + size + mtime). LRU eviction by file time; negative entries for
permanent failures; deletions gated by path containment and name pattern.
**Consequences:** a changed file automatically gets a new key; an unreachable file can still show its last thumbnail,
explicitly marked unverified. The cache can be deleted at any time.

### ADR-040 — Online-only cloud files are never read implicitly
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Thumbnails and the details pane skip files with `RECALL_ON_DATA_ACCESS`/`RECALL_ON_OPEN`/`OFFLINE`;
the full preview asks before reading (which downloads through the cloud provider), consistent with the scanner
(ARCHITECTURE §5.3), which never hydrates placeholders.

### ADR-041 — Media facts recorded in the existing Metadata table (no migration)
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `SqliteItemMetadataStore` replaces an item's `media.*` keys in one transaction, including the content
identity and time they were read. No schema change was needed; `content.text` (search) is untouched, so the FTS index
needs no update. Full-text extraction of document contents is left to the Phase 6 job engine.

### ADR-042 — "Open with" never exposes vault blobs and never runs programs
**Date:** 2026-11-16 · **Status:** Accepted (extended by ADR-069)
**Decision:** Referenced items open in place; managed items open as a read-only copy named like the item under
`<root>\cache\open\<guid>\` (removed after a day). Executable and script types — by extension or by detected content —
are refused; only "Show in folder" is offered for referenced files.

### ADR-043 — Preview UI is an in-page overlay, not a window or dialog
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `PreviewOverlay` covers the library page and shares its list: navigation moves the list selection, Esc
returns focus to the same row, tags/collections/favorites and filters are untouched. One session at a time; opening
another item, closing or leaving the page disposes it.

### ADR-044 — In-process persistent job engine with SQLite as the source of truth
**Date:** 2026-11-16 · **Status:** Accepted
**Context:** Scans and imports ran inside view models: lost on navigation or crash, no queue, no limits. ArchiveX is a
local-first desktop app; a message broker or a separate service would add moving parts without adding safety.
**Decision:** `JobScheduler` (Application) dispatches persisted jobs (`BackgroundJobs`) to `IJobHandler`s contributed by every
layer. One dispatcher loop and bounded slots (Disk 1, CPU ≤ 2) — no thread per job. Every state change is a conditional
UPDATE in a short IMMEDIATE transaction; no transaction is held during file I/O. The persisted state, not memory, decides what
happens after a restart.
**Consequences:** Exactly-one final state on races (cancel vs. complete); a crash can never lose a job silently. In-flight work
since the last checkpoint may be repeated, so handlers must be idempotent.

### ADR-045 — Explicit job state machine; Interrupted is a real state
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** The pinned `JobState` values are governed by `JobTransitions.IsAllowed` (enforced in the store). A job running
when the process stopped becomes Interrupted — graceful shutdown records it immediately, a crash is reconciled at the next
start. Kinds declare `ResumePolicy`: idempotent maintenance resumes automatically, imports wait for the user.
**Consequences:** Users see what was interrupted and why; an import never restarts copying from an unplugged drive unasked.

### ADR-046 — Cooperative pause at checkpoints; cancel overrides pause
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Pause, cancel, shutdown and "yield to a user job" all surface to the handler as cancellation of its token; the
scheduler records the reason. Handlers write a JSON checkpoint at most every 2 s (results before checkpoint). Pause/cancel
requests are persisted first, so a crash in between still honours them. Kinds whose work cannot resume meaningfully (scan,
database check) do not offer pause; cancel is the honest control.

### ADR-047 — Retry only what can succeed later; bounded and recorded
**Date:** 2026-11-16 · **Status:** Accepted (refined by ADR-077)
**Decision:** `RetryPolicy` classifies by exception and Win32 code: sharing/lock violations, device not ready, busy database,
timeouts and an unreachable vault are transient (exponential backoff 2 s · 2ⁿ ≤ 5 min, 2–3 attempts); disk full, access denied,
invalid data and programming errors are permanent. Every attempt's failure is a `JobErrors` row; unit-level failures are
`Item` errors and never fail the job.
**Consequences:** No retry storms on full disks; transient trouble heals itself; users get a precise error history.

### ADR-048 — Blob verification is read-only and never infers "missing" from an absent drive
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Verification streams each blob with `FileShare.Read`, stores the result in new `ManagedBlobs.verify_*` columns
and never moves, repairs, quarantines or deletes anything. If the vault folder is not reachable the run stops (progress kept)
and is recorded as Unknown. Unregistered files in `blobs/` are reported, not removed. A per-blob in-process gate serializes
verification with import finalization of the same blob.

### ADR-049 — Referenced-file hashes are stamped with size and write time; only user-initiated analysis hashes
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `FileLocations.content_hash` is stored with `hashed_size` and `hashed_write_utc` and counts only while both
still match. Scans never open files. Duplicate analysis (a user action) hashes only size-matched candidates, re-checks the
file before and after reading, skips online-only/offline/locked/changed files, and writes with a conditional update.
Duplicates are reported by SHA-256 equality only; a managed blob is one physical copy. No automatic deletion; the page offers
only non-destructive actions. A background-hashing option was not implemented.

### ADR-050 — Staged, verified, reversible database restore
**Date:** 2026-11-16 · **Status:** Accepted (extended by ADR-074, ADR-075)
**Context:** Replacing a live SQLite database while connections are pooled is unsafe, and a restore that loses the current
database cannot be undone.
**Decision:** Backups are online backups converted to single-file (DELETE journal) and validated read-only (integrity_check,
migration history/checksums, schema not newer, counts, SHA-256). The user confirms a validated backup; a marker is written.
At the next start, before anything opens the database, the marker's SHA-256 and integrity are re-checked, the current files are
moved to `library/preserved/…`, the backup is copied in, verified and renamed. Failures roll back. The marker is always removed.
**Consequences:** Two restarts' worth of friction in exchange for a restore that is always reversible.

### ADR-051 — Activity rows carry arguments, not localized text
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** `ActivityLog` gains `category`, `result`, `job_id`; `details_json` holds up to 8 bounded arguments and error
details. The UI renders a localized template per `kind` and falls back to the stored English message (all pre-Phase-6 rows).
Migration 0004 backfills categories/results of existing rows from their kind.

### ADR-052 — Diagnostics are redacted by default and never leave the machine on their own
**Date:** 2026-11-16 · **Status:** Accepted (refined by ADR-068)
**Decision:** The export replaces known roots with placeholders, any other path with `<path>`, the user name with `<user>`,
masks secret-looking values always, and omits file names, hashes, job payloads and activity messages unless the user opts in
(with a warning). The report is written only to a location the user picks. No upload exists.

### ADR-053 — Durable jobs only where durability buys something
**Date:** 2026-11-16 · **Status:** Accepted
**Decision:** Scans, import batches, verification, duplicate analysis, database checks, index rebuild and cache maintenance are
jobs. Thumbnail generation stays an on-demand, cancellable, deduplicated in-memory operation (its output is a disposable cache);
previews are interactive. Metadata/text extraction is deferred until an extractor exists. Persisting those would only add rows.

### ADR-054 — Single-project MSIX, opt-in, self-contained Windows App SDK
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** Phase 7 needs an installable package without giving up the unpackaged development loop or requiring Visual Studio.
**Decision:** Package with the Windows App SDK single-project MSIX tooling (restored from NuGet) only when
`ArchiveXPackage=true`; development builds keep `WindowsPackageType=None`. The Windows App SDK stays self-contained inside the
package (no framework package to install). One x64 `.msix`, no bundle. Packaged builds embed symbols in the binaries. The packaged
manifest is generated from `Package.appxmanifest` with version and publisher from MSBuild properties.
**Consequences:** One build output feeds both modes; the package is ~61 MB; Arm64 is not produced; the generated manifest gets
`MaxVersionTested` from the target framework (10.0.19041.0).

### ADR-055 — User data lives outside the package (write virtualization disabled)
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** By default Windows redirects a packaged desktop app's new files under `%LOCALAPPDATA%` into the package's private
`LocalCache` and deletes that location at uninstall — it would take the catalog, managed vault, backups and logs with it.
**Decision:** Declare `desktop6:FileSystemWriteVirtualization=disabled` with the restricted `unvirtualizedResources` capability.
ArchiveX keeps using the explicit data root (`%LOCALAPPDATA%\ArchiveX` or `ARCHIVEX_DATA_DIR`), identical for packaged and
unpackaged builds. Minimum OS becomes Windows 10 2004 (19041), which the declaration requires.
**Consequences:** Install, upgrade and uninstall never touch library data; uninstall leaves it for the user to keep or remove
(`docs/INSTALLATION.md`). Store submission would need a capability justification. Verified with real installs (PROGRESS.md).

### ADR-056 — Data compatibility record and downgrade policy
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** After every successful open, `archivex-data.json` in the data root records the last and highest ArchiveX version,
schema version, data format version and a capped history. Before opening anything at startup, `DataCompatibilityPolicy` refuses a
library whose schema or data format is newer than the running build (database left closed and untouched, scheduled restore not
applied, explanation shown); an older build on the same schema is allowed and recorded as a compatible downgrade; a missing or
damaged record never blocks (the migration runner's schema check remains the final guard).
**Consequences:** Downgrades are safe by construction; a future breaking layout change bumps `CurrentDataFormatVersion`.

### ADR-057 — No unsigned install path; development certificate is local and non-exportable
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** Windows refuses unsigned packages that contain an application (`0x80073D2B`); `-AllowUnsigned` only covers packages
without executables. App execution aliases are refused the same way in that state.
**Decision:** Default publisher `CN=ArchiveX Development`. A script creates a self-signed development certificate in the current
user's store with a non-exportable key and exports only the public certificate outside the repository; trusting it is a manual,
elevated step done by a person. CI builds unsigned packages (verifiable, not installable). Production signing is future work with a
real certificate, timestamping and a protected CI environment. No execution alias for now.
**Consequences:** Development and production packages will have different package family names (separate apps, shared data folder).

### ADR-058 — One version source; MSIX version = Major.Minor.Patch.Revision
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** `Directory.Build.props` holds prefix, pre-release label and package revision; assembly, file, informational and
package versions derive from them. SemVer precedence inside the app (`AppVersion`), numeric precedence for Windows. Every shipped
package must have a higher four-part version than the previous one (a final release after a preview bumps revision or patch).

### ADR-059 — No updater until there is a trustworthy channel
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** No update check, download or self-update code. The About section states that updates are not checked. Future paths
(App Installer over HTTPS with a production-signed package, Store, winget) rely on Windows to verify signatures.

### ADR-060 — CI is read-only and never publishes
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** GitHub Actions on Windows runners runs the same release script as a developer (build, tests, unsigned MSIX,
verification, checksums), uploads the artifact folder, and a second job re-verifies the downloaded artifacts. `permissions:
contents: read`, `persist-credentials: false`, no secrets, no release creation. Actions are referenced by major tag for now; pinning
to verified commit SHAs is a checklist item before any job handles signing material.

### ADR-061 — Benchmarks are opt-in tests on synthetic data
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** Phase 8 needs reproducible numbers for catalogs of 10k–1M records, real-folder scans and the thumbnail cache, without
slowing ordinary CI runs or touching personal files.
**Decision:** Benchmarks and stress tests are xUnit tests in the `Benchmark`/`Stress` categories that skip themselves unless
`ARCHIVEX_BENCH=1` / `ARCHIVEX_STRESS=1`. Catalogs are generated with a fixed seed (`SyntheticCatalog`, generator version in the
template name) and cached as templates in `%TEMP%\ArchiveX.Bench`; every run copies one into an isolated test directory. Scan
benchmarks generate files in the test directory. Each benchmark also checks its results against direct SQL. BenchmarkDotNet is not
used: the workloads are macro operations on multi-GB databases where its warm-up/iteration model adds hours, not accuracy.
`scripts/perf/Invoke-ArchiveXBenchmarks.ps1` runs the suites and collects one Markdown report.
**Consequences:** Numbers are indicative for the machine they were taken on; docs/PERFORMANCE.md states the environment.

### ADR-062 — Catalog statements are shaped explicitly, not by planner statistics
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** Without `ANALYZE` statistics SQLite picked plans that were quadratic (folder filter) or scanned every catalog row
(search, membership counts, dashboard). Running `ANALYZE`/`PRAGMA optimize` would change plans in ways that differ per library.
**Decision:** Statements state their access path: search starts from the matches (`m` = FTS hits ∪ name-index scan), counts start
from membership rows, `CROSS JOIN` fixes the join order where the planner chose the large side, `+column` disables a misleading
index, `INDEXED BY` names covering indexes. No `ANALYZE`, no `PRAGMA optimize`, no memory-mapped I/O (an I/O error on a mapped page
would terminate the process). Every rewritten statement is compared with its Phase 7 form by `QueryEquivalenceTests`.
**Consequences:** Plans are the same on every library and are documented with `EXPLAIN QUERY PLAN` (`QueryPlanReport`). New queries
must be checked the same way.

### ADR-063 — Substring name search keeps scanning the name index (no trigram index yet)
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** "Name contains" matches (for example "rapor" in "yillikrapor2025") need a substring test. After ADR-062 the test reads
only the covering name index, which is linear in the catalog size.
**Decision:** No FTS5 trigram table in Phase 8. It would add a schema migration with a backfill of every item at upgrade (tens of
seconds at 1M items, with no progress UI), more write work per item and database growth, while case folding would have to be
matched to the existing upper-invariant semantics exactly.
**Consequences:** Search latency still grows linearly (see docs/PERFORMANCE.md). A trigram index over `sort_name` with
`case_sensitive 1` as a pre-filter (results re-checked with `instr`) is the documented follow-up.

### ADR-064 — Schema 5 adds one index (IX_LibraryItems_Presence)
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** Migration 0005 only creates `IX_LibraryItems_Presence (trashed_utc, storage_presence)`; storage filters are written as
value lists so the index applies. Additive, no data change; the runner backs up the database first as for every migration.
**Consequences:** Per ADR-056 a library opened by this build is refused untouched by 0.1.0-preview (schema 4). Index cost: one entry
per item.

### ADR-065 — Cancellation interrupts SQLite; prepared statements are reused within one write
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** `SqliteExecutor.ReadAsync` maps cancellation to `sqlite3_interrupt` for the duration of the work and disposes the
registration before the pooled connection is released. Writes are not interrupted (they are short batches and must commit or roll
back as a whole). During one `WriteAsync` body, `Execute`/`Scalar` reuse prepared commands from a thread-static cache bound to that
connection; the cache is disposed when the body ends.
**Consequences:** The library list cancels obsolete page and count queries for real. Code that runs a write body on another thread
or connection simply does not use the cache.

### ADR-066 — Scans overlap walking with one batch commit; no parallel directory walking
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** A scan alternated between listing folders and committing 500-file batches. Parallel walking would multiply random I/O
on hard disks (the job engine deliberately has one disk slot) and SQLite has one writer anyway.
**Decision:** The walk queues a batch and continues while it commits; the next flush waits for it (two batches in memory at most).
Directory listing stays single-threaded.
**Consequences:** Bounded memory and machine load; throughput gains come from overlap and cheaper writes, not more threads.

### ADR-067 — One path-validation component; handle-based ownership of ArchiveX folders
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** Phase 9 found writes, moves and deletes in ArchiveX's own folders done by path, so a junction placed there (or
swapped in during an operation) redirected them; overlap checks were lexical; device paths and streams were accepted.
**Decision:** `ArchiveX.Application.Security` holds the only rules: `PathPolicy` (lexical: absolute Win32 paths only, `\\?\`
folded, device namespace, alternate data streams, reserved names, trailing dots/spaces, traversal components, invalid
characters and length refused; component-wise case-insensitive containment), `SafeFileSystem` (inspection and final paths by
handle; resolved overlap) and `OwnedDirectory` (below an anchor every folder must be a real directory; the chain is opened with
`FILE_LIST_DIRECTORY` without `FILE_SHARE_DELETE`, which pins it; files are created with `CreateNew`, deleted with
`FileDispositionInfoEx` and renamed with `NtSetInformationFile` through their own handle after a final-path parent check). The
anchor (data folder, vault folder) may be a junction chosen by the user. Every writer uses it: importer, recovery, staging and
"open with" cleanup, temporary copies, thumbnail cache, backups, restore. The code lives in Application (net10.0) because
Storage, Preview and Infrastructure may not reference each other; it is Windows-only like the rest of ArchiveX.
**Consequences:** A link inside ArchiveX's folders is refused with an explained error (`ImportFailure.UnsafePath`, additive enum
value) instead of followed. A few extra handle opens per import, thumbnail store and delete (measured, docs/PERFORMANCE.md §12).
Read-only paths in referenced folders keep their Phase 3/5 link policy. Threat model and entry-point matrix: docs/SECURITY.md.

### ADR-068 — Redaction removes everything user-named below known roots (refines ADR-052)
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** ADR-052 promises that redacted reports omit file names, but only the root of a path was replaced, so names below a
referenced folder or the profile survived (`<source-1>\2026\tapu.pdf`), as did blob hashes.
**Decision:** After root substitution, a path tail below `<source-N>` becomes `<path>`; below `%USERPROFILE%` only standard
profile folder names are kept; below `<data>`/`<vault>` only ArchiveX's layout and generated names (`library`, `blobs`, bucket and
GUID names, `archivex-*.db`). 64-hex values become `<hash>`; forward-slash drive paths and `file:` URIs are removed; a regex
timeout withholds the text. The detailed (opt-in) export is unchanged.
**Consequences:** Redacted reports are less specific about locations inside the data folder; detailed exports remain available.

### ADR-069 — "Open with" is decided at launch time on the launched path (extends ADR-042)
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** Windows picks the handler from the launched path's extension; a referenced file renamed in place keeps its item and
name, so a check based on the item allowed `report.txt` → `report.bat` to run.
**Decision:** `PrepareExternalOpenAsync` refuses when the launched path or the shown name has a program, script, shortcut,
installer, Office add-in or disk-image extension (`LaunchPolicy`), when the path is not an ordinary file path, or when the bytes
are a PE executable; `ExternalOpen` repeats the check on the exact path and asks `AssocIsDangerous` just before
`ShellExecute`. The UI hint stays but is not the decision.
**Consequences:** Some files that opened before are refused (shown only in their folder). The list is a block list; residual
risks are recorded in docs/SECURITY.md §9.

### ADR-070 — Mark-of-the-Web: record the zone number, restore it on "open with" copies
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** At import the `Zone.Identifier` stream of the source is read (≤ 4 KiB, `ZoneId` only). Zones 3–4 are stored as
`origin.zone_id` in the existing `Metadata` table (no migration; the stricter zone wins when copies are attached). "Open with"
copies of such items get `[ZoneTransfer] ZoneId=n`. `HostUrl`/`ReferrerUrl` are never read into the catalog, logged or copied.
**Consequences:** SmartScreen and Office Protected View apply to vault copies of downloaded files again. Items imported earlier
have no recorded zone. File systems without streams silently skip the marker.

### ADR-071 — Untrusted text: refuse unsafe characters in names users type; neutralize them on display
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** Tag and collection names refuse C0/C1 controls, bidi embedding/override/isolate controls (U+202A–U+202E,
U+2066–U+2069) and malformed UTF-16. File names and other values ArchiveX did not choose are stored unchanged (refusing them
would drop files from the catalog) and shown through `UntrustedText.ForDisplay` (such characters become U+FFFD; values are
capped). Text facts from file tags are clipped to 1024 characters. Test sources build such characters from code points so the
repository contains no invisible bidi controls.
**Consequences:** Existing tags/collections with such characters stay readable and are displayed neutralized; renaming them
requires a clean name.

### ADR-072 — Optional vault encryption: assessed, not implemented; BitLocker recommended
**Date:** 2026-11-17 · **Status:** Accepted (assessment)
**Context:** Phase 9 asked for a feasibility assessment only. Relevant threat: someone reading the disk, a backup copy or a
synced vault without the user's Windows session. Not relevant: malware or administrators in the session (they see decrypted
data anyway).
**Assessment.**
- *Scope:* to be meaningful it must cover vault blobs, the database (names, paths, tags), backups and the thumbnail cache;
  "open with" copies are necessarily plaintext. Database encryption needs SQLCipher (new native dependency, ADR required).
- *Keys:* a random 256-bit data key per library, wrapped by a key-encryption key from either DPAPI (user-bound; lost with the
  profile or an administrator password reset; not portable to another PC) or a password (Argon2id, high cost) — plus a
  printable recovery key. Lost password and recovery key = permanent loss of the vault; this must be stated before enabling.
- *Format:* streaming AEAD (AES-256-GCM in 64 KiB segments with per-segment nonces and an authenticated final-segment flag) so
  multi-gigabyte files stream and truncation is detected. Content addressing by plain SHA-256 would reveal equal files; blobs
  would be addressed by HMAC-SHA-256(key, content) instead, which changes deduplication and verification code paths.
- *Migration:* re-encrypting an existing vault rewrites every blob (resumable, verified job; needs free space for the largest
  blob plus margin); backups and restore must carry the wrapped key and its parameters.
- *Performance:* AES-GCM with AES-NI runs at several GB/s per core, below SSD hashing cost; the main cost is complexity,
  recovery UX and a second dependency surface.
- *Relation to BitLocker:* full-volume encryption already protects all of the above, including logs, temp files and Windows'
  own caches, with recovery keys managed by Windows/Entra/AD.

**Decision:** No app-level encryption in Phase 9. Recommend BitLocker (documented in PRIVACY.md). If app-level encryption is
wanted later it gets its own phase with the design above, a threat-model update and data-loss UX reviewed before any code.
**Consequences:** No partial or vault-only encryption ships (incomplete encryption would give false assurance).

### ADR-073 — Decoder isolation (re-decision of ADR-037): accepted as the Phase 13 direction
**Date:** 2026-11-17 · **Status:** Accepted; implemented in Phase 13.1 (ADR-099 … ADR-103)
**Context:** Decoders (WIC, Windows.Data.Pdf, Media Foundation, shell property handlers) run in the ArchiveX process; Phase 9's
malformed corpus shows ArchiveX's bounds work, but a codec bug can still crash or compromise the process.
**Decision:** Move *background* decoding (thumbnails and media facts) to a separate worker process in Phase 13: started by
ArchiveX, placed in a job object (memory and CPU-time limits, kill on close, no child processes), lowest feasible integrity
level (AppContainer if packaging allows), given a duplicated read-only file handle rather than a path, speaking a
length-prefixed, size-bounded message protocol over an anonymous pipe, returning bounded BGRA pixels or facts, and killed on
timeout. A crashed worker yields "not supported" for that file and is restarted with backoff. Interactive previews stay
in-process at first (they need UI-thread WinRT objects) and are reconsidered afterwards. No prototype was built in Phase 9.
**Consequences:** Until Phase 13 the ADR-037 mitigations and the residual risk in docs/SECURITY.md §9 stand. Phase 13 must
measure the thumbnail throughput impact (ADR-061).

### ADR-074 — Catalog backups are staged, described by a manifest, and hold the database only
**Date:** 2026-11-17 · **Status:** Accepted (extends ADR-050)
**Context:** Backups were written straight to their final name with one blocking `BackupDatabase` call: a killed or failing
backup could leave a half-written `.db` that looked like a backup, cancellation was impossible, and nothing on disk said what a
file was or whether it had been validated.
**Decision:** Copy with `sqlite3_backup_step` (1024 pages per step: bounded memory, cancellable, progress) into
`<name>.db.partial`; switch to rollback-journal mode; flush; validate read-only (integrity, foreign keys, migration history and
checksums, schema not newer, counts, SHA-256); only then rename to `<name>.db` (never replacing) and write
`<name>.db.manifest.json` (format 1, `content = archivex-catalog-database`, `includesFileContent = false`). A copy that does not
validate is discarded. Backups are serialized in-process, so any partial found when a backup starts was left by a kill and is
removed. Pre-migration backups get an unvalidated manifest (a migration does not wait for a full check). The inventory lists
regular `.db` files only, never opens or hashes them, and treats a manifest as a description, not a proof.
**Consequences:** "Backup created" means validated and complete. The UI and docs state that a catalog backup does not contain
file bytes; a full archive backup remains out of scope.

### ADR-075 — Restore steps are journaled and resolved from on-disk evidence
**Date:** 2026-11-17 · **Status:** Accepted (extends ADR-050)
**Context:** The staged restore deleted its marker before moving the current database aside. A kill after that move left no
marker and no database, and the next start would have created an empty library over the preserved one.
**Decision:** Re-check the backup at apply time, including its migration history against this build (an older build may have
been installed after scheduling). Write `library\restore-journal.json` (phase Preserving → Copying → Committed, the preserved
folder name, whether a database existed) before moving anything; delete the marker only after the journal exists. At start-up an
existing journal is resolved before anything else: committed → done; live database present and original not moved → nothing
changed; original moved and a database in place → keep it only if it verifies, else set it aside as `failed-restore-archivex.db`
and move the original back; live database missing → move the original back. A journal that cannot be read or names anything but
a `before-restore-<UTC>` folder is not acted upon; if the database is missing the library is kept closed
(`RestoreOutcome.KeepDatabaseClosed`) rather than replaced by an empty one. A verified safety backup of the current database is
written when a restore is scheduled.
**Consequences:** A kill at any restore step is recoverable without user action in every case the tests cover; the remaining
case (an untrusted journal with the database missing) stops and explains the manual fix (`docs/BACKUP_RECOVERY.md` §4.1).

### ADR-076 — A damaged database is detected before opening and never written to
**Date:** 2026-11-17 · **Status:** Accepted
**Context:** The migration runner opened any file whose schema rows were readable; a database with damaged pages was used and
written to, and the routine check even recorded its findings inside the damaged file. A full `quick_check` costs ≈ 3 s at 1M
items, too much for every start.
**Decision:** Every start runs a probe that cannot write (no pooling, `query_only`, `SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE`): header,
page count vs. file size, schema read. A deep check runs only with a reason: `library\session.json` left by a session that did not
end cleanly, or `library\database-health.json` (damage recorded by a check). Confirmed damage keeps the library closed
(`DatabaseFailureKind.Damaged`) and offers a restore from the newest verified backup; the restore preserves the damaged file. If
no backup exists the user may explicitly keep using it after a copy is preserved (`preserved\damaged-<UTC>`). Checks on a closed
or damaged database use the same write-free connection; damage findings are recorded only in the marker file. A record that a
deep check does not confirm is cleared. Logical findings (foreign keys, search index) never close the library. No automatic
repair.
**Consequences:** No added start-up cost after a clean shutdown; hidden damage after a clean shutdown is found by the daily
maintenance check and confirmed at the next start. Unreadable or locked files are `Storage` failures, never "damage"; transient read errors (busy, locked, I/O error, sharing violation — e.g. a process that was just killed or an antivirus still holding the files) are retried up to 5 times (≈ 6 s in total: 0.2 + 0.4 + 0.8 + 1.6 + 3.2 s; an earlier version of this text said ≈ 3 s) before the library is refused.

### ADR-077 — A full database drive is a classified disk-full error
**Date:** 2026-11-17 · **Status:** Accepted (refines ADR-047)
**Decision:** `SqliteExecutor` turns `SQLITE_FULL` into `DatabaseFullException` (an `IOException` with the disk-full HRESULT,
after the transaction rolled back), so retry policy treats it as permanent and imports explain which drive is full at every
commit point (journal start → "not started", verified mark → staging removed, catalog commit → catalog unchanged and the verified
vault copy kept for reuse). Backup copying reports `SQLITE_FULL` the same way and leaves no backup.

### ADR-078 — Backup retention is opt-in, confirmed and protects the newest verified backup
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** Library setting `backup.retention.keep_newest` (absent = keep every backup, the default; 1–100). It only shapes a
proposal: **Clean up old backups…** lists the exact files, defaults to Cancel, re-plans at deletion time, re-validates the newest
verified backup and deletes nothing if that fails. Never proposed: the newest verified backup, backups without an ArchiveX
manifest, changed/damaged/newer backups, the backup of a scheduled restore; nothing at all while no verified backup exists.
Deletion is by handle in the pinned backups folder; a backups folder that is a link is neither listed nor used for restore.
**Consequences:** No silent deletion; at least one known-good backup is kept whenever one exists.

### ADR-079 — Vault blobs are restored only from a user copy whose SHA-256 matches
**Date:** 2026-11-17 · **Status:** Accepted (closes the Phase 6 open item "restore of individual vault files")
**Decision:** A durable job (`JobKind.BlobRestore = 8`, Disk, not pausable, user-decided resume, one attempt) restores registered
blobs whose file is missing or whose last verification found other bytes, from a folder the user picks: recursive, read-only, no
links followed, ≤ 2,000,000 files, candidates by size then SHA-256 (each hashed once). The importer's own staging, re-read
verification and finalization are reused (a damaged blob goes to quarantine). Unmatched blobs are reported as not recoverable
from that folder. A folder overlapping the vault is refused.
**Consequences:** Restoring bytes never relies on names or sizes alone; the catalog is not changed except the verification status.

### ADR-080 — Crash recovery is tested with real process termination in a helper process
**Date:** 2026-11-17 · **Status:** Accepted
**Decision:** `tests\Helpers\ArchiveX.CrashHelper` (not a test project; refuses any folder outside `%TEMP%\ArchiveX.Tests`) runs one
operation on a synthetic library and announces when it reached a point; `ProcessKillTests` kill it with `Process.Kill` and check
recovery. In-process simulations (an exception no cleanup code catches, as in Phase 6) cover every step deterministically;
the helper confirms the important ones with the OS closing handles. Opt-in endurance tests repeat kills and restarts.
**Consequences:** Evidence is for process termination only; power loss is explicitly not claimed (`docs/BACKUP_RECOVERY.md` §10).

### ADR-081 — View models live in a WinUI-free assembly and are tested against the real services
**Date:** 2026-11-17 · **Status:** Accepted (Phase 11; answers audit #1 §16.0)
**Decision:** View models, rows and UI-independent interaction logic move from `ArchiveX.App` to `ArchiveX.Presentation`
(references Domain, Application, Storage, Indexing and Preview; no Infrastructure, no Windows App SDK — enforced by
`ArchitectureTests`). Namespaces stay `ArchiveX.App.*`, so XAML binds unchanged. The WinUI dependencies are five small seams the
app implements: `ILocalizer` (MRT), `IUiDispatcher`/`IUiTimer` (DispatcherQueue), `IImageFactory` (bitmaps as opaque objects),
`IIncrementalCollectionFactory` (adds `ISupportIncrementalLoading`) and `INavigationService`; `NoticeSeverity` replaces
`InfoBarSeverity`, mapped by an x:Bind function. One composition (`AddArchiveXPresentation`) serves the app and the tests.
`ArchiveX.Presentation.Tests` runs the view models on real SQLite libraries with the real storage, indexing, preview and job
services and the real `.resw` strings (a missing key fails a test); only the seams are faked.
**Alternatives:** a WinUI unit-test app (needs a window and the XAML runtime, hard to run in CI); referencing the WinExe from a
test project (drags the Windows App SDK bootstrapper into the test host); testing mocks of the services (would not have caught
AUD-006).
**Consequences:** XAML bindings, input routing and rendering are still not covered by automated tests; they are checked in the
real app (UI Automation scripts) and the coverage gap is stated in `docs/UI_UX.md` §9.

### ADR-082 — User-facing error messages are chosen by error kind, not taken from the exception
**Date:** 2026-11-17 · **Status:** Accepted (Phase 11)
**Decision:** `ErrorText` classifies exceptions by type and Win32/SQLite code (drive full, access denied, missing, disconnected,
in use, path too long, unsafe location, database busy/damaged/unavailable, conflict, not found, cancelled) and shows a localized
sentence. Messages of domain exceptions authored for display (catalog rules, import/preview reasons, `InvalidOperationException`
with a user message) are kept; anything else is shown as "The operation could not be completed: …". `ErrorText.IsOperational`
is the single filter for errors a view model reports and survives (it includes `IOException`, so `DatabaseFullException` can
never again escape a handler as in AUD-006).
**Consequences:** No raw SQLite/OS text in the UI; full details stay in the local log.

### ADR-083 — "No database call on the UI thread" is enforced by instrumentation
**Date:** 2026-11-17 · **Status:** Accepted (Phase 11 acceptance criterion)
**Decision:** `UiThreadGuard` (Application) is told by the host how to recognise its UI thread; `SqliteConnectionFactory.Open`
reports every connection opened there. The app logs each violation with its stack (first 20); the presentation tests run the
view models on a single-threaded "UI thread" and fail on any violation. A self-test proves the guard sees a synchronous call.
The guard reports and never refuses: refusing in production would turn a responsiveness bug into a failure.
**Consequences:** The rule covers SQLite. Synchronous file-system calls are kept off the UI thread by review and by the Recovery
and Dashboard changes (AUD-026); they are not instrumented.

### ADR-084 — View state is remembered per destination as a request, not as rows
**Date:** 2026-11-17 · **Status:** Accepted (Phase 11)
**Decision:** Pages are not cached by the frame. `NavigationStateStore` (in memory, per session) keeps, per destination, the
query, sort, filter-panel state, selected ids and the first visible item; entries expire after 30 minutes, at most 32 are kept.
Coming back re-runs the query, re-selects remembered ids as their pages load and scrolls back only when the anchor is within
five pages. List or grid is a user preference stored in `settings.json` (`LibraryLayout`), as is hiding the Get started card
(`ShowGettingStarted`); both are additive with defaults, so the settings schema version stays 1 and older files load unchanged
(tested).
**Consequences:** Returning to a page shows current data; a remembered selection never targets an item that is not listed.

### ADR-085 — Batch actions confirm the count; drag and drop uses the existing import and source services
**Date:** 2026-11-17 · **Status:** Accepted (Phase 11)
**Decision:** Every change applied to more than one item (favorite, tag, collection membership) is confirmed with the item count
and whether it can be undone; Delete removes from a manual collection only and is always confirmed. Dropping from File
Explorer never moves anything (`DataPackageOperation.Copy`): files are imported by the durable import job (copies, verified,
originals untouched), folders are offered for registration through `ISourceService` (Phase 9 path checks) and never expanded
into file imports. `DropImportPlanner` only sorts the dropped paths and refuses links, device paths, streams, duplicates,
missing entries and more than 5,000 entries. Library items dragged onto a manual collection carry a per-process token and item ids
only (`ItemDragPayload`); each drop is re-validated against the catalog and confirmed with the count when it adds several items.
**Consequences:** No drag-and-drop path bypasses validation; large drops are refused rather than queued.

### ADR-086 — Compound searches are a structured expression tree; saved searches store it (refines ADR-032/033)
**Date:** 2026-11-18 · **Status:** Accepted (Phase 12)
**Context:** Phase 12 needs AND / OR / NOT with grouping over every filter field, saved in smart collections, without losing
the Phase 8 statement shapes (ADR-062) or any Phase 4 saved search.
**Decision:** `ItemQuery.Where` (`SearchExpression`: All / Any / Not / Term; fields, comparisons and node kinds have pinned
values) is AND-combined with the existing flat filters, which keep their Phase 8 SQL unchanged. `SearchExpressionSql` compiles
the tree to one parenthesized predicate over `i`; every value is a bound parameter, full-text leaves reuse the sanitized match
builder (letters and digits only, every term quoted) and FTS column filters are fixed strings. Limits: 32 terms, 8 levels,
256 characters per value, 2,000 characters of typed text. The search language (`SearchSyntax`, English and Turkish field
names, capital keywords) is only an input method: what is stored is the tree, with tag/collection/folder **ids** (names are
resolved when typed, shown with current names, "(deleted)" when gone). Smart filter JSON version 2 adds `where`; a filter without
conditions is still written as version 1. A collection condition may name a smart collection: its filter is evaluated in place
(at most 4 levels); cycles are refused when saving and match nothing if found while evaluating (tampered data). The flat
`CollectionId` keeps the ADR-033 rule (manual collections only).
**Consequences:** One validated representation for typed, saved and code-built searches; equivalence with a reference evaluator
is tested on random expressions; older ArchiveX versions refuse version 2 filters (FormatException → the collection is shown as
unreadable, the app keeps running).

### ADR-087 — Name trigram pre-filter adopted, filled by a background job (supersedes the "no trigram yet" part of ADR-063)
**Date:** 2026-11-18 · **Status:** Accepted (Phase 12)
**Context:** Measured before any change (raw SQL, 1,000,000 synthetic items, performance cores pinned, `TrigramEvaluation`): the
name-index scan costs ≈ 100 ms for every "name contains" test, whatever the needle; an FTS5 trigram table over `sort_name`
(`case_sensitive 1`, phrase match = exactly `instr(sort_name, needle) > 0`) answers the same candidate set in 0.0–0.6 ms for rare
or absent needles, 7 ms for a 12-character phrase and 40–44 ms for needles in 5 % of the names (`detail=none` cannot answer
phrases). Cost: +118 MiB (+7 %) database, 22 s to fill at 1M, ≈ 9 µs per new item.
**Decision:** Schema 6 adds `ItemNameTrigram` (rowid = `IndexDocuments.doc_id`, stable across VACUUM). `SearchIndexWriter`
writes it with the item's search row (ADR-014). Name search uses it only when `Settings['search.trigram.state'] = 'ready'` and the
needle has ≥ 3 characters (and no NUL); otherwise the Phase 8 scan runs, so results are identical in both states (tested). An
upgraded library starts `pending`; the maintenance planner queues a resumable backfill job (`SearchIndexScope.NameTrigrams`, batches
of 5,000). Target: name-substring candidates ≤ 50 ms at 1M for needles of ≥ 3 characters (met; see PERFORMANCE §15).
**Consequences:** 1–2-character needles keep the linear scan; the index is derived data — the database check verifies its row
count and the rebuild recreates it.

### ADR-088 — Content indexing: opt-in, local, plain-text formats only, bounded job; text stored in Metadata
**Date:** 2026-11-18 · **Status:** Accepted (Phase 12)
**Decision:** Off by default (library setting `content.index.enabled`). Supported: txt, text, md, markdown, json, csv, tsv, log,
xml, yaml, yml, ini, toml, rst, srt, vtt — decoded as text (BOM, UTF-8, UTF-16, legacy code page), never parsed or executed. PDF,
Office and images are not supported (Windows.Data.Pdf renders but does not extract text; no parser dependency added; no OCR).
The `ContentIndex` job (JobKind 9) resolves the copy previews read (managed first; cloud placeholders, links, offline and missing
copies are never opened), reads ≤ 8 MiB per file with full sharing, keeps ≤ 200,000 characters, allows 10 s per file, one file at
a time, saves every 25 files with a checkpoint (pause, shutdown and resume), stores `content.text` / `content.state` /
`content.stamp` (bytes identity: blob hash or path+size+time) and reindexes the item in the same short transaction. Unchanged
stamps are skipped; transient failures keep the last text. Turning it off cancels extraction (takes effect within 25 files) and
leaves stored text, which the UI reports; "Remove stored text" turns it off and clears in batches. Job errors carry the item id
only; logs and diagnostics never contain content.
**Consequences:** The catalog (and backups made meanwhile) contain document text while it is stored; documented in PRIVACY.

### ADR-089 — Similar files: four labelled, bounded, deterministic reasons; no media similarity before Phase 13
**Date:** 2026-11-18 · **Status:** Accepted (Phase 12)
**Decision:** `ISimilarItemsService` lists, each item once under its strongest reason: identical content (item hash or a
referenced copy's hash that is still valid per ADR-049 — exact), similar name (full-text name candidates, ≤ 300, then trigram
Jaccard of the folded name without extension and copy markers ≥ 0.5 — approximate), same extension + size within 5 % + added within
7 days (size index range — approximate) and the same referenced folder (path-key range — related). At most 20 per reason; no file
is opened. The UI labels exact and approximate results and says that a similar name is not proof of identical content.
**Consequences:** Perceptual image/audio similarity stays in Phase 13.

### ADR-090 — The search-index rebuild runs in batches (audit AUD-021); folder counts use a covering index
**Date:** 2026-11-18 · **Status:** Accepted (Phase 12)
**Decision:** A full rebuild first drops and recreates both FTS tables (a damaged FTS index cannot always be emptied row by row;
dropping is instant) and records `search.rebuild.after`; then it reindexes 1,000 items per write transaction with a job checkpoint
after each (pausable, resumes after a restart; the planner requeues an unfinished rebuild). Other writers wait for at most one
batch. While unfinished, full-text results are incomplete (the database check says so) but name matches stay complete (scan).
Schema 6 also adds `IX_FileLocations_SourceItem (source_id, item_id) WHERE kind = 2`; a count of one referenced folder with no
other filter is answered as "the folder's items minus its trashed items" (measured 880 → 100 ms at 1M, one folder holding 90 %).
**Consequences:** AUD-021 closed; the rebuild is no longer atomic, which is acceptable for derived data.

### ADR-091 — Media facts in a typed MediaInfo table (schema 7), beside the Phase 5 `media.*` facts
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Context:** Phase 13 needs searchable, indexable media facts (dimensions, duration, capture time, camera, tags, fingerprints)
for hundreds of thousands of items. The Phase 5 key/value `Metadata` rows (`media.*`) are text and cannot be range-queried or
indexed per field.
**Decision:** Migration 0007 adds `MediaInfo` (one row per item, typed nullable columns with CHECK ranges, `ON DELETE CASCADE`),
11 partial indexes and two library settings. Text conditions compare upper-invariant, ı/İ- and diacritic-folded `*_key` columns.
Media conditions use bound parameters (ADR-086 rules) and choose their form by an index-bounded count (`LIMIT 50,001`, cached per
query): ≤ 50,000 matching rows → an id set `i.id IN (SELECT item_id FROM MediaInfo …)`, also used as the driver set of a page; more → a
per-row probe `EXISTS (… m.item_id = i.id AND …)` (the first form spilled large temporary id lists to disk at 1M items: 5–20 s per
page; both forms are checked for equal results). Each row carries a
stamp (`m1|` + content identity) so unchanged bytes are never analysed twice. The Phase 5 `media.*` rows are not migrated or changed.
**Consequences:** Additive and derived (clearing it loses nothing user-authored). Older builds refuse a schema-7 library (ADR-056);
the version bump of ADR-058 is still open before any distribution.

### ADR-092 — Metadata by bounded managed structure walking; pixels and streams only through Windows decoders; no new dependency
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Context:** EXIF/XMP/IPTC, ID3, Vorbis comments and MP4 atoms must be read for managed (extension-less) blobs and referenced files
alike, deterministically, with explicit time-zone semantics and without the shell (Phase 5 read tags through the shell, for
referenced files only). Third-party metadata libraries would add dependencies and licence review; LGPL tag libraries were not wanted.
**Decision:** Small managed readers walk the container structures with hard bounds (1 MiB per block, 4,096 entries per file, loop and
offset checks, 256-character text, XML without DTD or resolver). They never decode pixels or audio: WIC and Media Foundation (ADR-036)
remain the only decoders. Serial numbers, owner names, maker notes, captions and descriptions are not read. Nothing is ever written
to a file.
**Consequences:** No package added (DEPENDENCIES unchanged). Formats without a reader (MKV/ASF tags, HEIF EXIF, compressed PNG XMP)
are listed as limitations.

### ADR-093 — Visual similarity: pHash + dHash on a bounded 32×32 decode, Hamming thresholds, band index
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Context:** The milestone requires deterministic conventional similarity with measured detection and false-positive rates.
**Decision:** The decoder renders the oriented picture at 32×32 (WIC downsampling; the 300 MP declared-size limit is checked first);
pHash (8×8 DCT vs. median) and dHash (9×8 gradient) are stored. Rule: pHash ≤ 10 and dHash ≤ 16 bits. Flat pictures (luma σ < 2) get
no fingerprint. Four 16-bit pHash bands are indexed; probing radius 2 per band finds every pair within 11 bits. Measured on 120
synthetic pictures: resize and recompression 100 %, crop 5 % 97.5 %, crop 10 % 72.5 %, 0 false positives in 7,140 unrelated pairs.
**Consequences:** Results are labelled approximate ("looks similar", likeness %); SHA-256 identity stays the only exact match.
Mirrored/rotated/heavily cropped copies are not found.

### ADR-094 — Media analysis on by default; GPS coordinates stored only after opting in; clearing is a job
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Context:** Technical facts (and Phase 5 tag facts) were already stored without an opt-in; content text (ADR-088) is opt-in because
it copies document contents. Locations are the most sensitive media metadata.
**Decision:** Analysis is on by default (setting `media.analysis.enabled`), local only, and can be turned off; *Remove media records*
turns it off and clears `MediaInfo` in batches. Coordinates are written only while `media.location.store` = 1 (off by default; only
`has_location` otherwise); turning it off deletes stored coordinates at once. Only presence of a location is searchable. Logs, job
errors and diagnostic reports never contain embedded metadata.
**Consequences:** Upgraded libraries are analysed in the background after the first start (maintenance priority). Database backups
contain `MediaInfo` while it exists (documented).

### ADR-095 — Media grouping: visual components and bursts, recomputed from stored facts
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Decision:** At the end of each analysis job, visual groups (connected components of the ADR-093 rule) and bursts (same make+model,
camera-clock gaps ≤ 2 s) are recomputed in memory from stored rows (bounded at 2,000,000 fingerprints; a crowded band value is
compared with its 256 newest members only, so pathological data cannot make the work quadratic) and only changed rows are
written. Bursts are shown as related, never as similar.
**Consequences:** Groups are transitive; group values carry no meaning beyond membership.

### ADR-096 — Animations are checked frame by frame before the renderer gets them (audit AUD-017)
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Context:** AUD-017: the original bytes of multi-frame images ≤ 32 MiB were handed to XAML, which decodes every frame itself; only
frame 0 had been checked against the preview limits. A synthetic GIF with a 60,000×60,000 second frame was accepted for animation
(by the pre-Phase-13 code, whose only checks were "more than one frame" and "≤ 32 MiB"; frame 0 decodes normally). Asking WIC to describe that frame raises an arithmetic overflow; the first version of the new
check failed the whole preview on it (found by the regression test); it now treats such a frame as "not animatable".
**Decision:** Before `CanAnimate` is set, every frame's declared size, the GIF logical screen and the frame count (≤ 2,000) are checked
against `PreviewMaxPixels`; a frame the decoder cannot describe disables animation. Otherwise the downsampled first frame is shown.
**Consequences:** Regression tests (`AnimationLimitTests`). What XAML would have done with the hostile frame was not reproduced in the
real app; the bypass itself is closed.

### ADR-097 — Decoder isolation (ADR-073) is not implemented in Phase 13
**Date:** 2026-11-18 · **Status:** Superseded by ADR-099 (Phase 13.1, 2026-11-19): the worker exists; this record is kept for history
**Context:** ADR-073 planned a restricted worker process for background decoding in Phase 13. Phase 13 delivered the analysis engine,
schema, search and UI; a worker process (job object, lowered integrity, handle passing, bounded IPC, restart with backoff, packaging
and throughput measurement) could not be built and verified to the required standard in the same phase.
**Decision:** Analysis runs in-process behind the `IMediaAnalyzer` port (so a worker implementation can replace it without touching the
job, catalog or UI), with the ADR-037 mitigations: content detection, declared-size refusal before decoding, 32×32 downsampled decodes,
per-file timeouts, cancellation, read-only shared opens, changed-during-read detection, bounded metadata readers.
**Consequences:** The residual risk of SECURITY §9 stands and now also applies to background analysis of every media file; the worker
remains open (recorded in MILESTONES).

### ADR-098 — Embedded audio covers become thumbnails for every copy; no video frames for vault copies yet
**Date:** 2026-11-18 · **Status:** Accepted (Phase 13)
**Decision:** MP3 (APIC), FLAC (PICTURE) and MP4/M4A (`covr`) covers are located by the bounded readers and decoded through WIC with the
image limits (≤ 16 MiB, declared size checked), for vault blobs and referenced files alike. Thumbnail generator version 2 retires
earlier "not supported" cache entries for such files. Video poster frames still come from the shell for referenced files only:
extracting frames from extension-less vault blobs needs Media Foundation source-reader interop, deferred.
**Consequences:** No fake picture is ever shown: a file without an embedded cover keeps the type icon.

### ADR-099 — Decoder worker process (implements ADR-073; supersedes ADR-097)
**Date:** 2026-11-19 · **Status:** Accepted (Phase 13.1)
**Context:** ADR-073 accepted moving decoding out of ArchiveX; ADR-097 recorded that Phase 13 did not do it. Background analysis made
the exposure larger: every media file is decoded without the user looking at it.
**Decision:** `ArchiveX.MediaWorker.exe` decodes images (WIC), audio/video (Media Foundation, shell property store and thumbnails),
embedded covers, GIF animation frames, PDF (`Windows.Data.Pdf`) and media analysis. ArchiveX opens the file without following links,
duplicates a read-only handle into the worker and talks over private anonymous pipes with a versioned, length-prefixed protocol
(closed operation set, request ids, fixed DTOs, size limits, every pixel buffer checked). Interactive previews go through the
worker too (contrary to ADR-073's "at first in-process"): the WinRT objects the UI needs are produced by ArchiveX from checked
pixels. `AddArchiveXPreview()` registers the worker providers; `MediaDecoding.InProcess` exists for tests and benchmarks only.
There is **no in-process fallback**: if the worker cannot run, decoding fails as "not available".
**Consequences:** A codec crash, hang or memory blow-up ends a worker, not ArchiveX. Cold start ≈ 130 ms once per pool; warm
latency equal to in-process; analysis throughput 473 files/s vs 362 in-process at 10k (PERFORMANCE §17). A PDF session costs one
document load per rendered page. Details: docs/MEDIA_WORKER.md.

### ADR-100 — Worker containment: job object, low integrity, no child processes
**Date:** 2026-11-19 · **Status:** Accepted (Phase 13.1)
**Decision:** Created suspended, assigned to one job per ArchiveX process (kill on close, die on unhandled exception, 1.5 GiB commit
per process, active-process limit, UI limits for clipboard, system parameters, display settings, global atoms and log-off), then
resumed. Low mandatory label on a duplicated token, falling back to the user's level when Windows refuses (recorded in
`WorkerRestrictions`, logged). Child-process creation blocked by process attribute; extension-point DLLs and remote image loads
disabled; minimal environment with `DOTNET_EnableDiagnostics=0`; `DETACHED_PROCESS` (a console host would be a child process).
The job's desktop and handle UI limits are **not** set: user32 cannot initialise under them (status 0xC0000142), and the shell
thumbnail and Media Foundation paths need user32. Deadlines are enforced by ending the process (operation limit + 5 s); a cancelled
request may run 1 s more before its worker is ended; 6 failures in 60 s pause decoding for 30 s; idle workers exit after 60 s; pool
size clamp(CPUs / 4, 2, 4).
**Consequences:** Verified from outside with Windows APIs in `WorkerContainmentTests`.

### ADR-101 — No AppContainer for the worker (evaluated, not adopted)
**Date:** 2026-11-19 · **Status:** Accepted (Phase 13.1)
**Context:** An AppContainer (or a restricted token with deny-only SIDs) would also deny reading the user's other files.
**Decision:** Not adopted now. Media Foundation sources, the shell property system and Store-installed codec extensions (HEIF, WebP,
AV1 …) rely on COM activation, registry and file access that an AppContainer without broad capabilities lacks; making them work
would need capabilities that remove most of the benefit, and could not be verified for every codec extension in this phase.
**Consequences:** Residual risk SECURITY §9 1.1: a compromised worker can read what the user can read (it cannot write to it or
start programs). Revisit together with a codec allow-list.

### ADR-102 — Playback stays in ArchiveX; XAML decodes only ArchiveX's own encodings
**Date:** 2026-11-19 · **Status:** Accepted (Phase 13.1)
**Decision:** `MediaPlayerElement` needs the stream in the UI process; playback therefore remains in-process and starts only when
the user presses Play. Everything XAML decodes automatically is produced by ArchiveX: raw BGRA buffers (`WriteableBitmap`),
thumbnails re-encoded by ArchiveX's WIC encoder, and animated GIFs re-encoded by ArchiveX from frames the worker composited
(`GifAnimation.EncodeAsync`), so the original file's GIF bytes never reach XAML.
**Consequences:** Animation fidelity is GIF only (as before); playback is the one remaining in-process parser of original files.

### ADR-103 — How worker failures are recorded
**Date:** 2026-11-19 · **Status:** Accepted (Phase 13.1)
**Decision:** A worker crash or protocol violation fails the request as `Corrupt`; media analysis records the file as *Damaged*
("decoder-crashed") so it is not retried on every start (a re-analysis or a changed file tries again). A deadline records *TimedOut*.
A worker that cannot be used (breaker open, start refused, executable missing) raises `MediaDecoderUnavailableException`: the job
skips the file without recording anything. Thumbnails follow the existing negative-cache rules of the thumbnail service.
**Consequences:** A folder of hostile files costs at most a few worker restarts before the breaker pauses decoding.

### ADR-104 — Video poster frames from the stream (Media Foundation Source Reader)
**Date:** 2026-11-20 · **Status:** Accepted (Phase 13.2)
**Context:** Shell thumbnails need a file name with an extension; vault copies are named by their hash, so videos in the vault had no
poster (Phase 5, ADR-098 did covers only). A named copy (MILESTONES workstream 3) would copy whole videos for one frame.
**Decision:** The worker decodes a frame with the Media Foundation Source Reader over the handle ArchiveX opened
(`MFCreateMFByteStreamOnStreamEx`, the detected MIME type as `MF_BYTESTREAM_CONTENT_TYPE`): RGB32 output, software only (DXVA off),
first video stream only, frame size checked against the image limits before copying, at most 30 samples per position, the thumbnail
time limit. Position 10 % of the duration (at most 30 s); a frame darker than mean luma 16 is replaced by the middle frame when there
is one. Pixel aspect ratio and `MF_MT_VIDEO_ROTATION` (clockwise, as `tkhd`; verified against rotated test files) are applied, then
WIC downsamples. Referenced copies keep the shell thumbnail; when the shell has only a type icon the frame is decoded instead.
Thumbnail generator version 3 (earlier "not supported" entries are not reused).
**Consequences:** No copy, no file name, no shell for vault videos; the decoder is the same Media Foundation code that already reads
facts in the worker. Videos whose codec Windows lacks still have no poster (reported as not supported).

### ADR-105 — Duration and size badges come from stored analysis only
**Date:** 2026-11-20 · **Status:** Accepted (Phase 13.2)
**Decision:** List and grid rows show the duration (audio, video) or the pixel size (pictures) of items whose stored media analysis
state is *Analyzed*. One indexed lookup per loaded page (`IMediaCatalog.GetBadgesAsync`, ≤ 500 ids); no file is opened for a badge.
A failing lookup costs only the badges (logged at debug level). Rows loaded before an analysis finished show their badge after the
next list refresh (no live update).
**Consequences:** Badges never disagree with search (`duration:`, `width:`), which reads the same values.

### ADR-106 — More container metadata: Matroska/WebM, ASF, HEIF items
**Date:** 2026-11-20 · **Status:** Accepted (Phase 13.2)
**Decision:** Three more bounded managed walkers (same rules as ADR-092: bounds-checked, ≤ 1 MiB per block, entry budget, text
clipped): Matroska `Info`/`Tracks`/`Tags` (Tags after the clusters through the `SeekHead`, clusters skipped by size, an unknown-size
cluster ends the walk); ASF header objects (File/Stream Properties, Content Description, Extended Content Description; dates and
durations ignored while the broadcast flag is set); HEIF/AVIF `meta` items (`iinf`/`iloc`, file offsets or `idat`) handed to the
existing EXIF and XMP readers. Container dates (Matroska `DateUTC`, ASF creation date) are recorded as container UTC; `WM/Picture`
only sets "has a cover".
**Consequences:** HEIC photos without the HEIF extension installed still get capture time, camera and location (pixels and
fingerprints still need the codec). They run in the worker like every other reader.

### ADR-107 — Source identity: volume serial plus the folder's own file ID, adopted for old sources
**Date:** 2026-11-21 · **Status:** Accepted (Phase 15)
**Context:** A drive letter is not an identity: `E:\` can be a different USB stick tomorrow, a reformatted disk keeps its letter, and
a folder can be deleted and recreated with the same name. Phase 3 trusted the path; schema 1 reserved `FileLocations.volume_serial`
/ `file_id` without filling them. The milestone forbids marker files on user storage by default.
**Decision:** At registration and at every check ArchiveX opens the root folder for attributes only and records the volume serial
(`FILE_ID_INFO`, 64-bit where the file system reports it; `BY_HANDLE_FILE_INFORMATION` otherwise) and the folder's 128-bit file ID,
plus the volume GUID path (local volumes on this PC: used only to find where a volume is mounted now), the file-system name and the
resolved final path. `StorageIdentities.Compare` is conservative: same serial and same folder ID → **Verified**; a different serial
→ **Different**; same serial, other folder ID → **Uncertain**; a folder ID without serials, or nothing readable → never verified.
A 32-bit serial matches the low half of a 64-bit one. Only Verified (or NotRecorded) lets ArchiveX scan or re-associate on its own;
Different/Uncertain become the source state **IdentityMismatch** and wait for the user ("Use this storage" adopts what answers).
Sources registered before schema 8 have no record and **adopt** the identity at their first check — exactly the trust a schema-7
build gave the path, recorded once. No file is ever written to the user's storage.
**Consequences:** A recreated folder, a restored copy or a reformatted disk is not scanned until the user confirms; nothing is
marked missing meanwhile. Limits (documented in MULTI_STORAGE.md): two FAT volumes with the same serial and the same folder position
would be indistinguishable; servers that report no serial give no identity (the path is trusted, as before); volume GUIDs differ
between PCs (Phase 16 portability is out of scope).

### ADR-108 — Source states, bounded probes and monitoring without polling file contents
**Date:** 2026-11-21 · **Status:** Accepted (Phase 15)
**Decision:** A source has a state separate from its files' availability: Unknown, Available, Offline (volume absent), Unreachable
(network silent or timed out), AccessDenied, FolderMissing (the registered volume answers without the folder), IdentityMismatch,
Removed. `SourceStateRules.Evaluate` (pure, unit tested) maps a probe to a state and to the availability of the source's files:
Offline/Unreachable/IdentityMismatch → files Offline, AccessDenied → Inaccessible, FolderMissing → Missing — never Deleted, and
Missing only when the registered volume itself says the folder is gone. Whole-source changes run in short transactions of 5,000
locations with a set-based refresh of the items' derived availability (SQL equivalence with `Availability.Combine` tested over every
combination of up to three copies). Probes run on the thread pool with class timeouts (local 5 s, removable 10 s, network 15 s,
unknown = network) and join an unfinished call for the same folder (a hung share holds one thread). `StorageMonitor` compares the
drive-letter mask every 5 s (one call, no I/O): a change makes every local source due. Available sources are re-checked every 5 min
(network 2 min); unavailable shares back off 30 s → 10 min; unavailable local drives wait for a drive change or 10 min; at most 4
checks at once. A state change is recorded once in Activity (not on every check). Reconnection (verified) lifts Offline (and, after
AccessDenied, Inaccessible) back to Available at once and queues a normal-priority scan that reconciles what changed.
**Consequences:** Unplugging a drive with a million files makes them Offline in seconds (PERFORMANCE §19) without blocking the UI;
no device-notification window is needed. Device arrival is noticed within 5 s; a drive that comes back under the same letter
without the mask changing is noticed by the health check (≤ 5 min) or "Check now".

### ADR-109 — Drive-letter changes and overlap across path forms
**Date:** 2026-11-21 · **Status:** Accepted (Phase 15)
**Decision:** When a source's volume is absent, the local volumes mounted now are listed (`FindFirstVolume` +
`GetVolumePathNamesForVolumeName`); a volume with the same serial (or the same volume GUID) is probed at the source's path below its
mount point. A **Verified** match re-associates the source automatically (activity `source.relocated`, "auto"); an unverified one
is offered as a candidate ("Use the found location", with a confirmation). Relocation rewrites the root and records the old root;
the next scan first rewrites catalogued paths, directory keys and search documents in transactions of 2,000 locations (resumable:
rows still under the old root are found by key range), then scans normally — items, tags, collections and descriptions are kept, no
item is duplicated. A path already catalogued under the new root keeps its old path and becomes Missing at the next complete scan
(two items are never merged). Registration (and relocation) refuses a folder that is the same as, inside, or around a registered one
under any spelling: lexically, as Windows resolves both now (subst, mapped drives, junctions, 8.3), against the resolved path stored
for a source that is not connected, and by identity — the new folder's chain of (serial, folder ID) up to its volume root against
registered roots, and registered roots' chains against the new folder (UNC alias of a local folder, a volume mounted at two places).
**Consequences:** `subst` letters are not volumes, so automatic re-association needs a real volume (USB drives are); the user can
always relocate by hand. Removed folders keep their paths reserved until they are added again.

### ADR-110 — File-ID rename detection, native directory listing, pausable scans
**Date:** 2026-11-21 · **Status:** Accepted (Phase 15)
**Decision:** Directories are listed with `GetFileInformationByHandleEx(FileIdBothDirectoryInfo)` on one handle opened for listing:
the same metadata as the .NET enumerator plus each entry's 64-bit file ID, no per-file open, no cloud recall; file systems or servers
without that class fall back to the .NET enumerator. File IDs are stored and used **only on local NTFS** (FAT IDs are directory
positions, ReFS IDs are 128-bit, SMB servers may synthesise them). A known file that disappeared and a new file with the same ID on
the same volume and the same size and write time is a move/rename wherever it went; otherwise the Phase 3 heuristic applies
(unambiguous same name or same folder). Scans are pausable: at most every 2 s, at a directory boundary and after every pending batch
committed, the walk saves a checkpoint (folders still to list, rename candidates, inaccessible folders, counters; skipped above
10,000 folders / 5,000 candidates — an older checkpoint stays valid). A paused or interrupted job resumes with the **same scan
number**, so committed work counts as seen; a checkpoint from an older scan number is ignored.
**Consequences:** A file renamed *and* moved to another folder keeps its item, tags and collections on NTFS. Disconnect handling:
an error that may mean "the drive went away" (not ready, device gone, network name deleted, path not found …) is confirmed by a
bounded probe; the walk then stops and the files become Offline. Before reconciliation the root is probed again; only a walk over
the storage that is still there and still verified may decide what is missing.

### ADR-111 — Removing a folder that still has catalogued files
**Date:** 2026-11-21 · **Status:** Accepted (Phase 15)
**Decision:** Removing such a folder is an explicit, confirmed choice that shows counts first: the source becomes **Removed** at once
(hidden, never checked or scanned), and a `SourceRemoval` job moves the items whose only copies were there to ArchiveX Trash in
transactions of 1,000 (tags, collections, descriptions kept; restorable). Items with another copy keep it. The source row and its
location rows stay, so adding the same folder again brings the source back (same id); its items stay in Trash until restored. No
catalog record is deleted and no file is touched. Overlapping registrations are refused while a removed folder holds its paths.
**Consequences:** There is still no permanent deletion of catalog records anywhere in ArchiveX (milestone 19 owns destructive
operations).

### ADR-112 — Automation rules are data: Phase 12 conditions and six metadata actions, stored versioned and disabled
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** A rule is a condition plus at most 8 actions. The condition is a Phase 12 `SearchExpression` stored in the smart-collection
filter format (`SmartFilterJson` v2, the same parser, validation, Turkish/English syntax and SQL compiler as search); there is no second
query language and no expression evaluator. Actions are an allowlist of pinned kinds — add/remove tag, add to/remove from a **manual**
collection, set/clear favorite — each naming its target by id. `AutomationRules.definition_json` is versioned (v1); an unknown version,
action kind, property or malformed condition makes the rule *invalid*: listed with a reason, never run, never a crash. Rules are created
disabled; enabling records `enabled_utc`. Limits: 200 rules, 100-character names, 64 KiB definitions (schema CHECK).
**Consequences:** No action can touch a file, a path, a source registration, the vault, a smart collection's contents, names,
descriptions or embedded metadata; file operations stay with Phase 19's planner. Disabled rules can still be dry-run or run by hand.

### ADR-113 — Deterministic evaluation and conflict policy
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** Rules are ordered by `sort_order`, ties by rule id (UUIDv7, creation order). Every condition of a run is evaluated against
the item **as it was before the run touched it** (an item's facts are read once, in one read transaction per batch; actions only change
the item itself), so rules never see each other's effects within a run. Per item, the first rule (in that order) that claims a slot — tag
T, collection C, favorite — decides it; a later rule with the same value is a *duplicate*, one with the opposite value is a *conflict*,
recorded with both rules and actions (winner = higher precedence). A winning value equal to the current one is *already satisfied*.
Items are processed in ascending id order; the journal order is item, then precedence, then action order.
**Consequences:** The same catalog and rules give the same changes, conflicts and journal order every time (tested by randomized
equivalence and reordering tests). A rule that depends on another rule's tag sees it on the next run, not the same one. Conflicts are
always counted; at most 10,000 conflict rows per run are kept.

### ADR-114 — Dry run and real run are one code path; equivalence is tested, not assumed
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** Both are an `AutomationRun` job executing read batch → `AutomationPlanner.Plan` → commit. The only difference is inside the
commit transaction: a dry run writes `Planned` journal rows; a real run applies each change **only if the value is still the planned
"before"** (otherwise `Stale`, nothing written). A real run started from a dry run requires the same rule ids and versions (otherwise the
user must repeat the dry run) and is then compared with it (changes, conflicts and counts): `matches_preview` records the result, and a
difference is shown, never hidden. Runs use one "now" for the whole run and freeze their rule definitions in `rules_json`.
**Consequences:** Tests compare the full change and conflict sets of a dry run and a real run on the same state (random catalogs), and
check that a dry run changes no byte of the catalog facts. If the catalog changed in between, the real run applies the current plan
(metadata only, undoable) and reports the difference.

### ADR-115 — Reversible metadata journal and undo that never overwrites newer values
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** Each applied change is written together with its journal row (`AutomationChanges`: item, rule, action, target, before,
after, original membership time) and the run's counters and cursor in **one** `BEGIN IMMEDIATE` transaction of at most 500 items; a
failure rolls back changes and journal together. Undo (`AutomationRevert` job) processes applied rows newest first in batches of 500,
each in one transaction with its new state: the previous value is restored only while the slot still holds the value the run set;
otherwise the row becomes `KeptChanged` (changed since, by the user or another run) or `KeptGone` (item/tag/collection deleted). The run
ends `Reverted` or `Partial` with counts. Journal rows have no foreign keys to items or targets, so history survives deletions.
**Consequences:** Undo is idempotent (a second undo finds nothing applied), works after restarts, rule edits and rule deletion, and never
silently undoes a user's later change. Limitation: if the user removed and re-added the same tag after the run, the value equals what the
run set and undo removes it (no per-relation provenance). Journals are not pruned automatically (retention would remove undo data).

### ADR-116 — Triggers, schedules and the watcher only ask for ordinary jobs; no service, no backlog, no feedback loops
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** Triggers: a completed `FolderScan` (scope: that folder's items) or `ManagedImport` (scope: the items it imported) starts one
run per job, keyed `scan:<job>` / `import:<job>` (unique index): repeated signals, retries and the start-up catch-up (completed jobs of
the last 24 h without a run) never run the same event twice. Only rules enabled before the job finished take part. Runs never trigger
runs. Schedules (interval, daily, weekly, at start-up) are evaluated from the persisted last run with `ScheduleCalculator`: local
wall-clock times are recomputed with the current time zone (DST gaps run after the gap, repeated times once), an anchor later than now
(clock set back) is replaced by now, and a missed occurrence runs **once** at the next start. Schedules and the watcher request
`FolderScan` jobs at Normal priority: never for offline/unreachable/mismatched sources, never resuming a scan the user paused, deduplicated
per folder. Nothing runs while ArchiveX is closed; there is no Windows service or scheduled task.
**Consequences:** All Phase 15 protections (identity checks, offline handling, no false deletion, pausable scans) apply unchanged, because
the only thing automation can do to storage is ask for a scan.

### ADR-117 — Crash recovery of runs and undos
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** Runs and undos resume automatically (`ResumePolicy.Automatic`, lock `automation`, so they never overlap). The run's cursor
(last item id of the committed batch, an "end" sentinel after the last) moves in the same transaction as the batch; a commit whose
expected cursor no longer matches is ignored, so a resumed or duplicated job never applies a batch twice, and a finished run is never
executed again. At start-up `ReconcileRunsAsync` closes runs whose job was cancelled, failed or is gone, re-queues triggered runs that
never got a job, and closes manual runs that never started. Undo state lives in the journal rows themselves.
**Consequences:** Tested by in-process termination at each commit point (before/after a batch, after the last batch, during undo),
by real `Process.Kill` of the crash helper at the same points, by an injected failure inside a batch, and by duplicated jobs.

### ADR-118 — FileSystemWatcher is a hint source tied to Phase 15 storage states
**Date:** 2026-11-21 · **Status:** Accepted (Phase 14)
**Decision:** Watching is opt-in (library setting `automation.watch.enabled`, off). Only sources that are enabled, not removed, Available
with a recorded identity, not being relocated and on fixed (or subst) storage are watched — at most 64, one watcher each (64 KiB buffer,
subfolders). Removable drives are not watched (an open directory handle blocks safe removal) and network shares are left to schedules.
Events are only counted per folder (no event list, so memory is constant); a scan is requested when the folder has been quiet 5 s, or at
the latest 60 s after the first event, at most once per 30 s per folder. Buffer overflow, any watcher error, and every (re)start of a
watcher (start-up, reconnection, restart after an error) mean coverage is uncertain and request a scan. A source that becomes
unavailable or changes path is no longer watched under the old path; failed registrations back off from 1 to 10 minutes.
**Consequences:** A watcher event can never mark anything missing, deleted or renamed; the scanner decides, with its identity checks.
Watching a folder costs one handle and a kernel buffer; changes on unwatched storage are found by scheduled or manual scans.

### ADR-119 — Random device identity bound to the Windows user with DPAPI, kept outside the catalog
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** Each installation (data folder) has a device identity: 128 bits from the operating system's CSPRNG, a user-editable label
(default: the computer name, shown to other devices and written into packages) and a persisted export sequence, in
`<data>\device\identity.json`. No hardware, serial number, MAC address or account is used. The file contains a *binding* — 32 random bytes
protected with DPAPI (current user, fixed entropy) and their SHA-256 with the id. If the binding cannot be unprotected (the folder was
copied to another account or PC) the identity is *copied*; if it does not match, *damaged*. Either way export, import, pairing and
receiving are blocked until the user creates a new identity; the old id is kept in `PreviousIds` and the LAN key and pairings are
deleted. The device folder is not part of catalog backups.
**Consequences:** Two copies of one data folder never act as one device; a restore never resurrects an old identity or revoked pairing; a
package whose origin is this device or a previous identity of it is refused. Reinstalling with the same data folder keeps the identity. A
user moving the data folder to a new PC must renew the identity there (documented). The computer name in the default label is visible to
paired devices and in packages (PRIVACY.md); the user can change it.

### ADR-120 — Portable metadata package: ZIP of streamed JSON Lines and a manifest; integrity, not authentication
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** The interchange format is `.axmeta`: a ZIP with `records.jsonl` (one JSON object per line, in a fixed order: tags,
collections parent-first, folders, items by id, tombstones by kind and id) and `manifest.json` (format and minimum reader version, package
id, origin device and label, sequence, catalog schema, categories, counts, SHA-256, bytes and lines of the records). Writing streams the
records and computes the hash on the fly; the export is written to a temporary file, read back completely and renamed. Reading is strict:
exactly two entries, bounded declared and actual sizes, the version check before any record, typed field parsers (no polymorphic
deserialization), value rules shared with the catalog, references and order verified, counts and hash compared at the end. A full
validation pass runs before anything changes. A raw SQLite copy was rejected (local paths, jobs and caches, schema-specific, not mergeable).
**Consequences:** Constant memory in the number of items (definitions are bounded at 500,000). The checksum detects truncation and damage
but does not prove who wrote the package; over the LAN the authenticated sender must be the package's origin. Compatibility rules:
PORTABLE_FORMAT.md §5 and §7.

### ADR-121 — Three-way sync model with stored bases, deterministic planner, one code path for review and apply
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** Records keep their logical ids across devices. For every synchronized field the catalog stores the last agreed value
(schema 10: `SyncItemState` per item — hashes for name and description, favorite, tag and manual-collection id lists, origin, origin
sequence and a *seen* map; `SyncObjectState` per tag/collection definition). Packages carry the exporter's bases. Comparison (`ThreeWay`):
equal → nothing; one side equal to a known base → the other side wins; both or neither → conflict, except that when both are known bases the
seen maps decide when one side has already incorporated the other's agreement. Sets merge element-wise against a common ancestor (the
base received from the same device, or the exporter's base when it came from this device). Set fields are compared only over the package's
tags and collections. An older package from the same device (lower sequence than the one that set the base) changes nothing. Tombstones are
written by triggers on every deletion. The same `ImportPlanner` runs the analysis (records conflicts, changes nothing) and the apply (reads
the stored decisions; a record whose local value changed since the review is left alone and counted). Timestamps never decide.
**Consequences:** No silent loss: anything that is not provably one-sided is shown as a conflict and needs a decision ("keep local" also
moves the base so the same package does not ask again, "skip" asks again). Results are deterministic for the same inputs and decisions
(tested with repeated and reverse-order imports and identical libraries). Version vectors are kept per item only (not per field): a field
that was skipped keeps an older base — the result is an extra conflict, never a lost edit. Item tombstones only offer a move to the Trash.

### ADR-122 — Export scope, privacy categories and dependency expansion by definitions only
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** The selection uses the Phase 12 query model (scope filter, explicit ids) plus exclusions (folders, file types, collections
with their sub-collections, unavailable items), trash excluded. Categories are explicit: descriptions, favorites, tags, collections, smart
collections, folder-relative locations and deletions by default; full folder paths, media facts, photo locations and extracted text only
when chosen, marked private in the UI, with counts in the preview. Locations are always relative to a registered folder; the folder's
absolute path only with *full folder paths*. Dependencies add definitions (tags and manual collections used by the selection, ancestors,
references of smart collections), never items. Export is two bounded passes (references, then records) over the primary-key index.
**Consequences:** A partial export is marked partial and cannot delete anything on import. Local-only state (jobs, caches, histories,
journals, settings, absolute paths by default) never leaves the device. Measured cost: PERFORMANCE.md §21.

### ADR-123 — Import: private verified copy, review, folder mapping by lookup only, metadata-only entries, deletions opt-in
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** Opening a package copies it into `<data>\sync\imports\` (owned folder), hashes and validates it and records an import
(`SyncImports`) before the analysis; apply re-checks the copy's SHA-256. Matching order: same id, recorded match (`SyncIdMap`), aliases,
a user-mapped folder (`SyncSourceMap`: lookup of the catalogued path `localRoot + relative path` with equal size — never a scan, never a
registration), a unique SHA-256 (option), else a metadata-only entry (option). Metadata-only entries have no `FileLocations` (presence None,
availability Unknown); their foreign locations live in `SyncForeignLocations`; media facts and extracted text are written only for them
(local copies are analysed locally; imported GPS only if the local "store locations" setting is on; text kept while no copy exists).
Apply runs in batches of 500, each one transaction with the cursor; an interrupted apply resumes. Incoming deletions of unchanged
records are applied only with the "Apply deletions" option (items → Trash).
**Consequences:** Foreign paths are never trusted or touched; a package cannot cause a scan, an access to another drive or a share, or a
permanent deletion. The database check reports metadata-only entries separately. Limitation: an entry created without a mapping is not
merged with an item a later scan creates for the same file.

### ADR-124 — Opt-in LAN transport: no listener unless the user starts a session, no discovery, fixed operation allowlist
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16; supersedes the "no network calls" statement of ARCHITECTURE §8 for this feature)
**Decision:** LAN transfer is off by default (`LanTransferEnabled`). Enabling it opens nothing. A receiving session (user-started, 1–60
minutes) binds one `TcpListener` (IPv6 dual-mode on all interfaces, or loopback only) on a port Windows chooses, accepts at most 4
connections and closes on expiry, stop, disable, identity reset and shutdown. Outgoing connections are made only for a user's pairing,
metadata send or file send, to an address the user typed. No broadcast, mDNS, UPnP, relay, port forwarding or firewall rule. Protocol:
TLS (ADR-125), then length-prefixed frames (≤ 256 KiB + 64), control messages as small JSON objects with fixed fields; after `Hello` a
paired device may only offer a metadata package (→ inbox, never imported automatically, the package origin must equal the authenticated
peer) or a file transfer (→ receiver approval, ADR-126). Timeouts on every read; one operation at a time per connection; offers are
declined when the Devices & sync page is closed.
**Consequences:** With LAN transfer disabled or idle, ArchiveX has no listening socket (tested against the OS table). The attack surface
while receiving is the TLS handshake and two offer types; nothing can read files, list folders, query the catalog or run code. Windows
Firewall may prompt once; on networks marked public the receiver may be unreachable (accepted, documented). The protocol version is
negotiated (`min`/`max` in `Hello`).

### ADR-125 — Pairing with pinned device keys and a six-digit code compared on both devices
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** Each device has an ECDSA P-256 key with a self-signed certificate (`CertificateRequest`), stored DPAPI-protected as PKCS#12
in the device folder and never installed in a certificate store. TLS 1.2/1.3 with mutual certificates; trust is the pinned SHA-256 of the
peer's SubjectPublicKeyInfo — CA chains are not used, so chain/name errors are expected and ignored, while an unpinned key is refused.
Only during a session that allows pairing (≤ 3 attempts) is an unknown key accepted, and only for the pairing exchange: commitment
`SHA-256(nI)` → `nR` → reveal `nI` → both compute `SHA-256(label, pinI, pinR, nI, nR, idI, idR) mod 10^6`; both users must confirm that the
codes match; then each side pins the other's key with id and label. Revocation removes the pin (open connections close); key renewal and
identity reset remove all pairings. Same-identity peers are refused.
**Consequences:** A man in the middle must make two independently derived codes equal without being able to choose its keys after seeing
the other nonce: success probability 10⁻⁶ per attempt, ≤ 3 attempts per session. No custom cryptography (SChannel TLS, ECDSA, SHA-256,
CSPRNG, DPAPI). Pairing is not end-to-end beyond TLS: a compromised paired device can offer packages and files, which still need review
and approval.

### ADR-126 — Physical transfer: plan, two approvals, staging, SHA-256 verification, no-overwrite finalize, journaled recovery
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** The sender plans (copy selection, on-disk checks, SHA-256 per file; plan checksum over id, files, sizes, hashes) and the user
approves the preview. The receiver validates the offer (plain names, sizes, hashes, plan checksum), asks its user (files, size,
collisions, free space, policy) and requires an existing, non-link folder outside the data folder with enough space. Bytes go to
`<dest>\.archivex-incoming-<id>\<n>.part` (owned folder); every 8 MiB the part is flushed and its length journaled. After the last byte the
staged file is hashed from disk; only a match is renamed (by handle, never replacing) to the first free name and recorded as a referenced
copy — of the named item when it exists (metadata-only entries become real), else a new item — with the verified hash. Journal states per
file: Pending, Transferring, Received, Verified, Finalized, Registered, Failed, Skipped. Resume = the same plan offered again (sender reloads
it from its journal), approved again, continuing at journaled offsets (later bytes truncated). Start-up recovery: Verified → verified
again → finalized → registered; Finalized → registered if the hash still matches; unverified data never leaves the staging folder.
**Consequences:** No file is copied without both approvals; sources are never deleted or moved; a cancelled or failed transfer never
appears as a file; a crash at any stage either completes safely or leaves resumable, invisible staging data (tested at every stage). This is
not Phase 19's general file-operation engine (no moves, no deletes, no renames of existing files).

### ADR-127 — Separate version domains: catalog schema, portable format, LAN protocol, transfer checkpoints
**Date:** 2026-11-21 · **Status:** Accepted (Phase 16)
**Decision:** Schema 10 (migration `0010_device_sync.sql`, additive) follows ADR-056. The portable format has `formatVersion` and
`minReaderVersion` (1/1). The LAN protocol is negotiated per connection (range 1–1). Transfer checkpoints are journal rows (format 1); a
change is a schema migration. None of these versions has to equal another.
**Consequences:** A newer build can keep exporting packages older builds read; a schema change does not invalidate packages; two devices
with different builds can still pair while they share a protocol version.

### ADR-128 — Plugin contract: one dependency-free SDK assembly versioned by contract major.minor
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Context:** Plugins need a stable surface that does not move with every ArchiveX release and does not drag in WinUI, SQLite or internal
services.
**Decision:** `ArchiveX.Plugin.Abstractions` (net10.0, no package or project references) holds the only public types: `IArchiveXPlugin`,
`IPluginContext`, the two extension interfaces, `CatalogItem`/`ItemLabels`/`ExportInfo`, the permission and extension-type names and the
limits. `PluginContract` is 1.0. A plugin declares `"contract": "M.m"`; it runs when M equals the host major and m is not newer than the
host minor. Additions bump the minor; anything a plugin could rely on that changes or disappears bumps the major (old majors stay in
`PluginCompatibility.SupportedMajors` while they are still hosted; none is deprecated today). The assembly's `AssemblyVersion` is
`Major.0.0.0` (exempt from the central version policy, test-enforced). Unknown manifest fields, permissions and extension types are
refused, not ignored.
**Consequences:** Plugins built for 1.0 keep binding to every 1.x host. Incompatible plugins are listed with a sentence that names both
versions and are never started; start-up never depends on them.

### ADR-129 — Manifest and package: strict JSON manifest v1 in a ZIP, static inspection, private copy
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Decision:** A plugin is a `.axplugin` ZIP with `archivex-plugin.json` (manifest version 1) at its root. The parser is a bounded
`JsonDocument` reader (64 KiB, depth 8, no comments or trailing commas, duplicate and unknown fields refused, every value typed, display
text without control or direction characters); it never names a CLR type to create in ArchiveX. Ids are lower-case dotted names; ids
starting with `archivex` are reserved because no first-party plugin exists and a look-alike would only help impersonation. Packages:
≤ 64 MiB, ≤ 256 entries, depth ≤ 4, conservative names (no `..`, roots, drives, `:`, backslashes, device names), allowed types `.dll .pdb
.json .txt .md .xml`, no copy of the SDK, sizes counted while decompressing (entry ≤ 32 MiB, total ≤ 64 MiB, ratio ≤ 100 for entries over
1 MiB). The picked file is copied into `plugins\staging` before inspection; installation uses that copy and re-verifies its SHA-256,
every extracted file's hash and the tree (no links).
**Consequences:** Nothing in a package runs before the user enables it; a file swapped after the preview cannot be installed. Publisher
names are claims (shown as "stated, not verified"); there is no signing infrastructure (ADR-133).

### ADR-130 — Isolation: every plugin out of process in its own AppContainer; no in-process plugins
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Context:** An interface handed to in-process .NET code is not a security boundary: such code can use reflection, P/Invoke, the file
system and the network with ArchiveX's full authority. The decoder worker (ADR-099) runs at Low integrity, which can still read the
user's files.
**Decision:** Plugins run only in `ArchiveX.PluginHost.exe` (references nothing but the SDK), one process per session, started in an
AppContainer created for that plugin and data folder (`ArchiveX.Plugin.<hash>`), with **no capabilities**, inside a job object (kill on
close, 512 MiB commit per process, active-process limit, UI limits), child processes blocked, extension-point DLLs and remote image loads
disabled, three inherited handles, a minimal environment and `DOTNET_EnableDiagnostics=0`. The AppContainer SID is granted read/execute
on the plugin's package folder and modify on its data folder. A copy of the public host binaries under `plugins\runtime\<hash>` is
readable by all AppContainers, because the install folder of an MSIX cannot be granted. The media worker is not reused. A trusted
in-process mode was evaluated and **not implemented**: ArchiveX ships no first-party plugin that would need it, and offering it would
turn "trusted" into a user-facing switch for full authority.
**Consequences:** OS-enforced and verified by tests from outside and inside the process: no network (loopback included), no access to the
user's files, the catalog, the vault, the registry file or other plugins' data, no child processes, Low integrity. Residual: whatever any
AppContainer may read (system folders, `Program Files`, the public host copy), CPU time, DNS name resolution (not separately verified),
the kernel attack surface (docs/PLUGIN_SECURITY.md §8).

### ADR-131 — Plugin host protocol v1: anonymous pipes, closed operation set, ArchiveX validates everything
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Decision:** Frames `AXPH`, version 1, operation, request id, length; requests ≤ 16 MiB, answers ≤ 32 MiB, JSON of fixed DTO types
(source-generated, depth 8, unmapped members refused). Operations: Hello (version and process id, which must match), Initialize,
Classify, ExportBegin/Items/End, Cancel, Shutdown. Deadlines: start 15 s, initialize 10 s, call 30 s; a cancel gets 2 s of grace; then the
process is ended. Any framing, id, operation or JSON violation ends the process. Answers are validated in ArchiveX
(`PluginOutputValidator`) before anything is stored or written: ids from the request only, at most 16 labels of at most 64 characters,
no control or direction characters, export text at most 4 Mi characters per piece and 256 Mi per export, no NUL, well-formed UTF-16.
**Consequences:** The host is treated like the decoder worker: untrusted output, bounded input, ended rather than trusted. A plugin that
writes to the console cannot corrupt the stream by accident (console output is discarded); deliberate stream writes end it.

### ADR-132 — Lifecycle: install disabled, enable with a trial start and explicit grants, no silent permission growth
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Decision:** Plan → inspect → validate → preview → approve → stage → verify → register **disabled with no grants**. Enabling is a
separate action with an explicit grant set (every required permission, any declared optional ones) and a trial initialization in the
restricted host; a plugin that fails it stays disabled. Updates need a newer version of the same id from a local package; grants are kept
only where the new manifest still declares them, new permissions are never granted, a new required permission leaves the plugin disabled
until reviewed; the old version is deleted only after the registry names the new one, and a failure leaves the old version untouched and
is recorded. Disable and revocation end the plugin's host at once (running calls fail as "disabled"). Removal persists its intent, ends
sessions, deletes the code and, on request, the data (folder and labels) and the AppContainer profile; a removal that cannot finish is
recorded and completed at the next start. Start-up recovery deletes staging leftovers, unnamed version folders and pending label runs.
Runtime states (starting, running, stopping) are never persisted. Three failures within 10 minutes quarantine an enabled plugin (it is
disabled until the user enables it again), which bounds restart storms.
**Consequences:** Discovery and start-up never run plugin code. Nothing is enabled as a side effect of installing, updating, restoring a
backup or importing metadata.

### ADR-133 — Permission enforcement at the ArchiveX boundary; four narrow permissions; identity is a claim
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Decision:** Permissions (contract 1.0): `catalog.items.read`, `catalog.tags.read`, `labels.write`, `export.write`. No full-access,
file-content, path, GPS, network or database permission exists. `PluginGate.Check` decides every session and every call in ArchiveX:
installed, enabled, not quarantined or awaiting approval, compatible, extension declared, each needed permission declared **and**
granted. What a plugin receives is shaped by the grants (tags removed without `catalog.tags.read`; paths, content, descriptions and GPS
are never part of `CatalogItem`). Refusals are logged and recorded (redacted). Publisher names are shown as unverified claims; package
integrity (SHA-256 of every file) is checked before each start, which detects changes, not authorship.
**Consequences:** A plugin cannot use a capability it did not declare or the user did not grant (tests at the real boundary). Because the
host is OS-restricted, a plugin cannot reach around the SDK either: enforcement does not rest on the plugin's cooperation.

### ADR-134 — Plugin state outside the catalog; plugin data in per-plugin folders
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Decision:** Installed plugins, grants, file hashes and failure history live in `<root>\plugins\registry.json` (atomic replace, `.bak`;
a corrupt file is set aside and the backup is used; with neither, no plugin is registered, which is the safe side). Code in
`plugins\packages\<id>\<version>-<hash>\`, data in `plugins\data\<id>\` (only that plugin's AppContainer may write there; a 256 MiB limit
is checked after each session and a plugin over it is quarantined), staging in `plugins\staging\`, the host copy in `plugins\runtime\`.
Disable and update keep data; removal keeps it unless the user asks; data of "removed, data kept" plugins can be deleted later. Uninstalling
the MSIX does not touch the data root (ADR-055), so plugin folders survive like the rest of the user data.
**Consequences:** Restoring a catalog backup never re-enables or re-grants anything. One plugin's removal cannot delete another's data.

### ADR-135 — Two extension points: metadata classifier (labels, schema 11) and metadata exporter (user-chosen file)
**Date:** 2026-11-22 · **Status:** Accepted (Phase 17)
**Decision:** Classifier runs are a persistent job (`PluginClassification`, one per plugin, not retried, started over after an
interruption) over keyset pages of 500 items; validated answers become pending rows of a label run; completing the run is one transaction
that makes it current and deletes the previous run (`PluginLabelRuns`/`PluginLabels`, schema 11, additive, cascade on item deletion, one
current run per plugin through a unique partial index). Labels are not tags: they never change core metadata or files, are shown with the
plugin id and go with the plugin's data. Exports: the user picks scope and destination; text is validated and written to a temporary file
next to the destination, which replaces it only when complete. Search, automation-condition and media-metadata extensions were evaluated
and deferred: each needs its own query, determinism or decoder-isolation design and the milestone does not require them.
**Consequences:** A failing classifier leaves exactly the labels of the last complete run; a failing exporter leaves the destination as it
was. The catalog works unchanged without any plugin.

### ADR-136 — Focus management: platform defaults plus three explicit repairs
**Date:** 2026-11-22 · **Status:** Accepted (Phase 18)
**Context:** The keyboard walk showed focus landing on the Back button after a system picker, after Ctrl+, / Alt+Left / an in-page link,
and invisible tab stops on every plain ItemsControl.
**Decision:** Keep WinUI's focus behaviour (dialogs focus their first field or their default button, return focus to the invoker; sidebar
navigation keeps focus in the sidebar) and repair only what it gets wrong in ArchiveX: (1) `WindowContext` gives focus back to the control
that opened a picker, deferring until it is enabled again when the work it started disables it, unless the user moved focus meanwhile;
(2) a navigation that started while focus was inside the page moves focus to the first focusable element of the new page; (3) an implicit
style turns `IsTabStop` off for plain `ItemsControl`. Background refreshes never set focus. No focus-tracking service, no per-page focus
code.
**Consequences:** Keyboard and screen-reader users keep their place after pickers and shortcuts. A page whose first control is not the
natural start would need its own `XYFocus`/tab order (none found). Covered by the walk, not by an automated WinUI test.

### ADR-137 — Accessibility testing: static rules in CI, Axe.Windows and UIA walks on the desktop
**Date:** 2026-11-22 · **Status:** Accepted (Phase 18)
**Context:** The milestone asks for automated scans with no errors on every page. WinUI 3 UI cannot run headless in CI.
**Decision:** Three layers. (1) `XamlAccessibilityTests` (CI): names for every interactive control, explicit names for icon-only buttons,
no hard-coded text, no duplicate names on a page, focus visuals never disabled, no ItemsControl tab stops. (2) Axe.Windows 2.4.2 (the rules
engine of Accessibility Insights for Windows, MIT, approved by the owner as a developer-tool dependency) in `tools/ArchiveX.AccessibilityScan`,
driven by `scripts/accessibility/Invoke-ArchiveXAccessibilityScan.ps1` against a running development build with an isolated data folder.
(3) Scripted UI Automation walks (tab matrix, keyboard workflow, pseudo-localization). View-model tests check what the UI is given
(names, announcements) and are labelled as stand-ins, not WinUI tests. The tool is not in `ArchiveX.sln` and is never packaged.
**Consequences:** CI catches regressions in the XAML and resources; desktop scans must be run by hand before a release (RELEASE_CHECKLIST).
Axe.Windows reports errors only (no warnings via its API) and only the current UI tree.

### ADR-138 — Screen-reader announcements through UIA notifications, rate-limited
**Date:** 2026-11-22 · **Status:** Accepted (Phase 18)
**Decision:** View models call `IAnnouncer.Announce(text, Status|Important, activity)`; the app raises a UI Automation `NotificationEvent`
on the window content (`MostRecent` for status, `ImportantAll` for important). `AnnouncementThrottle` drops a repeat of the same text within
3 s and limits status announcements to one per activity per 1.5 s, speaking only the newest text of a burst; important announcements are
never deferred. Announced now: search outcome (count or no results) and InfoBar messages that change while the bar is open (WinUI already
announces an InfoBar when it opens). Progress percentages are not announced. The text is never logged. Live regions (`LiveSetting`) stay
only where a visible text changes in place (selection count).
**Consequences:** Outcomes reach screen readers without moving focus. Whether a given screen reader speaks notifications depends on it
(Narrator does; not verified with Narrator in this phase).

### ADR-139 — Resource fallback: MRT default language, then a visible key
**Date:** 2026-11-22 · **Status:** Accepted (Phase 18)
**Decision:** A key missing in one language falls back to en-US through MRT. A key missing everywhere shows `[Key]` and logs a warning;
it never throws. Tests make both cases fail before a release (parity, enum-derived keys, code keys in App and Presentation). Error texts
from lower layers go through `ErrorText`; user-facing problem codes get one resource each (`Sync_Problem_*`).
**Consequences:** A missing translation is visible in development instead of silently English or blank; users of a shipped build never see
a crash because of a string.

### ADR-140 — Pseudo-localization as a development build, not a language
**Date:** 2026-11-22 · **Status:** Accepted (Phase 18)
**Decision:** `PseudoLocalizer` (bracketed, accented, +40 %, format items untouched) writes `artifacts/pseudo-localization/tr-TR/Resources.resw`;
`-p:ArchiveXPseudoLocalization=true` builds the app with it in place of the Turkish resources (the swap happens in a target because the SDK
adds default PRI items after the project body). Choosing Türkçe in such a build shows pseudo text. The build refuses to package; no pseudo
language is registered, no code path exists in normal builds. A walk compares every UI Automation name against the brackets; a unit test
pseudo-localizes and formats every resource.
**Consequences:** Hard-coded text and fixed-width layouts show up in the real app without a user-visible test language. The walk covers the
states it opens; resources-only states rely on the static tests.

### ADR-141 — Right-to-left languages: feasible, not implemented
**Date:** 2026-11-22 · **Status:** Accepted (Phase 18, assessment only)
**Assessment:** WinUI mirrors layout when `FlowDirection=RightToLeft` is set on the window content (NavigationView, grids, stack panels,
scroll bars, dialogs and text alignment follow). Work an RTL language would need: (1) set `FlowDirection` from the resolved language at
startup (one place: `LanguageSetup`), (2) review about 30 directional glyphs (back/forward, chevrons, sort arrows, preview next/previous —
Segoe Fluent glyphs do not mirror themselves; use `MirroredWhenRightToLeft` icons or swap glyphs), (3) the preview's left/right keys and
image panning, (4) fixed margins in about a dozen templates that assume left-to-right, (5) **bidirectional paths and file names**: paths
must stay LTR runs inside RTL text (wrap in LRI…PDI isolates when composing), while Phase 9's rule stays — bidi controls *inside* untrusted
names are shown as markers, never applied, (6) mixed Arabic/English sentences with format items need isolates around arguments,
(7) numbers and dates already follow the culture, (8) keyboard navigation in mirrored layouts (arrow-key meaning in grids and the sidebar),
(9) tests: an RTL pseudo-locale (for example `qps-plocm`-style mirrored pseudo text) and RTL screenshots. Estimate: about two to three weeks
of development plus a native-speaker review per language.
**Decision:** No RTL language and no RTL code in Phase 18. The localization infrastructure (one resource file per language, keyed
`x:Uid`, culture formatting, pseudo-localization) does not block it.
**Consequences:** Adding Arabic or Hebrew later is a project of its own with the steps above; nothing in ArchiveX claims RTL support.

### ADR-142 — CI runs on pull requests and on demand, not on every push to `main`
**Date:** 2026-11-27 · **Status:** Accepted
**Context:** On the private-repository Windows runner a CI run takes about 30 minutes (the full suite alone about 27; locally about 2),
Windows minutes count twice, and each run uploads a ~63 MB package. Documentation-only pushes started full runs, and the artifact
storage quota was exhausted (run 46052986820 failed at upload after build and tests had passed).
**Decision:** `build.yml` runs on pull requests, except those changing only `docs/**` or Markdown files, and on demand
(`gh workflow run build.yml --ref <branch>`); pushes to `main` no longer start a run. Uploaded artifacts are kept 3 days instead of 14.
Developers run the suite or the release script locally before pushing; a phase is still recorded with a CI run (on its branch, its
pull request or `main`, started on demand).
**Consequences:** A direct push to `main` is not verified by CI unless a run is started for it. To be revisited when the repository
becomes public after Check #2 (larger free runners, no minute or artifact quota).

### ADR-143 — File operations: plan → preview → approve → execute → verify → record, on the job engine
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19)
**Context:** Phase 19 adds the first ArchiveX operations that change the user's files. The milestone asks for an operation planner, an
operation journal with per-step state for resume or compensation, and previews that match the executed result.
**Decision:** `FileOperationPlanner` (Application) turns a request into one row per file with the action it will take or the reason it will
not (`OperationIssue`), probing the disk and the catalog but changing nothing. `FileOperationService` stores the plan (schema 12,
`FileOperations` + `FileOperationItems`) as `Planned`; the preview shows those stored rows; approval flips the plan to `Approved` and
queues one `FileOperation` job (kind 15) that executes exactly those rows and nothing else. A discarded plan is deleted; an unapproved plan
is refused by the executor. The job holds the scan lock of every source folder it reads or writes and one global `file-operations` lock
(two plans never race for a destination name), resumes only on the user's decision after a crash (`ResumePolicy.UserDecision`, the
drive may be gone) and is never retried automatically (`MaxAttempts = 1`). The planner and service are registered by the Storage layer,
with the Windows primitives they need, so a composition without that layer cannot change files. The result is recorded as one activity
row under the existing `Job` category: `ActivityLog.category` is CHECK-limited to 0–10 (schema 4) and rebuilding that table for a new
category was not worth the risk.
**Consequences:** The preview is the plan; there is no second planning step at execution time. Conditions that change between preview and
execution are re-checked per row and end that row (skipped, failed or kept), never as an overwrite. One file operation runs at a time.

### ADR-144 — Phase 19 scope and ownership semantics (milestone over brief)
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19)
**Context:** The implementation brief listed rename, undo/redo, permanent deletion, automation integration and more. The authoritative
milestone (Phase 19 in `docs/MILESTONES.md`) lists relocation, copy/move planning, comparison, duplicate review, previews, journals,
recovery, checksum verification, batch progress, permission/storage error handling and background hashing; bulk rename and undo/redo are
Phase 20, file-move rule actions are optional.
**Decision:** Phase 19 offers three operations and one read-only tool. **Copy** — referenced or managed (vault) files to any ordinary
folder outside ArchiveX's data and vault; originals are only read; a copy inside a registered folder becomes a further location of the
same item (never a second item), a copy elsewhere is not catalogued. **Move** — referenced files only, into a registered, available,
writable folder, so they stay in the library with their item, tags, collections and favorites. **Recycle Bin clean-up** — extra copies of
duplicates (referenced only), each re-hashed with a copy that stays; the last copy of any content is never removed; an item left without a
copy goes to ArchiveX Trash. **Compare** — two items' metadata and, by SHA-256 of both files read now, their content. Not in Phase 19 and
not offered: rename (Phase 20 rename engine), undo/redo of finished operations (Phase 20 command model), Replace on conflict, permanent
deletion of any user file, secure erase, editing contents, file-moving automation actions, plugin access, sync. Managed vault blobs are
never moved or deleted by file operations; the vault keeps its own trash and retention.
**Consequences:** "Remove from ArchiveX" (Trash) and "send to the Recycle Bin" stay separate actions with separate words in the UI. The
brief's rename, undo and permanent-delete items are deliberately left to Phase 20 or rejected; the acceptance matrix records them as not in
scope.

### ADR-145 — Commit semantics: verified staging, handle-based rename, Recycle Bin only, group commits
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19)
**Decision:** A copy is streamed (1 MiB pooled buffer, source opened with read sharing only, so no writer can change it meanwhile) into
`<destination folder>\.axop-<operation>-<row>.tmp` while SHA-256 is computed; the file is flushed to disk, re-read independently and
compared; only then the journal records `Prepared` (hash and the staging file's id), and the staging file is renamed to its final name
through its own handle without replace. Same-volume moves are one handle-based rename (`NtSetInformationFile`, no replace, no copy
fallback), decided by equal volume serial **and** equal volume path; a local path and the same disk reached through a share or `subst`
count as different (copy and verify — the safe direction). Cross-volume moves: copy as above → `Committed` (destination file id) → the
destination re-checked as ArchiveX's own and the source re-checked unchanged (size, write time, file id) → Windows Recycle Bin
(`SHFileOperation`, `FOF_ALLOWUNDO | FOF_WANTNUKEWARNING`, on a single-threaded apartment thread) → source verified gone → `SourceRemoved`
→ catalog. The Recycle Bin is used only on local fixed drives with a Recycle Bin and shell-length paths; elsewhere the original is kept
(`SourceKept`, shown in the preview) — ArchiveX never deletes a user file permanently. If Windows asks to delete permanently (too large for
the Recycle Bin) and the answer is no, the original is kept. Metadata policy: content, last-write time and the Mark-of-the-Web zone travel;
creation time, attributes, ACLs and other streams do not. Copies and same-volume renames share journal transactions in groups of up to 64
rows (64 MiB for copies); every row keeps its own steps, so recovery is unchanged by grouping.
**Consequences:** A verified copy exists before any source is touched; atomicity across volumes is not claimed (both copies exist between
commit and recycle, by design). Small-file copy throughput is bounded by the per-file flush and re-read (PERFORMANCE §24).

### ADR-146 — Recovery and roll-back from the journal
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19)
**Decision:** Each row records `Pending → Prepared → (Committed) → (SourceRemoved) → Done`; a step is written only after its effect is
complete on disk, or, for `Prepared`, before the one effect it announces. Resume re-checks every recorded fact: a staging file is
re-hashed, a committed destination must have the recorded file id (and, after a restart, the recorded SHA-256) before the source is
touched, a source that is gone while its verified copy exists is treated as recycled. Roll-back undoes only provable ArchiveX work:
uncommitted staging files are removed; a committed copy is removed only when its file id and SHA-256 are ArchiveX's and (for a move) the
original is still in place; a same-volume move is renamed back when the old path is free; a row whose original is already in the Recycle
Bin, or whose destination is now the only copy, is finished forward (recorded at its new place) — never neither. Anything the journal and
the disk disagree about becomes `Blocked` (nothing deleted, shown for review). A database failure after a file effect leaves the row at its
last durable step (never reported done) and the next run applies the catalog change.
**Consequences:** "Exactly once" is not claimed for the file system; each side effect is idempotent or guarded by identity, which the
process-kill tests demonstrate at every step. Finished operations are not undone (Phase 20).

### ADR-147 — Links, reparse points and identity in file operations
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19)
**Decision:** A destination folder that is a link, junction or mount point is refused at planning ("choose the folder it points to") and
re-checked per row (a folder swapped for a link after the preview fails the row). Destinations inside the data folder or vault are refused
as written and after resolution. Sources that are links or folders are skipped; cloud placeholders and other non-link reparse points are
reported as not available (never recalled). Every probe, open, rename and delete goes through a handle opened with
`FILE_FLAG_OPEN_REPARSE_POINT`; renames and roll-back deletes check the file id read through that same handle. Comparisons of folders use
`PathPolicy` component rules and resolved paths, never a raw string prefix.
**Consequences:** Remaining time-of-check/time-of-use windows: the destination folder's path (not a handle) is used to create staging
files, and the Recycle Bin call takes a path (the shell has no handle API) — between the identity re-check and the shell call another
program could replace the source. Both windows are small and the outcomes are bounded (a staging file in a swapped folder is ArchiveX's
own; a replaced source would go to the Recycle Bin, restorable). Documented in FILE_OPERATIONS §8.

### ADR-148 — Security boundaries of file operations
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19)
**Decision:** Only the UI's explicit plan → preview → approve flow reaches file operations. Plugins (SDK, host, Application and
Infrastructure plugin code), automation (rules keep their six metadata actions) and device sync reference none of the file-operation types
(architecture test). The file-system contract has no overwrite, no recursive delete and no permanent delete except `DeleteOwnFile`, which
refuses links and files whose id is not the one ArchiveX recorded. Tests never use the real Recycle Bin: a test file system moves
"recycled" files into a folder of the test directory and refuses any path outside it. Background hashing (carried over from Phase 6) is an
opt-in library setting (`integrity.background_hashing`, off by default) that only queues the existing read-only duplicate analysis at
maintenance priority, at most daily.
**Consequences:** Phase 20 (rename engine, undo) and any future automation file actions must go through this planner and its preview.

### ADR-149 — Preview test host skips the Windows.Data.Pdf unload at exit
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19 follow-up)
**Context:** The Release Preview test host intermittently ended with exit code 2170 after every test passed: during `ExitProcess`,
Windows.Data.Pdf.dll's process-detach code creates a Direct3D device under the loader lock and dxgi raises 0x87A (PROGRESS, Phase 19,
"Preview test-host teardown crash"). The trigger is Windows-internal and depends on the executable's location; it made the local release
pipeline fail in the main working directory.
**Decision:** `ArchiveX.Preview.Tests` has its own entry point (`Program.cs`, `XunitAutoGeneratedEntryPoint=false`) that runs xUnit
exactly as the generated one does. Only when Windows.Data.Pdf.dll is loaded in the host does it flush the console and end with
`TerminateProcess(exitCode)` after the run has returned, so the run's own exit code (0, 2, 8, 9 …) is kept and the DLL unload is skipped.
Hosts that never loaded the PDF renderer exit normally. Application code, the decoder worker and the other test projects are unchanged.
**Consequences:** A crash in the Preview host's normal shutdown (managed `ProcessExit` handlers, DLL unload) after a PDF test would no
longer be visible; test results are complete before that point, and all test-owned clean-up runs inside the test run. The decoder
worker keeps the theoretical exit-time exposure (no data effect, its work is returned before exit); revisit if it is ever observed, or
remove the workaround if a Windows update stops the crash.

### ADR-150 — The large-PDF latency test runs in the serial decoder collection
**Date:** 2026-11-28 · **Status:** Accepted (Phase 19 follow-up)
**Context:** `Large_documents_open_quickly_and_render_any_page` (a 1,500-page PDF must open and render its last page within 10 s,
in-process and through the decoder worker) failed in three of four full-solution runs on 2026-11-28, including the official release
pipeline at `56c4c68` (open 8.6 s, total 14.8 s, worker variant). Measured on the development machine (Release, 12 logical processors):
alone 0.7–1.0 s; alone with the Integration and Plugins suites running 1.5–3.4 s; inside the whole Preview assembly 1.8–2.7 s, and
2.6–6.4 s with those two suites running beside it. The full solution runs seven test processes at once, each with parallel tests and
decoder workers, so the wall-clock budget measured machine load, not the renderer. Phase 19's heavier Integration tests made the
overload more frequent; the same test had failed once on the unchanged `main` baseline under load (10.1 s).
**Decision:** The test moves out of `PdfPreviewTests` into `LargePdfLatencyTests` (both variants), which belongs to the
`SerialDecoderTests` collection: it runs after the parallel tests of its assembly and alone in its process — the Phase 9 remedy
(commit 7a36976) applied to the timing test itself. The 10 s budget is unchanged. Test parallelism of the suite and the release
script are unchanged.
**Consequences:** Other test processes of a full solution run can still overlap with it, so the bound is not a controlled benchmark;
PERFORMANCE measurements (`ARCHIVEX_BENCH=1`) remain the place for latency numbers. If it fails again, the next step is to measure
it in a separate pipeline step, not to raise the bound.

### ADR-151 — Phase 20 rename engine: same-volume rename rows on the Phase 19 planner, templates are data
**Date:** 2026-11-28 · **Status:** Accepted (Phase 20)
**Context:** The milestone asks for bulk renaming with previews, configurable naming templates with metadata tokens and collision
detection, executing through the Phase 19 planner; ADR-144 and ADR-148 require that rename go through that planner and its preview.
**Decision:** A bulk rename is a `FileOperationKind.Rename` (4) plan whose rows are the existing `OperationItemAction.Rename` (one
handle-based, identity-checked, no-replace rename on the file's own volume): the journal, executor, group commits, recovery,
roll-back and catalog reconciliation are Phase 19's, unchanged. Only referenced files in available, writable registered folders are
renamed, each in its own folder; vault items keep their display-name edit (Edit details, catalog only). Templates are literal text
plus a closed token set — `{name}` `{ext}` `{n[:width]}` `{modified[:format]}` `{taken[:format]}` `{folder}` `{width}` `{height}` —
whose date formats may use only `y M d H h m s - _ .` and space, so no value can contain a separator or colon; nothing in a template is
evaluated. Then find/replace (literal), letter case in the plan's culture (the UI language; Turkish İ/ı), extension never changed (only
its case). A missing token value (no capture date) skips the row, never guesses. Counters follow a stated order (current name,
modified time, capture date). Related files (same folder and name, other extension: RAW + JPEG, sidecars) join and share one new name
and counter (on by default; only catalogued files). Collisions are found at planning: an existing file or folder, a catalogued path
(even a Missing one), two rows wanting one name, the old name of a row that does not run, and cycles (A↔B), which are refused rather
than broken through a temporary name. Chains (1→2, 2→3) are ordered so each target is free. Case-only renames are supported (NTFS sees
one path; roll-back puts the old name back through the file's handle). The item's display name follows the file name only while it
still equals the old file name; a name the user chose is kept.
**Consequences:** The preview is the result row for row (10,000-file test with collisions). A rename does not change content or
write time, so stored hashes stay valid. Cycles and renames into other folders are not offered (move does that).

### ADR-152 — Command model and undo: undo is a new previewed plan, only for tested reversal paths
**Date:** 2026-11-28 · **Status:** Accepted (Phase 20)
**Context:** The milestone asks for detailed history and undo/redo for supported operations; each command declares whether it is
reversible; undo is offered only where a tested reversal path exists, everything else is labelled irreversible and confirmed.
**Decision:** `OperationCommands` declares reversibility per kind (Rename and Undo reversible, Move partly, Copy and Recycle not) and
per row: only a succeeded `Rename` row (same-volume move, bulk rename, undo) is reversible. Undo (`FileOperationKind.Undo`, 5) is a new
plan, previewed and approved like any other, never a restoration of stored values: for each reversible row, newest first, it plans the
rename back only if the file at the new path is still the one the operation moved (file id recorded at `Prepared`), with the size and
write time it had, still catalogued at that path, its old folder present and its old name free (or freed by an earlier row of the same
undo). Anything else is a row with `ChangedSinceOperation`, `DestinationExists`, offline or read-only — never forced; the executor
re-checks again. Rows that changed the disk without a reversal path are listed as `NotUndoable`. Redo is the undo of an undo. An
operation is undone at most once (schema 13 unique index on `reverses_operation_id` for live plans; an abandoned unapproved undo
preview is discarded when a new one is made). Undo records are the existing journals: no backup material is kept, nothing accumulates;
eligibility is computed from the journal and the disk each time, so it survives restarts and needs no expiry. Not reversed: copies (the
copy may hold later work; it can be deleted like any file), Recycle Bin clean-ups and cross-volume moves (the original is in the
Recycle Bin, which ArchiveX does not restore). Phase 14 metadata-rule undo is separate and unchanged.
**Consequences:** A partially undone batch is reported with every count (95 done, 5 skipped is "finished with problems"). An undo
interrupted by a crash resumes or rolls back from its journal like any operation (in-process and Process.Kill tests). Renames of one
group commit (up to 64) are rolled back together when the process stops inside the group.

### ADR-153 — Workflow presets: versioned, closed-schema data; import validates everything first
**Date:** 2026-11-28 · **Status:** Accepted (Phase 20)
**Context:** The milestone asks for reusable operation presets, workflow templates and import/export of workflow configurations;
imported configurations of an unknown version are refused and cannot contain code; scripting and macros are non-goals.
**Decision:** A preset is a named set of values for one dialog (rename rules, or a copy/move destination and conflict policy). The
format `archivex.workflows` version 1 is read strictly: the format name and version must match, every object may contain only its
schema's properties (anything else — `$type`, `script`, a command — refuses the whole document), enumerations come from closed lists,
numbers are range-checked, strings have no control characters, templates are validated by the rename engine and destinations by
`PathPolicy`; size (256 KB), count (200) and nesting are bounded; comments and trailing commas are refused. Applying a preset only
fills the dialog; the operation is still planned, previewed and approved. Imported presets get new ids and never replace existing ones.
Presets are stored in `workflows.json` next to the settings (atomic replace with `.bak`; an invalid file is set aside and not used).
Three built-in templates ship read-only and are not exported. Multi-step workflows (for example rename then move in one approval)
are not implemented: each step needs its own preview of the state the previous step leaves. The rename dialog offers rename presets;
copy/move presets can be imported, exported and stored but are not yet offered by the copy/move dialogs (folder picker only).
**Consequences:** No preset can run anything by itself. Adding a property to the format is a reviewed change (a test lists the
complete property set).

### ADR-154 — Progressive disclosure: one off-by-default switch for power tools; irreversibility acknowledgement
**Date:** 2026-11-28 · **Status:** Accepted (Phase 20)
**Context:** Criterion: "With advanced features not enabled, the default UI is unchanged"; also "Operations without a reversal path
show 'cannot be undone' and need confirmation". Phase 19 previews already state that finished operations cannot be undone and need
the (non-default) approve button.
**Decision:** `AppSettings.AdvancedFeaturesEnabled`, off by default, shown as Settings → Power tools (the only visible addition when it
is off). Off: no rename command, button or Shift+F2; no Undo/Redo, undo state or Ctrl+Z/Ctrl+Y on the Operations page; previews show
the Phase 19 sentences and the approve button is the confirmation, as before. On: those appear; previews state the reversibility in
words, and an operation (or part of one) without a reversal path needs an explicit "I understand that this cannot be undone in
ArchiveX" before the approve button is enabled, because next to one-command undo the difference must be explicit. Rename and undo
history recorded while the switch was on stay listed when it is turned off (history is never hidden). Automation rules keep their six
metadata actions; plugins, rules and sync reference none of the Phase 20 types (architecture test). Workspaces and cross-collection
operations of the milestone scope are not implemented in Phase 20.
**Consequences:** Default users see the same menus, buttons and preview texts as Phase 19 (presentation test), plus one Settings
section. Turning the switch off does not cancel anything in progress.

### ADR-155 — V1 UI Redesign: a token and component layer over the WinUI defaults
**Date:** 2026-11-28 · **Status:** Accepted (V1 UI Redesign, between Phase 20 and Check #2)
**Context:** The owner's V1 visual direction asks for quiet, professional Windows 11 software with one consistent design system,
applied to every page, without a destructive redesign: the Phase 11/18 interface is the baseline. Check #2 must audit the interface
that ships. Before this change `Styles/Theme.xaml` held the accent ramp, four shared styles and the page padding; pages added their
own radii, icon colours and title sizes.
**Decision:** Three resource dictionaries merged in order: `Styles/Tokens.xaml` (accent ramp, 4 px spacing scale, page padding, radii,
icon sizes, motion durations, the shell's content-layer brushes with a high-contrast dictionary), `Styles/Components.xaml` (all shared
styles: page title 24 px as a level-1 heading, section header as a level-2 heading, panel title, labels, column header, statistic
value, card, side panel, dividers, meta glyph, empty state, toolbar icon button/toggle) and `Styles/Theme.xaml` (converters and syntax
brushes). Existing keys keep their names, so most pages change through the shared styles; page edits are limited to the Library
(rhythm, row density, column header, side-panel details, quieter icons), the Dashboard (one overview strip, application data in a
collapsed Expander) and empty states. Informative glyphs use the secondary text colour; the accent is kept for the primary action,
selection, focus, links and progress. No custom controls, no new fonts, no acrylic; WinUI control templates and states are unchanged.
Sidebar section headers were tried and rejected (fixed 40 px height, invisible to UI Automation). Grid column widths stay literal:
a `ColumnDefinition.Width` cannot take an `x:Double` resource (it fails at run time with a XamlParseException).
**Consequences:** About 40 % more Library rows at the same window size (14 instead of 10 at 1440 × 900); every page title and section
header is a Narrator heading. New pages must use `Components.xaml` styles instead of local styling (docs/UI_UX.md §2). Two static
tests that read `Theme.xaml` now read the dictionary that holds the value. No view model, command, shortcut, confirmation or text
changed, except one resource key renamed for the Expander header (`Dashboard_EnvExpander.Header`, both languages).

### ADR-156 — ArchiveX Trash is visible and restorable; re-adding a removed folder brings its items back
**Date:** 2026-11-28 · **Status:** Accepted (Check #2 remediation, CHECK2-001)
**Context:** Items were moved to ArchiveX Trash by folder removal, by duplicate clean-up (last copy in the Recycle Bin) and by sync
deletions, but no page listed them and `RestoreFromTrashAsync` had no caller, while three dialogs promised that they "can be restored"
and that "adding the same folder again brings it back".
**Decision:** A Trash page in the sidebar lists trashed items with the reason derived from their locations (folder removed / last copy
in the Recycle Bin / other), full path, time, availability and tag/collection counts, and restores the selection. Restore changes the
catalog only. An item whose every copy is in a removed folder is not restored on its own — the result names the folder, and adding
that folder again restores exactly the items its removal trashed (trashed at or after the removal, every copy in that folder). Items
whose file is still in the Windows Recycle Bin are restored in the catalog and the user is told to restore the file there.
**Consequences:** The dialog wording became true without changing it. No schema change. Trash is never emptied automatically and
vault blobs of trashed items are not removed (unchanged).

### ADR-157 — The MSIX carries the .NET runtime (self-contained package builds)
**Date:** 2026-11-28 · **Status:** Accepted (Check #2 remediation, CHECK2-003)
**Context:** MSIX has no way to declare a .NET runtime dependency; the three executables were framework-dependent, so a PC without the
.NET 10 runtime could not start the installed app.
**Decision:** With `ArchiveXPackage=true` the app, the media worker and the plugin host are published self-contained (a self-contained
exe cannot reference framework-dependent exe projects, so all three change together); development builds stay framework-dependent.
The package verifier fails a package that lacks the runtime files or whose runtimeconfig names a framework.
**Consequences:** 457 → 643 files, 65.0 MB → 101.3 MB. Runtime security updates now arrive with ArchiveX updates, not Windows Update —
an obligation for the release process. Still to be shown on a clean Windows 10/11 VM.

### ADR-158 — Confirmations start on Cancel; file paths are never shortened before a destructive choice
**Date:** 2026-11-28 · **Status:** Accepted (Check #2 remediation, CHECK2-013, CHECK2-037, CHECK2-017)
**Decision:** Every yes/no confirmation (`Dialogs.ConfirmAsync`, and `ConfirmConsequentialAsync` as an alias) has Cancel as default and
initial focus; only Save/Move form dialogs keep Enter on their primary button (pinned by `DialogSafetyTests`). Where a user chooses
which physical file goes to the Recycle Bin (Duplicates, the clean-up preview), the full path is shown wrapped, never end-trimmed, and
the preview names the copy that stays. Untrusted names and paths are neutralised (bidi and control characters) but not shortened.
**Consequences:** One extra Tab or click to confirm. Long paths take more vertical space on the Duplicates page.

### ADR-159 — Sync base claims need a local export ledger (proposed)
**Date:** 2026-11-28 · **Status:** Proposed (Check #2, CHECK2-007 open)
**Context:** `ThreeWay` treats a value equal to the package's `incomingBase` as "unchanged since an agreement" on the local side. A
package can name the current local value as its base and so win without a conflict. Dropping the package base entirely would turn the
legitimate round trip (A exports, B edits, A imports) into a conflict every time and is not a correct fix either.
**Proposal:** Record, per item and field, the hashes this catalog exported and to which device (a new table, schema 14), and accept an
incoming base as local agreement only when this catalog exported that value to that device. Show changed values, not only counts, in
the import review.
**Consequences:** Needs a migration tested on every earlier schema and a version bump; deferred to a planned change after the owner
agrees. Until then CHECK2-007 stays open with the existing mitigations (deletions opt-in, authenticated paired devices, review before
apply).

### ADR-159 (update) — Export ledger implemented, schema 14
**Date:** 2026-11-28 · **Status:** Accepted (Check #2 remediation round 2, CHECK2-007)
**Decision:** Implemented as proposed with one simplification: the ledger keeps, **per item**, the values of the last completed export
(`SyncExportLedger`), not per destination device — an `.axmeta` file can reach any device, so "exported to that device" cannot be known;
"this catalog exported exactly this value" is what matters. A package base vouches for the local value only when the local value equals
the ledger value (`ThreeWay.Scalar/Set(…, localExported)`); a base that claims to come from this device is a merge ancestor only when
it equals the ledger set. The incoming side is unchanged (it can only keep local data). Export values are staged per page
(`SyncExportStaging`) and promoted in one transaction after the package was verified and moved into place; a failed export discards
them; leftovers are never read. Schema 14 is additive (two tables); a populated schema-13 library upgrades unchanged.
**Consequences:** Exports made before schema 14 have no ledger rows, so a reply to them asks (conflict) instead of taking values — the
safe direction. The import review still lists conflicts with values but non-conflicting changes as counts; showing every changed value
is left for a later change (recorded as open in the ledger).

### ADR-160 — Isolated processes fail closed
**Date:** 2026-11-28 · **Status:** Accepted (Check #2 remediation round 2, CHECK2-012, CHECK2-028)
**Decision:** The media worker is not started when low integrity, the child-process policy, the mitigation policy or the job's UI limits
cannot be applied; the plugin host likewise for the child-process/mitigation policies and UI limits. There is no unrestricted fallback.
**Consequences:** On a system where these cannot be applied, thumbnails and media facts report "decoder unavailable" (retried later,
never cached as unsupported) and plugins do not run. A compromised worker at low integrity can still read files readable at low
integrity and use the network; an AppContainer for the worker is the next step and is not part of Check #2.

### ADR-161 — The import review lists every change; apply makes only reviewed changes (schema 15)
**Date:** 2026-11-29 · **Status:** Accepted (Check #2 remediation round 3, CHECK2-007)
**Context:** After ADR-159 the review showed conflicts with values but changes without a conflict as counts. Apply re-derived every
decision from the current catalog, so a change the user never saw could still be made: a record edited here after the review could
turn into a silent set merge, and a review screen could apply an analysis that was redone behind it.
**Decision:** The analysis records each change it would make without a conflict — field update, set merge, new record, deletion — with
record, field, display values of both sides and the hashes of the local and the planned value (`SyncImportChanges`, schema 15,
additive). The Devices & sync page lists them, filterable by field. Apply makes a change only when the review listed exactly that change
(same record, field, kind, local hash and planned hash); otherwise the change is not made, it counts as "changed since the review", and
the field's base does not move (the next import compares it again). `SyncImports.review_revision` grows with every analysis; the page
applies only the revision it shows (`ApplyReviewedAsync`; a stale review is refused and reloaded). ADR-159's export-ledger rule is
unchanged.
**Consequences:** Analysis writes one row per change (a 100k-item package with every item changed writes 100k+ rows; measured in the
ledger §6). A record that two incoming records match keeps only the first listed change; the second is then refused as unreviewed.

### ADR-162 — Migrations run statement by statement; flaky-test root causes fixed in the product
**Date:** 2026-11-29 · **Status:** Accepted (Check #2 remediation round 3)
**Decision:** (1) `MigrationRunner` splits each script where `sqlite3_complete` says a statement ends and runs each statement as its
own command inside the migration's transaction: with the whole script in one command, a statement failing after an `ALTER TABLE`
was skipped silently and the migration recorded as applied. (2) Before deciding to reuse a pre-migration backup, the WAL is
checkpointed (`TRUNCATE`) so the fingerprint describes the whole database; an empty WAL counts as no change. (3) The decoder worker asks
Windows Error Reporting to queue its crash reports without the heap (`WerSetFlags`, this process only), so a crashed worker ends in
under a second instead of up to 41 s and is classified as damaged, not timed out. (4) The plugin host's disposal waits (bounded) for
the process to end after `TerminateProcess`, and plugin folder deletion retries for at most 1.5 s.
**Consequences:** Script checksums are unchanged (only execution changed). Crash dumps of the worker no longer contain its heap.

### ADR-163 — Sync agreements are per peer device; the review shows everything Apply writes, in full (schema 16)
**Date:** 2026-11-29 · **Status:** Accepted (Check #2 final re-audit, RA-03 / CHECK2-007 residual)
**Context:** The base of a field was one row per item whoever it was agreed with, and the export ledger said "this catalog exported
that value", not to whom. A first package from device X that repeated the current value moved the base; a package from Y then took a
new value without a conflict, and any package naming an exported value could use the ledger. The review was the only barrier and
showed a new item by name only, a smart-filter change as the same text twice, values cut at 500 characters, applied rows that were
behind "more", showed package names unneutralised, and a local edit between planning and writing a batch was overwritten.
**Decision:** (1) Bases are kept per peer (`SyncPeerItemState`, `SyncPeerObjectState`, schema 16, seeded from the old bases under the
device that set them); a package from X compares only against bases agreed with X. `SyncItemState`/`SyncObjectState` remain the newest
agreement with any device, which an export reports as the package base (never trusted alone by the receiver). (2) The ledger is bound to
a device (`SyncPeerExportLedger`): an export made for a device (`ExportRequest.Recipient`; no page selector yet) or a package sent to a paired device over the
LAN (`MetadataExportService.RecordDeliveredAsync`, only the fields that package carried). It vouches only for a package from that device
whose base also claims to come from this device. Old ledger rows are bound to nobody. (3) The review lists every field Apply writes:
new items with description, favorite, tags, collections, size, added date, locations, media facts and extracted text; tag and
collection definitions with parent, description and smart filter; placeholder details of an existing item without a copy here (new
field `Details`, listed when they differ from what the same peer last sent). Values are stored whole; the page neutralises them
(`UntrustedText`, line by line), shows up to 12,000 characters per value and the whole value under "Full values". Field lines are
`Key: value` with continuation lines indented, so a value cannot fake another field. (4) `SyncImportChanges.shown`: the page marks
the rows it has put on screen; `ApplyReviewedAsync` makes only shown changes (others are counted as not shown, their bases do not move,
the next import lists them again). The programmatic `ApplyAsync` (all listed changes) is internal. (5) Apply writes with
compare-on-old-value inside the batch transaction: an item, tag or collection whose value differs from the one the batch was planned
from is left alone (base included) and counted as changed since the review.
**Consequences:** A reply to a file export not made for that device, or a package from a device this catalog never agreed with, is a
conflict even where the value is one-sided (the safe direction); three-device chains need an agreement with each device. A package
file's origin is still a claim (ADR-120): binding to a device is binding to the device the package says it comes from; over the LAN
the sender is authenticated. Analysis rows can be larger (full values; extracted text of new items up to 1 MiB each).

### ADR-164 — Only a package received over the authenticated LAN session uses per-peer agreements; the review and Apply read one value
**Date:** 2026-11-30 · **Status:** Accepted (Check #2 safety re-audit, SR-04 / SR-05 / RA-03 residuals; amends ADR-163)
**Context:** ADR-163 bound agreements to the device a package *names*. A `.axmeta` file proves nothing about its writer: a file edited
to name a synced device's id (ids are in every package) inherited that device's bases and ledger and took values with no conflict
(SR-04). Separately, the reader parsed a created item's description even when the manifest omitted the `descriptions` category and
Apply wrote it, while the review row did not show it (SR-05).
**Decision:** (1) Trust comes from how the package arrived, never from its content. `MetadataImportService.OpenAsync` (a file) is
always unauthenticated; `OpenReceivedAsync(path, authenticatedPeer)` is used only for an inbox package whose sender the LAN session
authenticated (and only while that device is still paired), and refuses a package not written by that device. The fact is kept with
the import record (options JSON, no schema change) and never taken from the caller's options on re-analysis. "Exported for that
device" (ADR-163, `SyncPeerExportLedger`) is local state, not a field of the file, and counts only for an authenticated package.
(2) An unauthenticated package uses no stored base, no ledger entry and none of the bases it reports; each field is equal or a
conflict (`NoCommonBase`), placeholder details included. It moves no agreement (`SyncPeerItemState`, `SyncPeerObjectState`,
`SyncItemState`, `SyncObjectState`); an item it creates is only marked as imported (a `SyncItemState` row with no values, sequence 0).
Tombstone deletions keep their rule (off by default, each a shown row; items go to the Trash). (3) The planner reduces every item record
to the fields the manifest declares (and drops coordinates where this library does not store them) before planning; the review texts
and the written values are both made from that one value. (4) Placeholder details are decided against the details the item has now
(this device's locations, media facts, text), which the review shows next to the incoming ones. (5) "For every conflict shown" decides
the conflicts loaded on the page only; the rest keep blocking Apply. (6) Review text also makes invisible formatting characters
(Unicode Cf: zero-width, word joiner, BOM, LRM/RLM, soft hyphen, tag characters) visible (`UntrustedText.ForReview`).
**Consequences:** Syncing by files always asks for every difference (one conflict per changed field); unattended agreement needs the
LAN. Imports in review when this build is installed, and inbox packages from a revoked pairing, are treated as files. A first
authenticated import after upgrading may list placeholder details once more where several locations were stored in another order.
### ADR-165 — An id mapping is remembered only from an authenticated package
**Date:** 2026-12-01 · **Status:** Accepted (Check #2 targeted verification, TV-01; amends ADR-164)
**Context:** `SyncIdMap` ("their item or tag id X is our L") is written by Apply and followed by every later import without asking
(`ItemMatchKind.RecordedMatch`, `LocalDefinitions.TagIdMap`), whatever device the later package comes from. ADR-164 kept a file from
using or moving agreements, but a file still wrote id mappings. A crafted `.axmeta` file could therefore carry a paired device's real
new item id with `aka` set to a local item (or its real new tag id under the name of a local tag); after the user kept the local values
in that file's review, the device's next genuine LAN package applied its unrelated item onto the local one as ordinary listed changes
(or tagged local items with the local tag), and the new item or tag was never created. Reproduced by the auditor's probe.
**Decision:** The planner adds an id mapping to the batch only for an authenticated package (`ImportPlanner.Remember`, gated on
`PeerAuthenticated` exactly like `AgreeOn`). A file still matches by alias, name, location or content for its own review and Apply; it
leaves no mapping behind. Item and tag mappings alike; `SyncSourceMap` (folder mappings) is unchanged, because each one is chosen by
the user in the review.
**Consequences:** Importing the same file again matches the same way again (by alias, name, location or content), so nothing is lost
for file sync. Mappings already stored by a file import before this build are not removed (they cannot be told apart from LAN ones;
no V1 build has been distributed).
### ADR-166 — Cross-collection operations change memberships only
**Date:** 2026-12-14 · **Status:** Accepted (Phase 20 completion)
**Context:** Phase 20 scope lists cross-collection operations. A collection holds catalog items; its members are files that may live
anywhere, so "move to another collection" could be read as moving files.
**Decision:** Copy items to… and Move items to… on the Collections page change memberships only; no file is copied, moved or deleted.
A move adds the items to the target before it removes them from the source, so an interruption leaves an item in both, never in
neither. A smart collection can be a source of a copy (its current matches) but not of a move, and never a target. Items in the
ArchiveX Trash are not transferred (their memberships stay as they are). The two commands are shown with power tools on only (ADR-154).
**Consequences:** Moving files between folders stays the job of the Phase 19 planner (Move to…), which previews and journals it.
### ADR-167 — The copy and move dialogs offer copy and move presets
**Date:** 2026-12-14 · **Status:** Accepted (Phase 20 completion; amends ADR-153)
**Context:** ADR-153 stored copy/move presets but the dialogs did not offer them.
**Decision:** With power tools on, Copy to… and Move to… first show the presets of that kind that have a folder, then the folder picker;
a picked folder can be saved as a new preset (a failed save is reported and the operation goes on). A preset only fills in the folder and
conflict choice: the operation is still planned, previewed and approved. With power tools off nothing changes.
**Consequences:** One more dialog before the folder picker when power tools are on and the user has such presets.
### ADR-168 — Multi-step workflows run one previewed step at a time (preset format version 2)
**Date:** 2026-12-14 · **Status:** Accepted (Phase 20 completion; amends ADR-153)
**Context:** Phase 20 workflows were single-step presets. Planning every step up front would preview paths that do not exist yet.
**Decision:** A `workflow` preset holds two to four rename, move or copy steps, a copy only last. Files with a workflow are written as
version 2, others as version 1; version 2 is validated as strictly as version 1 (closed property sets per step, no nesting, a folder
for every copy or move step). The runner plans a step only after the previous one has finished; each step is previewed and approved on
its own, "Keep both" re-plans it, cancelling stops the workflow and keeps the earlier steps, and a step that does not finish completely
stops the rest. Workflows are built in Settings from existing presets and run from the library (power tools on).
**Consequences:** Older builds refuse a version 2 file as an unknown version (by design, ADR-153). Undo stays per operation: each step
is its own entry in the operation history.
### ADR-169 — Workspaces arrange the window only
**Date:** 2026-12-14 · **Status:** Accepted (Phase 20 completion)
**Context:** Phase 20 scope lists customizable workspaces; the default interface must stay unchanged unless power tools are on (ADR-154).
**Decision:** A workspace stores a name, the page the window opens on, the pane sections it hides and, optionally, the library layout.
Workspaces live in `settings.json` (no schema change; older files load with none) and are checked when read: malformed ones are dropped,
at most 10 are kept, an active id that points at nothing is cleared. They apply only with power tools on; with them off, or no workspace
in use, the window opens on the Dashboard with every section, as before. The Dashboard and Settings are never hidden, unknown keys are
ignored, and a hidden section is still reachable by links and shortcuts. Saving does not switch; switching from Settings keeps Settings
open. Settings → Power tools saves, switches, deletes and returns to the standard arrangement.
**Consequences:** A workspace never hides data, changes a catalog or turns a feature on or off. Workspace names compare
case-insensitively by ordinal rules (Turkish dotted and dotless I are distinct letters there).

### ADR-170 — v1.0 ships with LAN transfer hidden
**Date:** 2026-12-14 · **Status:** Accepted (owner's decision, Check #2)
**Context:** The owner wants to release v1 now. The two-PC LAN test (Check #2 item, handoff §10 D; CHECK2-007, 008, 019, 026 on a real
network) cannot be done before Tuesday 2026-12-15. Its code, protocol tests and hostile-peer tests pass, but it has never run between two
real PCs.
**Decision:** v1.0 hides the LAN card and the file-transfer card on Devices & sync (`DeviceSyncPage.LanInThisRelease = false`) and shows
one line that LAN transfer comes in a later update. If a preview build left `LanTransferEnabled` on, opening the page turns it off, so
no receiving session can be started. Export and import of a metadata package as a file stay available. The service, settings, schema
and tests are unchanged.
**Consequences:** v1.0 opens no network port in any configuration reachable from its interface. Turning the feature on later means
setting the constant to true after the two-PC test passes; pairings, inbox and transfers from a preview build stay in the library and
reappear then. The Check #2 LAN item is deferred, not passed.


### ADR-171 — Folder exclusions and protected locations

**Context:** A folder that contained ArchiveX's own data (a whole drive, a user profile) could not be registered at all, and nothing
stopped a file operation from moving or recycling Windows' own files.

**Decision:**
- Three sets. *Owned* (data folder, vault, plugin sandbox folders) is never scanned or changed and cannot be turned off. *Critical*
  (Windows, Program Files, ProgramData, drive-root boot and system entries) is left out by default for newly registered folders, can
  be included in scans, and is never the source or destination of move, rename, recycle or copy-into. *AppData* of users is left out
  by default only. The user adds further folders per registered folder.
- A folder is registrable unless it is inside an owned folder; containing one is allowed.
- Protection is decided by the written path, the path Windows resolves and the folder identity chain, so junctions, `subst`, 8.3
  names and loopback shares do not bypass it. An excluded folder is followed by its file id after a rename; another folder at its
  path is left unscanned until the user confirms it.
- A scan that runs while the exclusions change marks nothing and starts over. Dropping a folder onto the library adds it with the
  defaults and says so; the Add button asks first.
- Items whose every copy is excluded go to Trash marked `exclusion_trashed` (schema 17). Files on disk are never touched; tags,
  collections, favorite and description stay, and removing the exclusion brings the items back. Trash restore refuses them.
- ArchiveX has no "empty Trash" operation. Any future one **must skip `exclusion_trashed` items**.
- Folders registered before this change get no default exclusions, so an update moves nothing to Trash by itself.
- Out of scope: LAN receive destinations (tracked separately) and file-level exclusions.

**Consequences:** `C:\` can be registered. The existing name-pattern exclusions are unchanged.
