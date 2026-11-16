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
