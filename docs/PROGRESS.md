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

## 2026-11-16 — Milestone: Phase 2 (Database and library model)

### Implemented
- **Domain:** `LibraryItem`, `FileLocation` (invariants), `ManagedBlob` (fan-out path), `Source`, `LibraryCollection`,
  `Tag` (color validation), `StoragePresence`, `Availability.Combine`, `PathKey`, `SearchText` (Turkish ı/İ folding).
- **Application:** `ILibraryCatalog`, `ICatalogSearch`, `ICatalogStatistics`, `ICollectionService`, `ITagService`,
  `ILibraryDatabase`, catalog models (`ItemQuery`, `Page<T>`, `CatalogStatistics`) and exceptions.
- **Infrastructure:** `SqliteConnectionFactory` (FK on, busy timeout, synchronous FULL), `SqliteExecutor`
  (thread-pool execution, IMMEDIATE transactions, refuses until DB ready), `MigrationRunner` (checksums, backup,
  refuses newer/edited/foreign databases), migration `0001_initial_schema.sql` (16 core tables + FTS5, STRICT),
  `LibraryDatabase` (init, integrity check, online backup), `SqliteLibraryCatalog` (keyset paging),
  `SqliteCatalogSearch` (safe FTS expressions, bm25), `SqliteCollectionService` (cycle prevention),
  `SqliteTagService`, `SqliteCatalogStatistics`, `SearchIndexWriter` (explicit FTS sync).
- **App:** database initialized at startup before the window; Dashboard shows real statistics (items, deduplicated
  managed bytes, referenced bytes, collections), database path and schema version, or an error banner on failure.

### Build result
`dotnet build ArchiveX.sln --no-incremental` → **0 warnings, 0 errors**.

### Test results
`dotnet test --solution ArchiveX.sln` → **194 total, 194 passed, 0 failed, 0 skipped** (62 existing + 132 new).
New coverage: migrations (fresh, idempotent, WAL, backup-before-migrate, rollback on failure, newer DB untouched by
hash, edited script, foreign SQLite file untouched, gaps), schema constraints (FK, location shape, blob retention by
locations and versions, STRICT types, self-parent), catalog (derived fields, duplicate path case-insensitive, managed
blob required, shared blob with independent metadata and single-counted bytes, both copies, offline ≠ deleted, trash
never touches files, atomic bulk failure, Unicode + >260-char paths, activity log), keyset paging (all sorts, both
directions, ties, invalid cursors, bounds), search (prefix, extension, description, path, tags, collections,
Turkish folding, sync after renames/removals, trash, injection inputs, ranking, rebuild), collections, tags,
statistics, integrity, backup, restart persistence, startup composition.

### Verified manually (isolated data dir, screenshots)
- Fresh start creates `library\archivex.db` (WAL), applies migration 1, Dashboard shows 0 / 0 B / 0 B / 0 and schema 1.
- A non-SQLite file at the database path: app starts, Dashboard shows "Library unavailable" with the reason,
  file hash unchanged.

### Bugs found during this milestone
- Two test expectations were wrong (not product bugs): backup directory is legitimately absent when nothing is
  migrated; a renamed item is still found by its unchanged file path. Tests corrected.

### Known problems / not done
- No UI yet to add items, browse, search, or manage collections/tags (Phases 3–4). Services are tested only.
- Name sort is ordinal on invariant upper case: Ç, Ğ, Ö, Ş, Ü sort after Z (ADR-017).
- Database restore flow not implemented; backups accumulate and are never pruned automatically.
- Sources CRUD service not implemented (table exists).
- No performance benchmark yet at 100k/1M items; indexes and keyset paging are designed for it but unmeasured.

### Next recommended milestone
Phase 3 — referenced folder registration and non-destructive scanning, virtualized library list, managed import
with staging, streaming hash verification, atomic finalize, dedupe and recovery journal.

## 2026-11-16 — Milestone: Phase 3 (Hybrid storage MVP)

### Implemented
- **Application:** `ISourceService`, `ISourceCatalog`, `IFolderScanner` (+ scan models), `IManagedImporter`,
  `IImportJournal`, `IImportRecovery`, `IManagedStorageLocation`, `ImportException` with typed reasons.
- **Infrastructure:** migration `0002_scan_tracking.sql` (`dir_key`, `seen_scan`, `scan_number`), `CatalogWriter`
  (shared in-transaction catalog writes), `SqliteSourceService` (registration with overlap checks, exclusions,
  batched scan persistence with savepoints, offline/missing marking), `SqliteImportJournal` (atomic commit),
  `SqliteManagedStorageLocation` (vault root setting, relocation only while empty).
- **Indexing:** `FolderScanner` (per-directory, batched, link-safe, error-isolated reconciliation with
  conservative move detection), `ExclusionMatcher` with default exclusions.
- **Storage:** `VaultLayout`, `ManagedImporter` (staging copy with SHA-256, independent re-read verification,
  atomic finalize, dedupe, read-only blobs, quarantine), `ImportRecovery`.
- **App:** All Files / Managed Archive page (virtualized incremental list, storage filter, details with every
  physical location, import with progress/cancel, "copy into vault"), Referenced Folders page (add, rescan,
  cancel, remove with confirmation), vault location in Settings, Dashboard recent imports / sources / recovery
  notice, startup import recovery, Windows App SDK pickers. All new strings in en-US and tr-TR.

### Build result
`dotnet build ArchiveX.sln --no-incremental` → **0 warnings, 0 errors**.

### Test results
`dotnet test --solution ArchiveX.sln` → **230 total, 230 passed, 0 failed, 0 skipped** (194 existing + 36 new).
All filesystem tests run on generated files inside `%TEMP%\ArchiveX.Tests\<guid>`; none touch user folders.
New coverage: initial scan with default exclusions; source tree byte-for-byte unchanged by scans; idempotent
rescan; modified, deleted-then-restored, renamed and moved files (item, tags kept); ambiguous moves not guessed;
offline volume (Offline, then Available on reconnect); missing root; junction loop (`mklink /J`); unreadable folder
via ACL deny (Inaccessible, not Missing); cancelled scan marks nothing missing; custom exclusions; Unicode + >260
char paths; 3,000-file tree; source registration rules; import copy + verify with original unchanged; dedupe
(one blob, two items); referenced item gaining a managed copy and staying Available after the original is deleted;
insufficient space; simulated disk full; locked source; missing source / file inside vault; cancellation; corrupted
write caught by verification; corrupt existing blob quarantined; crash after finalize recovered and retried;
crash during copy cleaned up (foreign files in staging untouched); vault relocation rules; 64 MiB import;
every localized key used in code and every enum-derived key exists.

### Measured (dev machine, files in OS cache — indicative only, not guarantees)
- Scan of 3,000 files in 60 folders: ~0.74 s; rescan ~0.07 s.
- Import of a 64 MiB file (copy + verify + finalize): ~0.17 s.

### Verified manually (isolated data dir + generated sample folder, UI Automation, screenshots)
- Add folder via picker → scan registered 4 files; All Files lists them; details show the referenced path.
- "Copy into vault" → item becomes Managed + referenced; details show vault blob path and original path.
- Import via file picker → managed item; Dashboard shows 5 items, 307 KB managed, 2.0 MB referenced, recent imports,
  indexed source. Sample files' hashes, sizes and timestamps unchanged; 2 blobs in the vault; staging empty.

### Bugs found and fixed during this milestone
- **App crash:** `Windows.Storage.Pickers.FolderPicker` threw COMException 0x80004005 and the exception escaped an
  `async void` handler. Switched to `Microsoft.Windows.Storage.Pickers`; picker errors are now shown in the page (ADR-030).
- **Unreadable list:** fixed-width columns squeezed the Name column to one character; rows are now two-line.
- **Stray tooltips:** keyboard-accelerator hints appeared over the whole window; placement hidden.
- **Test cleanup:** read-only blobs blocked temp-directory cleanup; the test helper now clears ReadOnly inside its own root.

### Known problems / not done
- No FileSystemWatcher; changes are picked up on Rescan (ADR-031).
- Scans are single-threaded and not resumable mid-walk (a cancelled scan is simply re-run); no pause/resume yet.
- Referenced files are not hashed; rename detection is heuristic (size + time + name/folder).
- A source with catalogued files cannot be unregistered yet; items cannot be removed from the library via the UI.
- Import of very large files was tested up to 64 MiB in tests (design streams any size; >100 GB not exercised).
- Cancel and startup recovery were verified by automated tests only, not by interacting with the running app.
- Orphan blobs (from a failed commit) are kept but not yet reported anywhere (integrity scan is Phase 6).
- Search, collections and tags have services but no UI yet (Phase 4).

### Next recommended milestone
Phase 4 — search UI (FTS5 already in place), filters and sorting, collections and tags UI, saved searches.
## 2026-11-16 — Milestone: Phase 4 (Search and organization)

### Implemented
- **Domain:** `FileKind` + `FileKinds` (extension → Image/Video/Audio/Document/Archive/Other, pinned values);
  `LibraryCollection.IsSmart`.
- **Application:** `ItemQuery` gains text, referenced folder, file kind, size range, added date (absolute range or
  rolling days), include-subcollections and relevance sort. `ICollectionService` gains smart collections
  (create/update/read filter), `ListAllAsync`, `CountMembersAsync`; `ITagService.CountItemsAsync`.
- **Infrastructure:** `ItemQuerySql` (one parameterized statement: FTS5 `LEFT JOIN` + name substring, every filter,
  recursive CTE for subcollections), relevance keyset cursor, `SmartFilterJson` (versioned, validated on read).
  Migration **0003** (additive): `(trashed_utc, extension)` index, index on `is_smart`, four triggers (smart needs a
  filter; smart has no manual members). Existing data is untouched; the runner backs up before migrating.
- **App:** always-visible search (Ctrl+F, debounce, Esc), Filters panel (type, size, date incl. custom range, storage,
  referenced folder, tag, collection + subcollections, favorites only, clear) with an active-filter count and a
  fade/slide animation; sort (best match / name / date added / size) and direction; multi-selection with bulk
  favorite / tag / add to collection / remove from this collection; details pane with favorite toggle, tag chips
  (remove), collection memberships (remove), "Add tag" and "Add to collection" menus that can create new ones.
  Save filters as a smart collection; a smart collection's view can save changes back. New Collections page
  (tree, counts, create, subcollection, open, rename, move, delete) and Tags page (color, count, create, edit,
  delete, show files). New Favorites section; Recent Files now lists the library by date added. Scoped views of one
  collection or tag. All new strings in en-US and tr-TR.

### Build result
`dotnet build ArchiveX.sln --no-incremental` → **0 warnings, 0 errors**.

### Test results
`dotnet test --solution ArchiveX.sln` → **286 total, 286 passed, 0 failed, 0 skipped** (230 existing + 56 new).
One existing test (`PagingTests.Keyset_paging_returns_every_item_exactly_once_in_order`) iterated every
`ItemSortField` and treated unknown values as size order; it now has an explicit case for `Relevance` (which falls
back to name order without text) and fails loudly on any future value. Its assertions are otherwise unchanged.
New coverage: prefix + substring name search; FTS operators and SQL in search text are plain text; relevance order;
every sort pages through filtered text results exactly once; file kind, size bounds, absolute and relative dates,
referenced folder, collection with subcollections, combined filters with trash; contradictory filters rejected;
2,000-item search bounded at 2 s; smart collections (contents follow filter, full round trip of every field,
relative date stays relative, no manual members — service and schema, filter needed — schema, no smart-to-smart
references, update, survives restart, malformed stored filters reported); member/tag counts ignore trash;
upgrade from a version-2 database keeps items, tags and memberships and takes a backup; `FileKinds` mapping and
pinned values.

### Verified manually (isolated data dir `%TEMP%\ArchiveX.Phase4` + 15 generated sample files, UI Automation, screenshots)
- Search: "fatura" (2), "rapor" → yillikrapor2025.docx (substring), "istanbul" → İstanbul…, "islak" → ıslak…,
  "subat" → Şubat…, "belgeler" (folder in path, 6), "OR" is plain text; sort switches to Best match while searching.
- Filters: Images (4), Images + 1–10 MB (3), Other (2), ≥ 1 GB (empty state "Nothing matches"), 10–100 MB (4);
  filter count badge; clear.
- Created tag "Önemli" (red) from the details pane, favorited a file (star in the list), multi-selected 3 files and
  added them to a new collection "Tatil 2026"; search by tag and collection name finds them.
- Restarted the app: favorite, tag and collection were still there. Favorites section and tag view list the item.
- Collections: subcollection "Fotoğraflar", delete of a parent with children refused with a message, include
  subcollections filter, removed 2 items from a collection view, moved a subcollection to the top level (the move
  dialog does not offer the collection itself), deleted a smart collection and a tag after confirmation.
- Smart collection "Son görseller" (Images, last 7 days) saved from the filter panel (4 items), opened with its
  filters restored, narrowed to 1–10 MB and updated (tree count 3).
- Turkish UI in light theme checked (screenshot). Sample files: count, total size and last-write times unchanged.

### Bugs found and fixed during this milestone
- Toolbar buttons with icon + text had no UI Automation name on the new pages; added `AutomationProperties.Name`.
- Collection tree selection made with the keyboard/assistive technology did not enable the toolbar (only
  `ItemInvoked` was handled); `SelectionChanged` is now handled too, and the tree highlights view-model selections.
- Filter panel buttons were clipped on a smart collection view (three buttons in two columns); moved to their own row.
- Favorite toggle replaced list rows and lost the selection; `ItemRow` now updates `IsFavorite` in place.

### Known problems / not done
- Duplicates moved to Phase 6 (ADR-035). Item name/description cannot be edited in the UI yet; no drag and drop.
- Name-substring matching scans names (no index); fine for the tested sizes, not measured beyond 2,000 items in tests.
- Search text uses the tokenizer's diacritic folding, but the name-substring part does not fold diacritics
  ("subat" finds "Şubat" through FTS, not through the substring test).
- The Sources page toolbar buttons (Phase 3) also lack automation names; not changed in this milestone.
- Keyboard-only walkthrough and high-contrast theme still not checked (carried over from Phase 1).

### Next recommended milestone
Phase 5 — preview and media (thumbnails, previews, metadata extraction that can feed `content.text` search).

## 2026-11-16 — Milestone: Phase 5 (Preview and media)

Branch `phase-5-preview-media`, started from `main` @ `bf628e9` (Phase 4 was already merged into `main`).

### Implemented
- **Application (ports, `Application/Preview`):** `IFileTypeDetector`, `IPreviewSourceResolver`, `IPreviewProvider` /
  `IThumbnailProvider` with declared formats and capabilities, sessions (`IImagePreviewSession`, `IPdfPreviewSession`,
  `ITextPreviewSession`, `IMediaPreviewSession`), `IPreviewService`, `IThumbnailService`, `IThumbnailCache`,
  `IItemMetadataStore`, `MediaFacts`, `RasterImage`, `PreviewLimits`, `PreviewException`. `IAppPaths.CacheDirectory`;
  `AppSettings.ThumbnailCacheMegabytes` (clamped 64 MB–16 GB).
- **Preview (now `net10.0-windows`):** content-signature detector; resolver (managed first, live checks, links refused,
  cloud placeholders not read without consent); WIC image provider (header limits, downsampled decode, EXIF
  orientation, animated GIF); Windows.Data.Pdf provider (page rendering within a pixel budget, password prompt);
  chunked text provider (BOM / UTF-16 / UTF-8 / reported code-page fallback, 16 MiB cap, long-line splitting) with a
  small syntax tokenizer; media provider (Media Foundation facts for any copy, shell tags and poster frames for
  referenced files); disk `ThumbnailCache` and `ThumbnailService`; `PreviewService`; `TemporaryCopies` for "open with".
- **Infrastructure:** `SqliteItemMetadataStore` (`media.*` keys in the existing `Metadata` table). **No migration.**
- **App:** list thumbnails (lazy, cancelled when recycled, stale badge); details pane content section (thumbnail,
  Preview / Open, facts with their source, dates, SHA-256, capability); full-preview overlay for images, PDF, text,
  media and every fallback state; keyboard (Enter, Esc, ←/→, Ctrl ±/0, Page Up/Down, Ctrl+F); Settings card for the
  thumbnail cache; 149 new strings in en-US and tr-TR; syntax colors for light, dark and high contrast.
- **Scripts:** `scripts/new-preview-samples.ps1` generates synthetic sample files for manual checks.

### Build result
`dotnet build ArchiveX.sln --no-incremental` → **0 warnings, 0 errors**.

### Test results
`dotnet test --solution ArchiveX.sln` → **438 total, 437 passed, 0 failed, 1 skipped** (286 existing + 152 new).
The skipped test (`Symbolic_links_are_not_followed`) skips itself when Windows refuses to create a symbolic link
(no Developer Mode or elevation on this machine); the resolver's link check is otherwise covered by code review only.
No existing test was weakened. `CompositionTests.Build` now also registers Indexing and Preview, like the app.

New coverage: signature detection (21 formats, misleading extensions, executables named .txt, "BM" text, PDF with a
junk prefix); encodings (UTF-8 ± BOM, UTF-16 LE/BE ± BOM, UTF-32, Windows-1254 fallback flagged), line endings,
long-line splitting without breaking surrogate pairs, a 64 MiB file loaded only up to its 2 MiB cap, handle sharing
and release, change between chunks detected; tokenizer for each language family; images (dimensions, EXIF
orientation applied to size and pixels, downsampling, 100 000×100 000 header bomb refused, corrupt/truncated JPEGs,
animated GIF, BMP/TIFF/alpha PNG, WebP when the codec exists, cancellation, change during decode, sources unchanged);
PDF (render size and content, pixel budget, thumbnail, RC4-encrypted documents: password required / wrong / right,
corrupt, 1500 pages, cancellation, disposal releases the file, file unchanged); media (WAV facts, extension-less
vault blob, read-only playback stream, corrupt MP4/MKV/MP3/WAV never crash); cache (round trip and restart, five kinds
of damage, key path traversal, LRU eviction to the limit, clear deletes only cache files, crash-left temp files,
folder deleted by hand); thumbnail service (cache hit, changed file → new thumbnail, missing file → cached and
unverified, never-seen missing → unavailable, remembered failures, unsupported, 12 concurrent requests → 1
generation, rapid-scroll cancellation, one cancelled requester does not cancel the others, managed items,
offline-attribute files never read, restart, sources and vault unchanged); service (content-based selection,
fallbacks, missing/offline/online-only, ACL-denied file, managed preferred, facts recorded and shown offline after a
restart, `Metadata` keys other than `media.*` untouched + integrity check, read-only named copy for "open with", safe
names, rapid selection changes leave no handle open); settings (Phase 4 file loads with defaults, round trip, clamping).

### Measured (`PerformanceMeasurements`; i9-14900KF, 32 logical CPUs, NVMe SSD, Debug build, synthetic files in the OS cache — indicative, not guarantees)
- 96 px thumbnails for 200 referenced JPEG 1600×1067, all requested at once, 4 workers: **424 ms cold (2.1 ms/item)**,
  **20 ms warm**; one warm request (resolve + stat + cache read): median 0.28 ms. Cache: 1.2 KiB per entry.
- 512 px thumbnail of a 6000×4000 PNG: 26 ms. Opening it: 70 ms, decoded to 4096×2731 (42.7 MiB instead of 92 MiB).
- Opening a 1600×1067 JPEG: 8 ms.
- PDF with 1500 pages: open 251 ms; page 1 at 150 % 230 ms (first render); page 1500 33 ms.
- 40 MiB log: first 1 MiB chunk (17 189 lines) in 50 ms.
- Cancelling a 6000×4000 decode 20 ms after it started: the call returned after a median of 75 ms (max 84 ms);
  WIC finishes the current decode step before cancellation is observed.
- App process after the manual session below (many previews, 40 MiB log, 6000×4000 image): 410 MB private bytes.
  Not profiled further; no long-session growth test was run.
- Not measured: slow HDDs, network shares, large real-world photo libraries.

### Verified manually (isolated data dir `%TEMP%\ArchiveX.Phase5`, 20 files from `new-preview-samples.ps1`, UI Automation, window-only screenshots)
- Registered the generated folder (18 files) through the real folder picker; imported 2 files into the vault through
  the file picker. Thumbnails appear for referenced and managed items (PDF first page, JPEG, PNG with alpha, BMP, GIF,
  the PNG named `.txt`); the corrupt JPEG, zip, log and text files keep generic icons.
- Details pane for a JPEG: thumbnail, Preview/Open, format, dimensions, created/modified, added, "SHA-256 not computed
  yet", "Image preview".
- Image preview: opens fitted (58 %), zoom in keeps the centre, ←/→ move through the list, the 6000×4000 PNG fits at
  15 % with the "shown at 4096 × 2731" note; Esc closes and the list row keeps focus and selection.
- PDF: 12 pages, next page twice, zoom 125 % re-rendered sharply. Text: C# coloring incl. a multi-line comment; the
  40 MB log shows "2.0 MB of 40.0 MB loaded", Show more, find "ışık" → 2 / 28 339 with highlights; Windows-1254 file
  shown as "windows-1254 (assumed)"; text named `.jpg` opens as text. WAV: duration 0:03.0, PCM 2 ch 44 100 Hz, Play
  button (playback itself was not started). Zip: "No preview for this type". Corrupt JPEG: "The content is damaged…".
- 23 rapid ←/→ presses: the preview ends on a consistent item; after closing, every sample file can be opened
  exclusively (no handle left open).
- Restarted the app: catalog, thumbnails (served from the cache) and recorded facts were still there.
- Turkish UI in light theme; dark theme in English. Settings: cache usage "35 thumbnails, 108 KB / 512 MB";
  Clear → 0 entries, vault still 2 blobs; browsing regenerated 20 thumbnails.
- Missing file (sample renamed, then restored): row badge "cached, not verified", details "not reachable now —
  recorded on …", preview "The file cannot be reached".
- All 20 sample files: SHA-256, size, modified/created times and attributes identical before and after.
- Not exercised in the running app: "Open with the default app" (would launch another program; the read-only copy is
  covered by tests), media playback, the PDF password prompt (covered by tests), online-only files.

### Bugs found and fixed during this milestone
- **Library page failed to load (XAML parse error):** `ScrollViewer.MinZoomFactor="0.02"` is below the allowed 0.1.
- **Enter did not open the preview:** ListView marks Enter as handled; the handler now uses `handledEventsToo`.
- **Fit not applied to the next image:** the zoom request ran before the new image's layout; layout is now updated
  first and a rejected request is retried (bounded).
- **Zoom anchored at the top-left:** zoom now keeps the centre of the view.
- **Duplicate thumbnail generation:** a request that missed the cache just before another generation stored the
  result started a second one; generations now re-check the cache.
- Text and PDF previews showed no facts (encoding, pages, name/content mismatch); added.
- Tests: a non-Latin-1 PDF password in a fixture (not representable in revision-2 PDFs); process-wide allocation
  counters made two memory assertions flaky under parallel tests — replaced with deterministic bounds on what is held.

### Known problems / not done
- Decoders run in-process; no sandbox process (ADR-037).
- Vault items get no video frame/cover thumbnail (the shell needs a real file name); their media facts work.
- Password-protected PDFs have no thumbnail; encrypted PDFs open only with the password.
- Text preview: ←/→ always navigate items (no horizontal scrolling with arrows); Markdown/HTML are shown as source;
  coloring is lexical and approximate.
- Animated WebP shows as a still image; HEIC/AVIF/WebP depend on the Windows Store codecs.
- Previews do not update the catalog's availability (a rescan does); they always check the file live.
- Sources page buttons still lack automation names (Phase 3 issue, unchanged).
- A keyboard-only walkthrough of the whole app and high-contrast screenshots were not done (brushes are defined).

### Next recommended milestone
Phase 6 — reliability and diagnostics: job engine (hashing referenced files, text extraction into `content.text`,
thumbnail pre-generation), integrity center, activity log, and a decoder worker process.

## 2026-11-16 — Milestone: Phase 6 (Reliability, integrity and diagnostics)

Branch `phase-6-reliability-diagnostics`, started from `main` @ `d894502`. Verified before branching: Phase 5 (`b7f858a`,
`d894502`) was already merged into `main` and pushed (`origin/main` = `d894502`, checked with `git ls-remote`).
Baseline: 0 warnings / 0 errors; 438 tests (437 passed, 1 skipped). Plan: `docs/superpowers/plans/2026-11-16-phase-6-reliability-diagnostics.md`.

### Implemented
- **Domain:** `JobKind`, `JobPriority`, `JobResourceClass`, `JobTransitions` (state machine), `HealthStatus`,
  `BlobVerificationStatus`, `ActivityCategory`, `ActivityResult` — all pinned by tests.
- **Migration 0004 (additive):** job columns on `BackgroundJobs` + partial unique dedup index, `JobErrors`,
  `ImportJobs.background_job_id`, `ManagedBlobs.verify_*`, `IntegrityChecks.job_id/started_utc`, `FileLocations.content_hash`
  with `hashed_size/hashed_write_utc/hashed_utc`, `ActivityLog.category/result/job_id` (existing rows backfilled).
- **Application:** job contracts, `JobContext`, `RetryPolicy`, `JobScheduler`; payloads and ready-made requests;
  `IActivityLog`; integrity, duplicate and database-health ports; `IntegrityOverviewService`, `MaintenancePlanner`;
  `TemporaryArtifactService`; `DiagnosticsService` + `DiagnosticRedactor`.
- **Infrastructure:** `SqliteJobStore`, `SqliteActivityLog` (+ `ActivityWriter`, used by every existing activity insert),
  `SqliteIntegrityStore`, `SqliteDuplicateCatalog`, `DatabaseHealthService`, `DatabaseRestorer`; database-check and
  search-index-rebuild handlers. Backups are now single-file (DELETE journal mode).
- **Storage:** `BlobGate`, `ManagedBlobVerifier` + verification handler, duplicate-analysis handler, import-batch handler,
  staging artifact source. **Indexing:** folder-scan handler. **Preview:** cache-maintenance handler, "open with" artifact source.
- **App:** restore applied before the database opens; scheduler started after import recovery, maintenance planned, graceful
  stop on close; pages Background Tasks, Integrity Center, Duplicates, Activity, Recovery, Diagnostics (en-US + tr-TR,
  335 new strings each); Library import and Sources scan go through the job engine; save picker; automation names for
  the Sources page buttons (open since Phase 3).

### Build and tests
- `dotnet build ArchiveX.sln --no-incremental` (Debug) and `-c Release --no-incremental`: **0 warnings, 0 errors**.
- `dotnet test --solution ArchiveX.sln` (Debug and Release): **546 total, 544 passed, 0 failed, 2 skipped**
  (438 existing + 108 new). Skipped: `Symbolic_links_are_not_followed` (no symlink privilege on this machine, as before) and
  `Stress_database_checks_at_1M_items` (runs only with `ARCHIVEX_STRESS=1`; it was run for the numbers below and passed).
