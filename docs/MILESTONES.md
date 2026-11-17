# Milestone Checklist

Legend: `[x]` done and verified · `[~]` partially done · `[ ]` not started.

## Phase 0 — Foundation
- [x] Inspect environment (.NET SDK 10.0.400, no Visual Studio, no Windows SDK install; NuGet build tools used)
- [x] Solution + 7 source projects + 4 test projects, layered references
- [x] Central package management with pinned versions (`Directory.Packages.props`)
- [x] Coding standards: `.editorconfig`, analyzers at `latest-recommended`, warnings as errors (libraries)
- [x] Dependency injection (`AddArchiveX*` extensions, validated graph in tests)
- [x] Logging (Serilog file sink, crash handlers, startup failure logging)
- [x] Test infrastructure (xUnit v3/MTP, isolated temp directories, fakes)
- [x] Architecture document, decisions log, progress log, build instructions, dependency list

## Phase 1 — Working desktop shell
- [x] WinUI 3 app builds and launches (unpackaged, self-contained WinAppSDK)
- [x] Navigation with all 11 sections, back navigation, Alt+Left, Ctrl+,
- [x] Light/dark/system theme, persisted, applied live
- [x] Localization infrastructure (en-US, tr-TR) with automated parity tests
- [x] Dashboard shell (honest empty states; no fabricated statistics)
- [x] Settings persisted atomically with backup and corrupt-file quarantine
- [ ] Keyboard focus visuals / full keyboard-only walkthrough verified manually
- [ ] High-contrast theme check
- [ ] Narrow-window layout (dashboard tiles currently fixed 4 columns)

## Phase 2 — Database and library model
- [x] SQLite connection factory (WAL, foreign keys, busy timeout, synchronous=FULL)
- [x] Migration runner + `schema_migrations` (checksums) + pre-migration online backup
- [x] Initial schema (all core tables, STRICT) + FTS5 table
- [x] Domain models: LibraryItem, FileLocation, ManagedBlob, Source, LibraryCollection, Tag
- [x] Catalog services with keyset-paginated queries, search, collections, tags, statistics
- [x] Database integrity check (`integrity_check`, `foreign_key_check`, FTS integrity, unindexed items)
- [x] Metadata backup (online backup, never overwrites) — verified backups and staged restore delivered in Phase 6
- [x] Dashboard shows real catalog statistics and database failures
- [x] Sources service (delivered in Phase 3)

## Phase 3 — Hybrid storage MVP
- [x] Referenced folder registration (overlap and self-indexing protection) + non-destructive scan
- [x] Reconciliation: changed, missing, moved/renamed (unambiguous), inaccessible, offline/missing root
- [x] Library list (virtualized, keyset pages on demand) showing scanned and imported files
- [x] Managed import: staging, streaming hash, independent verification, atomic finalize, dedupe, read-only blobs
- [x] Corrupt existing blob quarantined, never overwritten
- [x] Recovery journal + startup recovery of interrupted imports (staging cleanup, verified blobs reused)
- [x] Storage kind, availability and every physical location shown per item; "copy into vault" for referenced items
- [x] Vault location setting (changeable only while empty)
- [x] Dashboard: recent imports, indexed sources, recovery notice
- [ ] FileSystemWatcher as a change hint (scans are triggered manually / on registration for now)
- [~] Scans run as durable, bounded, cancellable background jobs (Phase 6); a scan itself is still single-threaded and is not pausable (cancel only)
- [~] Hashing of referenced files on request (Phase 6 duplicate analysis); file-ID based rename detection still not done (`file_id` column reserved)
- [ ] Unregistering a source that still has catalogued items (currently refused)

## Phase 4 — Search and organization
- [x] Search (FTS5 + name substring; name, extension, path, description, tags, collections), filters (type, size, date added, referenced folder, storage, tag, collection incl. subcollections, favorites), sorting incl. relevance, keyset paging
- [x] Collections (nested, cycle prevention, move, delete), tags with colors, favorites — services and UI (Collections and Tags pages, Favorites section, details pane, bulk actions on multi-selection)
- [x] Saved searches = smart collections (stored filter, relative dates stay relative, schema-enforced: no manual members)
- [x] Recent Files section (library sorted by date added)
- [x] Duplicates section (delivered in Phase 6, ADR-049)
- [ ] Drag and drop of files onto collections; editing item name/description in the UI

