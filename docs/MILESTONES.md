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
- [~] Metadata backup (online backup, never overwrites) — restore UI/flow not implemented (Phase 6)
- [x] Dashboard shows real catalog statistics and database failures
- [ ] Sources CRUD service (schema exists; registration arrives with Phase 3 scanning)

## Phase 3 — Hybrid storage MVP
- [ ] Referenced folder registration + non-destructive scan
- [ ] Library list (virtualized) showing scanned files
- [ ] Managed import: staging, streaming hash, verify, atomic finalize, dedupe
- [ ] Recovery journal + interrupted import recovery
- [ ] Storage kind + availability shown per item
- [ ] Watcher + reconciliation scan; offline drive handling

## Phase 4 — Search and organization
- [ ] FTS5 search (filename, metadata, tags), filters, sorting
- [ ] Collections (nested, cycle prevention), tags with colors, favorites
- [ ] Saved searches / smart collections

## Phase 5 — Preview and media
## Phase 6 — Reliability and diagnostics (job engine, integrity center, activity)
## Phase 7 — Distribution (MSIX)

## MVP acceptance criteria (section 17)
| # | Criterion | Status |
|---|---|---|
| 1 | Launch ArchiveX on Windows | ✅ verified (unpackaged dev build) |
| 2 | Register a folder for referenced indexing | ❌ Phase 3 |
| 3 | See indexed files in the library | ❌ Phase 3 |
| 4 | Import a file into managed storage | ❌ Phase 3 |
| 5 | Verify original file remains intact | ❌ Phase 3 (hasher proven non-modifying) |
| 6 | Distinguish managed and referenced content | ❌ Phase 3 (domain enums exist) |
| 7 | Search by filename and metadata | ❌ Phase 4 |
| 8 | Create a collection | ❌ Phase 4 |
| 9 | Add files to collections without duplication | ❌ Phase 4 |
| 10 | Restart without losing the catalog | ✅ verified by tests (catalog + collections survive restart); not yet reachable from the UI since items cannot be added until Phase 3 |
| 11 | Inspect failures in a diagnostics interface | ❌ Phase 6 (logs exist, folder openable from Settings) |
| 12 | Cancel or recover an interrupted import | ❌ Phase 3 |