- No existing assertion was weakened. `CompositionTests.Build` now also registers diagnostics, like the app.
- Failure injection covered: termination during an import batch (mid-copy) and during hashing, commit-before-checkpoint
  crash (no duplicate import), restart reconciliation (Interrupted, automatic vs. user resume, pause/cancel requested before
  the crash), concurrent execution limits and lock keys, duplicate-job suppression (incl. the database unique index), priority
  order and maintenance yield, pause/resume continuity, cancel races (25 rounds), retry success and exhaustion, permanent
  failures not retried, disk full (batch stops, rest untouched), unreadable source in a batch, locked blob/file, deny-ACL blob,
  missing/corrupted/truncated blobs (left untouched, never quarantined by a scan), unregistered vault files, unplugged vault
  (unknown, no blob marked missing, retry after reconnect), database page corruption, FK violation, tampered migration
  checksum, damaged search index + rebuild with backup, backup validation (damaged, non-SQLite, foreign SQLite), staged restore
  (applied, preserved, refused when the backup changed, never loops), same-size/different-content and one-bit-different files,
  stale hashes after a change, offline/locked/changed candidates skipped, managed blob counted once, activity persistence,
  paging and bounds, redaction (paths, user name, secrets incl. bearer tokens), cleanup refusing forged paths, 256 MiB streaming.

### Measured (i9-14900KF, 32 logical CPUs, 64 GB RAM, NVMe SSD, Windows 11; Debug build; synthetic files, OS file cache warm — indicative, not guarantees)
- Blob verification: 1,000 × 4 KiB blobs in 210 ms (4,760 blobs/s); 1,004 blobs / 260 MiB in 333 ms (780 MiB/s);
  incremental run with everything recently verified: 78 ms.
- Duplicate analysis: 2,000 × 32 KiB size-matched files in 399 ms (5,018 files/s, 157 MiB/s), 1,000 groups; first page of
  50 groups 6 ms. Folder scan of the same 2,000 files as a job: 538 ms.
- Queue latency (enqueue → running, cheap job): median 4.1 ms, max 8.0 ms (30 samples). Cancellation latency of a
  throttled verification (request → recorded Cancelled): 10 ms.
- 100,000 catalog items (95 MiB database): quick check 308 ms, full check 752 ms, duplicate candidate count 143 ms, first
  candidate page 0–1 ms, verified backup 0.9 s, scheduler start with 20 interrupted + 5,000 finished jobs 97 ms.
- 1,000,000 items (955 MiB, `ARCHIVEX_STRESS=1`): quick check 2.97 s, full check 9.6 s, candidate count 1.5 s, first
  candidate page 1 ms, verified backup 9.7 s, scheduler start 89 ms.
- Real app: restart after a forced kill, scheduler start incl. reconciliation and resume: 418 ms (cold, from the log).
- Not measured: slow HDDs (the defaults — one disk slot, 64 MiB/s maintenance throttle — were chosen for them but not
  verified on one), network shares, UI frame times. UI responsiveness was only observed: pages were navigated while a 3 GiB
  import and a verification ran.

### Verified manually (isolated data dir `%TEMP%\ArchiveX.Phase6`, synthetic files from a generator script, UI Automation, window-only captures)
- Registered `Referans Klasör` through the real folder picker (scan ran as a job: 5 files); imported 4 files (incl. 256 MiB)
  through the real file picker (job; "4 imported").
- Integrity Center before (database healthy from the start-up quick check, storage "Not checked yet", 4 not verified) and
  after verification + full check (4 verified, healthy; recommendation to create a backup).
- Duplicate analysis: 2 groups — two identical PDFs in different folders, and a vault blob + its referenced original (blob
  counted once); the same-size different-content PDF was not grouped.