## Phase 5 — Preview and media
- [x] Preview engine: ports, content-based type detection, provider selection, source resolution (managed first, live checks, links refused, cloud placeholders never read implicitly)
- [x] Thumbnails: lazy, disk cache (self-validating, atomic, LRU, configurable size, clear), dedupe, bounded workers, cancellation of off-screen rows, negative entries, cached-but-unverified state
- [x] Image preview: downsampled decode, EXIF orientation, fit / 100 % / zoom / pan, previous/next, animated GIF, facts
- [x] PDF preview: pages, page box, zoom (re-rendered), password prompt, protected/corrupt states, no active content
- [x] Text/code preview: encodings (BOM, UTF-16 sniffing, UTF-8, explicit fallback), chunked loading with a memory cap, long-line splitting, coloring, find, word wrap
- [x] Audio/video: facts via Media Foundation (vault blobs too) + shell tags/poster (referenced), explicit playback
- [x] Unsupported/corrupt/offline/missing/permission/online-only fallbacks with explanations; "open with" (read-only copy for vault items; programs never run)
- [x] Details pane: thumbnail, format, dates, SHA-256, recorded vs. current facts, capability
- [x] Settings: cache size and clear; en-US and tr-TR strings
- [x] Tests (152 new) and real-app verification (isolated data dir, synthetic files, screenshots)
- [ ] Decoder isolation in a separate restricted process (ADR-037)
- [ ] Video frames / cover art for vault items (shell needs a real file name)
- [ ] Full-text extraction into `content.text` (job engine exists since Phase 6; no extractor yet)
- [ ] Password-protected PDF thumbnails (by design: never bypassed)
## Phase 6 — Reliability and diagnostics (job engine, integrity center, activity)
- [x] Persistent job engine: SQLite state, conditional transitions, dedup (partial unique index), checkpoints, bounded Disk/CPU slots, lock keys, priorities with maintenance yield
- [x] Pause/resume (checkpoint-based), cancel (races resolve to one final state), retry with exponential backoff and bounded attempts, structured `JobErrors`
- [x] Startup reconciliation (crash → Interrupted), graceful shutdown (→ Interrupted, resumed), automatic vs. user-decided resume per kind
- [x] Job kinds: folder scan, import batch (idempotent resume via journal link), blob verification, database check, duplicate analysis, search index rebuild, cache maintenance; maintenance planner
- [x] Integrity Center with real persisted results (not checked / healthy / warning / error / unknown), recommendations, blob problems
- [x] Managed blob verification (path, presence, size, streamed SHA-256; missing vs. inaccessible vs. corrupted; offline vault = unknown; unregistered files reported)
- [x] Database checks (quick/full, FK, migration checksums, version), verified backups, staged reversible restore
- [x] Duplicate detection (size filter → SHA-256; managed blob counted once; stale hashes ignored; non-destructive actions)
- [x] Activity history (category/result/job, localized, keyset paging, filters)
- [x] Recovery page (interrupted/failed tasks, re-import, abandoned temporary data with confirmed cleanup, backups/restore)
- [x] Diagnostics page (facts, redacted export, summary, log folder, clear cache, database check)
- [x] Library import and folder scans run through the job engine (keep running when the page is left)
- [x] Tests: 108 new (546 total), incl. failure injection; measurements at 100k and 1M items
- [x] Real-app verification (isolated data dir, synthetic files, UI Automation, forced kill, restore, en/tr, dark/light)
- [ ] Background hashing setting for referenced files (only user-initiated analysis hashes)
- [ ] Text/metadata extraction jobs (no extractor yet); thumbnail pre-generation (kept on demand by design, ADR-053)
- [ ] Decoder isolation process (ADR-037, unchanged)
- [ ] Restore of individual vault files (only the database can be restored; blobs must come from the user's own backup)

## Phase 7 — Distribution (MSIX)
- [x] Release architecture: source / build output / artifacts / installed program / package state / user data separated (ARCHITECTURE §12)
- [x] MSIX packaging (single-project, opt-in, self-contained, x64, Windows 10 2004+), Start menu tile, provisional icons and splash
- [x] User data outside the package (write virtualization disabled) — verified by real install, upgrade, uninstall and reinstall
- [x] Central version policy (0.1.0-preview → package 0.1.0.0), `AppVersion`, consistency tests, release notes
- [x] Data compatibility record + downgrade policy (newer schema/format refused untouched; compatible downgrade allowed)
- [x] Release scripts: build, test, package, verify, sign, checksums, release manifest, artifact verification (nonzero exit on failure)
- [x] Development signing (non-exportable self-signed certificate; trust is a manual admin step); no secrets in the repository
- [x] GitHub Actions workflow (read-only token, Windows runner, unsigned package, artifact upload + re-verification); **not pushed**
- [x] About section (version, build, runtime, package identity, schema, data history, updates "not checked", licenses), en/tr
- [x] Installation verification on the development machine (12 functional checks), upgrade 0.0.9 → 0.1.0 with synthetic data, package downgrade refusal, uninstall retention, reinstall
- [ ] Clean-VM installation test (no VM/Sandbox available) and Windows 10 test
- [ ] Launch from the Start menu tile itself (not exercised: it would use the real `%LOCALAPPDATA%\ArchiveX`)
- [ ] Production signing certificate, timestamping, protected CI signing; pinning Actions to commit SHAs
- [ ] Update channel (App Installer / Store / winget) — intentionally absent (ADR-059)
- [ ] Final artwork (current icons are provisional)
- [ ] Arm64 package

## Phase 8 — Performance and scalability
- [x] Reproducible opt-in benchmarks (10k/100k/500k/1M synthetic records; real generated files; thumbnail cache) with
      correctness checks, query-plan report, script and docs/PERFORMANCE.md (ADR-061)
- [x] Baseline measured on Phase 7 code before optimizing; before/after for every change
- [x] SQLite: quadratic folder filter fixed; search driven from matches; membership-driven counts; presence index
      (migration 0005, ADR-064); dashboard and tag/collection counts from covering indexes; explicit query shapes (ADR-062)
- [x] Query cancellation interrupts SQLite; prepared statements reused within writes (ADR-065)
- [x] Scan pipeline: walking overlaps batch commits (one in flight), cheaper new-item writes, first-scan lookup skipped (ADR-066)
- [x] Library list: first page before the count, obsolete queries cancelled, selection kept, loading indicator
- [x] Thumbnail cache: reads never wait for the usage index; index built from the directory listing
- [x] Equivalence tests for every rewritten statement and for the new-item path (run on every build)
- [x] Opt-in stress tests: repeated initialization, high-volume updates with concurrent searches, random scan cancellation,
      scan memory bound (100k/500k/1M)
- [~] Search is still linear in catalog size (name substring scan); trigram pre-filter deferred (ADR-063)
- [~] The count for a referenced folder holding most of the catalog takes ≈0.9 s at 1M (non-blocking, cancellable)
- [ ] HDD / network share / cold-cache measurements; automated UI frame-time measurements
- [ ] Version bump for the schema-5 release (0.1.0-preview cannot open a library opened by this build, by ADR-056)

## MVP acceptance criteria (section 17)
| # | Criterion | Status |
|---|---|---|
| 1 | Launch ArchiveX on Windows | ✅ verified (unpackaged dev build) |
| 2 | Register a folder for referenced indexing | ✅ tests + verified in the app (isolated folder) |
| 3 | See indexed files in the library | ✅ tests + verified in the app |
| 4 | Import a file into managed storage | ✅ tests + verified in the app (file picker and "copy into vault") |
| 5 | Verify original file remains intact | ✅ tests compare hash/size/timestamps before and after; app run confirmed the same |
| 6 | Distinguish managed and referenced content | ✅ list, filter and details pane |
| 7 | Search by filename and metadata | ✅ tests + verified in the app (isolated data dir) |
| 8 | Create a collection | ✅ tests + verified in the app (manual, nested, smart) |
| 9 | Add files to collections without duplication | ✅ tests (one item, one location, idempotent add) + verified in the app (sample files unchanged) |
| 10 | Restart without losing the catalog | ✅ verified by tests (catalog + collections survive restart) |
| 11 | Inspect failures in a diagnostics interface | ✅ Background Tasks (error history), Integrity Center, Recovery, Activity and Diagnostics pages; verified in the app |
| 12 | Cancel or recover an interrupted import | ✅ implemented and tested; Phase 6: pause → cancel → retry of an import and a forced kill during verification were exercised in the running app |