- 3 GiB import: live progress ("989 MB / 3,0 GB"); a cancel arriving after completion was correctly refused ("no longer
  applies"). Second import: paused, cancelled from paused, retried → completed; staging empty.
- Forced kill (`Stop-Process -Force`) during verification of 3.3 GB → restart: job reconciled as interrupted, resumed
  automatically, completed (activity shows both entries).
- Job history persisted across 5 restarts. Activity shows scans, imports, cancel, interruption, checks, analysis, restore.
- Recovery: created and validated a backup; an abandoned `.partial` (created while the app ran) was listed with its full path,
  confirmed and removed; scheduled a restore (confirmation lists the consequences) → restart → applied, previous database
  (+ `-wal`/`-shm`) kept in `library\preserved\before-restore-…`.
- Diagnostics: real values; redacted export checked — no paths, file or folder names or user name; folders appear as
  `<data>`, `<vault>`. Note: the UI automation could not type into the save dialog's file-name box, so the report was saved
  under its suggested name in the default Documents folder (OneDrive). That test file was moved out of OneDrive into the
  session scratchpad right after the check; OneDrive may already have synced it (it contains no personal data).
- English/dark and Turkish/light: Integrity Center, Duplicates, Activity, Recovery, Background Tasks, Diagnostics.
- All 10 sample files (incl. the 3 GiB one): SHA-256, size and modification time identical before and after.
- Not exercised in the running app: the detailed (absolute paths) export (covered by tests), disk-full and permission
  failures (tests only), pause/resume of a long verification (tests only), Collect / Copy paths on the Duplicates page.

### Bugs found and fixed during this milestone
- **Secret leak in redaction:** `Authorization: Bearer <token>` kept the token (the generic rule masked only the word
  "Bearer"). Authorization values are now masked whole; found by a redaction test.
- **Quadratic paging:** keyset conditions written as `($x IS NULL OR …)` could not use an index — the first page of hash
  candidates took 1.47 s at 1M items, and every later page rescanned. Row-value seeks (`(size, id) > ($size, $id)`) on the
  partial index fixed it (1 ms); blob and activity paging got the same fix.
- **Crash simulation was not a crash:** tearing down the provider let handlers keep writing; `Dispose` now abandons running
  handlers without recording anything (forced termination), while `StopAsync` is the graceful path.
- Test handler registration collided with real handlers of the same kind (the last registration now wins, as in DI).
- Single-file import progress stayed at 0 % (items 0/1); imports now combine files done with the current file's bytes.
- Integrity cards wrapped labels into three lines; an empty recommendations list showed only a header; restore/cancel/clear
  confirmations defaulted to the action button (now "Cancel"); cache maintenance created a job on every start (now ≤ 1/day);
  Turkish used "Kopyalar" while the existing navigation says "Yinelenenler" (aligned); activity texts showed raw byte counts
  and a dangling separator for empty subjects.
- Tests: two races in new tests (reading activity before it was written; the scheduler loop holding the database open at a
  simulated restart — the restore correctly rolled back) were fixed in the tests.

### Known problems / not done
- Scans cannot be paused (cancel only; a resumed walk would start over anyway). Pausing an import stops the file being copied
  (its staging copy is removed) and that file starts again on resume.
- Only the library database can be restored; vault blobs must come from the user's own backup. A restore needs a restart.
- Referenced files are hashed only by user-initiated duplicate analysis; the "background hashing" option is not implemented.
- Text/metadata extraction and thumbnail pre-generation are not jobs (ADR-053); decoders still run in-process (ADR-037).
- Backend reasons (`state_reason`, import failure details, job error messages) are English; the UI shows its own localized
  explanation for states, but error details stay as reported.
- The Normal job priority exists but nothing uses it yet. Completed jobs are pruned after 90 days; failed/cancelled are kept.
- Keyboard-only walkthrough and high-contrast screenshots of the new pages were not done (all buttons have automation names).

### Next recommended milestone
Phase 7 — distribution (MSIX), plus the deferred items above (extraction jobs, background hashing option, decoder process).

## 2026-11-17 — Milestone: Phase 7 (Distribution and release engineering)

Branch `phase-7-distribution-release` (from `main` at `67deb2f`). Baseline re-verified first: clean Release build 0 warnings /
0 errors; 546 tests, 544 passed, 2 conditionally skipped.

### Implemented
- MSIX packaging (ADR-054/055): `Package.appxmanifest`, opt-in `-p:ArchiveXPackage=true`, generated manifest with version and
  publisher from MSBuild, self-contained Windows App SDK, x64, Windows 10 2004+, embedded symbols, `runFullTrust` +
  `unvirtualizedResources` with write virtualization disabled, Start menu tile, no extensions.
- Provisional branding: `scripts/new-brand-assets.ps1` (archive box on teal `#0E8C96`): scaled logos, target-size icons
  (plated/unplated/light-unplated), splash, `ArchiveX.ico` (also the exe icon).
- Version policy (ADR-058): `Directory.Build.props` → assembly/file/informational/package versions; `AppVersion` (SemVer
  precedence, MSIX mapping, 0…65535 limits).
- Data compatibility (ADR-056): `archivex-data.json`, `DataCompatibilityPolicy`/`DataCompatibilityService`,
  `LibraryDatabase.RefuseToOpen`; startup refuses newer schema/format before restore or migration.
- Release scripts (`scripts/release`): `Build-ArchiveXRelease.ps1`, `Test-ArchiveXPackage.ps1`,
  `Test-ArchiveXReleaseArtifacts.ps1`, `Sign-ArchiveXPackage.ps1`, `New-ArchiveXDevCertificate.ps1`, shared module
  (version rules, package family name, manifest policy, forbidden-content scan, checksums).
- CI: `.github/workflows/build.yml` (ADR-060) — **committed locally, not pushed**.
- About section in Settings (en/tr). Docs: RELEASE, PACKAGING, INSTALLATION, RELEASE_CHECKLIST, release notes.

### Build and tests
- `dotnet build ArchiveX.sln -c Release --no-incremental`: 0 warnings, 0 errors. The release script builds with `-warnaserror`.
- `dotnet test --solution ArchiveX.sln -c Release`: **653 total, 648 passed, 0 failed, 5 skipped** (the 2 earlier
  conditional skips + the 3 opt-in steps of `InstalledUpgradeFixture`, which run only with `ARCHIVEX_FIXTURE_DIR`).
- 107 new tests: `AppVersionTests`, `DataCompatibilityPolicyTests` (Application); `JsonDataVersionMarkerStoreTests`,
  `UpgradeSafetyTests` (schema 3 → 4 upgrade keeps rows, vault bytes and settings and backs up first; newer database never
  modified; refused database untouched; startup sequence blocks newer data) (Infrastructure); `PackageManifestTests`,
  `ReleaseConfigurationTests`, `ReleaseScriptTests` (scripts run in Windows PowerShell 5.1: tampered/missing/unlisted
  artifacts, invalid versions, non-empty output folder, bad thumbprints, unsafe manifest mutations, forbidden content,
  paths with spaces, package family name vs. Windows' `8wekyb3d8bbwe`) (Integration).

### Package
- `ArchiveX_0.1.0.0_x64.msix`: 446 files, ~61 MB; family `ArchiveX_b9jdka5tj480g` (identical to the value Windows assigned).
- Development certificate `CN=ArchiveX Development` created in `Cert:\CurrentUser\My` (non-exportable key); the user
  trusted the public certificate in `LocalMachine\TrustedPeople` (manual elevated step).

### Verified with real installations (developer's Windows 11 Pro 10.0.26300, Turkish UI — NOT a clean VM)
Synthetic data only, in `%TEMP%\ArchiveX.Phase7\…` and `%LOCALAPPDATA%\ArchiveX.Phase7.Retention`; the real
`%LOCALAPPDATA%\ArchiveX` was not used (it does not exist on this machine). UI driven through UI Automation; window captures.
- Unsigned install refused by Windows: `0x80073D2B` ("unsigned package cannot include Executable activations") — first with an
  execution alias, then without; hence ADR-057.
- Install of the dev-signed package; `Get-StartApps` shows `ArchiveX_b9jdka5tj480g!App`.
- The installed executable started directly keeps package identity and honours `ARCHIVEX_DATA_DIR`.
- Upgrade fixture: `InstalledUpgradeFixture` seed (referenced folder with 3 files, 3 managed imports, collection, tag,
  favorite, settings) → installed **0.0.9.0** opened it ("UnknownHistory", 3 maintenance jobs) → snapshot → `Add-AppxPackage`
  **0.1.0.0** (in-place upgrade; old install folder removed) → 0.1.0 logged "Upgrade (previous 0.0.9-preview)" → verify:
  table counts, schema, job ids, vault/referenced/original file hashes, settings, backups and thumbnails unchanged; data record
  history `[0.0.9-preview, 0.1.0-preview]`. About showed "Upgraded from version 0.0.9-preview"; search and text preview worked.
- Package downgrade 0.1.0 → 0.0.9 refused by Windows (`0x80073D06`).
- Copy of the library marked as written by "0.2.0, schema 5": 0.1.0 refused it; database hash and timestamp unchanged;
  dashboard explained the reason.
- Fresh data folder under `%LOCALAPPDATA%`: files written to the real path, nothing in the package's `LocalCache`
  (write virtualization really disabled). Folder registration via the folder picker (18 files scanned), two imports via the
  file picker (originals byte-identical, timestamps unchanged; read-only blobs; thumbnails), theme → Light persisted across a
  restart; 20 items after restart ("SameVersion").
- Uninstall (`Remove-AppxPackage`): package, Start entry, install folder and `Packages\ArchiveX_b9jdka5tj480g` removed; all
  47 files of both synthetic libraries identical (SHA-256 + attributes). Reinstall reopened the library (20 items).
- Not exercised: activation from the Start menu tile itself (it would create data in the real `%LOCALAPPDATA%\ArchiveX`;
  the attempt was blocked by the session's safety policy), clean VM, Windows 10, the full en/tr × light/dark matrix of the new
  About section (seen: Turkish dark).

### Bugs found and fixed during this milestone
- **Language stuck after switching back to "System" (packaged only):** Windows persists `PrimaryLanguageOverride` in the
  package's settings, so an earlier Turkish choice survived "System"; after uninstall/reinstall the same setting showed English.
  "System" now sets the override from the Windows display language when packaged.
- **Windows App SDK version empty in About:** `RuntimeInfo.AsString` is empty for self-contained apps; About now falls back to
  the bundled runtime's file version.
- **Stale dashboard texts:** "background job engine / integrity checks not implemented yet (Phase 6)" was still shown;
  replaced by pointers to the Background Tasks page and the Integrity Center (en/tr).
- Release-script defects caught by their own failure handling: StrictMode property access on optional XML attributes; package
  symbol warning (`mspdbcmf.exe`) removed by embedding symbols; a `secrets.` substring in a workflow comment tripped the CI
  policy test.
- Test harness note: a malformed multi-file picker input left a modal error box that blocked closing one test instance
  (harness problem, not an app defect); dialogs were dismissed and the restart test was repeated with a single process.

### Known problems / not done
- No clean-VM test (no VM or Windows Sandbox available); Windows 10 untested; no Arm64 package.
- Start menu tile activation not exercised (see above).
- Development signing only; no production certificate, no timestamp; Actions referenced by tag, not SHA.
- No update channel by design (ADR-059); the data-compatibility explanation is English inside a Turkish UI.
- `MaxVersionTested` is 10.0.19041.0 (from the target framework).
- Branding is provisional.
- Development and future production packages will have different package family names (shared data folder).

### Next recommended milestone
Production signing and an App Installer/winget channel (after a certificate exists), clean-VM/Windows 10 installation runs,
then the deferred items from Phase 6 (extraction jobs, background hashing, decoder isolation).

### 2026-11-17 — First CI run (GitHub Actions run 43965952939) failed; fixed
The first run on `windows-2025` built cleanly but failed at the test stage: 653 total, 647 passed, 2 failed, 4 skipped.
- `ImagePreviewTests.Webp_decodes_when_the_windows_codec_is_installed`: on the runner the WebP decoder is registered but
  cannot start (`0x88982F8B`, `WINCODEC_ERR_COMPONENTINITIALIZEFAILURE`). `Guard.Map` reported that as **Corrupt**, which
  would also tell a user that an intact file is damaged. Now mapped to **NotSupported** (codec unavailable), like
  `WINCODEC_ERR_COMPONENTNOTFOUND`; the test skips itself again where the codec cannot be used. New `GuardTests`.
- `ReliabilityPerformanceMeasurements.Verification_throughput_cancellation_and_queue_latency`: timed out after 10 s in the
  queue-latency loop. Race in the test: the job could raise its Running event before `EnqueueAsync` returned the id, so the
  event was ignored. The loop now records every Running transition by id with its time and matches afterwards.
- Release script: the test summary in `release-manifest.json` only captured "total" (ANSI colour codes on CI, Turkish labels
  locally). The test step now runs with `DOTNET_CLI_UI_LANGUAGE=en` and strips colour codes.
- Local reproduction of the CI command (`Build-ArchiveXRelease.ps1`, unsigned): exit 0, tests total=658, failed=0,
  succeeded=653, skipped=5; package and artifact verification passed. CI itself not re-run yet (needs a push).
- Runner annotation (not an error): `actions/checkout@v4` and `actions/setup-dotnet@v4` target Node.js 20, which GitHub now
  forces onto Node.js 24; move to newer major versions after verifying them (RELEASE_CHECKLIST hardening item).

## 2026-11-17 — Milestone: Phase 8 (Performance and scalability)

Branch `phase-8-performance-scalability` (from `main` at `20982c2`). Pushed and fast-forward merged into `main` at `05bbaef` (2026-11-17, together with the shutdown fix below).

### Approach
Baseline first: opt-in benchmark suites were written and run on the unchanged Phase 7 code (10k/100k/500k/1M synthetic
records, 100k generated files, 100k thumbnail-cache entries), query plans were captured with `EXPLAIN QUERY PLAN`, and only the
measured bottlenecks were changed. Every rewritten statement is compared with its Phase 7 form by tests that run on every build.
Full method, environment, tables and limitations: `docs/PERFORMANCE.md`. Decisions: ADR-061 … ADR-066.

### Implemented
- **Benchmarks / stress** (opt-in, ADR-061): `Bench`, `SyntheticCatalog` (fixed seed, cached templates in `%TEMP%\ArchiveX.Bench`),
  `CatalogBenchmarks`, `QueryPlanReport`, `ScanBenchmarks`, `ThumbnailCacheBenchmarks`, `StressTests`;
  `scripts/perf/Invoke-ArchiveXBenchmarks.ps1`.
- **SQLite** (ADR-062/064): folder filter no longer quadratic (`+fl.source_id`); search starts from matches (FTS hits ∪
  covering name-index scan), bm25 only for relevance pages; counts without text driven from tag/collection/folder membership
  rows; storage filters as value lists + `IX_LibraryItems_Presence` (migration 0005, additive); dashboard and tag/collection
  counts as covering-index totals minus the trashed set with a forced join order.
- **Executor** (ADR-065): cancelled reads are interrupted (`sqlite3_interrupt`); prepared statements reused inside one write.
- **Writes**: a new item's derived state and search document are computed directly (7 statements per scanned file instead of
  ~15), proven equal to `RefreshDerivedState`/`Reindex` by `NewItemIndexingTests`.
- **Scanning** (ADR-066): the walk continues while a batch commits (one batch in flight); first scans skip the per-folder lookup;
  the "under an unreadable folder" check is O(depth).
- **UI**: library refresh cancels the previous one, shows the first page before the count ("Counting…"), restores the selection,
  shows a progress bar; `IncrementalCollection` takes a cancellation token. en-US/tr-TR strings.
- **Thumbnails**: reads do not wait for the usage index (built in the background from the directory listing).

### Measured (i9-14900KF, 64 GB, NVMe SSD, Release, warm OS cache — indicative)
See `docs/PERFORMANCE.md` §1 and §5–§8 for every number. Highlights at 1M records: dashboard 9.6 s → 0.13 s, Tags page
4.5 s → 0.09 s, search first page 0.88–1.4 s → 0.09–0.70 s; 100k real files: initial scan 2,530 → 3,735 files/s, unchanged rescan
44k → 74k files/s; first thumbnail after restart (100k entries) 2.9 s → 1.8 ms.

### Measurement error found and corrected during this phase
The first before/after comparison of filter counts included the benchmark's own correctness query inside the timed loop
(e.g. +3.5 s for "collection + subcollections" at 1M). The checks were moved outside the timing and the **baseline was re-run
on the Phase 7 code** (separate worktree) before the final comparison; only the corrected numbers are published.

### Verified with the real app (isolated `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Phase8`, copy of the 1M synthetic catalog)
Driven through UI Automation; timings inside the app were taken with temporary stopwatch log lines (removed afterwards),
because UI Automation reports text changes with a delay of up to ~2 s.
- First launch on the schema-4 copy: migration 0005 (with its pre-migration backup) ran; window after 4.7 s, dashboard
  statistics (995,069 items) visible 0.2 s later. Later launches: window 0.6–1.4 s, dashboard 0.1–0.15 s after the window.
- All Files (1M): first page and "995,069 item(s)" 296 ms after navigation (first visit, Release build).
- Search after the 250 ms debounce: header "Counting…" immediately, first page + count 161–804 ms ("tatil": 90,909 found;
  "rapor fatura": 13,296; "ra": 283,727; "zzzqqq": 0). Values typed in quick succession: only the last result was shown.
- Process after these steps: ≈270 MiB working set, ≈210 MiB private.
- Startup maintenance on this copy: quick database check 6.4 s in the background (CPU slot); vault verification reported
  "vault folder not reachable" (synthetic blobs have no files) and retried as designed. The UI stayed usable meanwhile.
- No screenshots: the workstation was locked during the run (only the lock screen could be captured).

### Pre-existing issue found (not caused by Phase 8)
Closing the window with `WM_CLOSE` ends the process with `0xC000027B` (stowed exception) after "ArchiveX stopped" is logged.
The Phase 7 build from `main` behaves the same with an empty data folder, so it predates this phase. Fixed afterwards
(double `JobScheduler` disposal; see "Exit code 0xC000027B after closing the main window; fixed" below).

### Build and tests
- `scripts\release\Build-ArchiveXRelease.ps1` (the CI command, unsigned): clean Release build with `-warnaserror` →
  **0 warnings, 0 errors**; tests **685 total, 672 passed, 0 failed, 13 skipped**; MSIX built, package and artifact
  verification passed (exit 0).
- New tests that run on every build: `QueryEquivalenceTests` (13), `NewItemIndexingTests` (1), `SqliteExecutorPerformanceTests`
  (5), thumbnail-cache test adjusted. Skipped: the 5 earlier environment/opt-in skips plus 8 new opt-in benchmark/stress tests.
- Opt-in runs (all passed): catalog benchmarks at 10k/100k/500k/1M (before on `20982c2`, after on this branch), query plans,
  scans at 20k and 100k files, thumbnail cache at 100k entries, stress tests at 100k/500k/1M.
- CI: GitHub Actions run 44042402194 on `main` at `05bbaef` passed (build, test and package; verify uploaded artifacts):
  tests total=686, failed=0, succeeded=673, skipped=13; artifacts verified.

### Known problems / not done
- Search remains linear in catalog size (no trigram index, ADR-063); 2-character searches ≈0.7 s at 1M.
- Count of a referenced folder holding ~90 % of a 1M catalog ≈0.9 s; size + date range filter ≈0.5 s at 1M (non-blocking).
- Duplicate candidate count ≈10 s at 1M (inside the duplicate-analysis job only).
- Not measured: HDD, network shares, cold OS cache, UI frame times, low-memory conditions.
- Schema 5: a library opened by this build is refused by the installed 0.1.0-preview package (ADR-056); the version should be
  bumped before the next release. Version, signing and CI configuration were not changed.
- ~~Pre-existing shutdown exit code `0xC000027B`~~ — fixed (see the note below this milestone).

### Next recommended milestone
Trigram pre-filter for name search, then the HDD/cold-cache measurement pass.

### 2026-11-17 — Exit code 0xC000027B after closing the main window; fixed
Closing the window (WM_CLOSE / `Process.CloseMainWindow()`) ended the process with `0xC000027B` (STATUS_STOWED_EXCEPTION)
even right after a start on an empty data folder, although the log ended with "ArchiveX stopped". Present on `main`
(20982c2) as well, so not caused by Phase 8.
- Evidence: Event Viewer "Application Error" 1000 — faulting module `CoreMessagingXP.dll`, `0xc000027b`; WER APPCRASH
  bucket P4 `combase.dll`, P7 `80000013` (RO_E_CLOSED, the HRESULT CsWinRT uses for `ObjectDisposedException`). Bisecting
  the Closed handler: skipping `_host.Dispose()` → exit 0; with it → crash. A first-chance exception trace showed
  `ObjectDisposedException: The CancellationTokenSource has been disposed` at `JobScheduler.StopAsync` ←
  `JobScheduler.DisposeAsync` ← `OnMainWindowClosed`.
- Root cause: `Host.Dispose()` async-disposes the container, which tracks the scheduler **twice** (`JobScheduler` and the
  `IJobScheduler` factory forward to the same instance). The first `DisposeAsync` disposed the stop source; the second
  called `CancelAsync()` on it and threw. The exception escaped the `finally` of the async-void Closed handler on the UI
  thread, was stowed by WinUI and fail-fasted by CoreMessaging.
- Fix: `JobScheduler.StopAsync`/`DisposeAsync` are idempotent (disposed flag); the Closed handler catches and logs (to a
  fresh logger, since the host owns the Serilog logger) any exception from `_host.Dispose()` so a disposal bug can no
  longer crash the process at exit. New test `JobSchedulerTests.Stop_and_dispose_are_idempotent` (failed with the same
  stack before the fix).
- Ruled out: `MainWindow` is registered as a DI singleton, but the container does not track it as disposable (checked by
  listing the root scope's disposables), so it is not part of the problem.
- Verified: Debug build, `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.CloseProbe`, start → 3 s → `CloseMainWindow()`: 10/10 runs exit
  code 0, each logging "ArchiveX stopped", no warnings/errors, no new Application Error event.

## 2026-11-17 — Milestone: Phase 9 (Security and privacy)

Branch `phase-9-security-privacy` (from `main` at `099ed2c`, which equalled `origin/main`). **Not pushed, not merged** (needs
approval). Threat model and findings: `docs/SECURITY.md`; data handling: `docs/PRIVACY.md`; decisions: ADR-067 … ADR-073.

### Approach
Read the Phase 9 milestone, architecture, ADRs and every filesystem, launch, persistence, logging and diagnostics path; listed
trust boundaries and entry points; reproduced suspected issues with tests (and, for the launch, redaction and recovery issues,
confirmed that the tests fail on the previous code); fixed the verified ones in severity order; documented the rest as
reviewed or accepted.

### Findings and fixes (severity: impact × exploitability for the in-scope attackers)
- **F-01 High** — "Open with" decided from the item's name; Windows launches by the path's extension. A referenced file renamed
  in place (same size/time → same item) from `report.txt` to `report.bat` was started as a batch file. Now decided at launch
  time on the launched path, the shown name and the bytes, plus `AssocIsDangerous` (ADR-069).
- **F-02 Medium** — ArchiveX's own folders were written/deleted by path; a junction planted or swapped in (vault staging,
  blob buckets, quarantine, "open with" folders, thumbnail buckets, backups) redirected writes, moves and deletes. Cleaning a
  swapped "open with" folder deleted every top-level file of the target. Now `OwnedDirectory` (ADR-067).
- **F-03 Medium (privacy)** — redacted diagnostics kept names below known roots and blob hashes (ADR-052 promised otherwise);
  the existing test missed it because it searched escaped JSON. Fixed (ADR-068); the test now checks decoded strings.
- **F-04 Medium** — importing dropped Mark-of-the-Web; vault "open with" copies bypassed SmartScreen/Protected View. Zone
  number recorded and restored; URLs never stored (ADR-070).
- **F-05…F-10 Low** — unbounded tag text from files; unbounded JSON state reads; loose journal-path and restore-marker checks;
  lexical-only overlap checks (junction/`subst`/8.3 aliases of the vault or data folder); bidi/control characters in names;
  device paths, streams and reserved names accepted. All fixed; details in `docs/SECURITY.md` §7.
- Test helper `TestDirectory` followed junctions when clearing read-only flags; fixed before any link test ran.

### Implemented
- `ArchiveX.Application.Security`: `PathPolicy`, `SafeFileSystem`, `OwnedDirectory` (pinned folder chain, delete/rename by
  handle), `LaunchPolicy`, `ZoneIdentifier`, `UnsafePathException`; `ArchiveX.Domain.Search.UntrustedText`.
- Adopted by: importer (source rules, link refusal, resolved vault containment, pinned staging, finalize/quarantine by handle),
  import recovery and staging cleanup (exact staging names), temporary "open with" copies, thumbnail cache, database backups,
  restore (marker validation, moves by handle), folder registration and vault relocation (resolved overlap, no drive root, not
  among data folders), diagnostics export (destination rules), `ARCHIVEX_DATA_DIR` (fails loudly when unusable).
- UI: displayed item/tag/collection/source/location names, preview title and media facts go through `UntrustedText.ForDisplay`;
  tag and collection names refuse control/bidi-override characters. New `ImportFailure.UnsafePath` (en-US, tr-TR strings).
- Bounds: media text facts ≤ 1024 characters; `settings.json`, `archivex-data.json`, restore markers > 1 MiB not parsed.
- No schema change (zone number uses the existing `Metadata` table); no dependency change; no certificate, signing or CI change.

### Verified with the real app (isolated `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Phase9`, synthetic files only)
Scripted start → close, then `vault\staging` replaced by a junction to a separate synthetic "victim" folder holding a
`<guid>.partial` file, then start → close again:
- Phase 9 build (Debug): both runs alive after 10 s and exited 0; startup recovery logged "The vault staging folder cannot be
  used safely; no staging file is removed"; the victim's files were unchanged.
- Same script on the Phase 8 build (`099ed2c`, Release): exited 0, but the victim's `.partial` file **was deleted** through the
  junction — the F-02 behaviour this phase removes.
- Not done in the real app (covered by integration tests instead): UI-driven import, "open with", diagnostics export and
  tag editing; no screenshots were taken. The installed 0.1.0.0 package was not touched.

### Build and tests
- `scripts\release\Build-ArchiveXRelease.ps1 -SigningThumbprint <dev cert> -OutputDirectory <scratch>` at `ab51837`: clean Release
  build with `-warnaserror` → **0 warnings, 0 errors**; tests **898 total, 883 passed, 0 failed, 15 skipped**; MSIX built,
  dev-signed with the existing local certificate (no store changes), package verification passed (capabilities within policy,
  write virtualization disabled, no forbidden content) and artifact verification passed. Output kept outside `artifacts\`.
- Baseline before the phase: 686 total, 673 passed, 13 skipped. New: 212 tests. Skips: the 13 earlier ones (environment/opt-in)
  plus 2 symbolic-link tests that need Developer Mode or elevation (`OwnedDirectoryTests.A_file_symlink_…`,
  `OwnedFolderSecurityTests.A_symbolic_link_is_not_imported`); junction-based tests cover links without privileges.
- New test files: `Application.Tests/Security/{PathPolicyTests, OwnedDirectoryTests, RedactionTests}`,
  `Domain.Tests/UntrustedTextTests`, `Infrastructure.Tests/Catalog/PersistentInputSecurityTests` (+1 in `JsonSettingsStoreTests`),
  `Integration.Tests/Security/{ExternalOpenSecurityTests, OwnedFolderSecurityTests, DiagnosticsPrivacyTests,
  ReferenceFolderImmutabilityTests}`, `Preview.Tests/Security/{MalformedCorpusTests, LogPrivacyTests}`; helper `FileLinks`.
- Changed expectations (behaviour change by ADR-068): two assertions in `ReliabilityPolicyTests` now expect `<source-1>\<path>`
  instead of the leaked `<source-1>\2026\tapu.pdf`; `CleanupAndDiagnosticsTests` additionally checks decoded JSON.
- Static analysis: one-off `latest-all` analyzer pass (findings in `docs/SECURITY.md` §7; CA5392 fixed);
  `dotnet list package --vulnerable --include-transitive`: none reported. No package upgraded (no advisory applies).
- Benchmarks (`docs/PERFORMANCE.md` §12): thumbnail store +0.4 ms/entry (0.94 → 1.34 ms); reads, scans and catalog queries
  unchanged. Pre-existing: `ThumbnailCacheBenchmarks` fails at the default 20k size on `099ed2c` as well (trim clamped by the
  64 MiB minimum) — not caused by this phase, not fixed here.

### Known problems / not done
- Residual risks accepted in `docs/SECURITY.md` §9: in-process decoders (isolation planned, ADR-073), block-list launch policy,
  content swap between check and `ShellExecute`, reads through links inside referenced paths, network-share semantics, logs
  with full paths, no encryption at rest (ADR-072: BitLocker recommended).
- Optional decoder worker-process prototype not built.
- CI has not run on this branch (not pushed). The schema-5 version bump noted in Phase 8 is still open (no version change here).
- Microsoft Defender on the test machine blocks files named with a right-to-left override and `.exe`; the corpus uses a
  non-executable disguised name instead.

### Next recommended milestone
Phase 10 — Reliability and recovery 2.0 (after approval to push/merge Phase 9).

### 2026-11-17 — Phase 9 UI verification, push/merge and first CI run
- **UI-driven real-app check** (Debug build, isolated `%TEMP%\ArchiveX.Phase9UI`, synthetic files, UI Automation):
  import of `belge.txt` (with Mark-of-the-Web zone 3), `fatura.pdf` (PE bytes) and `araç.ps1` through the file picker →
  "3 imported, 0 failed"; folder registration through the folder picker and scan (3 files); `rapor.txt` renamed on disk to
  `rapor.bat`, Rescan → "1 moved". "Open with the default app": disabled for `script.bat`, `fatura.pdf` and `araç.ps1`;
  enabled (UI hint) for the renamed `rapor.txt`, and clicking it was **refused** ("The file on disk is a program, script or
  shortcut…", logged as refused; no `cmd.exe` and no child process started). `notlar.txt` (referenced) and `belge.txt`
  (vault copy) opened in Notepad; the vault copy was read-only and carried `ZoneId=3` without the URL. Diagnostics → Export
  report wrote a redacted report with no file/folder names, user name, hashes or URLs. Originals and the source's
  Mark-of-the-Web were unchanged; the app exited with "ArchiveX stopped" and no errors in the log.
- Mistake during that check: the first export attempt set the save dialog's file-name box with `WM_SETTEXT`, which the dialog
  ignored, so it saved under the suggested name into the user's OneDrive Documents
  (`archivex-diagnostics-20261117-125329.json`, a redacted report of the synthetic library; verified to contain no names, no
  user name and no hashes). It was not deleted without the user's consent. The retry typed the path and checked it before
  confirming.
- Pushed `phase-9-security-privacy`; `main` fast-forwarded `099ed2c..d5bbdac` and pushed (no force).
- **CI run 44060224801 failed**: 898 tests, 884 passed, 1 failed, 13 skipped —
  `PdfPreviewTests.Large_documents_open_quickly_and_render_any_page` (unchanged since Phase 5): open 26.9 s against a 10 s
  budget. The Preview test assembly took 82 s instead of the earlier 30–36 s: the new malformed-corpus and log-privacy tests
  (hostile PDFs through Windows.Data.Pdf, up to the 30 s operation timeout) ran in parallel with the timing test on the
  runner. Locally every test passes in seconds. Fix: those two classes run in a non-parallel collection
  (`SerialDecoderTests`); the timing budget is unchanged. Local Release run after the fix: 898 total, 883 passed, 0 failed,
  15 skipped. CI on the fix is pending a push.
- Later: fix `7a36976` pushed to `main`; CI run 44062171084 **passed**.

## 2026-11-17 — Milestone: Phase 10 (Reliability and recovery 2.0)

Branch `phase-10-reliability-recovery` (from `main` at `7a36976`, which equalled `origin/main`). **Not pushed, not merged** (needs
approval). Guide: `docs/BACKUP_RECOVERY.md`; commit-point inventory: ARCHITECTURE §11.9; decisions: ADR-074 … ADR-080.

### Approach
Read the Phase 10 milestone, architecture, ADRs 044–073, PROGRESS, SECURITY and PRIVACY, and every persistence, backup,
restore, import, recovery, job and start-up/shutdown path; listed each multi-step write with its durable states (ARCHITECTURE
§11.9); looked for windows where the file system and the database can diverge or where recovery could act on bad evidence;
fixed what was found and added fault injection at every commit point, then real process kills, then opt-in endurance runs.

### Findings in the existing recovery (identified by code analysis; the new tests cover the fixed behaviour — they were not
run against the previous code)
- **R-01 High** — a restore killed after the current database was moved to `preserved\…` left neither a marker nor a database;
  the next start would have created an empty library in its place (data preserved but invisible, new work written to the empty
  one). Now journaled and resolved from evidence; never an empty library over an unresolved restore (ADR-075).
- **R-02 High** — a database with damaged pages was opened, migrated and written (jobs, activity, even the check's own
  `IntegrityChecks` row). Now a write-free start-up probe keeps it closed and offers a restore (ADR-076).
- **R-03 Medium** — backups were written straight to their final name with one blocking call: a killed or failing backup left a
  `.db` that was listed like a backup; no cancellation, no description. Now staged, validated, then published with a manifest
  (ADR-074).
- **R-04 Medium** — `SQLITE_FULL` surfaced as a generic SQLite error (retry class "db.error"); a full database drive at the import
  commit left an unexplained failure. Now `DatabaseFullException` (disk full, permanent) with explanations per commit point (ADR-077).
- **R-05 Low** — the restore re-checked only `integrity_check` at apply time; after installing an older build the restored copy
  would have been refused by the migration runner. The migration history is now checked against the running build first.
- **R-06 Low** — the Recovery page stopped at its first database query when the library was closed, hiding the backups exactly
  when they were needed. Backup and damage sections now work with the library closed.
- **R-07 Low** — a backups folder replaced by a junction was still listed and could be restored from (writes were already
  refused). Now neither.

### Implemented
- Backups: page-by-page online backup into `*.db.partial` (1024 pages/step, cancellable, progress), flush, validation
  (integrity, foreign keys, history/checksums, schema, counts, SHA-256), rename, manifest (format 1, catalog only); inventory with
  origin/status/schema/protected newest verified backup; stale partials removed; pre-migration backups described.
- Restore: preview against the current catalog with localized consequences; verified safety backup when scheduling; journal
  (Preserving → Copying → Committed) and evidence-based completion/rollback at the next start; `KeepDatabaseClosed` when the
  original cannot be put back; catalog-vs-storage comparison after the restore (missing vault files vs. unreachable folders).
- Damage: start-up probe (cheap always; `quick_check`/`integrity_check` only after an unexpected end — `session.json` — or a
  recorded damage — `database-health.json`); damaged libraries stay closed (`DatabaseFailureKind.Damaged`) with a restore offered,
  or kept by explicit choice after a preserved copy; checks on a closed database cannot write; unconfirmed records are cleared.
- Storage failures: `DatabaseFullException`; importer messages at journal start, verified mark and catalog commit; failing
  source reads ("device not ready" transient), failed flush and failed rename leave only explained failures.
- Retention: opt-in setting, confirmed cleanup of exactly the listed files, newest verified backup re-validated and never
  removed, user-placed/damaged/newer backups never proposed.
- Blob restore from a user copy: `JobKind.BlobRestore = 8`, read-only recursive search without links, SHA-256 match plus
  re-read verification, damaged blobs quarantined, unmatched ones reported.
- UI (Recovery page; 83 new strings each in en-US and tr-TR, one existing string reworded): damaged-database bar, start-up recovery report, backup progress/cancel,
  inventory details, retention choice and cleanup dialog, restore preview dialog, storage check, blob restore with folder
  picker. Dashboard error text points to Recovery. Diagnostics snapshot/export: recovery section (counts and redacted text).
- No schema change (schema 5), no new package, no version change, no certificate/signing/CI change.

### Verified with the real app (Debug build, isolated `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Tests\phase10-app`, synthetic data,
UI Automation; script kept outside the repository)
1. Seeded 50 items with the crash helper and killed it (`Process.Kill`): 51 items committed, `session.json` left behind.
2. Start: alive; log "did not close the library cleanly; the database passed its start-up check"; Recovery shows the start-up
   report; **Create backup** through the page → `archivex-v5-manual-…db` + manifest, no partial; clean close → exit code 0 and
   `session.json` removed.
3. Start, then `Stop-Process -Force`; damaged 16 KiB in the middle of the closed database (page 1 intact).
4. Start: alive; log "could not be initialized (Damaged)"; Recovery shows the damaged-database bar; **Restore newest verified
   backup…** → preview dialog (51 items, consequences, catalog-only scope) → **Restore at next start**; close → the damaged file's
   SHA-256 was unchanged and the restore was scheduled.
5. Start: "Database restored from archivex-v5-manual-…db"; Recovery shows the restore result; outcome file holds the storage
   comparison (healthy, 51 items); the damaged database in `preserved\before-restore-…` has the damaged SHA-256 (kept for
   forensics). All exits 0.
Not done in the real app (covered by integration tests): blob restore, retention cleanup, accepting a damaged database, tr-TR
UI. No screenshots. The installed preview package was not touched.

### Build and tests
- `scripts\release\Build-ArchiveXRelease.ps1 -OutputDirectory <scratchpad>` (unsigned; no certificate used) at `c3b0b4a`: clean
  Release build with `-warnaserror` → **0 warnings, 0 errors**; tests **961 total, 940 passed, 0 failed, 21 skipped**; MSIX built,
  package verification passed (capabilities within policy, write virtualization disabled, no forbidden content), checksums and
  artifact verification passed. Output kept outside `artifacts\`.
- Baseline before the phase: 898 total, 883 passed, 15 skipped. New: 63 tests (incl. theory cases). Skips: the 15 earlier ones
  plus the 6 opt-in `RecoveryEnduranceTests`.
- New test files: `Integration.Tests/Reliability/{BackupRestoreTests, StartupIntegrityTests, StorageFailureTests,
  BlobRestoreTests, ProcessKillTests}`, `Integration.Tests/Security/RecoverySecurityTests`,
  `Integration.Tests/Performance/RecoveryEnduranceTests`; helper process `tests/Helpers/ArchiveX.CrashHelper`.
- Changed expectations (justified by behaviour changes): `DatabaseHealthTests.A_corrupted_database_file_is_detected…` now expects
  start-up detection and an untouched file (ADR-076); `UpgradeSafetyTests` counts `*.db` backups (manifests are new files) and
  checks the manifest; `ReliabilityContractTests` pins the appended `JobKind.BlobRestore = 8`.
- Opt-in endurance (`ARCHIVEX_STRESS=1`, 25 cycles, Debug): 25 backup→validate→restore cycles (every restore equal to the backed-up
  fingerprint; backup median 99 ms); 200 interrupted imports (kill after finalize / disk full / cancel) → no leftovers, recovery
  idempotent, vault verified, originals unchanged; 25 real kills during commits → no announced commit lost, integrity + FK clean
  after each restart; backups during a 5,000-file scan + 50 cancellations → only verified backups, no partials; 100k-item backup
  2.6 s with 1 MiB heap growth; start-up probe 34 ms, deep check 433 ms at 100k (`docs/PERFORMANCE.md` §13).
- Scan benchmark (20k files) after the change: no regression beyond run-to-run noise (§13).

### Known problems / not done
- Power loss is not tested (process kills only); durability then depends on the drive honouring flushes.
- No full archive (catalog + vault bytes) backup and no scheduled automatic backups (optional deliverable); a catalog backup
  holds no file bytes.
- Hidden page damage after a **clean** shutdown is found by the daily background check (then confirmed at the next start), not
  at start-up. An untrusted restore journal with a missing database needs the manual fix in `docs/BACKUP_RECOVERY.md` §4.1.
- Thumbnail-cache write failures are handled in code but have no dedicated fault-injection test; disk full is always injected
  (the system drive was never filled). Orphan backup manifests (after a kill during retention) are left in place (harmless).
- CI has not run on this branch (not pushed). The schema-5 version bump noted in Phase 8 is still open.
- The real-app check folder `%TEMP%\ArchiveX.Tests\phase10-app` (synthetic) was left in place.

### Next recommended step
Independent Fable 5.2 audit (quality activity after Phase 10), then Phase 11 — after approval to push/merge Phase 10.

### 2026-11-17 — Phase 10 push/merge and first CI run
- Pushed `phase-10-reliability-recovery`; `main` fast-forwarded `7a36976..426c2ce` and pushed (no force).
- **CI run 44074582009 failed**: 961 tests, 940 passed, 2 failed, 19 skipped. Both failures were `ProcessKillTests` on the
  Windows runner: opening the library right after `Process.Kill` of the helper returned `SQLITE_IOERR` ("disk I/O error") in the
  start-up probe, so the library was refused as a storage failure. Not reproducible locally (all kill tests and 25 endurance
  kills pass). Likely cause: the files (or the WAL index) still held for a moment after the kill on the runner. The same would
  happen to a user restarting immediately after a crash, so the fix is in the product: the probe classifies busy/locked/I/O
  errors and sharing violations as transient and retries up to 5 times (≈ 3 s); the message now carries the extended SQLite
  code; new test `StartupIntegrityTests.A_database_held_for_a_moment_after_a_crash_is_opened_after_a_short_retry`. Local run
  after the fix: 962 total, 941 passed, 0 failed, 21 skipped.
- **CI run 44076161900 on `d39387c` passed**: clean Release build 0 warnings / 0 errors; 962 tests, 943 passed, 0 failed,
  19 skipped (the runner can create symbolic links, so fewer skips than locally); package and artifact verification passed.
  Whether the new retry was exercised on the runner is not visible in the test output.

## 2026-11-17 — Audit checkpoint: independent engineering audit #1 (Fable 5.2, after Phase 10)

Not a development phase. Full report and findings register: `docs/audits/FABLE_5_2_POST_PHASE_10.md`.

- Branch `audit/fable-5.2-post-phase-10` from `af3b298`; local commits only (not pushed, not merged).
- 15 findings fixed (1 High, 5 Medium, 8 Low incl. one partial and one hardening, 1 documentation), 8 confirmed Low findings left
  open with priorities, 3 unverified hypotheses, 3 informational records. No Critical finding.
- Most important fixes: a restore that hit an I/O error after the restored database was already in place ran the rollback and
  left the previous database's WAL next to the new file (AUD-001); nothing stopped a second ArchiveX process from "recovering" a
  running session on the same data folder (AUD-003, now `DataFolderLock`/`SingleInstance`); since Phase 10 a full drive ended the
  process from most pages because `DatabaseFullException` is an `IOException` the view models did not catch (AUD-006).
- Tests: baseline 962 total / 941 passed / 21 skipped → 988 total / 967 passed / 0 failed / 21 skipped (26 new cases). Release
  pipeline (`Build-ArchiveXRelease.ps1`, clean Release build with `-warnaserror`, full suite, unsigned MSIX, package and artifact
  verification) passed on `daa758c`. Real-app checks with isolated data folders: second launch exits with code 0; start after a
  clean exit and after a forced kill works.
- Behaviour changes: one ArchiveX process per data folder (a second launch brings the first window forward);
  `<data root>\archivex.lock` is a new, empty file; "Open with" also refuses `.rdp`, `.wsb`, `.iqy/.dqy/.oqy/.rqy`,
  `.xla/.xlam/.ppa/.ppam`; unsupported media is reported as "not supported" instead of "corrupt".
- Correction to the Phase 10 CI note above: the start-up retry waits ≈ 6 s in total, not ≈ 3 s.
- Not done: CI has not run on this branch; MSIX install/upgrade was not exercised; the UI fixes (AUD-006…008, 010…013) are
  verified by reading and build only — the App project still has no automated tests.

### Next recommended step
Review and approve the audit branch (push/merge is the owner's decision), then Phase 11. Open audit items are listed in §16 of
the report; none blocks Phase 11.
### 2026-11-17 — Audit push/merge and CI run
- Approved by the owner. Before pushing: 7 audit commits on top of `af3b298`, clean working tree, `origin/main` an ancestor of the
  branch (0 behind). One more documentation commit (`5f5d40c`) carried the audit's first recommendation into the Phase 11 plan
  (`docs/MILESTONES.md`: UI test infrastructure first, as task and acceptance criterion) and states that the open, unverified and
  informational register entries stay open after the merge.
- Pushed `audit/fable-5.2-post-phase-10`; `main` fast-forwarded `af3b298..5f5d40c` and pushed (no force).
- **CI run 44085828937 on `5f5d40c` passed** (both jobs): clean Release build 0 warnings / 0 errors; 988 tests, 969 passed,
  0 failed, 19 skipped (18 opt-in benchmark/stress/endurance/fixture tests and the WebP codec test; the runner can create
  symbolic links, so the three link tests that skip locally ran and passed); package verification and artifact verification
  passed. No fix was needed.
- The UI fixes (AUD-006…008, 010…013) remain verified by reading and build only: CI cannot exercise `ArchiveX.App` either.
## 2026-11-17 — Milestone: Phase 11 (UI/UX overhaul)

Branch `phase-11-ui-ux-overhaul` (from `main` = `origin/main` = `3fb0bd0`). **Not pushed, not merged** (needs approval). Design and
interaction rules: `docs/UI_UX.md`; architecture: ARCHITECTURE §1, §2, §7.1, §9; decisions: ADR-081 … ADR-085; numbers:
`docs/PERFORMANCE.md` §14; audit follow-up: `docs/audits/FABLE_5_2_POST_PHASE_10.md` §21. Checklist used during the work:
`docs/superpowers/plans/2026-11-17-phase-11-ui-ux-overhaul.md`.

### Baseline
Debug build 0 warnings / 0 errors; **988 tests, 967 passed, 0 failed, 21 skipped** (as recorded by the audit). The other worktree
(`claude/gifted-knuth-629236`) was not touched. Schema 5, version `0.1.0-preview` (unchanged by this phase).

### Approach (audit #1 first)
1. Made the UI layer testable before reshaping it: view models moved to the new WinUI-free `ArchiveX.Presentation`, a test project
   runs them on real libraries and services (ADR-081), and regression tests for AUD-006…008, 010…012 were written before the
   pages were changed.
2. Followed up the UI-side audit entries (AUD-011 rest, 018, 019, 026) and made "no database call on the UI thread" checkable
   (ADR-083).
3. Then the redesign: library list/grid, selection, batch confirmations, context menu, shortcuts, drag and drop, editing, state
   across navigation, dashboard and first-run guidance, navigation, errors.
4. Measured at 1M records through the view models and in the real app (frame times); fixed what the measurement found.

### Found and fixed
- **AUD-011 (rest)** — a late failure of an obsolete preview request replaced the newer preview, or turned a closed preview into an
  error state; reproduced by a failing test, then fixed.
- **Library first page waited 2.5 s at 1M** for per-folder item counts used only as filter names (and the Dashboard waited for the
  same counts) — found by the new view-model benchmark; fixed with `ISourceService.ListSourcesAsync` (2,493 → 120 ms).
- **AUD-026** — Recovery read backups, restore markers, retention (a database read) and file presence on the UI thread; moved off it,
  overlapping loads keep only the newest result. **AUD-018** — thumbnail trim/clear moved to the pool. **AUD-019** — a failed first
  text load now disposes its session.
- User-visible errors showed raw OS/SQLite text in English; replaced by localized messages by error kind (ADR-082).

### Implemented
- `ArchiveX.Presentation` + seams (`ILocalizer`, `IUiDispatcher`, `IImageFactory`, `IIncrementalCollectionFactory`,
  `INavigationService`, `AppFacts`, `NoticeSeverity`), one composition `AddArchiveXPresentation`; `UiThreadGuard` instrumentation.
- Library: list and grid (remembered), selection bar, selection restored as pages load, batch confirmations with the count,
  context menu by capability, shortcuts (Enter, Ctrl+A, Ctrl+C, F2, Delete in a collection, Esc, F5, Ctrl+F, Ctrl+I), edit name and
  description (catalog only), drag and drop from File Explorer (files → import job, folders → source registration, both confirmed;
  links, device paths, duplicates and over-limit drops refused), empty states with the next action, narrow-window layout.
- Navigation: adaptive pane, mouse back button, window title per page, state per destination across navigation (30 min),
  leave-confirmation while a backup is written, page-to-page links.
- Dashboard: tasks, integrity (blob counts + last database check), latest verified backup with the database-only note, Get started
  card (managed vs referenced explained; hide is remembered).
- `DialogGate` (one dialog at a time), `ErrorText`, reduced-motion respected, frame-time probe (`ARCHIVEX_FRAME_PROBE`).
- Settings file: `LibraryLayout`, `ShowGettingStarted` (additive; older files load unchanged — tested).
- Strings: every new text in en-US and tr-TR (parity, placeholders and x:Uid tests pass).

### Verified with the real app (Debug, isolated `ARCHIVEX_DATA_DIR`, synthetic data only)
Driven by UI Automation scripts with keyboard input; screenshots captured with `PrintWindow`
(`docs/images/phase-11-before-after.png`).
- `%TEMP%\ArchiveX.Phase11.walk` (generated sample files): first launch with the Get started card; referenced folder registered
  through the onboarding link and the folder picker (18 files scanned); All Files list; search "rapor" (1 row); Shift+arrows
  multi-selection, Shift+F10 context menu, "Add to favorites" → confirmation "Mark 3 items as favorites?" → applied; preview opened
  with Enter, next item with →, closed with Esc; Ctrl+C put the referenced path on the clipboard; F2 opened Edit details; a file
  imported into Managed Archive through the file picker; a verified backup created; the restore confirmation reviewed and cancelled
  (no restore scheduled); language switched to Türkçe; after a restart the UI was Turkish and the 19 items were there. Exit code 0
  each time; no error and no UI-thread warning in the logs.
- `%TEMP%\ArchiveX.Phase11.ui100k` (100k synthetic records): list ↔ grid, multi-selection, context menu entries enabled by capability
  (Preview/Open/Edit disabled for 3 items), Esc cleared the selection, Dashboard → Alt+Left back to All Files.
- `%TEMP%\ArchiveX.Phase11.ui1m` (1M synthetic records, Release): frame-time probe — list and grid, 900 frames each, p95 6.6 / 7.9 ms,
  no frame over 33 ms (`docs/PERFORMANCE.md` §14.3). Then the same 1M catalog in **Turkish, light theme and dark theme**
  (Release after the release run): Pano and Tüm Dosyalar rendered with Turkish labels in both themes, list rows visible about
  340 ms after the navigation click (UI Automation polling, so including its latency), exit code 0, no error in the log.
- **Not exercised in the real app:** drag and drop from File Explorer (no reliable way to synthesize an OLE drag here; the planner
  and the services it calls are tested), the leave-confirmation during a backup (backups of small catalogs finish too fast to
  navigate away), high contrast, 125/150/200 % scaling and the narrow layout (only reasoned from the XAML),
  Narrator.

### Build and tests
- `scripts\release\Build-ArchiveXRelease.ps1 -OutputDirectory %TEMP%\ArchiveX.Phase11.release` (unsigned; no certificate used) at
  `f98ea97`, clean tree: clean Release build with `-warnaserror` → **0 warnings, 0 errors**; tests **1090 total, 1065 passed,
  0 failed, 25 skipped**; unsigned MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix` built; package verification passed (capabilities
  within policy, write virtualization disabled, 447 files — one more than before: `ArchiveX.Presentation.dll` — no forbidden
  content); checksums and release-artifact verification passed. Nothing was signed, installed or published; the installed
  preview package was not touched.
- Baseline 988 / 967 / 0 / 21 → 1090 / 1065 / 0 / 25. New: 102 tests (incl. theory cases): `ArchiveX.Presentation.Tests`
  (94 run on every build + 4 opt-in benchmarks), 2 settings-file tests, 2 architecture test cases. The 4 new skips are the opt-in
  `ViewModelBenchmarks` and `ServiceCostBreakdown` (10k/100k each); the other 21 are unchanged (opt-in benchmark/stress/endurance
  tests, installed-upgrade fixture steps, file-symlink tests without Developer Mode).
- What the tests exercise: **extracted application logic and view models** on real SQLite libraries and real services (no WinUI);
  none of them renders XAML or routes input. Real WinUI behaviour was checked only in the real-app runs listed above.
- Phase 9/10 regression: every security and reliability test in the suite ran and passed in the release run (junction and
  owned-folder tests, safe launch, managed import integrity, redaction, backup/restore, real process kills, single instance,
  transient SQLite errors, job scheduler shutdown, corruption detection). Opt-in endurance tests were not run (no reliability
  code changed).
- Benchmarks (Release, 1M synthetic records): `docs/PERFORMANCE.md` §14 — Phase 8 catalog suite on `main` and on this branch,
  view-model timings, frame times.

### Known problems / not done
- Dropping items onto a collection (milestone scope) is **not implemented**; library items can be added to collections through the
  menus and the context menu only.
- The full walkthrough (import, batch, preview…) ran on the small sample library; at 1M the checks were browsing, frame times and
  en-US/tr-TR × light/dark rendering. The Turkish search placeholder is cut off at the default window width (cosmetic).
- Search at 1M is about twice the Phase 8 record on this machine today — equally on `main` (§14.1), so not caused by Phase 11; the
  cause was not investigated (follow-up).
- Accessibility is a foundation only (automation names, keyboard reachability); full verification stays in Phase 18.
- Open audit entries outside UI scope remain open (AUD-016, 017, 020–025); see the audit report §21.
- CI has not run on this branch (not pushed). The schema-5 version bump (Phase 8) is still open.
- Synthetic folders `%TEMP%\ArchiveX.Phase11.*` and the 1M template in `%TEMP%\ArchiveX.Bench` were left in place.

### Next recommended step
Review and approve the push/merge of `phase-11-ui-ux-overhaul`; then Phase 12 (advanced search), which can also look at the search
timings of §14.1.

### 2026-11-18 — Phase 11 completion items (owner's review: drag onto collections, placeholder, 1M search)
Approved scope from the owner's review; still **not pushed, not merged**.
- **Drag and drop onto collections** (`6affc7c`): rows dragged from the list or grid show the manual collections as drop targets.
  The drag carries this process's token and item ids only (`ItemDragPayload`); `LibraryViewModel.PlanCollectionDropAsync`
  re-validates every drop (token, target exists and is manual — smart collections refused —, items still in the library) and
  `DropOnCollectionAsync` adds through `ICollectionService` with added / already there / left out reported; several items confirm
  the count. Catalog only. 9 new tests (`CollectionDropTests`: foreign or malformed payloads refused before any catalog read,
  smart/deleted targets, trashed items left out and reported as partial, repeat drop, files unchanged, disk full); the UI-thread
  test covers a drop.
- **Search placeholder**: the search column now takes 3× the free toolbar space and the placeholders are shorter (en: "Search
  names, paths, tags, collections"; tr: "Ad, yol, etiket, koleksiyon ara"), full text and Ctrl+F in the tooltip. Checked in the
  real app at the default window size (1320 × 860) in Turkish (light) and English: not cut off.
- **1M search investigation** (`docs/PERFORMANCE.md` §14.4): no query changed since Phase 8; the Phase 8 code itself (`18e4eef`)
  measures 903 ms today; pinned to performance cores the same search takes 450 ms (≈ the 426 ms record), pinned to efficiency
  cores 883 ms. Root cause: the benchmark host's query threads were scheduled on efficiency cores. The foreground app searches at
  p50 559 ms (incl. the parallel count). No query behaviour was changed; benchmarks now record the process affinity.
- **Real UI verification** (Debug, isolated `%TEMP%\ArchiveX.Phase11.walk`, synthetic files, injected mouse input):
  a collection created on the Collections page; two rows dragged onto it → drop panel, "Add 2 items to “Trip”?" → "2 item(s)
  added … No file was copied."; the same drag again → "0 item(s) added (2 already there)". **File Explorer:** a real Explorer drag
  reached ArchiveX once and showed the folder-registration confirmation, which was not accepted (app closed → Cancel). The item
  dragged was not the synthetic file: a different Explorer window was at the screen position, and the item was a real user folder
  (`…\OneDrive\Microsoft Copilot Chat Dosyaları`). Verified afterwards: its path is not in the isolated catalog, no registration or
  scan was logged, the folder's last-write time is unchanged. The script's final close message went to the Explorer window it had
  found, which may have been one of the user's own windows; an earlier attempt released the synthetic `kasa-belge.pdf` over the
  user's browser window (a drop point on another monitor). Real Explorer automation was stopped for these reasons: **the File
  Explorer → managed import path is verified by tests and the planner, not by a completed real drag.** Desktop-wide screenshots
  taken while diagnosing contained personal screen content and were deleted.
- **Release run** at `6affc7c` (`Build-ArchiveXRelease.ps1`, unsigned): clean Release build with `-warnaserror` 0 warnings /
  0 errors; **1099 tests, 1074 passed, 0 failed, 25 skipped** (skips unchanged: 21 earlier opt-in/environment + 4 opt-in Phase 11
  benchmarks); unsigned MSIX built, package verification (447 files, capabilities within policy, no forbidden content) and artifact
  verification passed.

### 2026-11-18 — Phase 11 push/merge and CI run
- Approved by the owner after reviewing the documented limitations. Before pushing: clean working tree, 9 commits on top of
  `3fb0bd0`, `origin/main` an ancestor of the branch (0 behind).
- Pushed `phase-11-ui-ux-overhaul`; `main` fast-forwarded `3fb0bd0..374e4c1` and pushed (no force, no merge commit).
- **CI run 44181119110 on `374e4c1` passed** (both jobs): clean Release build 0 warnings / 0 errors; **1099 tests, 1076 passed,
  0 failed, 23 skipped** (the runner can create symbolic links, so two link tests that skip locally ran and passed; the skips are the
  opt-in benchmark/stress/endurance/fixture tests and the WebP codec test); unsigned MSIX built, package verification (447 files)
  and the separate artifact-verification job passed. No fix was needed.
- Still open (by decision of the owner): a completed real File Explorer → managed import drag. It is verified by tests and the drop
  planner only; real-desktop automation of File Explorer is not to be repeated on the owner's personal desktop.

## 2026-11-18 — Milestone: Phase 12 (Advanced search and discovery)

Branch `phase-12-advanced-search-discovery` from `main` = `origin/main` = `5c45aa5`. **Not pushed, not merged** (needs approval).
Details: `docs/SEARCH_DISCOVERY.md`; decisions ADR-086 … ADR-090; numbers `docs/PERFORMANCE.md` §15; checklist
`docs/superpowers/plans/2026-11-18-phase-12-advanced-search-discovery.md`.

### Baseline
Debug build 0 warnings / 0 errors; **1,099 tests, 1,074 passed, 0 failed, 25 skipped** locally (CI on `374e4c1`: 1,076 / 23 — the
runner can create symbolic links). Schema 5, version `0.1.0-preview`. The worktree `claude/gifted-knuth-629236` was not touched.

### Approach
1. Measured name-substring search before changing anything (raw SQL, 100k/1M, performance cores pinned); adopted the trigram table
   only after the numbers (ADR-087), and a covering folder index after measuring the folder count.
2. Query model and language first, with an independent reference evaluator; then saved searches, index maintenance (AUD-021),
   content indexing, discovery, UI; then benchmarks at 10k/100k/500k/1M; fixes for what they found; real-app walkthrough.

### Implemented
- **Compound searches** (ADR-086): `SearchExpression` (AND/OR/NOT, grouping, pinned values, limits), the search language
  `SearchSyntax` (English + Turkish fields, capital keywords, sizes, local dates, ranges, relative days), name resolution
  (`SearchReferenceResolver`), compilation to one parameterized predicate (`SearchExpressionSql`), smart-collection references
  evaluated in place (at most 4 levels, cycles refused), driver sets for top-level full-text/trigram conditions.
- **Saved searches**: smart filter JSON version 2 with the structured tree (version 1 still written without conditions); every Phase 4
  filter loads unchanged; ids stored, current names shown, "(deleted)" for removed references.
- **Schema 6** (migration 0006, additive): `ItemNameTrigram`, `IX_FileLocations_SourceItem`, `search.trigram.state`; name-index
  backfill job queued by the maintenance planner; folder-only counts from the covering index.
- **AUD-021 closed**: the search-index rebuild runs in batches of 1,000 with checkpoints and a 100 ms pause (pausable, resumable,
  requeued if unfinished); the database check reports an unfinished rebuild or a short trigram table.
- **Content indexing** (ADR-088, opt-in, off by default): plain-text formats only, 8 MiB / 200,000 characters / 10 s per file, one
  file at a time, never opens cloud placeholders or links, incremental by stamp, stops when turned off, *Remove stored text* clears in
  batches; content never in logs, job errors, activity text or diagnostics.
- **Discovery** (ADR-089): similar files (identical content = exact; similar name, similar properties = approximate; same folder =
  related), match explanations with an excerpt cut from the item's own text.
- **UI**: Conditions box (errors with position, previous results kept), details pane "Matched in" + excerpt, *Find similar files*
  (cancel, stale-result guard), Settings → Document text search; 62 new strings in en-US and tr-TR.

### Found and fixed during the phase
- NUL inside search text ended the FTS5 trigram query string ("unterminated string") — the trigram is not used for such text.
- `path:` as a per-item EXISTS took 7.8 s to count at 1M → one pass over the partial path-key index: 272 ms (first page 149 ms).
- A writer could wait up to 9.4 s during a rebuild (it lost the lock race to the next batch) → 100 ms pause per batch: p95 67 ms.
- A rare content word walked every catalog row (114 ms at 1M) → driver set (0.3 ms).
- Real-app check: snippet parts were clipped (horizontal panel) → one wrapping text; same-folder rows showed a "% alike" value →
  labelled "related only".
- Benchmark artefact: templates generated at schema 6 by raw SQL claimed a complete trigram table → generator marks it pending.

### Verified with the real app (Debug, `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Phase12.walk\data`, 11 synthetic files)
Driven by UI Automation (only the ArchiveX process; window-only `PrintWindow` captures; no File Explorer): first launch; folder
registered through the folder picker (path checked to be under the synthetic root first) and scanned; basic search "rapor";
Conditions `(name:rapor OR ext:json) -name:2024` (3 rows), a missing parenthesis (localized error, previous rows kept), an unknown
tag (error); `type:document size<60B`; *Save as smart collection* "Küçük belgeler", reopened from Collections with the same rows and
its conditions; a new synthetic file + rescan → it appeared in the smart collection; Settings → document text search on → 9 of 9
files indexed; `content:zeytinyağı`, `içerik:izmir`, search "abone" → "Matched in: document text" with the excerpt; *Find similar
files* (name / properties / related rows); restart → smart collection persisted, excerpt shown; *Remove stored text* with its
confirmation → 0 files with text, content search empty, 11 records kept; language → Türkçe, restart → "Koşullar", Turkish syntax
`tür:belge -uzantı:csv (ad:rapor VEYA ad:not)` (5 rows) and its Turkish error. Each close logged "ArchiveX stopped"; 0 warnings or
errors in the log; no extracted text in the logs (searched). Screenshot: `docs/images/phase-12-conditions-tr.png`.
**Not exercised in the real app:** query cancellation (fast at this size; covered by tests and the 1M benchmark), a 1M catalog in
the UI (benchmarks only), the trigram backfill job in the UI (tests and benchmarks), File Explorer (not to be driven).

### Build and tests
- `scripts\release\Build-ArchiveXRelease.ps1 -OutputDirectory %TEMP%\ArchiveX.Phase12.release` (unsigned) at `882f955`, clean tree:
  clean Release build with `-warnaserror` **0 warnings, 0 errors**; **1,235 tests, 1,207 passed, 0 failed, 28 skipped**; unsigned
  MSIX built; package verification passed (447 files, capabilities within policy, write virtualization disabled, no forbidden
  content); checksums and artifact verification passed. Nothing signed, installed or published; the installed preview untouched.
- New tests: 136 (1,099 → 1,235). Domain `SearchSyntaxTests`; Infrastructure `CompoundSearchTests` (300 random expressions vs. a
  reference evaluation on both name-search paths; flat = expression; hostile values; limits; cancellation; folder count),
  `SavedSearchTests` (persistence, v1 compatibility, references, cycles, depth, tampered JSON, restart), `SearchIndexRebuildTests`
  (definitions, batched rebuild, unfinished rebuild, pause/resume job, backfill via the planner, check), `Schema6MigrationTests`
  (schema 5 → 6 with a Phase 4 saved search, empty library, additive script), `DiscoveryTests`; Preview `ContentIndexTests` (opt-in,
  formats, files unchanged and unlocked, limits, binary/empty/bidi, incremental, missing file keeps text, job error without path or
  content, off cancels, clear, unavailable copies never read, timeout, cancellation); Presentation `AdvancedSearchViewModelTests`;
  the `JobKind` contract. The 3 new skips are opt-in benchmarks (`TrigramEvaluation` x2, `SearchDiscoveryBenchmarks`).
- Phase 9/10/11 regressions: every security, recovery and view-model test of the suite ran and passed in the release run.

### Known problems / not done
- No new sort orders; no PDF/Office text extraction (no extractor without a new dependency), no OCR; no visual condition builder;
  no search history (optional); explanations for the selected item only.
- `path:` remains a scan of all referenced path keys; 1–2-character name needles scan; name substring keeps invariant casing (ı/İ).
- Identical-content detection needs hashes (managed imports or duplicate analysis); two unhashed referenced copies with equal bytes
  are reported as "similar name".
- The package version is still `0.1.0-preview` while the schema is now 6: the version must be raised before any package is
  distributed (ADR-058; open since Phase 8).
- CI has not run on this branch (not pushed). Synthetic data left in `%TEMP%\ArchiveX.Phase12.walk` and `%TEMP%\ArchiveX.Bench`
  (now also a 10k and a 500k template).

### Next recommended step
Review and approve push/merge of `phase-12-advanced-search-discovery`; raise the package version before distributing; Phase 13.

### 2026-11-18 — Phase 12 push/merge and CI run
- Approved by the owner after review. Before pushing: clean working tree, 7 commits on top of `5c45aa5`, `origin/main` an ancestor
  of the branch (0 behind).
- Pushed `phase-12-advanced-search-discovery`; `main` fast-forwarded `5c45aa5..4a76bb8` and pushed (no force, no merge commit).
- **CI run 44252820468 on `4a76bb8` passed** (both jobs): clean Release build; **1,235 tests, 1,209 passed, 0 failed,
  26 skipped** (the runner can create symbolic links, so two link tests that skip locally ran and passed; the skips are the opt-in
  benchmark/stress/endurance/fixture tests and the WebP codec test); unsigned MSIX built, package verification and the separate
  artifact-verification job passed. No fix was needed.
- Still open: the package version bump before distribution (schema 6, version `0.1.0-preview`); Phase 13 next.
- **CI run 44325394678 on the docs commit `887e41d` failed**: 1,235 tests, 1,208 passed, 1 failed, 26 skipped. The failure was the
  Phase 11 test `IncrementalCollectionTests.Waiting_for_a_row_beyond_the_loaded_ones_completes_while_a_page_is_in_flight`
  (timeout). Cause: a race in the test, not in `IncrementalCollection` — the test stopped releasing pages the first time none was
  pending, but the follow-up page is requested from a thread-pool continuation that can arrive a moment later on a busy runner; the
  test's page queue was also not thread-safe. Fixed in the test (locked queue; keep releasing until the wait completes or 5 s);
  the method passed 20 of 20 runs locally and the Presentation tests pass (116; 112 passed, 4 skipped).

## 2026-11-18 — Milestone: Phase 13 (Media intelligence, non-AI)

Branch `phase-13-media-intelligence` from `main` = `origin/main` = `8dc47be` (Phase 12 merged, CI passed). **Not pushed, not merged,
nothing published.** Details: `docs/MEDIA_INTELLIGENCE.md`; decisions ADR-091 … ADR-098; numbers `docs/PERFORMANCE.md` §16.

### Baseline
Debug build 0 warnings / 0 errors; **1,235 tests, 1,207 passed, 0 failed, 28 skipped** locally (CI run 44252820468 on the Phase 12
head: 1,209 / 26 — the runner can create symbolic links). Schema 6, version `0.1.0-preview`. The worktree
`claude/gifted-knuth-629236` was not touched.

### Implemented
- **Model and schema 7** (ADR-091): `MediaInfo` (typed, nullable facts, CHECK ranges, cascade), 11 partial indexes, settings
  `media.analysis.enabled` = 1 / `media.location.store` = 0 (existing values kept); stamp-based incremental analysis.
- **Bounded metadata readers** (ADR-092, no new package): EXIF/TIFF incl. GPS, offsets and sub-seconds; XMP (no DTD/resolver);
  IPTC-IIM; JPEG/PNG/WebP/TIFF/GIF/BMP containers (bit depth, alpha, ICC name); ID3v2.2–2.4 (+ unsynchronisation) and ID3v1; FLAC;
  Ogg Vorbis/Opus (duration from the last page); RIFF INFO; MP4/QuickTime (duration, rotation, creation time, iTunes tags, QuickTime
  keys, ISO 6709 location, cover).
- **Analyzer** (`MediaAnalyzer`): WIC for images (declared size checked first, 32×32 decode for fingerprints), Media Foundation for
  streams, one read-only shared open, changed-during-read → nothing recorded; explained failure states.
- **Fingerprints and similarity** (ADR-093): pHash + dHash, band index, measured detection/false positives; similar files gains
  *Looks similar* (approximate) and *Same burst* (related) (ADR-095 grouping).
- **Job** `MediaAnalysis` (JobKind 10): pages of 48, bounded parallelism, checkpoints, pause/resume, stop when turned off, clear mode,
  regrouping; queued after scans/imports and at start-up.
- **Search**: 15 media fields (English/Turkish), smart collections, folded "contains" keys, wall-clock capture dates.
- **Privacy** (ADR-094): coordinates only after opt-in, removed when turned off; nothing in logs, job errors or diagnostics.
- **AUD-017** fixed (ADR-096); **covers** for vault audio (ADR-098); **UI**: Settings → Media analysis, details-pane media rows,
  similar labels; 94 strings in en-US and tr-TR.

### Found and fixed during the phase
- AUD-017 check: WIC throws an arithmetic overflow when asked to describe a 60,000² GIF frame; the first version of the check failed
  the whole preview → such a frame now disables animation (regression test).
- `camera:istanbul` did not find "İstanbul" (upper-invariant İ ≠ I) → media keys folded like full-text search (ı/İ, diacritics).
- Settings view model: an action's error was cleared by the reload that followed it → the error is reset when the next action
  starts (test with a disk-full fault). The Phase 12 content-index view model has the same pattern (not changed here; follow-up).
- Similar-files test: an unrelated picture of similar size appeared (Phase 12 "similar properties" reason) — correct behaviour; the
  test now only requires that it is never labelled "looks similar".
- Benchmarks at 100k/1M found four performance defects, all fixed and re-measured (PERFORMANCE §16): candidate pages re-sorted
  every media item (unchanged re-run 214.7 s → 33.1 s at 100k); media conditions materialized large text-id lists that spilled to
  disk (first pages 5–20 s → 10–700 ms at 1M); range conditions were estimated per half (now combined); visual grouping was
  dominated by dictionary overhead (388.7 s → 53.0 s compute at 1M).
- Disk full: the job fails (not retried on its own, ADR-077 classification) and a user retry completes without duplicates — the
  documentation first claimed an automatic retry; corrected after the test showed the real behaviour.
- Real-app walkthrough: the English search hint was corrupted by an editing step (`&` in a replacement), media toggles showed
  Windows' own "Açık/Kapalı", and the details pane had two "Analysed" labels — all fixed (`94f334d`).

### Verified with the real app (Debug, `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Phase13.walk\data`, 14 + 1 synthetic files, 2 vault items)
Seeded by the opt-in `MediaWalkFixture` (folder registered and scanned, two imports; analysis left to the app). Driven by UI Automation
on the ArchiveX process only, window-only `PrintWindow` captures, no File Explorer, no desktop capture:
- first start → media analysis ran by itself: "15 of 16 media file(s) analysed; 1 damaged … 3 in groups of similar pictures, 3 in bursts";
- details pane of `deniz.jpg`: capture time with UTC+03:00 and source, Canon EOS R6, lens, exposure, "contains a location; coordinates
  are not stored", fingerprint and group; the vault MP3 shows its embedded cover as thumbnail;
- *Find similar files*: the resized and recompressed copies as "Looks similar (approximate)", Phase 12 reasons unchanged;
- conditions `camera:canon`, `similar:yes`, `burst:yes`, `orientation:portrait` (incl. the 90°-rotated MP4), `duration>1m`,
  `artist:grup`, `location:yes`, `media:damaged`, `taken:2023`, `width>=640 type:image -similar:yes` — expected rows; an invalid value
  shows the error and keeps the rows; Turkish `çekim:2023 kamera:nikon`, `yön:dikey`, `sanatçı:"örnek grup"`, `süre>1dk`,
  `benzer:evet`, `seri:evet`;
- *Save as smart collection* "Camera 2023" (4 items) → a synthetic copy added to the folder and *Rescan* → the coordinator queued
  analysis and the collection showed 5 items without any further action;
- *Store GPS coordinates* on → *Analyse all again* → coordinates in the details pane; off → "0 stored", details say "not stored";
- language → Türkçe (UI), restart: Turkish texts, records and the smart collection kept; back to English, restart; three normal
  closes, each logged "ArchiveX stopped"; the log has no coordinates or camera names (searched); the only warnings are the two caused
  by seeding (no data-version record, no clean-exit marker of the seed). Screenshots: `docs/images/phase-13-*.png`.
- **Not exercised in the real app:** media import through the file picker (seeded instead), video facts from a real encoded video (no
  synthetic encoder: containers only; Media Foundation stream facts are covered by WAV), *Remove media records* (tests), cancellation
  in the UI (tests and benchmark), 100k/1M libraries in the UI (benchmarks only). Some Turkish condition attempts received stray
  keystrokes from the desktop while the window was in front; keyboard input was then no longer used (conditions apply without Enter).

### Build and tests
- `scripts\release\Build-ArchiveXRelease.ps1 -OutputDirectory %TEMP%\ArchiveX.Phase13.release` (unsigned) at `d56120f`, clean tree:
  clean Release build **0 warnings, 0 errors**; **1,361 tests: 1,329 passed, 0 failed, 32 skipped**; MSIX
  `ArchiveX_0.1.0.0_x64_unsigned.msix` built and verified (unpack, manifest policy, 447 files, no forbidden content), checksums and
  artifacts verified. Not installed, not signed, not published.
- Skipped: the 28 of the baseline (opt-in benchmarks/stress/fixtures, symbolic links without Developer Mode) plus 4 new opt-in ones
  (`MediaBenchmarks` ×2, `MediaQueryPlans`, `MediaWalkFixture`).
- New tests (≈ 126): `MediaSearchSyntaxTests`, `MediaAlgorithmTests`, `Schema7MigrationTests` (schemas 1–6, refusal by schema 6),
  `MediaCatalogTests` (typed storage, privacy, search, both query forms equal), `MediaAnalyzerTests` (29), `MediaAnalysisJobTests` (10),
  `MediaAnalysisFailureTests`, `MediaSimilarityMeasurements`, `AnimationLimitTests` (AUD-017), `MediaPresentationTests`, diagnostics
  privacy for embedded metadata.
- Benchmarks (PERFORMANCE §16): 334 files/s first analysis and 3,021 files/s unchanged re-run at 100k; Phase 8 suite on this branch
  equals `main` measured in the same session (§16.6).

### Known problems / not done
- **Decoder isolation (ADR-073) not implemented** (ADR-097) — the main open item of the official milestone; MILESTONES keeps it open.
- Counts of broad media conditions at 1M take 6–11 s (a 64 MiB page cache measured 2.2 s; not adopted — affects all statements).
- *Find similar files* ≈ 1.5–2 s per item at 1M on the unpinned run (Phase 12 reasons; +5 % from Phase 13).
- No video poster frames for vault copies; no duration badges in rows; MKV/ASF tags, HEIF EXIF, compressed PNG XMP not read; no map.
- Raw camera files, real encoded videos and real photo libraries were not tested (synthetic data only).
- The Phase 12 content-index settings view model clears an action's error on the following reload (same pattern fixed in the media
  view model) — follow-up.
- Package version still `0.1.0-preview` with schema 7 (ADR-058 bump before any distribution).

### Next recommended step
Owner review of the branch; then the decoder worker process (ADR-073/097) before or alongside Phase 14, and the page-cache decision
for large counts measured against the Phase 8 suite.

## 2026-11-19 — Milestone: Phase 13.1 (Decoder isolation and media security hardening)

Branch `phase-13-1-decoder-isolation` from the validated Phase 13 head `2cd66f7`. **Not pushed, not merged, nothing published or
installed.** Details: `docs/MEDIA_WORKER.md`; decisions ADR-099 … ADR-103 (ADR-097 superseded); numbers `docs/PERFORMANCE.md` §17;
security review `docs/SECURITY.md` §15.

### Call-site inventory (before → after)
| Decoder call site | Before | After |
| --- | --- | --- |
| `ImagePreviewProvider` (facts, preview, thumbnails, GIF frames) | in-process | worker (`IsolatedImageProvider`) |
| `MediaPreviewProvider` (Media Foundation facts, shell properties, shell thumbnails, posters) | in-process | worker (`IsolatedMediaProvider`) |
| `EmbeddedCover` (APIC / FLAC PICTURE / `covr` via WIC) | in-process | worker (inside media/thumbnail operations) |
| `MediaAnalyzer` (background analysis) | in-process | worker (`IsolatedMediaAnalyzer`) |
| `PdfPreviewProvider` (page count, sizes, renders, thumbnails) | in-process | worker (`IsolatedPdfProvider`, one request per page) |
| XAML `BitmapImage` for animations | original GIF bytes | ArchiveX-encoded GIF from worker frames |
| XAML thumbnails / `WriteableBitmap` | ArchiveX-encoded / raw pixels | unchanged |
| `MediaPlayerElement` playback | in-process | in-process, user-started only (ADR-102) |
| `FileTypeDetector`, text/code previews, text content extraction | managed, in-process | unchanged (no native parsing) |

### Implemented
- `ArchiveX.MediaWorker.exe`: Low integrity, job object (kill on close, 1.5 GiB commit, UI limits), no child processes,
  mitigations, minimal environment, `DETACHED_PROCESS`; anonymous pipes, protocol v1 with closed operations and hard limits;
  duplicated read-only handles opened without following links; deadlines by termination; breaker; idle exit; no in-process fallback.
- `MediaWorkerPool` + isolated providers + `WorkerResults` validation; DI default `MediaDecoding.Worker`; app and MSIX ship the worker.
- Fault-injection host `tests/Helpers/ArchiveX.MediaWorker.TestHost` (test-only; package check forbids it).

### Problems found and fixed during the phase
- Worker died with 0xC0000142: job UI limits *desktop/handles* break user32; child-process policy blocks conhost (→ `DETACHED_PROCESS`);
  parent kept the child pipe ends open (EOF never seen).
- Cancellation kill never fired: the cancel registration could be disposed before its callback ran (await resumed inline) — kill is
  now scheduled in the catch; a nulled captured variable in the continuation fixed at the same time.
- The production worker decoded the payload before refusing an unknown operation — now refused first.
- `Rapid_selection_changes_cancel_cleanly` assumed no handle survives cancellation; a cancelled worker may hold its shared read handle
  up to the 1 s grace — test waits for it.

### Verification
- Process-level tests (`WorkerContainmentTests` 23 cases, `IsolatedProviderTests` 9, `IsolatedPdfPreviewTests` 10, smoke 2): integrity RID,
  job membership, child process refused, write into user folder denied, environment, crash, hang, 9 protocol violations, memory limit,
  cancellation, breaker, pool dispose, concurrency, unknown operation, missing executable, decoder crash/hang on a real operation.
  The symbolic-link test is skipped on this machine (no symlink privilege); offline-attribute refusal is tested instead.
- Release run at `86221f5`: clean Release build **0 warnings, 0 errors**; **1,408 tests: 1,373 passed, 0 failed, 35 skipped**;
  `ArchiveX_0.1.0.0_x64_unsigned.msix` verified (451 files, worker present, no test executables), checksums verified. Not signed,
  not installed, not published.
- Real app (Debug, unpackaged, isolated synthetic data `%TEMP%\ArchiveX.Phase13.walk`, UIA select/invoke only, window-only captures):
  4 workers at Low integrity in a job; thumbnails, covers (vault MP3), GIF/JPEG/MP4/MP3 details, corrupt JPEG; all workers killed from
  outside → ArchiveX stayed up and started new ones on the next selection; GIF preview overlay opened; normal close → no worker left.
  The fixture GIF's frames differ by one pixel, so animation itself could not be judged visually (frame count verified in tests).

### Known problems / not done
- The worker can still read files the user can read (no AppContainer, ADR-101).
- User-started playback parses the original file in ArchiveX (ADR-102).
- The worker was not exercised inside an installed MSIX (installing was out of scope); package contents verified only.
- A PDF session reloads the document for every rendered page (no measured problem; 1,500-page test passes its bound).

### Next recommended step
Owner review of `phase-13-media-intelligence` and `phase-13-1-decoder-isolation`; a signed dev install to check the worker in the
MSIX; then Phase 14.

## 2026-11-20 — Milestone: Phase 13.2 (Media completion)

Branch `phase-13-2-media-completion` from `main` `01c1e23` (Phase 13 + 13.1 merged). **Not pushed, not merged, nothing published or
installed.** Decisions ADR-104 … ADR-106; numbers `docs/PERFORMANCE.md` §18; security notes `docs/SECURITY.md` §14.

### What was built
- **Video poster frames for every copy** (ADR-104): `VideoFrames` decodes one frame with the Media Foundation Source Reader over the
  handle ArchiveX opened — vault copies (named by hash) now get posters; referenced copies keep the shell thumbnail and fall back to a
  decoded frame when the shell has only an icon. 10 % in (≤ 30 s), dark frames replaced by the middle one, pixel aspect ratio and
  rotation applied; runs in the decoder worker. Thumbnail generator version 3.
- **Duration/size badges** on list rows (second line) and grid tiles (corner) from stored analysis (ADR-105; `GetBadgesAsync`, which
  existed since Phase 13 but was not used by the UI).
- **Container metadata** (ADR-106): Matroska/WebM (`MatroskaTags`), ASF (`AsfTags`), EXIF/XMP items inside HEIF/AVIF (`HeifMetadata`).
- **Bug fix found in the real-app walk**: an image bound through an x:Bind function (`Ui.Image(...)`) kept the previous picture when
  the new value was null — details pane after selecting an item without a thumbnail, recycled list/grid rows, preview poster. The
  generated code skips the function call for a null argument. All six image bindings now use `ImageSourceConverter`;
  `XamlBindingRulesTests` forbids the old pattern. Pre-existing since Phase 11; more visible now that more items have pictures.

### Tests
New: `VideoPosterTests` (15: in-process and worker, MP4 and WMV vault copies, dark leader, all-dark video, rotation 0/90/180/270
against the `tkhd` matrix, damaged videos in the worker, cancellation), `ContainerTagTests` (30: Matroska with Tags before/after the
clusters through the SeekHead, album-level titles, WebM with unknown sizes, 6 hostile Matroska, ASF tags/duration/date/broadcast,
6 hostile ASF, a real encoder-written WMV, HEIF EXIF from file offsets and `idat`, AVIF without the "Exif" prefix, HEIF XMP,
6 hostile HEIF, worker = in-process), `MediaBadgeTests` (11), `XamlBindingRulesTests` (1), `VideoPosterMeasurements` (1).
Real videos are written by the Windows encoders in the test (`SyntheticVideo`, solid colours / a still picture); machines without
Media Foundation encoders skip those tests.

### Verification
- Full suite (Debug, `dotnet test --solution ArchiveX.sln`, 2026-11-20): **1,466 tests, 1,431 passed, 0 failed, 35 skipped** (opt-in
  benchmarks/seeds and symbolic-link tests, as before). Solution build: 0 warnings, 0 errors. Release build and MSIX not re-run in this phase.
- Real app (Debug x64, unpackaged, isolated synthetic data `%TEMP%\ArchiveX.Phase132.walk` seeded by `MediaWalkFixture`, UIA
  select/toggle only, window-only captures): list rows show `0:15`, `0:10`, `2:05`, `1:35`, `640×480`, … and nothing for the damaged
  JPEG and the HEIC without a codec; grid tiles show the same badges; the vault video shows its orange frame (the black first second
  skipped) in the grid and the details pane; the MKV shows its tag title; after the fix, selecting an item without a picture shows the
  generic icon instead of the previous picture; normal close, no worker left.

### Known problems / not done
- Map display (optional deliverable) not built.
- Compressed PNG XMP, XMP sidecars, Matroska attachments (cover art) and chapters are not read.
- Container readers and rotation were tested with synthetic files and encoder-written videos only; no real phone/camera files.
- Badge lookup cost not measured separately; badges appear after a list refresh when analysis finishes later.
- The grid badge is not in the UI Automation tree (a `Border`); the list row's text includes it.

### Next recommended step
Owner review of `phase-13-2-media-completion`; then Phase 14.

## 2026-11-21 — Milestone: Phase 15 (Multi-storage support) — partially complete

Branch `phase-15-multi-storage-support` from `main` `8d680f1` (Phase 13.2 merged; Phase 14 not started). **Not pushed, not merged,
nothing published or installed.** Decisions ADR-107 … ADR-111; reference `docs/MULTI_STORAGE.md`; numbers `docs/PERFORMANCE.md` §19;
security `docs/SECURITY.md` §16; privacy `docs/PRIVACY.md` §2d; recovery `docs/BACKUP_RECOVERY.md` §8, §13.

### Baseline and scope
- Reconnaissance: `main` = `origin/main` = `8d680f1`, clean; Phase 13.1 and 13.2 merged; **Phase 14 (automation engine) not started**
  (no branch, no code, MILESTONES "not started"). The owner decided to build Phase 15 first (2026-11-21); Phase 15's own
  dependencies (Phases 3, 6, 8, 10) are met. Consequence: no storage-event automations (prompt part 11 not applicable).
- Baseline: Debug build 0 warnings / 0 errors; 1,466 tests (1,431 passed, 35 skipped, 0 failed); schema 7.
- The official milestone (authoritative) asks for removable/NAS/SMB sources, offline states, identity, drive-letter changes, overlap
  across path forms, disconnect handling, pausable scans, file-ID renames, unregistering a source with items and HDD/network/cold-cache
  numbers. Several managed vaults and file transfers between storage roots are **not** in it and were not built (documented).

### What was built
- **Schema 8** (migration 0008, additive): source storage state/class, volume serial, root folder file ID, volume GUID, file system,
  resolved path, mount point, capacity, read-only, candidate path, relocation and removal markers; location file IDs filled on NTFS.
- **Storage identity** (ADR-107) and the **availability model** (ADR-108): `IStorageInspector` (`WindowsStorageInspector`: bounded
  probes 5/10/15 s, joined in-flight calls, quiet error mode), `SourceStateRules` (never Deleted), batched set-based availability.
- **Monitoring** (`StorageMonitor`): drive-mask changes, health checks, network back-off 30 s → 10 min, ≤ 4 checks at once; started
  with the job engine, stopped before it.
- **Reconnection and drive-letter changes** (ADR-109): Offline lifted at once + queued reconciling scan; verified volume found under
  another mount point re-associated automatically, otherwise offered; resumable path rewrite; user relocation and "Use this storage".
- **Overlap across path forms** (ADR-109): lexical, resolved now, stored resolved path, (serial, folder ID) chains.
- **Scanner** (ADR-110): identity check first, disconnect detection mid-walk, root re-check before reconciliation, native directory
  listing with file IDs, file-ID rename/move detection (NTFS), checkpoints → pausable/resumable scans.
- **Removal with items** (ADR-111): Removed state + `SourceRemoval` job (Trash in batches), revival by adding the folder again.
- **UI**: Referenced Folders rows (type, state glyph + text, capacity, checks), attention bar with fitting actions, Check now, Locate
  folder, Pause, removal dialog with counts; details-pane reasons per copy; 80 new strings in en-US and tr-TR.
- Restore comparison uses bounded probes; diagnostics count folders whose storage is unavailable.

### Tests added
`StorageIdentityTests` (10, Domain), `SourceStateRulesTests` (25, Application), `WindowsStorageInspectorTests` (9: identity,
rename vs. recreate, missing folder, absent letter, file, hung device bounded and joined, folder chain, volume list, loopback share),
`Schema8MigrationTests` (11: upgrade from schemas 1–7, adoption at the first check, refusal by a schema-7 build, constraints,
set-based availability equivalence over every combination of up to three copies), `MultiStorageTests` (24, real SQLite and folders,
session-local `subst` drives, loopback share, scripted unplugging), `ScanProcessKillTests` (1, real `Process.Kill` mid-walk, resume
after restart), `MultiStorageRestoreTests` (1), `SourcesStorageViewModelTests` (7, EN/TR), `ActivityKindTextTests` (18), opt-in
`MultiStorageBenchmarks` (5) and `MultiStorageWalkFixture` (1). Updated: `ReliabilityContractTests` (JobKind 11),
`Schema7MigrationTests`, `FolderScannerTests` (scripted unplug instead of the removed volume delegate).

### Real-app walkthrough (Debug x64, unpackaged, `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Phase15.walk\data`, synthetic files only)
Seeded by `MultiStorageWalkFixture`: a local folder (1,500 files), a "USB" folder on a session-local `subst` letter and a "NAS"
folder through `\\localhost\C$`. UIA select/invoke only, window-only captures, the test letter removed at the end. Verified:
startup and the Referenced Folders list (type, state, capacity, checks); removing the drive mapping → "Drive not connected" and the
attention bar within ≈9 s without any action; the copy in the details pane reads "Offline — drive not connected"; mapping it again →
Available and an automatic reconciling scan within ≈12 s; the same folder under another letter through "Locate folder…" and the real
folder picker → verified, no confirmation, paths rewritten by the scan; a recreated NAS folder → "Different drive or folder at this
path", nothing scanned, "Use this storage…" with a Cancel-default confirmation → Available; removing the NAS folder with items →
counts dialog, folder hidden, files on disk unchanged (4/4); Activity records each state change once; switching to Turkish and
restarting → all new texts in Turkish, state persisted; normal close ("ArchiveX stopped", no crash event).
**Found and fixed during the walk:** (1) a volume-root source offered the root of another drive as its "found location" — volume
roots are now offered only when verified (test added); (2) **pre-existing since Phase 10**: the Activity page ended the app
(0xC000027B) as soon as a "recovery.unclean-shutdown" record existed (hyphen not mapped to the resource name; MRT throws for missing
names) — fixed in the key mapping and in `ResourceLocalizer` (missing text shows its key), test for every kind; (3) the list lost its
visual selection when storage events reloaded it.
Not exercised in the real app: pausing a scan (tests only: the walk's scans finish in well under a second), a real removable device.

### Verification
- Full suite (Debug, before the walkthrough fixes): 1,557 tests, 0 failed; final suite in the Release run below: **1,576 tests, 1,537 passed, 0 failed, 39 skipped** (the 35 of Phase 13.2
  plus the opt-in multi-storage benchmarks and walkthrough seed). On this machine the `subst` and loopback-share tests ran (not skipped).
- Release validation (`scripts\release\Build-ArchiveXRelease.ps1`, unsigned, commit `42b50955`): clean Release build with warnings as
  errors — succeeded; full suite in Release — 1,576 / 1,537 passed / 0 failed / 39 skipped; MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix`
  built; package check (unpacks, manifest, capabilities within policy, write virtualization disabled, 451 files, decoder worker present,
  no forbidden content), checksums and release manifest verified. The package was **not signed and not installed**; storage behaviour
  inside an installed MSIX is therefore not verified (the code uses no packaged-only API; `runFullTrust` with write virtualization
  disabled reaches drives and shares like the unpackaged build).
- Performance: `docs/PERFORMANCE.md` §19 (10k–1M catalogs, probes, scans locally and through the loopback share, a back-to-back
  comparison with `main`: scans +2–8 %).

### Known problems / not done
- **Partially complete milestone**: HDD and cold-cache numbers not measured (no HDD; no cache purge without administrator rights); the
  manual check with a real removable drive was not performed (no disposable device; unplugging simulated by removing a session-local
  drive mapping and by scripted probe answers).
- Automatic re-association after a letter change needs a real volume; `subst` letters and mapped network drives are relocated by hand.
- The path rewrite after a drive-letter change takes ≈150 s at 1M locations (transactions of ≤ 0.6 s; UI responsive).
- Not built (outside the official milestone): several managed vaults, transfers between storage roots, cloud providers, per-source
  scan schedules (optional deliverable), storage-event automations (Phase 14 not built).
- A drive that returns under the same letter without any change of the drive-letter set is noticed by the 5-minute check.
- The package version is still 0.1.0-preview although the schema is now 8 (bump before any distribution, as before).

### Push, merge and CI
Owner-approved: branch `phase-15-multi-storage-support` pushed and fast-forward merged into `main` (`8d680f1` → `f7c10ba`, 2026-11-21).
CI run 44826682391 on `main`: success — build, test and package 11m59s (1,576 tests, 1,540 passed, 0 failed, 36 skipped on CI), artifact
verification passed. Annotation only: GitHub Actions warns that the pinned actions target Node.js 20.

### Next recommended step
A manual check with a disposable USB drive; then Phase 14 (automation engine),
which can now offer storage events as triggers.

## 2026-11-21 — Milestone: Phase 14 (Automation engine) — complete (merged into `main`, CI passed)

Branch `phase-14-automation-engine` from `main` `f0b4b4b`. **Pushed and fast-forward merged into `main` (owner-approved); nothing published, signed or installed.**
Decisions ADR-112 … ADR-118; reference `docs/AUTOMATION_ENGINE.md`; architecture §15; numbers `docs/PERFORMANCE.md` §20; security
`docs/SECURITY.md` §17; privacy `docs/PRIVACY.md` §2e; UI `docs/UI_UX.md` §13; storage interplay `docs/MULTI_STORAGE.md` §11.

### Order of phases (recorded, history unchanged)
Phase 15 was built and merged **before** Phase 14 by the owner's decision (see the Phase 15 entry above); this phase was built after
it, on `main` with Phase 15 merged (`f0b4b4b`, CI run 44826682391 green). Phase 14's own dependencies (Phases 3, 6, 10, 12) were met.
The Phase 15 record is not changed: its HDD/cold-cache measurements and the real removable-drive check stay open.

### Baseline (verified before any change)
`main` = `origin/main` = `f0b4b4b`, clean; Phase 15 merged and pushed; schema 8; Debug suite 1,576 tests, 1,537 passed, 0 failed,
39 skipped (same as the Phase 15 record). A second `main` run later in the session (detached worktree) gave the same result.

### What was built
- **Rules** (ADR-112): Phase 12 conditions (same language, Turkish/English, stored-filter format) + up to 8 of six metadata actions
  (add/remove tag, add to/remove from manual collection, set/clear favorite); versioned definition; invalid stored rules listed, never
  run; disabled by default; order + id precedence.
- **Engine** (ADR-113/114): `AutomationRun` job — read batch (500 items, one snapshot) → pure `AutomationPlanner` → one commit
  transaction (planned rows for a dry run; conditional apply + journal + conflicts + counts + cursor for a real run). Dry run = same
  path; real runs from a dry run are compared with it and refused if a rule changed.
- **Journal and undo** (ADR-115): `AutomationRevert` job, newest first, never overwrites a newer value (kept + reported, Partial).
- **Triggers** (ADR-116): after imports (imported items) and folder scans (that folder), one run per job ever, 24 h start-up
  catch-up, never retroactive, no feedback loops.
- **Scheduled scans** (ADR-116): interval/daily/weekly/at start-up, computed from persisted last run + current zone (DST, clock
  jumps), missed once, offline skipped, paused scans never resumed.
- **Folder watching** (ADR-118): opt-in; FileSystemWatcher hints on verified Available fixed folders only, counted not queued,
  quiet/max-delay coalescing, overflow/error/(re)start → scan, back-off; never marks anything missing.
- **Recovery** (ADR-117): cursor committed with each batch, stale commits ignored, start-up reconciliation of runs.
- **Schema 9** (migration 0009, additive): `AutomationRules`, `AutomationRuns`, `AutomationChanges`, `AutomationConflicts`,
  `AutomationSchedules`. Activity uses the existing Metadata category (no change to the ActivityLog CHECK).
- **UI**: Automation page (rules, editor, preview, history/undo, watching, schedules), 182 strings in en-US and tr-TR; app start-up
  reconciles runs, starts the coordinator, catches up triggers and starts the monitor; the monitor stops before the job engine.

### Fixed along the way (outside the new code)
- **Phase 15 latent race** (`WindowsStorageInspector`): a finished probe could be handed to a later check of the same folder (its
  in-flight entry is removed by a lagging thread-pool continuation): a recreated folder looked Verified, a renamed root still
  Available. Found because two Phase 15 tests failed in this branch's full-suite runs (heavier load) while `main` stayed green;
  fixed (finished probes are never reused) with a deterministic regression test that fails without the fix.
- **Phase 12 timing** (`TextContentExtractor`): a zero time limit could report Indexed when the `CancelAfter` timer fired late on a
  busy machine (first Release run); the elapsed time now decides as well.
- **Real-app walk**: the Automation page failed to load (`ItemWidth="Auto"`: XAML parse error that compiled; with a mouse click it
  would have ended the app) — fixed, rule test added; the rule editor was wider than the default dialog (clipped) — widened; the
  watch status said "0 folders" until the monitor's first pass — now says it is starting.
- **Performance** (§20.2): rule matching and undo state their access paths (dry run at 100k 4.0 → 1.2 s; undo at 1M 217 → 83 s).

### Tests added (Debug suite 1,576 → 1,684; real SQLite and the production services unless noted)
`AutomationPlannerTests` (8, Domain), `ScheduleCalculatorTests` (11, Domain: DST gap/overlap with a custom zone, clock back/forward,
missed runs, zone change), `AutomationEngineTests` (19: persistence, references, dry run changes nothing, dry-run = real run on 4
random catalogs, conflicts, idempotence, every kind reverted exactly, partial/idempotent undo, undo after restart and rule edit,
stale plans, stale apply, duplicate requests, trash, paging, deleted targets), `AutomationRecoveryTests` (12: in-process kills after a
batch / before a commit / after the last batch, undo killed midway, cancel, injected failure inside a batch, never-started runs,
duplicated job, **real `Process.Kill`** at four points), `AutomationTriggerTests` (3), `AutomationMonitorTests` (20: watching off by
default, coalescing 10,000 events, overflow/error restart, registration back-off, offline folder, watchability by state/class (11
cases), paused scans, schedules, **real FileSystemWatcher overflow** and a watcher-driven scan), `AutomationSecurityTests` (15: 10
hostile stored rules, schema checks, unreadable frozen rules, SQL-looking text, every file byte/time/attribute unchanged, code
capability scan), `Schema9MigrationTests` (10: upgrade from schemas 1–8 with catalog facts compared, refusal by a schema-8 build,
constraints), `AutomationViewModelTests` (7, Presentation: EN/TR editor, localized errors, dry run → apply → undo, watching,
schedules, invalid rules), `A_finished_probe_is_never_handed_to_a_later_check`, `No_item_size_or_spacing_property_is_set_to_auto`,
opt-in `AutomationBenchmarks` (2). Updated: `ReliabilityContractTests` (JobKind 12, 13), `LocalizationResourceTests` (automation
and job-kind enum keys), crash helper scenarios `automation <stage>` and `seed-walk`.

### Real-app walkthrough (Debug x64, unpackaged, `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Tests\Phase14Walk\appdata`, synthetic files only)
Seeded by the crash helper (`seed-walk`: one folder of 6 generated files under the test root, scanned; tags "Belge", "Fotoğraf";
collection "Proje"). Driven with UI Automation patterns only (no mouse or keyboard injection), window-only captures. Verified in the
real app: Automation in the sidebar; creating a rule in the editor (saved **Off**, condition shown canonically, action "Add tag
'Belge'"); editing it (condition shown with current names; an invalid condition keeps the dialog open with the localized error and the
input); dry run → "Dry run: 2 change(s) would be made", "nothing has been changed", the two PDFs listed (the draft excluded); apply →
confirmation → Tags page shows Belge 2 items; History shows the run and the dry run; Undo → confirmation → "undone (2 restored)", Belge
0 items; Activity shows "Rules ran …" and "Automation run undone …"; enabling the scan trigger and the rule (confirmation text names
the triggers); turning watching on → the watcher's first reconciliation scan triggered a run (2 changes); adding `yeni-fatura.pdf` →
scan within ≈ 10 s, "1 added", triggered run tagged it; weekly schedule saved and shown with next time; restart → rules, history,
schedule and watching kept; Turkish → every automation text in Turkish, Turkish condition errors ("Sonda bir koşul eksik (16.
karakter)", "\"YokBöyle\" adında bir etiket yok."); normal close ("ArchiveX stopped").
Not exercised in the real app: a scheduled time actually arriving (covered by tests with a fake clock), cancelling a long run, a
crash during a run (tests, including real process kills), the MSIX build (not installed).

### Verification
- Debug full suite (after the inspector fix): 1,684 tests, 1,643 passed, 0 failed, 41 skipped (the 39 of Phase 15 plus the two
  opt-in automation benchmarks).
- Release validation (`scripts\release\Build-ArchiveXRelease.ps1`, unsigned, commit `7eaf5286`): clean Release build with warnings as
  errors — succeeded; full suite in Release — **1,685 tests, 1,644 passed, 0 failed, 41 skipped**; MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix`
  built; package check (unpacks, manifest, capabilities within policy, write virtualization disabled, 451 files — no new executable,
  service or scheduled task — no forbidden content), checksums and release manifest verified. **Not signed, not installed.** The first
  Release run (on `6b634bd`) stopped at the tests on the Phase 12 timing issue above; fixed in `0d8d803`.
- Performance (§20): 10k–1M; a back-to-back Phase 8 `CatalogBenchmarks` comparison with `main` at 100k: equal within noise.

### Known limitations / not done
- Nothing runs while ArchiveX is closed (by design). Watching covers fixed drives only; removable drives and shares use schedules.
- Undo cannot distinguish a value the user re-set to the same value after the run (ADR-115). Run journals are never pruned.
- Every start with watching on scans each watched folder once (coverage after a restart is unknown), so a scan-triggered run with
  0 changes appears in the history after each start.
- Real-run throughput ≈ 18,000 changes/s (dominated by re-indexing search documents); a 1M-change run takes about a minute, its
  undo about 80 s, both in the background with searches unaffected.
- Rule templates (optional deliverable) not built. Schema 9 still ships as package version 0.1.0-preview (bump before distribution).
- Phase 15 open items unchanged (HDD and cold-cache numbers, real removable-drive check).

### Push and CI (Phase 14)
Owner-approved push of `phase-14-automation-engine` (2026-11-21); **not merged**. CI runs on `main` pushes and pull requests, so the
workflow was started by hand on the branch (`workflow_dispatch`). Run 44899376541 (`da6a6a4`) failed on two tests that assumed local
conditions: the regional time format (CI is en-US) and the order of a finished scan versus the start-up schedule pass — fixed in
`bce1a8e`. Run 44900914014 failed once more: the real process-kill helper (seed 3,000 items, run, undo) exceeded the 2-minute safety
timeout on the hosted runner — raised to 5 minutes in `9a3707b`. Run **44902689859** (`9a3707b`): **success** — build, test and package
28 min (1,685 tests, 1,647 passed, 0 failed, 38 skipped on CI), artifact verification passed. No product code changed after the local
Release run; only these three tests.
Merged: owner-approved fast-forward of `main` `f0b4b4b` → `efcd0c8` (2026-11-21). CI run **44909540122** on `main`: success (1,685 tests, 1,647
passed, 0 failed, 38 skipped), artifact verification passed.

### Next recommended step
Phase 16 (device sync). Phase 15 open items (HDD/cold-cache numbers, real removable-drive check) remain.

## 2026-11-21 — Milestone: Phase 16 (Device sync and portability) — implemented, partially complete (merged into `main`, CI passed)

Branch `phase-16-device-sync-portability` from `main` `fc5fbca` (Phases 14 and 15 merged). **Local commits only: nothing pushed, merged,
published, signed or installed.** Decisions ADR-119 … ADR-127; references `docs/DEVICE_SYNC.md`, `docs/PORTABLE_FORMAT.md`; architecture §8
and §16; security `docs/SECURITY.md` §18; privacy `docs/PRIVACY.md` §2f; recovery `docs/BACKUP_RECOVERY.md` §14; storage
`docs/MULTI_STORAGE.md` §12; UI `docs/UI_UX.md` §14; numbers `docs/PERFORMANCE.md` §21.

### Baseline (verified before any change)
`main` = `origin/main` = `fc5fbca`, clean; Phase 15 (`f0b4b4b`) and Phase 14 (`efcd0c8`, record `fc5fbca`) both merged — Phase 15 was built
before Phase 14 by the owner's recorded decision; that order and Phase 15's open items (HDD/cold-cache numbers, real removable-drive check)
are unchanged. Schema 9. Debug suite 1,685 tests: 1,643 passed, 1 failed, 41 skipped — the failure
(`JobSchedulerTests.Disk_slots_bound_concurrency_while_cpu_jobs_run_alongside`, a timing assertion) passed 3/3 when run alone (flaky under
full-suite load, pre-existing).

### What was built
- **Device identity** (ADR-119): random 128-bit id, label, export sequence, DPAPI binding; copied/damaged detection blocks sync; renewal
  keeps previous ids; device folder outside catalog backups.
- **Portable format** (ADR-120, ADR-127): `.axmeta` = ZIP of streamed `records.jsonl` + `manifest.json` (versions, origin, sequence,
  categories, counts, SHA-256); strict bounded reader; complete validation before any change; temporary file + read-back + rename.
- **Export** (ADR-122): Phase 12 scopes, exclusions, privacy categories (private ones off by default, counted in the preview),
  folder-relative locations, dependency expansion by definitions only, two bounded passes.
- **Import and conflicts** (ADR-121, ADR-123): private verified copy, analysis without writes, review with folder mappings (lookups of
  catalogued paths only), paged conflicts with decisions (keep local / incoming / both / skip), batched apply with cursor, one planner for
  review and apply (changes after the review are left alone and reported), three-way comparison with stored bases and seen maps, set
  merges, stale packages, tombstones by triggers (deletions offered, applied only on request, items to the Trash), metadata-only entries.
- **Schema 10** (`0010_device_sync.sql`, additive): sync bases, tombstones + triggers, peers, id/folder maps, foreign locations, imports,
  conflicts, transfer journal.
- **LAN** (ADR-124, ADR-125): off by default; listener only during a user-started session (≤ 60 min, ≤ 4 connections, all interfaces or
  loopback); TLS 1.2/1.3 with pinned ECDSA device keys; pairing by commitment + nonces → six-digit code confirmed on both devices (≤ 3
  attempts); revocation, key renewal; frames ≤ 256 KiB, operation allowlist (metadata offer → inbox; transfer offer → approval).
- **File transfer** (ADR-126): plan with SHA-256 → sender approval → receiver approval with destination (checks: plain names, plan
  checksum, folder rules, free space) → staging in an owned folder → SHA-256 of staged bytes → rename without replacing → registered as a
  referenced copy (metadata-only entries become real) → per-file journal, resume from flushed offsets, start-up recovery.
- **UI**: Devices & sync page (five separate cards, pairing and offer dialogs), 256 strings in en-US and tr-TR; start-up recovery of
  imports and transfers.

### Fixed along the way
- **Phase 3 importer** (`ManagedImporter`): verification progress went through `Progress<long>` (thread pool), so a late "Verifying"
  report could arrive after "Completed" and race with the caller; now reported synchronously. Found because `ManagedImporterTests` failed
  in two Release runs of this branch.
- **Content index** (Phase 12): an imported metadata-only item keeps its imported text when extraction reports "missing" (it has no copy).
- **Database check**: metadata-only items are reported as such, not as items without a copy.
- **Performance** (PERFORMANCE §21.2): export paging over the primary key; filtered exports through a selection spool (1M partial export
  999 → 17 s).
- **Real-app walk** (UI_UX §14): clipped Turkish labels, focus-dependent saves, label spacing, review counts, history refresh; a release run
  found overlapping LAN refreshes in the view model (serialized).

### Tests added (Release suite 1,685 → 1,774; real SQLite, real loopback TLS sockets, production services)
`PortableMetadataTests` (19: round trip compared row by row, idempotent re-import, determinism, partial export with dependencies,
exclusions, privacy categories, local GPS setting, newer major/minor versions, 8 damaged/malformed packages, own package, cancelled export,
failed verification, no write permission), `SyncConflictTests` (17: one-sided changes both ways, concurrent edits, keep local remembered,
per-field accept, set merges, no common base, favorites and memberships, stale packages, reverse order, deletions both ways, item
deletions to the Trash, changed after review, same-name tags, mapped folders, interrupted apply resumed), `LanSecurityTests` (14: no
listener when disabled/idle/expired/stopped/disposed, composition opens none, pairing codes, declines, pairing limits, unpaired and
impostor keys, revocation, TLS on the wire, sender ≠ origin, hostile frames, connection limits, copied identity, identity storage),
`FileTransferTests` (16: verified registered transfer with untouched sources, no approval, refused destinations, resume after
disconnect, hash mismatch, changed source, collision, duplicate offer, disk full, receiver killed at 5 stages, slow/latent link, plan
exclusions), `Schema10MigrationTests` (12: upgrades from schemas 1–9, refusal by a schema-9 build, tombstone triggers, constraints),
`DeviceSyncViewModelTests` (6, both languages), localization keys for the new enums, `SyncBenchmarks` (opt-in).

### Real-app walkthrough (Debug x64, two isolated installations A and B on this PC, `%TEMP%\ArchiveX.Tests\Phase16Walk`, synthetic files)
Launch both → Devices & sync (LAN off text; no listening socket per `Get-NetTCPConnection`) → export from A through the real save dialog
(preview counts, "read back and verified") → import on B (review, metadata-only items "No copy · Unknown") → apply → conflicting
descriptions edited in both apps → second export/import shows the conflict with both values, Apply disabled → "Use the incoming value" →
apply → restart both → value persisted → LAN on (still no socket) → B receiving (loopback, pairing allowed, socket appears) → pair from A:
same code `422 397` on both windows → confirmed → transfer plan on A (14 files, 2.0 GB, hashed) → B's offer dialog (sender, key, size,
free space, policy) → folder chosen → receive → cancelled from A mid-transfer (13 files saved, 2 GiB file only in staging) → history shows
"interrupted" → resume → B approves the resume → SHA-256 of the 2 GiB file equal, staging removed, source untouched, 14 items now
"Referenced · Available" (13 placeholders became real) → revoke on B → LAN off (no socket) → Turkish UI after restart → normal shutdown
of both. Screenshots were window-only. Not done in the UI: export categories other than the defaults, the identity renewal dialog
(covered by tests).

### Two-device LAN test
**Not performed.** No second authorized Windows device was available. Everything above ran on one PC over loopback; it is not a
two-device test. Outstanding: pairing, encrypted metadata sync, approved transfer, interruption and resume, SHA-256, revocation between two
physical PCs on a LAN (and observation of Windows Firewall behaviour).

### Verification
- Release validation (`Build-ArchiveXRelease.ps1`, unsigned) on `91f0e9e`: clean Release build 0 warnings, 0 errors; **1,774 tests,
  1,729 passed, 0 failed, 45 skipped**; unsigned MSIX built and verified (unpacks, manifest, capabilities, write virtualization off, 451
  files, no forbidden content), checksums and release manifest verified. **Not installed, not signed, not published.**
- Earlier runs of the same validation on this branch: run 1 failed in a new Phase 16 view-model test (overlapping refreshes — fixed);
  runs 2–3 failed in `ManagedImporterTests` (Phase 3 progress race — fixed); run 4 failed once in
  `MediaPresentationTests.Settings_show_status_and_apply_choices` (Phase 13 timing; passed 3/3 alone; not changed).
- Benchmarks: PERFORMANCE §21 (10k–1M) and §21.4 (Phase 8 catalog suite equal to `main` back to back at 100k).
- Secret/personal-data scan of the diff: no credentials, keys, user names or personal paths committed.

### Known limitations / not done
- Two-device LAN test outstanding (above); milestone `[~]`.
- File packages are unsigned (integrity, not authenticity); metadata-only entries created without a folder mapping are not merged with
  items a later scan creates; smart-collection folder conditions are not remapped; incoming offers need the page open; no discovery.
- First import of 1M items takes ≈ 17 min (search documents written per item); analysis ≈ 1 min.
- Phase 15's open items (HDD/cold-cache numbers, real removable-drive check) are unchanged.

### Push and CI
Pushed (owner-approved) as `origin/phase-16-device-sync-portability` at `abef51b`. CI only runs on `main`/PR, so it was started with
`gh workflow run build.yml --ref phase-16-device-sync-portability`: run 44939857425 **passed** (release script: build, 1,774 tests,
1,732 passed, 0 failed, 42 skipped, unsigned MSIX built and verified). **Fast-forward merged into `main` (owner-approved):** `fc5fbca` →
`0765336`; main CI run 44943607557 passed (1,774 tests, 1,732 passed, 0 failed, 42 skipped). Nothing installed, signed or published.

## 2026-11-22 — Milestone: Phase 17 (Plugin architecture and SDK) — implemented and verified (merged into `main`, CI passed)

Branch `phase-17-plugin-architecture-sdk` from `main` `3ab00b7`. Local commits only: nothing pushed, merged, installed, signed or
published. Specification: MILESTONES.md Phase 17 (all five acceptance criteria met; one verification gap: an installed MSIX).

### Baseline (verified before any change)
- `main` = `origin/main` = `3ab00b7` (docs commit after the Phase 16 merge record `e04f87b`); Phase 14 (`efcd0c8`), 15 and 16 (`0765336`)
  merged. Main CI run 44947975859 on `3ab00b7` was **in progress** at the start and later finished **success**. One other worktree
  (`claude/gifted-knuth-629236`) left untouched. Working tree clean. App 0.1.0-preview, catalog schema 10.
- Baseline Debug run: 1,774 tests, 1,728 passed, **1 failed**, 45 skipped. The failure was in `ArchiveX.Presentation.Tests` during the
  full parallel run; the project alone passed 170/170 on rerun (intermittent, not investigated further; it did not recur in later full runs).
- No plugin code existed before Phase 17.

### What was built
- **SDK** `src/ArchiveX.Plugin.Abstractions` (contract 1.0, no dependencies, AssemblyVersion 1.0.0.0): `IArchiveXPlugin`, `IPluginContext`,
  `IMetadataClassifier`, `IMetadataExporter`, `CatalogItem`, `ItemLabels`, `ExportInfo`, four permissions, two extension types, limits (ADR-128).
- **Manifest and packages** (`Application/Plugins`): strict manifest v1 parser; `.axplugin` inspection and extraction with traversal,
  bomb, layout and SDK-substitution defences; private copy before preview; per-file SHA-256 (ADR-129).
- **Host** `src/ArchiveX.PluginHost` + `Infrastructure/Plugins`: one process per session in a per-plugin AppContainer without capabilities,
  job object, child processes blocked, protocol v1 over anonymous pipes, deadlines, Cancel with grace (ADR-130/131). A spike first
  confirmed on this machine that .NET runs in an AppContainer and that user files and loopback are denied.
- **Lifecycle** (`PluginService`): preview → approve → stage → verify → registered disabled; enable with explicit grants and a trial start;
  disable/revoke end the host; updates (newer only, no permission growth, old version kept on failure); removal with optional data deletion;
  start-up recovery; redacted failure history; quarantine after 3 failures in 10 min; data folder limit (ADR-132/134).
- **Enforcement** (`PluginGate`, `PluginOutputValidator`) at session open and every call (ADR-133).
- **Extension points** (ADR-135): classifier job `PluginClassification` (pages of 500, pending label run made current in one transaction;
  schema 11 `0011_plugins.sql`), exporter service (validated text → temp file → replace).
- **UI**: Plugins page (`PluginsViewModel`, `PluginsPage`): install preview, permission dialog with plain explanations, enable/disable,
  change permissions, update, remove with data choice, delete kept data, finish removal, run classifier on a scope, export with a save picker,
  label summary, failure history, always-visible isolation note; 184 strings in English and Turkish.
- **Examples** `samples/ArchiveX.Sample.MetadataClassifier`, `samples/ArchiveX.Sample.MetadataExporter`; `samples/ArchiveX.Plugin.Package.targets`
  packs `.axplugin` after each build. Test-only `tests/Helpers/ArchiveX.Plugin.FaultSample`.
- **App integration**: plugin recovery before the job engine starts; hosts ended on window close; the MSIX ships the host and SDK; package
  verification requires them and forbids example/test plugins and `*.axplugin`.

### Fixed along the way
- AppContainer start failed with ERROR_ENVVAR_NOT_FOUND (203) with the minimal environment: the profile variables are now passed (no folder
  is granted).
- The first redaction filtered characters (a path would still leak a user name); details that are not codes now become `redacted`.
- The release pipeline found a timing issue in a test: under full load a FailFast host took longer than a 3 s test deadline to exit, so
  an initialization crash was recorded as TimedOut (correct containment, wrong expectation). Crash tests now use production deadlines.

### Tests added
New project `tests/ArchiveX.Plugins.Tests` (manifest, package, gate/validator, lifecycle, failure isolation, OS containment, examples,
opt-in benchmarks), `Schema11MigrationTests`, `PluginsViewModelTests` (en/tr, real host); updated architecture, release-version,
localization-key, JobKind and schema-10 tests. Every failure-isolation test runs real host processes and ends with a clean full database
check. Containment is read from outside (AppContainer token, integrity RID, job membership) and probed from inside.

### Real-app walkthrough (Debug x64, `ARCHIVEX_DATA_DIR=%TEMP%\ArchiveX.Tests\Phase17Walk`, synthetic files, UI Automation only)
Done through the real UI: start; Plugins navigation; install example A (preview: unverified publisher, unsigned note, permissions, "stays
disabled"; no plugin code ran — no state file); permission dialog (required fixed, optional unticked, explanations); enable (trial start in
the AppContainer created the state file, host exited); run classifier (10 items labeled, summary visible); disable (run button gone);
install and enable example B without the tag permission; export through the save picker (CSV without a tags column, formula guard
`'=HYPERLINK…`, no partial file); update A from a local 1.1.0 package (old folder removed, data and grants kept, stayed disabled); install
the fault plugin and make it crash (run "did not finish", failure history "process ended unexpectedly", app responsive, library still 10
items); a refused package ("not a valid plugin package"); a plugin built **outside the repository** against the SDK DLL only (installed,
enabled, ran); remove A keeping data, then "Delete plugin data"; remove B with data (user files and the export file intact); normal close
and restart (state persisted, logs contain codes only); switch to Turkish and restart (Plugins page in Turkish); removal of the remaining
plugins in Turkish; normal exit; no AppContainer profile left.
Covered by tests only (not in the UI): hangs and deadlines, cancellation, quarantine, a call refused for an undeclared capability (the UI
never offers one), an update adding a required permission, the data limit, memory exhaustion, protocol abuse.
Window screenshots came out black this session (PrintWindow); verification used UI Automation text instead.

### Performance (PERFORMANCE §22)
Discovery with 25 registered plugins ≈ 14 ms, no code loaded; session start p50 82 ms; IPC round trip p50 0.09 ms (1 item) / 3.1 ms
(500 items); disable → host exited 14 ms; classifier 27–38k items/s and exporter 57–186k items/s at 10k–1M with constant memory;
catalog queries unaffected.

### Verification
- Plugin tests alone (Debug): 171 passed in the final local run of `ArchiveX.Plugins.Tests` before the benchmarks were added; the
  failure-isolation class 18/18 again under load after the deadline fix; Plugins page view model 4/4; schema 11 tests 9/9.
- Release pipeline (`scripts\release\Build-ArchiveXRelease.ps1`, unsigned, output in `%TEMP%\ArchiveX.Release17`, not committed) on
  `f1a9110`: clean Release build with warnings as errors (0 warnings, 0 errors); **1,964 tests, 1,916 passed, 0 failed, 48 skipped**
  (skips: opt-in benchmarks and stress tests, symbolic links without Developer Mode, optional codecs); unsigned MSIX
  `ArchiveX_0.1.0.0_x64_unsigned.msix` built and verified (unpacks, manifest and capabilities within policy, 456 files, no forbidden
  content; contains `ArchiveX.PluginHost.exe/.dll/.runtimeconfig.json/.deps.json` and `ArchiveX.Plugin.Abstractions.dll`, no example or
  test plugin, no `*.axplugin`); release artifacts verified. Two earlier runs of the pipeline stopped at the tests: first the FailFast
  timing issue above, then a pre-existing race in a Phase 14 test (`AutomationSecurityTests` file snapshot stat-ing a `-wal` file SQLite
  had just deleted; fixed in `f1a9110` by skipping database and log files, which were already excluded from the comparison).
- Not installed, not signed: the MSIX was only built and verified.
- Checks: no new NuGet dependency (SDK and host have none); no personal data or secrets in the branch diff; every relative link in the
  changed documents resolves; no AppContainer profile left behind by tests or the walk.

### Known limitations / not done
- Plugin hosting inside an **installed MSIX** was not exercised (no package was installed); the design does not depend on the package
  folder (host copy under the data root), but AppContainer creation from a packaged process is unverified.
- Packages are unsigned; publishers are unverified claims. DNS resolution from the AppContainer was not separately tested. CPU time is
  bounded only by deadlines.
- Only two extension points; search, automation-condition and media extensions were evaluated and deferred (ADR-135). Plugin labels are
  shown on the Plugins page, not yet in item details or search.
- Phase 15/16 open items unchanged: Phase 15 partial items (MULTI_STORAGE.md) and the Phase 16 two-device LAN test (planned in Check #2).

### Commits
`628d29b` platform (SDK, host, lifecycle, schema 11) · `dc45f1e` examples, fault plugin, plugin tests · `020a55a` Plugins page ·
`83e1ae0` view model tests · `c3728df` benchmarks · `4bc1f39` SDK and security docs, ADRs · `7ba7d82` crash-test deadlines ·
`856fe26` docs · `f1a9110` automation test race fix · this record. Nothing pushed, merged, installed or published.

### Push and CI
Pushed (owner-approved) as `origin/phase-17-plugin-architecture-sdk` at `ec2d1e3`. CI runs only on `main`/PR, so it was started with
`gh workflow run build.yml --ref phase-17-plugin-architecture-sdk`: run 44957717001 **passed** (release script on the GitHub Windows
runner: build, 1,964 tests, 1,919 passed, 0 failed, 45 skipped, including the AppContainer host tests; unsigned MSIX built and verified;
artifact checksums verified). Not merged into `main`; nothing installed, signed or published.
**Fast-forward merged into `main` (owner-approved):** `3ab00b7` → `1f692f1`; main CI run 44960302146 passed (1,964 tests, 1,919 passed,
0 failed, 45 skipped; unsigned MSIX built and verified). Nothing installed, signed or published.

## 2026-11-22 — Milestone: Phase 18 (Accessibility and localization) — implemented, partially complete (merged into `main`, CI passed)

Branch `phase-18-accessibility-localization` from `main` `6477eac`. Local commits only: nothing pushed, merged, installed, signed or
published. Specification: MILESTONES.md Phase 18 (five of six acceptance criteria met; 200 % display scaling could only be run at
175 %, the maximum of the test display). Checklist and results: `docs/ACCESSIBILITY.md`; guide: `docs/LOCALIZATION.md`.

### Baseline (verified before any change)
- `main` = `origin/main` = `6477eac` (Phase 17 merge record; Phase 17 fast-forward merged `3ab00b7` → `1f692f1`, main CI run
  44960302146 passed per the record). One other worktree (`claude/gifted-knuth-629236`) left untouched. Working tree clean.
  App 0.1.0-preview, catalog schema 11, resources 1,879 keys per language.
- Baseline Debug run: **1,964 tests, 1,916 passed, 0 failed, 48 skipped** (matches the Phase 17 report).
- Baseline Axe.Windows scan of the 18 pages in their default state: 0 errors (the scanner does not judge meaning or focus order; the
  walks below found most defects).

### What was built
- **Test infrastructure:** `tools/ArchiveX.AccessibilityScan` (Axe.Windows 2.4.2, owner-approved developer dependency, not in the solution,
  never packaged; also `pseudo` / `pseudo-text` commands), `scripts/accessibility/Invoke-ArchiveXAccessibilityScan.ps1`,
  `XamlAccessibilityTests` (names, icon-only names, hard-coded text, duplicate names per page, focus visuals, ItemsControl tab stops),
  `LocalizationQualityTests`, `SettingsUpgradeTests` with settings files written by the real code of `20982c2` (0.1.0-preview),
  `9a1e29e` (Phase 11) and `6477eac` (Phase 17), view-model accessibility tests (stand-ins, labelled as such).
- **Screen readers:** `IAnnouncer` + `AnnouncementThrottle` (Presentation) and `UiaAnnouncer` (UIA NotificationEvent; search results,
  InfoBar messages changing while open); row accessible names (library rows with storage/availability/badge/favourite, sync conflict
  rows naming both sides and the decision); remove buttons; tag colour names; distinct names where a page had two "Refresh", "Cancel"
  or "Items"; plugin permission check boxes named as labelled (ADR-138).
- **Keyboard and focus (ADR-136):** focus back to the control that opened a picker (also after it was disabled during the work), first
  control of the new page after in-page navigation, Alt+Left from radio groups, no invisible ItemsControl tab stops.
- **Visual adaptation:** sidebar width and library layout follow the Windows text size; caption buttons in system colours under high
  contrast; transitions off when Windows animation effects are off (`Motion`).
- **Localization:** pseudo-localization build (`-p:ArchiveXPseudoLocalization=true`, ADR-140); hard-coded "px", "WAL" and the title-bar
  "X" fixed; refused sync packages explained per `PackageProblem` in both languages; Turkish "favori" / "cihaz" / "yinelenen öğe"
  unified; 35 new resource keys (1,914 per language). RTL assessed only (ADR-141).

### Fixed along the way (all found by real-app checks in this phase)
Startup crash introduced and fixed within the phase (`AccessibilitySettings.HighContrastChanged` throws in an HWND app; `296ac5b`); nine
unnamed colour radio buttons (Axe `NameNotNull`); invisible tab stops (Dashboard 2, Recovery 3); focus lost to the Back button after
pickers and shortcuts; Alt+Left swallowed by RadioButtons; English exception text inside the Turkish sync refusal; sidebar labels and the
Import button cut off at 200 % text.

### Tests added
XamlAccessibilityTests (per XAML file: names, icon-only, hard-coded text, shared names; focus visuals; ItemsControl style),
LocalizationQualityTests (format items, hostile formatting en/tr, invisible/bidi characters, line breaks, untranslated values, Turkish İ,
glossary, Presentation keys, localized accessible names, pseudo-localization), SettingsUpgradeTests (3 real fixtures),
AccessibilityPresentationTests (row names en/tr, rename, search announcements, remove-tag name en/tr, bidi), AnnouncementThrottleTests,
AdaptiveLayoutTests, LibraryLayoutTests, DeviceSyncViewModelTests (refused own package en/tr, conflict row name),
LocalizationResourceTests (Sync_Problem_* keys).

### Real-app verification (Debug x64, isolated `ARCHIVEX_DATA_DIR` under `%TEMP%\ArchiveX.Tests\Phase18Walk`, synthetic files)
- Axe.Windows: 18 pages × English and Turkish, seven deeper states, high contrast, 200 % text (en, tr), 175 % display (en, tr):
  0 errors after the fixes.
- Tab matrix of all 18 pages: 0 invisible and 0 unnamed stops after the fixes.
- Keyboard-only 20-step workflow incl. import, folder registration, collection, language change and restart, plugin install and
  permission dialog, sync export / new identity / conflict decision, Alt+F4 (ACCESSIBILITY.md §5). Keyboard input only while the desktop
  was idle and only into ArchiveX windows; the guard stopped input once when another window took the foreground.
- Pseudo-localization walk of 18 pages + 7 states; Turkish UI from a settings file written by 0.1.0-preview.
- **Narrator** (owner-approved, owner listened): five core flows, all confirmed meaningful (ACCESSIBILITY.md §6).
- **Global settings** (owner-approved, each restored and checked): high contrast on/off (flags 126 → 127 → 126; the "High Contrast
  Scheme" registry value had been set to "H" by an ANSI call and was reset to empty), `TextScaleFactor` 200 → removed, display scale
  100 → 175 (200 requested; display maximum) → 100.

### Performance (PERFORMANCE §23)
1M catalog, Release, `main` vs Phase 18 back to back: view-model timings and scroll frame times equal within noise (All Files first page
≈ 40 ms, list frames p50 5.6 ms / p95 ≈ 8 ms, 0 frames over 33 ms); UIA walk of the window 418 elements in 71 ms (51 realized rows).


### Verification
- Release pipeline (`scripts\release\Build-ArchiveXRelease.ps1`, unsigned, output in `%TEMP%\ArchiveX.Release18b`, not committed) on
  `58c6e8b`, clean tree (`workingTreeDirty=false`): clean Release build with warnings as errors (0 warnings, 0 errors);
  **2,096 tests, 2,048 passed, 0 failed, 48 skipped** (skips as before: opt-in benchmarks and stress tests, symbolic links without
  Developer Mode, optional codecs); unsigned MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix` built and verified (capabilities within policy,
  456 files, no forbidden content; no Axe.Windows, scan tool or pseudo resources inside); release artifacts verified. The same pipeline
  had passed on `9d0b9bc` before the Alt+Left guard (2,096 / 2,048 / 0 / 48).
- Test count: 1,964 → 2,096 (+132). Regression suites of Phases 9–17 (security, recovery, UI, search, media, worker, automation,
  multi-storage, sync, plugins) are part of the run and passed.
- Not installed, not signed: the MSIX was only built and verified.
- Checks: branch diff contains no personal data, secrets, certificates, databases or packages; every relative link in README and
  `docs/*.md` resolves; global Windows settings restored (high contrast off, text scale default, display 100 %, Narrator off).

### Known limitations / not done
- 200 % display scaling not tested (display maximum 175 %, which was tested). MSIX upgrade of the language preference not run (file-level
  compatibility test and real-app start from an old file instead). Narrator pass covered the five core flows only; scan-mode and other
  screen readers not tried.
- Error texts of `ErrorKind.Domain` exceptions are still shown as written (English) in the Turkish UI (LOCALIZATION.md §9).
- Plural handling is "item(s)"-style; dates/numbers follow the Windows region, not the UI language; no live language switch; no RTL.
- Visible focus was judged from dialog screenshots and the static "focus visuals never off" rule, not a screenshot per control type.
- Phase 15/16/17 open items unchanged: Phase 15 partial items (MULTI_STORAGE.md), the Phase 16 two-device LAN test (Check #2), plugin
  hosting inside an installed MSIX.

### Commits
`64458ae` scan tool, static rules, announcements · `296ac5b` startup crash fix · `24b32e6` pseudo-localization, localization tests,
upgrade fixtures · `d085b1f` colour radio names · `011392e` ItemsControl tab stops · `6a65775` distinct names · `2bab4f1` focus management,
localized sync refusals · `44b61cf` conflict row names · `fb8c50f` announcement log line · `6c0960f` text-size layout · `9d0b9bc` docs · `58c6e8b` Alt+Left guard ·
this record. Nothing pushed, merged, installed or published.

### Push and CI
Pushed (owner-approved) as `origin/phase-18-accessibility-localization` at `270eda2`. CI runs only on `main`/PR, so it was started with
`gh workflow run build.yml --ref phase-18-accessibility-localization`: run 45067373296 **passed** (release script on the GitHub Windows
runner: build, 2,096 tests, 2,051 passed, 0 failed, 45 skipped; unsigned MSIX built and verified; artifact checksums verified). Not
merged into `main`; nothing installed, signed or published.
**Fast-forward merged into `main`:** `6477eac` → `14a180f`; main CI run 45069869675 passed (2,096 tests, 2,051 passed, 0 failed,
45 skipped). Nothing installed, signed or published.

## 2026-11-28 — Milestone: Phase 19 (Advanced file operations) — implemented, partially complete (merged into `main`, local release pipeline passed)

Branch `phase-19-advanced-file-operations` from `main` `a3cb379`. Local commits only: nothing pushed, merged, installed, signed or
published. Specification: MILESTONES.md Phase 19 (all six acceptance criteria met with tests; the required **manual cross-volume check
with removable storage** was not possible — no second physical volume or removable device on the test machine). Guarantees and limits:
`docs/FILE_OPERATIONS.md`; decisions ADR-143 … ADR-148.

### Baseline (verified before any change)
- `main` = `origin/main` = `a3cb379` (Phase 18 merge recorded in `4077a5e`; CLAUDE.md and ADR-142 on top). Working tree clean, no other
  worktree. App 0.1.0-preview, catalog schema 11, ADR-142 the latest decision, 1,914 resource keys per language.
- Last CI runs on `main` (46059864371, 46052986820) failed **at the artifact upload** (storage quota) after build and tests; run
  45069869675 (Phase 18 record) passed. No CI run was started in Phase 19 (ADR-142).
- Baseline Debug run: **2,096 tests, 2,048 passed, 0 failed, 48 skipped** (matches the Phase 18 report).

### Scope decision (ADR-144)
The brief asked for rename, undo/redo, permanent deletion and automation file actions; the milestone puts bulk rename and undo/redo in
Phase 20 and lists file-move rule actions as optional. Phase 19 therefore delivers copy, move, duplicate clean-up to the Recycle Bin,
comparison and background hashing through one planner and journal; no rename, no undo of finished operations, no Replace, no permanent
delete of user files, no automation or plugin access.

### What was built
- **Domain** (`FileOperations`): kinds, conflict policy (Skip default, Keep both), plan states, row actions, durable steps with a pure
  transition table (`OperationSteps`), outcomes, 28 issues, `OperationCounts` (only an all-succeeded batch is a success).
- **Schema 12** (migration 0012): `FileOperations` + `FileOperationItems` (no foreign keys to items/sources; rows cascade with their
  operation). Activity rows use the existing Job category (ActivityLog's category CHECK is not rebuilt, ADR-143).
- **Planner** (Application): whole-request validation (path rules, links, data folder/vault aliases, registered/available/writable
  destination for moves, read-only volumes), per-row decisions (offline vs missing, links and placeholders, unchanged facts, name
  conflicts on disk, in the catalog and inside the batch, Keep both naming, cumulative free space + 64 MiB margin, same-volume test by
  serial and volume path, Recycle Bin availability, surviving copy for clean-up).
- **Store** (Infrastructure): plans saved before approval, conditional step changes, final step + catalog change in one transaction
  (move keeps the location id and rewrites path, folder, dir key, scan number, file id, hash and search document; copy adds a location
  of the same item; recycle marks Deleted and trashes an item left without copies), group commits, counts and the result activity row.
- **Executor and Windows primitives** (Storage): handle-based probe/open/rename/delete-own with `FILE_FLAG_OPEN_REPARSE_POINT` and file-id
  checks; staging `.axop-<op>-<row>.tmp` with streamed SHA-256, flush, independent re-read; rename without replace; cross-volume
  commit → re-check → Recycle Bin (`SHFileOperation`, `FOF_ALLOWUNDO | FOF_WANTNUKEWARNING`, STA thread, local fixed drives only) →
  verify → catalog; write time and Mark-of-the-Web carried; resume and roll-back per step (ADR-146); groups of ≤ 64 rows.
- **Job**: `FileOperation` (kind 15), Disk resource, pausable between rows, waits for the user after a crash, one attempt, locks
  `file-operations` + `source:{id}` of every folder involved.
- **Comparison** (read-only, SHA-256 of both files now) and **background hashing** (opt-in library setting; maintenance planner queues
  duplicate analysis at maintenance priority at most daily).
- **UI**: Library details pane, bulk panel and context menu (*Copy to folder…*, *Move to folder…*, *Compare*), preview dialog
  (consequences first, counts, first 300 rows, Cancel default, *Keep both (rename)* for conflicts), Duplicates check boxes + *Clean up…*
  + background switch, **Operations** page (status, counts, per-file results, Pause, Cancel, Resume, Roll back). 174 new resource keys
  (2,088 per language), activity templates, announcements.
- **Test helpers**: `TestFileSystem` (real primitives, simulated Recycle Bin inside the test folder, fault injection, refuses other
  paths), `FaultStream` (disk full, corrupted write), crash-helper scenarios `fileop` and `fileops-walk`.

### Fixed along the way
- `ActivityLog.category` CHECK (0–10) rejected a new category → file operations record under Job (no table rebuild).
- DI: the planner needs the Windows primitives, so it is registered by the Storage layer (compositions without Storage failed validation).
- 10,000 same-volume moves took 64 s with one transaction per step → group commits: 20–22 s.
- Real-app walk findings: "Copy 1 files" (now "file(s)"); Cancel/Pause said "after the current file" although a copy in progress is
  stopped and discarded (text corrected); the item details still said referenced files are hashed "by a later phase" (corrected); visible
  Copy/Move/Compare buttons added next to the context menu (the menu alone was not reachable without keyboard input).

### Tests added (83)
Domain `FileOperationContractTests` (pinned values, step paths, success rule); Infrastructure `Schema12MigrationTests` (schemas 1–11
upgrade, refusal by a schema-11 build, constraints); Integration `FileOperationTests` (15), `FileOperationRecoveryTests` (18: crash at
every step × resume and roll-back, rename crashes, interrupted recovery, verification failure, changed destination, database failure,
cancellation, real ACL/lock/offline + injected disk full, free space), `FileOperationBatchTests` (duplicate clean-up, last copy, vault
survivor, job integration and locks, real loopback-share cross-device move), `PreviewEqualsResult{Copy,Move}Tests` (1,000 by default,
10,000 with `ARCHIVEX_STRESS=1`), `FileOperationProcessKillTests` (8 real kills), `FileOperationBoundaryTests` (plugins/automation/sync,
contract surface, job traits, real Recycle Bin checks), `FileOperationBenchmarks` (gated); Presentation `FileOperationsViewModelTests`
(6) and activity kinds; localization enum keys extended.

### Real-app walkthrough (Debug x64, isolated `ARCHIVEX_DATA_DIR` under `%TEMP%\ArchiveX.Tests\Phase19Walk`, synthetic files, UI Automation only)
The library was seeded by `ArchiveX.CrashHelper fileops-walk` (two registered folders, Turkish file names, a duplicate pair, a 1 GiB file)
and a same-volume move job was **killed for real** at its prepared step. Then, in the real app:
1. Operations page listed the move as *Interrupted · 1 remaining*; **Resume** completed it (file only in `B`).
2. *Copy to folder…* → real folder picker (filled through its own window handles) → preview ("Copy 1 file(s)?", destination,
   "originals are only read…", "nothing is ever overwritten…", "a finished copy cannot be undone…") → approved → copy hash equal, original
   untouched, no staging file.
3. Same copy again: preview with approve disabled (conflict skipped) → *Keep both (rename)* → `rapor 2026 (2).pdf`; existing copy unchanged.
4. *Move to folder…* (same drive) → "1 file(s) move on the same drive" → file only in `B`, still one library row.
5. *Compare the two selected items* (duplicate pair) → "identical (SHA-256 of both files, read now)", names marked different.
6. Duplicates: marked one copy → *Clean up…* → preview → approved → the file went to the **real Windows Recycle Bin** (found there by name,
   59 bytes, with its original folder; the synthetic file `ArchiveX-walk-kopya-2.txt` is still in the owner's Recycle Bin and can be
   deleted from there); its item moved to ArchiveX Trash.
7. A 1 GiB copy was cancelled from the Operations page mid-file → *Cancelled, 1 not started*; no partial copy, no staging file.
8. Restart in Turkish: İşlemler page, rows and statuses in Turkish; **Geri al** (roll back) on the cancelled operation → *Geri alındı,
   1 başlamadı*.
9. Data check after closing: `integrity_check` ok, `foreign_key_check` 0, FTS integrity ok, 0 unindexed items, 7 operations all
   finished or discarded, 6 file-operation jobs completed, 0 staging files, every copy's SHA-256 equal to its source.
10. Axe.Windows scan of all 19 pages in English and Turkish: **0 errors** (Operations page included).
The walk folder (including the 1 GiB file) was deleted afterwards (test folder only).

### Performance (PERFORMANCE §24)
512 MiB copy+verify ≈ 211 MiB/s; 4 KiB files 7.5 ms each (flush + re-read dominate); same-volume moves 1.0 ms each; 10,000-file
acceptance runs: copy 82.7 s, move 21.8 s, planning ≈ 1 s. View-model benchmark at 100k records, `main` vs branch, two runs each: equal
within noise. The 1M template was not on the machine and was not regenerated.

### Verification
- **Release pipeline** (`scripts\release\Build-ArchiveXRelease.ps1`, unsigned, run from a clean checkout of `40944a4` in a separate
  worktree): clean Release build with warnings as errors, **2,179 tests, 2,130 passed, 0 failed, 49 skipped**, unsigned
  `ArchiveX_0.1.0.0_x64_unsigned.msix` (SHA-256 `97c176a8dcb540678280c0e6e5b64c899c061b2d72bcf54bb18942933842b946`) unpacked and verified:
  manifest ArchiveX 0.1.0.0 x64, publisher `CN=ArchiveX Development`, capabilities within policy, write virtualization disabled, 457
  entries, no PDBs, no test-only tool (crash helper, worker test host, accessibility scanner, samples, test assemblies);
  `release-manifest.json` `workingTreeDirty=false`, `versionOverridden=false`; `Test-ArchiveXReleaseArtifacts` passed. Not installed, not
  signed. The package lives only in that worktree's `artifacts\` folder (not committed).
- **Debug suite** in the main working tree (several runs while the phase was finished): 2,177–2,179 tests, 0 or 1 failed — the one
  failure each time the load-sensitive PDF latency test (11–14 s against a 10 s limit under full-suite load; 0.6–0.9 s alone). The same
  test failed on the unchanged `main` baseline under the same load (10.1 s), and no Phase 19 test class reproduces it on its own.
- **10,000-file acceptance runs** (`ARCHIVEX_STRESS=1`): copy (Keep both) and move (Skip) passed; benchmark run passed (§ Performance).
- Data integrity: walk library checked (§ walkthrough step 9); every recovery and kill test compares SHA-256 values of source and
  destination; no staging file left anywhere after the tests.
- Secrets and personal data: none in the diff (pattern scan); documentation links resolve (15 changed Markdown files).

### Final validation before push and merge (2026-11-28, main working directory)
Gate is local (ADR-142): `.github/workflows/build.yml` runs only on pull requests and on demand, so pushing the branch and
fast-forwarding `main` start no remote run; none was started.
- **First pipeline run at `56c4c68` failed** at the test step: 2,179 total, 1 failed (`IsolatedPdfPreviewTests.Large_documents_…`,
  open 8.6 s, total 14.8 s against 10 s). Investigated rather than rerun: alone 0.7–1.0 s; alone beside the Integration and Plugins
  suites 1.5–3.4 s; inside the whole Preview assembly 1.8–2.7 s, 2.6–6.4 s with those suites beside it — CPU oversubscription by seven
  test processes. Fix `071139b` (ADR-150): the test moves to `LargePdfLatencyTests` in the serial decoder collection, budget unchanged.
  Three full Release suites after the fix: 2,179 total, 0 failed each, the test at 0.4–3.8 s.
- **Added test** (`071139b`): `A_source_replaced_by_a_link_is_skipped_and_the_link_target_is_never_touched` — ADR-147's source-side
  rule had no test. A catalogued file replaced by a junction is skipped at planning (`SourceIsLink`); one replaced after the preview
  is refused at execution; the junction's target folder is byte-for-byte unchanged, nothing is recycled. Mutation check: with the
  planner's link guard removed the test fails (the row falls to the next guard, `SourceOffline`); source restored afterwards.
- **Official pipeline** `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\release\Build-ArchiveXRelease.ps1` at `071139b`
  (isolated `ARCHIVEX_DATA_DIR`), exit 0 in 168 s: clean Release build with warnings as errors; **2,180 total, 2,131 passed,
  0 failed, 49 skipped**; unsigned `ArchiveX_0.1.0.0_x64_unsigned.msix` (64,896,032 bytes, SHA-256
  `ecbc60cb17951a05545680b591a003350a08dd8a3d527c60f768c2ee0458db77`) unpacked and verified (manifest 0.1.0.0 x64,
  `CN=ArchiveX Development`, capabilities within policy, write virtualization disabled, no forbidden content: no test tools, test
  assemblies, samples, PDBs, databases or keys; same 457 package entries as the `40944a4` package); checksums and
  `release-manifest.json` (`workingTreeDirty=false`, `versionOverridden=false`) verified. In `artifacts\0.1.0-preview\` (not committed).
  Not installed, not signed, not published.
- **ADR-149 re-verified** on the pipeline's Release binaries: full Preview runs 3/3 exit 0 (306 total, 302 passed, 4 skipped); PDF
  classes only exit 0 (20 tests); classes that never load the PDF renderer exit 0 (24 tests); a temporary test that loads
  Windows.Data.Pdf and then fails returned **exit 2** (file removed, DLL rebuilt without it); no tests → 8; count check above the
  number run on the PDF path → 9; no decoder worker process left. `56c4c68` changes only the Preview test project and docs; no change
  under `src\ArchiveX.Preview` or `src\ArchiveX.MediaWorker` since `main`.
- Secrets and personal data: none in the 69-file branch diff (pattern scan); no binary or generated file added.

| Official criterion (MILESTONES) | Implementation | Automated evidence | Real app (walkthrough above) | Limits | Status |
|---|---|---|---|---|---|
| Termination at any step of a cross-volume move: source intact or verified destination, never neither | Per-row journal, ADR-145/146 | `FileOperationProcessKillTests` (8 real kills), `FileOperationRecoveryTests` | Killed move resumed after restart (step 1) | No physical second drive; forced cross-volume mode and `\\localhost\C$` | Pass (manual removable-drive check open) |
| Source removed only after matching SHA-256 at the destination | Independent re-read, identity re-check before recycle | `A_copy_that_does_not_verify_…`, `A_destination_modified_after_it_was_verified_…`, `The_last_copy_is_never_recycled_…` | Copy hashes equal (steps 2, 9) | — | Pass |
| No referenced file changes without an approved plan | Plan → preview → approve; executor refuses unapproved plans | `Planning_and_discarding_change_nothing_on_disk`, `An_unapproved_or_discarded_plan_never_runs`, `Only_the_approved_rows_run_…`, `FileOperationBoundaryTests` | Every change went through the preview dialog | Plugins, automation, sync have no path (ADR-148) | Pass |
| Interrupted operation resumes or compensates per journal | Resume and roll-back, ADR-146 | Recovery and kill tests; `Cancellation_mid_copy_…`, `Roll_back_after_a_crash_…` | Resume (step 1), cancel (7), roll back in Turkish (8) | Finished operations cannot be undone (Phase 20) | Pass |
| Preview matches the executed result for 10k synthetic files | Stored rows are what runs | `PreviewEqualsResultCopyTests`, `PreviewEqualsResultMoveTests` (1k default; 10k with `ARCHIVEX_STRESS=1`, passed earlier, not rerun today) | — | — | Pass |
| Permission, disk-full and offline errors reported per item | Per-row outcome; batch continues | `Permission_disk_full_lock_and_offline_errors_…`, `Free_space_is_checked_…` | — | Real "too large for the Recycle Bin" prompt not triggered | Pass |
| Required: manual cross-volume check with removable storage | — | — | Not done (no device) | Environmental | Open |

Areas named in the release brief that are not Phase 19 criteria: **rename and undo** are Phase 20 (ADR-144) and were not implemented
or claimed; conflicts are Skip (default) / Keep both, never overwrite (`Conflicts_are_never_overwritten_…`); catalog consistency
(row step and catalog change in one SQLite transaction; schema 12 migration with `PRAGMA integrity_check`; walk library checked);
links and reparse points (`Move_destination_…` refuses a junction destination; new source-side test above); Phase 14 automation has
only metadata actions, Phase 16 sync and Phase 17 plugins cannot reach file operations (`FileOperationBoundaryTests`); Phase 15
offline handling (`A_disconnected_source_is_offline_never_missing_…`). No critical unresolved data-loss risk was found; the residual
time-of-check/time-of-use windows (FILE_OPERATIONS §8) end in the Recycle Bin at worst.

### Known limitations / not done
- **Manual cross-volume check with removable storage**: not done (no device). Cross-volume moves verified on one NTFS volume (forced
  mode, same executor code) and through the loopback share (real cross-device refusal, SMB copy).
- The "too large for the Recycle Bin" prompt (`FOF_WANTNUKEWARNING`) was not triggered on a real drive.
- No rename, no undo of finished operations, no Replace (ADR-144; Phase 20). Roll-back covers unfinished operations only.
- Small-file copy throughput ≈ 130 files/s on this machine (flush + independent re-read per file).
- Residual time-of-check/time-of-use windows (FILE_OPERATIONS §8).
- Restoring a catalog backup taken before a move leaves catalog and disk apart until both folders are rescanned (BACKUP_RECOVERY §15).
- If queuing the job fails right after approval (database error), the plan stays approved without a job and cannot be resumed from the
  UI (not observed; a known gap).
- Load-sensitive existing tests: the PDF latency test (Preview) and a LAN timeout test (Phase 16) failed intermittently under full-suite
  load — the PDF test also on the unchanged `main` baseline. The PDF test now runs serially (ADR-150; 4/4 full runs clean since); its
  10 s bound still overlaps with other test processes, so it is not a controlled benchmark. The LAN timeout test is unchanged.
- **Preview test-host teardown crash (mechanism found, Windows-side; worked around in the test host, ADR-149):** in the main working directory (`C:\Projeler\ArchiveX`),
  the **Release** build of `ArchiveX.Preview.Tests` under `dotnet test` intermittently ends with exit code 2170 (native exception
  0x87A) **after every test passed** (306/306). The release script therefore failed twice there and passed in a fresh worktree.
  - *Mechanism* (native stack captured with a temporary hand-written vectored exception handler and unwound offline from the modules'
    unwind tables): `ExitProcess` → `LdrShutdownProcess` → **Windows.Data.Pdf.dll** process detach → CRT `_execute_onexit_table` →
    a Windows.Data.Pdf static destructor → `D3D11CreateDevice` → dxgi. dxgi checks `RtlIsCriticalSectionLockedByThread(PEB->LoaderLock)`
    and, because the loader lock is held during process exit, raises 0x87A with `DXGI_ERROR_INVALID_CALL` (its guard against creating
    devices from `DllMain`); nothing handles it, so the process ends. ArchiveX code is not on the stack.
  - *When:* only when the in-process PDF renderer was used (`PdfPreviewTests`, and the in-process tests that `IsolatedPdfPreviewTests`
    inherits). Measured on 2026-11-28: this folder, Release ≈ 50 % of full runs (the rate varies: 1 in 5 earlier that day); this folder,
    Debug 0/10; subsets of the test classes (PDF classes alone, with the media, video and other Direct3D classes, or with either half of the rest)
    0/45; a fresh worktree of the same commit 0/8; **the same Release
    binaries copied into that worktree 0/6**. So the trigger depends on the executable's location (some per-executable state kept by
    Windows or the GPU drivers; per-app GPU preferences, compatibility layers and fault-tolerant-heap entries checked: none), not on the
    build. A minimal program that renders PDFs (sequentially, in parallel, with GC, waits up to 40 s) never reproduced it. The exact state
    that makes the Windows.Data.Pdf destructor create a device is internal to Windows and was not identified (no symbols).
  - *Not caused by Phase 19* (no Preview code changed; ArchiveX's app process never loads Windows.Data.Pdf: PDF rendering runs in the
    decoder worker). The decoder worker renders PDFs in-process and exits normally, so in principle it can hit the same exit-time
    crash after its work is done (no data effect; no such event recorded on this machine).
  - *Workaround (applied, ADR-149):* `ArchiveX.Preview.Tests` has its own entry point (`Program.cs`). It runs xUnit exactly as the
    generated entry point did and, only when Windows.Data.Pdf.dll is loaded, flushes the console and ends with
    `TerminateProcess(exitCode)` after the run has returned, which skips the faulty unload. Checked in this folder, Release: full runs
    10/10 exit 0 (306 total, 0 failed, 4 skipped); PDF tests alone exit 0; exit codes kept on the PDF path (`--minimum-expected-tests`
    above the count → 9) and with no tests (→ 8); no decoder worker processes left afterwards. The release pipeline no longer needs a
    clean worktree. Cost: a crash in the Preview host's own normal shutdown after a PDF test would no longer show.
  - *Side finding:* while rebuilding, a `ArchiveX.MediaWorker.exe` started at 08:11 from this folder's test output, whose parent test
    host no longer existed, was still running and locked the build output; it was test-owned and was stopped. It most likely came from
    one of the diagnostic runs of this investigation (hosts killed or delayed at exit); it was not reproduced in the 13 runs above.
  - *Full suite after the change:* 2179 total, 0 failed. One earlier full run had 2 failures of the 10-second large-PDF timing check
    (`Large_documents_open_quickly_and_render_any_page`, Debug: open 14.4 s and 7.1 s inside the Windows PDF API while the machine was
    busy); two Debug Preview reruns and the next full run passed.
- Carried forward unchanged: Phase 15 real removable-device/reconnect verification and HDD/cold-cache numbers; Phase 16 physical
  two-device LAN test; Phase 17 installed-MSIX plugin hosting and publisher provenance; Phase 18 200 % display scaling (only 175 %
  available) and untranslated internal error messages; schema bump of the package version before any distribution.

### Commits
- `b450747` file operation planner, journal (schema 12), executor and Windows primitives
- `29d997e` group commits, failure-injection, recovery and 10k preview-equivalence tests
- `34c3957` process-kill, schema 12 migration, contract and boundary tests
- `92444b8` Operations page, preview dialog, copy/move/compare in Library, duplicate clean-up, background hashing
- `eb5edbc` documentation (FILE_OPERATIONS, ADR-143 … 148, architecture and cross-cutting docs), test grouping, benchmark
- `14ffc09` Copy/Move/Compare buttons in the Library details pane; walk helper scenario
- `83fb651` wording fixes found in the real-app walk
- `40944a4` acceptance matrix, PERFORMANCE §24, free-space test, doc corrections
- this commit: PROGRESS record

### Push and CI
- Pushed `phase-19-advanced-file-operations` at `812a1f2` (new remote branch); `main` fast-forwarded `a3cb379..812a1f2` and pushed
  (no force, no merge commit; 13 commits). Local `main`, `origin/main` and the branch point to `812a1f2`.
- Remote CI: none ran. `build.yml` runs only on pull requests and on demand (ADR-142); no run was started. The two last `main`
  runs (46052986820, 46059864371, 2026-11-27, before the trigger change) failed only at "Upload artifacts" (Actions storage quota
  exhausted); their build and test steps were not the failure. The local release pipeline at `071139b` is the gate for this merge.
- Nothing installed, signed or published; no GitHub release.

---

## Phase 20 — Power tools and advanced workflows (2026-11-28)

Status: **implemented, partially complete** — all five acceptance criteria met; scope items *customizable workspaces* and
*cross-collection operations* not implemented; workflows are single-step presets. Branch `phase-20-power-tools`, pushed and
fast-forwarded into `main` (see Push and integration). Nothing installed, signed or published.

### Baseline (verified)
- `main` = `origin/main` = `e783460` (Phase 19 fast-forward, docs record); working tree clean; one worktree; branch created from it.
- Catalog schema 12; package version `0.1.0-preview` (0.1.0.0); CI `build.yml` on pull requests and on demand only (ADR-142).
- Phase 19 record: 2,180 tests, 0 failed, 49 skipped at `071139b`; Phase 19 partially complete (removable-storage move not done).

### Scope decisions (milestone over brief)
- Rename and undo through the Phase 19 planner and journal (ADR-144, ADR-148) — no second file-operation system (ADR-151, ADR-152).
- Undo only where a tested reversal path exists: renames and same-volume moves (and undo itself = redo). Copies, Recycle Bin
  clean-ups and cross-volume moves are declared irreversible; ArchiveX does not restore from the Windows Recycle Bin.
- Workflows = versioned presets with built-in templates and strict import/export (ADR-153); no scripting, no multi-step workflows.
- One off-by-default switch for all power tools; with it off the interface is the Phase 19 one plus that Settings section (ADR-154).
- Not implemented (recorded as open scope): customizable workspaces, cross-collection operations, filtered "apply to all results"
  bulk actions (selection only), copy/move presets in the copy/move dialogs, file-moving automation actions (optional, not taken).

### Implementation
- Domain: `FileOperationKind.Rename` (4), `Undo` (5); issues `NameUnchanged`, `RenameCycle`, `TokenUnavailable`, `NotUndoable`,
  `ChangedSinceOperation`; `Reversibility`, `OperationCommands`.
- Application: `RenameTemplate` (closed token set, validated formats, culture-aware letter case), rename planning (related files,
  ordering, on-disk/catalog/batch collisions, chains, cycles, Keep both), undo planning (identity, size, write time, catalog path, free
  old name, chain-aware), `FileOperationService` (stale undo previews discarded, duplicate undo refused), `Workflows` (format, strict
  reader, built-in templates, `WorkflowPresetService`).
- Infrastructure: schema 13 (`0013_power_tools.sql`, journal tables rebuilt child-first because the kind CHECK cannot be altered and
  foreign keys cascade during migrations; `reverses_operation_id` with a unique live index; per-row `destination_source_id`); store:
  reversal counts, related-file and media lookups, display name following the file name; `JsonWorkflowPresetStore`.
- Storage: executor per-row destination folder, case-only renames (and their roll-back), chains inside a group commit.
- Presentation/App: rename dialog, previews with reversibility and acknowledgement, Undo…/Redo… with undo states and Ctrl+Z/Ctrl+Y,
  Settings → Power tools (switch, presets, import/export), Shift+F2; 125 new resources per language (en-US, tr-TR).
- Test helpers: crash-helper scenario `renameop` (rename or its undo killed at a durable point; `walk` seeds the real-app walk);
  `scripts/walk/Invoke-PowerToolsWalk.ps1`.

### Tests (new)
`RenameTests` (13), `UndoTests` (14), `RenameProcessKillTests` (8, real `Process.Kill`), `Schema13MigrationTests` (3),
`JsonWorkflowPresetStoreTests` (4), `RenameTemplateTests` + `WorkflowConfigurationTests` (Application), `PowerToolsViewModelTests` (7),
contract tests for the new persisted values and the command model, boundary tokens for Phase 20 types. Full suite **2,293 total,
2,244 passed, 0 failed, 49 skipped** (Debug, development machine; +113 tests; the 49 skips are the baseline's environment skips).
Failures found and fixed while building: two wrong test expectations (invariant casing keeps `ı`; ordinal order), group-commit roll-back
expectation, four resources with literal braces that broke the format-items and pseudo-localization tests, a Turkish glossary term.

### Real-app walkthrough (Debug x64, isolated `ARCHIVEX_DATA_DIR` under `%TEMP%\ArchiveX.Tests\Phase20Walk`, synthetic files, UI Automation patterns only)
Seeded by `ArchiveX.CrashHelper renameop … walk`: a bulk rename of three files **killed for real** at its prepared step, plus a
RAW + JPEG pair, a sidecar, another JPEG and a PDF. `scripts/walk/Invoke-PowerToolsWalk.ps1`, 22/22 checks PASS:
1. Power tools off: no Undo button on Operations, no rename buttons in All Files; the interrupted rename offered **Resume**, which
   completed it (`Kapadokya 01–03.jpg` on disk, old names gone).
2. Settings → Power tools was off by default; switched on; `settings.json` records it.
3. Two JPEGs selected → *Rename the selected files…* → template `Gezi {n:3}`: example "DSC_0042.jpg → Gezi 001.jpg"; `Gezi {nope}`
   refused with "Unknown token…"; *Preview*: "2 related file(s)… get the same new name", "can be undone on the Operations page";
   *Rename 4 file(s)* → `Gezi 001.NEF`, `Gezi 001.jpg`, `Gezi 001.xmp`, `Gezi 002.jpg` on disk.
4. Operations → *Undo…* → preview → *Undo for 4 file(s)* → original names back (incl. lower-case `dsc_0042.xmp`); *Redo…* on the undo →
   renamed again; history shows *Undone*, *Redone*, *Can be undone while the files stay unchanged*; app closed normally (exit 0).
5. Restart in Turkish: İşlemler page with "4 dosya için Yeniden adlandırma", "Geri alındı", "Yinelendi", "Ctrl+Z seçili işlemi geri
   alır…", buttons "İşlemi geri al…", "İşlemi yinele…" (the undo state texts were then changed to "İşlem geri alındı" / "İşlem
   yinelendi" to keep them apart from roll back; that wording was verified by resource tests, not in the app).
6. Data check after closing: `integrity_check` ok, `foreign_key_check` 0, FTS integrity ok, 8 items, 8 referenced locations all
   available, 0 unindexed, 4 operations finished, 15 rows succeeded, 4 file-operation jobs completed, 0 staging files.
7. Axe.Windows scan of all 19 pages with power tools on (English): **0 errors**.
Not done in the real app: copy/cross-volume preview with the acknowledgement check box (covered by view-model tests; needs the
system folder picker), keyboard-only operation with real key presses (Shift+F2, Ctrl+Z/Y; covered by view-model tests only), Narrator,
high contrast and 200 % scaling of the new dialog. The walk folder stays under the test root.

### Performance (PERFORMANCE §25)
Bulk rename of 10,000 files with 100 collisions (`ARCHIVEX_STRESS=1`, Debug, two runs): planning 1.02 s / 1.05 s, execution 9.18 s /
8.97 s; preview equal to result row by row. Library, search and dashboard paths unchanged (Phase 8 benchmarks not re-run).

### Release pipeline
`scripts\release\Build-ArchiveXRelease.ps1` at `a6346ce`: exit 0 — clean Release build with warnings as errors (0 warnings), full suite
2,293 total / 0 failed / 2,244 passed / 49 skipped, unsigned MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix` built and verified (unpacks,
manifest, capabilities within policy, 456 files, no forbidden content), SHA-256 checksums, release manifest and notes verified.
Two Turkish strings changed while that run was building, so the pipeline was run again on the final commit `f9b5e1e`:
- Run 2 at `f9b5e1e`: **failed** at the test step — 2,293 total, 1 failed: `Sync.FileTransferTests.An_interrupted_transfer_resumes_…`
  threw `SocketException` WSAENOBUFS ("no buffer space / queue full") inside `TcpListener.Start` → `Bind` of its loopback test relay
  (`LanTestKit.cs:159`), i.e. Windows refused a socket bind, before any assertion. Phase 20 touches no sync or socket code. Afterwards
  the machine had 356 TCP connections (97 TIME_WAIT, default 16,384-port dynamic range): no exhaustion left. The class alone in
  Release passed 5/5. Assessed as transient socket-resource pressure under full-suite parallel load — the same Phase 16 LAN suite that
  Phase 19 recorded as load-sensitive; not fixed in Phase 20 (no threshold or retry added).
- Run 3 at `f9b5e1e` (one rerun after that analysis): **exit 0** — Release build 0 warnings, 2,293 total / 0 failed / 2,244 passed /
  49 skipped, unsigned MSIX verified (456 files, no forbidden content), SHA-256 `ca424239…73c6d`, manifest and notes verified.
  Artifacts in `artifacts\0.1.0-preview-phase20-f9b5e1e` (git-ignored, not committed, not installed, not signed).

### Known limitations (Phase 20) and carried forward
- Scope not implemented: customizable workspaces, cross-collection operations, multi-step workflows, copy/move presets in dialogs.
- Undo does not cover copies, Recycle Bin clean-ups or cross-volume moves; an operation is undone once (redo is a new undo); renames
  of one group commit (≤ 64) roll back together after a crash.
- Related files are renamed together only when catalogued; uncatalogued sidecars keep their names.
- Collision checks assume NTFS case-insensitive names (conservative on case-sensitive folders).
- PDF test-host workaround (ADR-149) and the serial large-PDF timing test (ADR-150) unchanged; no new timing threshold.
- Carried forward unchanged: Phase 15 removable-device checks; Phase 16 two-PC LAN test and the load-sensitive LAN timeout test;
  Phase 17 installed-MSIX plugin host and publisher provenance; Phase 18 200 % display scaling and some English internal error texts;
  Phase 19 manual cross-volume move with removable storage; package version bump before distribution (schema now 13).
- Check #2 handoff: `docs/audits/CHECK_2_HANDOFF.md`.

### Commits (branch `phase-20-power-tools`)
- `cf89615` rename engine and undo/redo on the Phase 19 planner and journal (schema 13)
- `e04fe7a` validated workflow presets with import/export
- `cdfff8a` power-tools UI behind an off-by-default switch
- `480709e` real Process.Kill tests for bulk rename and its undo
- `a6346ce` real-app walkthrough script and walk seed; ADR-151 … ADR-154
- `6b34fbc` Turkish undo states distinguishable from roll back
- `f9b5e1e` documentation (this record, MILESTONES, FILE_OPERATIONS §16–§19, cross-cutting docs, README, Check #2 handoff)
- this commit: release-pipeline record

### Push and integration
- Before integrating: working tree clean; `git fetch` showed `origin/main` still at `e783460` (an ancestor of the branch); the only
  commit after the pipeline-validated `f9b5e1e` was documentation (`40deaba`); the local release pipeline run 3 at `f9b5e1e` passed.
- Pushed `phase-20-power-tools` (new remote branch); `main` fast-forwarded `e783460..40deaba` and pushed (no force, no merge commit,
  8 commits). This record is one more documentation commit, fast-forwarded the same way.
- Remote CI: none ran and none was started. `build.yml` runs only on pull requests (not for docs-only changes) and on demand
  (ADR-142); branch protection is not available on this private-repository plan (API 403), so no rule requires a pull request. The
  local release pipeline is the gate for this integration.
- Phase 20 stays partially complete: customizable workspaces and cross-collection operations, the unverified real-app interactions
  listed above, and the load-sensitive Phase 16 LAN test remain open.
- Nothing installed, signed or published; no GitHub release.

## 2026-11-28 — Milestone: V1 UI Redesign — implemented and verified locally (fast-forwarded into `main`, local release pipeline passed)

Owner decision (2026-11-28): a standalone milestone after Phase 20 and before Check #2, so that Check #2 audits the interface that ships
in V1; not Phase 21 (local AI). Refinement of the Phase 11/18 interface, not a reset. Design record:
`docs/superpowers/specs/2026-11-28-v1-ui-redesign-design.md`; decision: ADR-155; rationale per change: `docs/UI_UX.md` §2a;
before/after: `docs/images/v1-ui-redesign-before-after.png`.

### Implemented
- **Design system.** `Styles/Tokens.xaml` (accent ramp moved here unchanged, 4 px spacing scale, page padding 32,20,32,32, radii 4/8,
  icon sizes, motion 83/167 ms, the shell's content-layer brushes with a high-contrast dictionary) and `Styles/Components.xaml` (all
  shared styles; existing keys `CardStyle`, `CardLabelStyle`, `SectionHeaderStyle`, `MutedBodyStyle` keep their names). New:
  `PageTitleStyle` (24 px, heading level 1), `PanelTitleStyle`, `ColumnHeaderStyle`, `StatValueStyle`, `SidePanelStyle`, divider styles,
  `MetaGlyphStyle`, empty-state styles, toolbar icon button/toggle. `Theme.xaml` keeps converters and syntax brushes.
- **Shell.** Smaller app mark; navigation, separators and sidebar width unchanged.
- **Library.** Removed 36 px of blank space above the list (grid `RowSpacing` over usually empty rows); rows 56 → 44 px; column
  header in semibold caption over a hairline, aligned with the names; kind/storage glyphs in secondary colour; details pane as a side
  panel; toolbar icon buttons 36 × 32. Result at 1440 × 900: 14 rows visible instead of 10.
- **Dashboard.** Four statistic cards → one overview strip; "Application data" in a collapsed Expander.
- **All pages.** Page titles and section headers through the shared styles (Narrator headings everywhere); one empty-state style;
  informative glyphs secondary instead of accent (Collections, Duplicates, Sources, Background Tasks, preview overlay).
- No view model, command, shortcut, confirmation, text or behaviour change. One resource key renamed (`Dashboard_EnvHeader.Text` →
  `Dashboard_EnvExpander.Header`, en-US and tr-TR, same values).

### Tried and rejected
- Sidebar section headers ("Library", "Organize", "Maintenance"): WinUI's header has a fixed 40 px height and is hidden from UI
  Automation; three headers pushed the last three destinations below the fold at 900 px. Reverted to separators.
- A `x:Double` token for grid column widths: `ColumnDefinition.Width` cannot take it (XamlParseException when the Library opened, found
  in the real-app run). Column widths stay literal.

### Verification
- `dotnet test --solution ArchiveX.sln` → **2301 total, 2252 passed, 0 failed, 49 skipped** (skips are the opt-in benchmarks and stress
  runs). Two static tests that read `Styles/Theme.xaml` (implicit ItemsControl style, teal accent in the tile colours) now read the
  dictionary that holds the value; what they check is unchanged.
- Real app, Debug x64, isolated synthetic library below `%TEMP%\ArchiveX.Tests\V1Design` (CrashHelper `seed-walk` over
  `scripts/new-preview-samples.ps1` output plus 191 generated files; 209 items in the catalog): every one of the 19 destinations opened by UI Automation and
  captured before and after, in dark and light theme, at 860 × 760 (compact sidebar, Library details hidden) and in grid view.
- Axe.Windows scan of all 19 pages (`scripts/accessibility/Invoke-ArchiveXAccessibilityScan.ps1`, English, dark): **0 errors**.
- Local release pipeline (`scripts/release/Build-ArchiveXRelease.ps1 -Force`, at `8f2745c`): **passed** in 172 s: tests 2301 total / 0 failed (Release), MSIX built with `-warnaserror` (456 files), package and artifact verification passed; unsigned `ArchiveX_0.1.0.0_x64_unsigned.msix` SHA-256 `3a625cf77ae3247d0dc2b0ab391817c07236d3ebfad68c59d47c87f670ed1fa3` in the git-ignored `artifacts/0.1.0-preview` (replaces the Phase 20 build output there).
- Not verified: Narrator speech, keyboard-only walk with real key presses, high contrast and 200 % text size of the redesigned pages
  (they need Windows settings changed on the development PC); recorded for Check #2 (`docs/ACCESSIBILITY.md` §12, Check #2 handoff §6).
  Turkish UI not screenshotted (the strings are unchanged apart from the renamed key).

### Commits (branch `v1-ui-redesign`)
- `8f2745c` design-system layer and refined shell, Library and Dashboard (with design record, ADR-155, UI_UX, ACCESSIBILITY, MILESTONES)
- `bd222ee` release-pipeline result, Check #2 handoff update, this record
- this commit: integration record

### Push and integration
- Before integrating: working tree clean; branch = `8f2745c` + `bd222ee` on top of `a10e51e`; `bd222ee` changes documentation only
  (`docs/PROGRESS.md`, `docs/audits/CHECK_2_HANDOFF.md`); the release manifest of the passing local pipeline run records commit
  `8f2745c`; `git fetch` showed `origin/main` still at `a10e51e` (an ancestor of the branch).
- Pushed `v1-ui-redesign` (new remote branch); `main` fast-forwarded `a10e51e..bd222ee` and pushed (no force, no merge commit, no pull
  request). After the push `main`, `origin/main` and `origin/v1-ui-redesign` were all `bd222ee`. This record is one more documentation
  commit, fast-forwarded the same way.
- Remote CI: none ran and none was started (`build.yml` runs only on pull requests and on demand, ADR-142). The local release pipeline
  is the gate for this integration.
- **Open for Check #2** (not closed by this milestone): Narrator speech, keyboard-only walkthrough with real key presses, high
  contrast, 200 % text size of the redesigned pages; visual verification of the Turkish UI (no tr-TR screenshots were taken; longer
  Turkish labels in the overview strip, column header and toolbar are the places to look).

Nothing installed, signed or published; no GitHub release.

## 2026-11-28 — Check #2 remediation — implemented, locally verified, awaiting independent re-audit (branch `check-2-remediation`, not pushed)

Answer to the independent audit `docs/audits/CHECK_2_FABLE_5_2.md` (decision **NO-GO**, unchanged). Ledger:
`docs/audits/CHECK_2_REMEDIATION.md`; decisions ADR-156 … ADR-159. Branch from `main` = `origin/main` = `d0f9c50`. Nothing was pushed,
merged, installed, signed or published; no CI run was started.

### Implemented (21 of 37 findings fixed in code; 16 open, none High)
- High: CHECK2-032 (roll-back never deletes a copy whose original is gone, unreachable or changed), CHECK2-001 (ArchiveX Trash page,
  restore, re-adding a removed folder brings its items back), CHECK2-002 (exporter type allow-list enforced in the service, MotW),
  CHECK2-003 (self-contained MSIX; package check fails without the runtime).
- Medium: 004, 005, 006, 008, 009, 010, 011, 013, 014, 016, 017, 033, 037. Low: 021, 022, 023, 027.
- Open with reasons in the ledger: 007 (needs an export ledger, ADR-159 proposed), 012, 015, 018 (owner decision), 019, 020, 024,
  025 (hardware / system settings), 026, 028, 029, 030, 031, 034, 035, 036.

### Verification
- `dotnet test --solution ArchiveX.sln` → **2392 total, 2343 passed, 0 failed, 49 skipped** (baseline 2301; +91 tests).
- Local release pipeline: **passed** at `2e0f857` (184 s): clean Release build with `-warnaserror`; tests total=2392, failed=0, succeeded=2343, skipped=49; unsigned MSIX `ArchiveX_0.1.0.0_x64_unsigned.msix`, 101,324,435 bytes, 643 files, package verification passed (incl. the new runtime check), SHA-256 `bac3fbba751e33c4d5069151c3bf7af2a56074a0e639e71d5fa1a0726e9e3f2e`. Not installed, not signed. An earlier run at `023a694` failed two tests (persisted-enum pin, two orphaned x:Uid) that the targeted runs had not covered; fixed in `e1f3327`.
- Real-app walk `scripts/walk/Invoke-Check2RemediationWalk.ps1` (UIA patterns and window captures only, no input): 24 PASS, 2 FAIL
  — both FAILs are focus readings taken while another application was in the foreground (desktop in use); focus after deleting the
  last tag is therefore unverified live. Axe.Windows: 0 errors in 10 scans.
- Regression tests that fail against the original code were confirmed red→green for CHECK2-032, 009, 011.

### Not verified
Clean-VM install/upgrade/uninstall (CHECK2-003 evidence), Narrator speech, high contrast, 200 % text and display scaling, two-PC LAN,
removable media, the real Recycle Bin, installed-MSIX plugin host and worker. Performance benchmarks were not re-run (one extra query
per scan start for CHECK2-004; no change to catalog queries, thumbnails or the scan walk otherwise).

## 2026-11-28 — Check #2 remediation round 2 — all 37 findings addressed, locally verified where possible, awaiting independent re-audit (branch `check-2-remediation`, not pushed)

Second round against `docs/audits/CHECK_2_FABLE_5_2.md` (decision **NO-GO**, unchanged; the report was not edited). Ledger with the
full 37-finding matrix: `docs/audits/CHECK_2_REMEDIATION.md`; decisions ADR-159 (updated: implemented) and ADR-160 (isolated
processes fail closed); hardware/clean-machine plans: `docs/audits/CHECK_2_HANDOFF.md` §10. Nothing was pushed, merged, installed,
signed or published; no CI run was started; no Windows setting was changed.

### Implemented (the 16 findings left open by round 1)
- 007 export ledger (schema 14, additive; a package's base vouches for the local value only if this catalog exported it);
  012/028 decoder worker and plugin host refuse to run without their hardening; 015 Turkish texts for domain messages;
  018 development version 0.2.0-preview (public version = owner's decision); 019 received files attach only to matching content;
  020 storage probed when a file operation is planned; 024 Recycle Bin policy read first, row skipped when Windows would delete;
  025 no file ids on FAT family, copy recognized by verified SHA-256; 026 LAN connection cap, repeated FileDone, outgoing peer,
  4 GiB inbox; 029 release script and pinned workflow; 030 redaction of relative paths and names, probe only with isolated data;
  031 documentation wording; 034 resume/discard of half-created operations; 035 five database start-up safeguards; 036 user's
  stop wins over a failure while stopping.
- Independent review of the round-2 diff: no data-loss path in `src`; four issues found and fixed (release `-Force` order, FAT moves,
  foreign file on FAT without ids, backup reuse by time only).

### Verification
- Full suite in the Release pipeline: **2451 total, 2402 passed, 0 failed, 49 skipped** (Release pipeline at `536dc71`; round-1 end 2392; baseline 2301).
- Local Release pipeline: **passed** at `536dc71` (2451 total, 0 failed; `ArchiveX_0.2.0.0_x64_unsigned.msix`, 101,346,922 bytes, 643 files, SHA-256 `63d382c8…0c4e`; not installed, not signed). The first round-2 run (`d40f063`) failed 6 tests: 4 real omissions of the version bump
  (fixed in `536dc71`) and 2 intermittent under load (decoder crash via WER slower than the deadline; plugin folder briefly in use at
  removal), each passing 3 of 3 alone, recorded in the ledger §6.
- Real-app walk (no input): 24 PASS, 0 FAIL, 2 BLOCKED (desktop in use). Axe.Windows: all 20 pages en and tr, 0 errors.
- LAN suite 3 of 3 runs green (WSAENOBUFS: test-relay contention, harness leak fixed). Benchmarks within noise except export
  (+0.2–0.4 s for the ledger), PERFORMANCE figures in the ledger §6.

### Not verified
Clean-VM install/upgrade/uninstall (003), removable/FAT media (020, 025), Recycle Bin settings (024), installed-MSIX worker and plugin
host (012, 028), two PCs (006/007/008/019/026), Narrator, high contrast, 200 % text and scaling, CI run of the pinned workflow (029).
The import review still shows non-conflicting changes as counts (second half of 007); three of the four 026 items have no automated
test.

## 2026-11-29 — Check #2 remediation round 3 — last engineering items closed; awaiting external verification and independent re-audit (branch `check-2-remediation`, not pushed)

Decision of `docs/audits/CHECK_2_FABLE_5_2.md` (**NO-GO**) unchanged; the report was not edited. Ledger §3 and §6 "Round 3", ADR-161 and
ADR-162. Nothing was pushed, merged, installed, signed or published; no CI run was started; no Windows setting was changed.

- CHECK2-007: field-by-field import review (record, field, value here, value after the import), apply makes only reviewed changes,
  stale reviews refused; schema 15 (additive).
- CHECK2-026: hostile-peer tests for repeated FileDone, revoke during an outgoing transfer and the inbox total.
- Intermittent failures: product root causes fixed (WER hold of a crashed worker; plugin host not waited for; backup fingerprint read
  before a WAL checkpoint); a pairing test race fixed in the test; one LanSecurityTests failure seen once, cause not established.
- Found on the way: migration scripts could skip a failing statement after `ALTER TABLE`; now run statement by statement.
- Verification: full suite 2471 total, 2422 passed, 0 failed, 49 skipped; local Release pipeline passed at `b3c2d4b`
  (`ArchiveX_0.2.0.0_x64_unsigned.msix`, SHA-256 `51f9fab0…a6bb7`); sync benchmarks without regression.
- Not verified: everything in the handoff §10 (clean VM, removable media, Recycle Bin settings, installed MSIX, two PCs, Narrator, high
  contrast, scaling); the new review list in the running app.

## 2026-11-29 — Check #2 remediation round 4 — answer to the final re-audit (branch `check-2-remediation`)

Input: `docs/audits/CHECK_2_FINAL_REAUDIT.md` (**NO-GO**), committed unchanged. Ledger §11; ADR-163 (per-peer sync agreements, complete
review, schema 16, additive).

- High: RA-02 (one rule for every deletion of a copy ArchiveX made: the original must be in place and re-hash to the verified
  SHA-256, otherwise the copy is kept), RA-01 (Restore in Trash brings a removed folder back; Locate folder… re-points it).
- Medium/Low: 007/RA-03, RA-04, RA-05, RA-06/024, RA-07/010, 014, 022, 006, 033.
- Verification: official Release pipeline at `63842fb`: 2,541 tests, 0 failed, 49 skipped; unsigned MSIX `0.2.0.0` built and verified.
  Real app (owner-approved, isolated data): UIA walk 34 PASS / 0 FAIL, Axe.Windows 0 errors on all 20 pages (en, tr), keyboard Tab walk
  24 PASS / 0 FAIL.
- Not verified: Narrator, high contrast, 200 % text and display scaling, the sync review dialog live, everything in handoff §10.

## 2026-11-30 — Check #2 remediation round 5 and targeted verification — **CONDITIONAL GO** (branch `check-2-remediation`)

Input: `docs/audits/CHECK_2_SAFETY_REAUDIT.md` (**NO-GO**, narrower basis), committed unchanged. Ledger §12; ADR-164 (only LAN-received
packages use per-peer agreements; review and Apply read one value).

- Fixed with red→green tests: SR-01 … SR-06, the RA-02 destination residual, RA-03 residuals, RA-04, RA-05, RA-06, 033, 010/RA-07, and
  a job-settle race found by the Release pipeline.
- Verification: official Release pipeline at `5dae395`: 2,628 tests, 0 failed, 49 skipped; unsigned MSIX `0.2.0.0` built and verified.
- Independent targeted verification (`docs/audits/CHECK_2_TARGETED_VERIFICATION.md`, at `60a0ef0`): **CONDITIONAL GO**. SR-01 … SR-06
  reproduced as fixed, RA-02 protections intact, one residual TV-01 (Medium). Conditions for release (§7): TV-01 fixed or metadata-file
  import disabled; the external verifications for every feature that ships enabled; production signing and timestamping, the public
  version decision, the About link.

## 2026-12-01 — Check #2 remediation round 6 — TV-01 fixed; PR #4 opened, CI passed (branch `check-2-remediation`)

Ledger §13; ADR-165 (an id mapping is remembered only from an authenticated package).

- TV-01: a metadata file can no longer plant an item or tag id mapping that a later genuine LAN package follows. The auditor's probe is
  a regression test (red→green); new tag-mapping test (red→green). Commit `0144f25`.
- Verification: full suite (Debug) 2,636 tests, 0 failed, 49 skipped (one unrelated Presentation test failed once in a first run and
  passed alone and in the second run; cause not established). Branch pushed; PR #4 opened; CI run 46682228177 at `0144f25` passed
  (build, test and package x64; artifact verification).
- Not run: the Release pipeline after `0144f25`, a real-app walk, benchmarks. TV-01's fix has not been checked independently.

## 2026-12-14 — Check #2 status recorded in MILESTONES; real USB-unplug test added to the Check #2 list (documentation only)

- MILESTONES Check #2: status `[~]` in progress with the audit record (NO-GO → NO-GO → NO-GO → CONDITIONAL GO), each list item marked
  with its evidence and what is still open; the status paragraph moved out of the roadmap sequence table, where it split the table.
- Added to the Check #2 list at the owner's request: a real USB-unplug test with a removable drive (exFAT and NTFS, synthetic data):
  unplug during a scan, a cross-volume copy and a cross-volume move; nothing marked missing or deleted, nothing lost, SHA-256 of every
  finished file equal to its source.
- No code changed; no test run needed.

## 2026-12-14 — Phase 20 completion: the four open scope items (branch `phase-20-completion`, local only)

Branch `phase-20-completion` from `check-2-remediation` (`cd44f35`, PR #4 head), because the new code builds on the Check #2 fixes.
Not pushed, not merged (owner's instruction). Everything new is shown with power tools on only; with them off the interface is unchanged.

- **Cross-collection operations** (ADR-166, `a925b3b`): Copy items to… / Move items to… on the Collections page change memberships only;
  a move adds before it removes; smart collections can be copied from, never moved from or into; trashed items are not transferred.
  Tests: 9 Application, 6 Presentation.
- **Copy/move presets in the dialogs** (ADR-167, `ee2701f`): the copy and move commands offer the matching presets before the folder
  picker, and a picked folder can be saved as a preset. Tests: 6 Presentation.
- **Multi-step workflows** (ADR-168, `9fc46c2`): `workflow` presets of two to four steps (copy only last), preset file version 2 only
  when a workflow exists; strict reader extended; a step-by-step runner that plans each step after the previous one finished and asks for
  each preview; builder in Settings, run from the library. Tests: 6 Application (format), 6 + 4 Presentation (runner, builder).
- **Customizable workspaces** (ADR-169, `4ee1dd5`): name, start page, hidden pane sections, optional library layout; stored in
  `settings.json` without a schema change and checked when read; Dashboard and Settings never hidden; Settings → Power tools saves,
  switches, deletes and returns to the standard arrangement. Tests: 12 Application, 9 Presentation.
- Cross-collection buttons are now hidden with power tools off (they were visible in `a925b3b`).
- Resources: en-US and tr-TR keys added in pairs (2,424 keys each, same set).

### Verification (Linux, .NET SDK 10.0.116)
- Domain, Application, Infrastructure and Presentation build with 0 warnings (Presentation with `EnableWindowsTargeting`).
- New tests: 58, all pass. Full Application suite: 325 tests, 73 failures, the same 73 as the Linux baseline before this branch (path
  rules and file system behaviour that only hold on Windows). Full Presentation suite: 277 tests, 151 failures, the same 151 as the
  baseline. No new failure.

### Not verified
- The WinUI app (`ArchiveX.App`) cannot be built on Linux: the new XAML, dialogs, Settings section, shell wiring of workspaces and the
  Collections page change are unbuilt. Run `scripts\release\Build-ArchiveXRelease.ps1` and the full Windows suite on this branch.
- Infrastructure, database and resource-parity tests run only on Windows.
- Real-app walk of the four features; Narrator, keyboard-only use, high contrast and 200 % scaling of the new dialogs.

## 2026-12-14 — v1.0 release preparation: LAN transfer hidden (branch `v1-release`, local only)

Branch `v1-release` from `phase-20-completion` (`6938efa`). The owner wants to release v1 tonight; the two-PC LAN test can only be done
on 2026-12-15, so LAN transfer ships hidden (ADR-170).

- `DeviceSyncPage`: the LAN card and the file-transfer card (which needs a paired device) are collapsed; one line says LAN transfer
  comes in a later update (`Sync_LanLater`, en-US and tr-TR). If `LanTransferEnabled` is on from a preview build, opening the page turns
  it off. Re-enable: `DeviceSyncPage.LanInThisRelease = true`.
- MILESTONES: the Check #2 LAN item is marked deferred; DEVICE_SYNC §4 notes v1.0; release-notes draft `docs/release-notes/1.0.0.md`.

### Not verified
- `ArchiveX.App` cannot be built on Linux; the page change is unbuilt. Verify with the Windows release build and a look at Devices & sync
  (LAN card hidden, the line shown, metadata export and import still work).

## 2026-12-14 — CI fix on PR #5: settings equality
CI run 49349021730 failed two `JsonSettingsStoreTests` round trips: `AppSettings` and `WorkspaceDefinition` are records with list
properties, compared by reference, so a file read back never equalled the saved value. Both records now compare their lists by value
(and `SettingsService` no longer treats an unchanged list as a change). New test in `WorkspaceRulesTests`; the two failing tests pass on
Linux; Application and Presentation suites unchanged against the Linux baseline (73 and 151 platform failures).
