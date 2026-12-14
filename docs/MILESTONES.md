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
- [x] Scans run as durable, bounded, cancellable background jobs (Phase 6); pausable and resumable from a checkpoint since Phase 15 (ADR-110)
- [x] Hashing of referenced files on request (Phase 6 duplicate analysis); file-ID based rename detection on local NTFS since Phase 15 (ADR-110)
- [x] Unregistering a source that still has catalogued items — Phase 15: explicit removal, items to Trash, files untouched (ADR-111)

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
- [x] Decoder isolation in a separate restricted process (ADR-037) — Phase 13.1 (ADR-099…103)
- [x] Video frames / cover art for vault items — covers Phase 13 (ADR-098), video poster frames Phase 13.2 (ADR-104)
- [x] Full-text extraction into `content.text` — done in Phase 12 for plain-text formats, opt-in (ADR-088); PDF/Office text not supported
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
- [x] Decoder isolation process (ADR-037) — Phase 13.1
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
- [~] HDD / network share / cold-cache measurements (Phase 15: loopback-share and warm-cache numbers in PERFORMANCE §19; no HDD and no cache purge on the test machine); automated UI frame-time measurements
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

---

## Roadmap — Phases 9–20, Check #2 and Phase 21 (planned, not started)

Added 2026-11-17. Everything below is a plan: no item is started or done, and nothing here changes the Phase 0–8 record
above. The same legend applies. A phase is complete only when its acceptance criteria and the definition of done are met
and recorded in `docs/PROGRESS.md`.

### Sequence
| Step | Kind | Starts after |
|---|---|---|
| Phase 9 — Security and privacy | Development phase | Phase 8 (merged into `main`) |
| Phase 10 — Reliability and recovery 2.0 | Development phase | Phase 9 |
| Independent Fable 5.2 audit | Quality activity — not a phase, not a milestone gate | Phase 10 |
| Phase 11 — UI/UX overhaul | Development phase | Phase 10 |
| Phase 12 — Advanced search and discovery | Development phase | Phase 11 |
| Phase 13 — Media intelligence (non-AI) | Development phase | Phase 12 |
| Phase 14 — Automation engine | Development phase | Phase 13 |
| Phase 15 — Multi-storage support | Development phase | Phase 14 |
| Phase 16 — Device sync and portability | Development phase | Phase 15 |
| Phase 17 — Plugin architecture and SDK | Development phase | Phase 16 |
| Phase 18 — Accessibility and localization | Development phase | Phase 17 |
| Phase 19 — Advanced file operations | Development phase | Phase 18 |
| Phase 20 — Power tools and advanced workflows | Development phase | Phase 19 |
| V1 UI Redesign — refinement of the shipped interface | Milestone — not a numbered phase (added 2026-11-28, ADR-155) | Phase 20 |
| Check #2 — Independent final audit and release readiness | Checkpoint — not a phase | V1 UI Redesign |
| Phase 21 — Local AI intelligence | First AI development phase | Check #2 concluded |

Check #2 status (2026-12-14): in progress, decision **CONDITIONAL GO** (`docs/audits/CHECK_2_TARGETED_VERIFICATION.md`, 2026-11-30). Remediation rounds 1–6 are on branch `check-2-remediation` (PR #4, CI run 46682228177 passed at `0144f25`; ledger `docs/audits/CHECK_2_REMEDIATION.md`). The two-PC LAN test is deferred and LAN transfer is hidden in v1.0 (ADR-170). Open before a go: the other external verifications in the Check #2 list below, production signing and timestamping, the public version decision and the About link. Development version 0.2.0-preview, schema 16.

- Phases 9–20 are feature-development phases, not release checklists. None of them is a release; Phase 20 is **not** the
  stable-launch phase.
- A stable public release depends only on a successful Check #2 (go/no-go), never on a phase number or a date.
- No AI, machine-learning model, model download or inference of any kind is introduced before Phase 21.
- Phases run in the order above. Reordering needs a recorded reason (ADR) and must respect the listed dependencies.

### Universal engineering rules (every phase from Phase 9 on)
- Priority order stays: user data safety > correctness > performance > UI polish > feature breadth (ARCHITECTURE).
- Phase 0–8 behavior is preserved unless an approved change (ADR) explicitly supersedes it. Working functionality is not
  rewritten to match roadmap wording.
- Local-first: no telemetry, no account, no mandatory network. The only planned network uses are the user-started LAN
  transfer (Phase 16) and user-approved model downloads (Phase 21); each needs an ADR and an update of ARCHITECTURE §8.
- Personal files and metadata are protected: referenced files are never modified, moved or deleted without explicit,
  per-operation user authorization; irreversible operations always need confirmation.
- Migrations are additive and follow ADR-056 (a newer schema is refused untouched; downgrades only when compatible). Every
  new migration is tested on libraries created by every earlier schema. A distributed package that changes the schema bumps
  the version (ADR-058) — the schema-5 bump left open by Phase 8 must be done before any package is distributed.
- Destructive tests use synthetic data in isolated temporary directories only; real-app checks use an isolated
  `ARCHIVEX_DATA_DIR`.
- Phases touching catalog queries, scanning or thumbnails re-run the Phase 8 benchmarks (ADR-061); a regression is fixed or
  accepted in an ADR with the numbers.
- New UI strings are added in en-US and tr-TR (parity tests stay green).
- Separate feature branch per phase; no push or merge without explicit approval.
- Never commit secrets, signing certificates, real personal datasets or generated release packages.

### Definition of done (every phase)
- [ ] Clean Release build with `scripts\release\Build-ArchiveXRelease.ps1`: 0 warnings, 0 errors
- [ ] All automated tests pass (new tests listed in `docs/PROGRESS.md`); CI passes after an approved push
- [ ] Real-app verification with an isolated data directory and synthetic data
- [ ] ADRs for new decisions (numbering continues from ADR-067); ARCHITECTURE updated; limitations stated
- [ ] This checklist and `docs/PROGRESS.md` updated with what was and was not verified

### Open items from Phases 0–8 and where they are planned
The checklists above are unchanged; this table only assigns each open item to a future step.

| Open item (origin) | Planned in |
|---|---|
| Keyboard focus visuals, keyboard-only walkthrough (1) | Phase 11 (shortcuts), Phase 18 (full verification) — done (Phase 18) |
| High-contrast check (1) | Phase 18 — done |
| Narrow-window layout (1) | Phase 11 |
| FileSystemWatcher as a change hint (3) | Phase 14 — done (ADR-118) |
| Pausable scans; file-ID based rename detection; unregistering a source with items (3) | Phase 15 — done (ADR-110, ADR-111) |
| Drag and drop onto collections; editing name/description in the UI (4) | Phase 11 |
| Decoder isolation process, ADR-037 (5, 6) | Phase 9 (decision, ADR-073) — implemented in Phase 13.1 (ADR-099…103) |
| Video frames / cover art for vault items (5) | Phase 13 — cover art (ADR-098); video poster frames for vault copies in Phase 13.2 (ADR-104) |
| Full-text extraction into `content.text` (5, 6) | Phase 12 |
| Background hashing setting for referenced files (6) | Phase 19 — done (opt-in switch on the Duplicates page, ADR-148) |
| Restore of individual vault files (6) | Phase 10 |
| Clean-VM and Windows 10 tests, Start-tile launch, production signing, timestamping, Actions pinned to SHAs, final artwork (7) | Check #2 (preparation may start earlier) |
| Update channel (7) | Check #2 decides; ADR-059 stays in force until then |
| Arm64 package (7) | Optional; evaluated in Check #2 |
| Trigram pre-filter, large referenced-folder count (8) | Phase 12 |
| HDD / network share / cold-cache measurements (8) | Phase 15 — loopback share and warm cache measured (PERFORMANCE §19); HDD and cold cache not measurable on the test machine, still open |
| Automated UI frame-time measurements (8) | Phase 11 |
| Schema-5 version bump (8) | Before any package is distributed; verified in Check #2 |
| Password-protected PDF thumbnails (5) | Not planned (by design: never bypassed) |

### Conflicts with earlier documents and how they are resolved
- Phase 8 "Next recommended milestone" (trigram pre-filter, then HDD/cold-cache pass, `docs/PROGRESS.md`) is superseded as
  the next step by Phase 9; both items are kept and moved to Phases 12 and 15. The progress log is not edited.
- Saved searches / smart collections exist since Phase 4, verified backups and staged restore since Phase 6 (ADR-050), and
  duplicate detection since Phase 6 (ADR-049). Phases 10, 12 and 19 extend these; they do not re-implement them.
- ADR-037 named a decoder sandbox as a candidate for Phase 6/7; it was not done. Phase 9 decides, Phase 13 implements if
  accepted.
- ARCHITECTURE §8 states "no network calls". Phases 16 and 21 introduce opt-in, user-started exceptions and must update §8.
- No "Check #1" is recorded in this repository; the name "Check #2" is kept as given and Check #2 does not depend on one.
- README "Current status" still describes Phase 0/1; it is left unchanged here (outside this roadmap update).

---

## Phase 9 — Security and privacy
Status: `[x]` implemented on branch `phase-9-security-privacy` (2026-11-17); pushed and fast-forward merged into `main`
(`099ed2c` → `d5bbdac`); first main CI run 44060224801 failed (decoder timing test), fix `7a36976` passed in CI run 44062171084. Record: `docs/PROGRESS.md`, `docs/SECURITY.md`, `docs/PRIVACY.md`, ADR-067 … ADR-073.

**Objective.** Harden ArchiveX against accidental data exposure, unsafe filesystem operations and malicious or malformed
input, with a documented threat model.

**Scope**
- Threat model and trust boundaries: user files, file metadata, vault, database, settings, logs and diagnostic exports,
  Windows components (codecs, shell), future plugins and network features.
- Filesystem access and path validation; path traversal; junctions, symbolic links and other reparse points.
- Safe handling of malicious or malformed metadata (names, tags, EXIF, text encodings, control and bidi characters).
- Secure managed-vault imports (no escape from vault, staging or cache directories).
- Data access boundaries between modules (which layer may read or write which store).
- Redaction of sensitive data in logs and diagnostics (review of ADR-052 in practice).
- Privacy controls and a transparent data-handling statement.
- Review of local configuration for secrets or credentials.
- Security regression tests.
- Feasibility assessment of optional encryption (assessment only).

**Workstreams**
1. Threat model: assets, attackers (malicious file, hostile folder structure, swapped reparse point; not an administrator
   or same-user malware), boundaries, each mapped to a control or an accepted risk.
2. Filesystem safety: one validation component for canonicalization (`\\?\` and device paths, alternate data streams,
   reserved names, trailing dots/spaces, 8.3 names, long paths), reparse-point policy per operation, and time-of-check /
   time-of-use defences (open by handle, re-check the final path).
3. Untrusted input: length and character bounds on every stored or displayed value; bounded parsing.
4. Privacy and diagnostics: audit of what logs, exports and settings contain; `docs/PRIVACY.md`.
5. Decisions: encryption feasibility ADR (key management, recovery, migration, UX, performance, relation to BitLocker);
   ADR-037 decoder isolation re-decision.

**Depends on.** Phases 3 (scan, import), 5 (preview boundaries, §10.7), 6 (diagnostics, restore), 7 (package, data
locations).

**Non-goals.** Implementing encryption; anti-malware scanning; protection against an administrator or malware running as
the same user; plugin sandboxing (Phase 17); network security (no network features yet).

**Data safety and compatibility.** Stricter validation may refuse inputs accepted before; refusal must never delete catalog
entries — affected items get an explained state. Existing libraries open unchanged; new state only via additive migrations.

**Acceptance criteria**
- [x] `docs/SECURITY.md` threat model covers every trust boundary with a control or an accepted, documented risk (§3, §9)
- [x] Every filesystem entry point (scan, import, copy into vault, open with, restore, cache clear, temporary-data cleanup,
      export) uses the validation component — listed in the threat model (§5) and covered by tests. Scans are read-only:
      the root is validated at registration and links below it are not followed
- [x] Tests prove that traversal sequences, junctions/symlinks pointing outside a root, a reparse point swapped during an
      operation, alternate data streams, device paths and over-long paths cannot write, move or delete anything outside
      ArchiveX-owned directories, and that referenced files keep hash, size and timestamps (`OwnedDirectoryTests`,
      `OwnedFolderSecurityTests`, `PathPolicyTests`, `ReferenceFolderImmutabilityTests`). Links are tested with junctions
      (no privilege needed); the three symbolic-link tests skip without Developer Mode (reason in the skip message)
- [x] A synthetic malformed-metadata corpus causes no crash, no unbounded memory use and no catalog corruption
      (`MalformedCorpusTests`; bounded = managed heap growth < 128 MiB over two passes, integrity_check ok)
- [x] Tests prove logs and redacted diagnostic exports contain no secrets and follow the redaction policy (`LogPrivacyTests`,
      `RedactionTests`, `DiagnosticsPrivacyTests`, `CleanupAndDiagnosticsTests`)
- [x] Encryption feasibility ADR and ADR-037 re-decision accepted (ADR-072, ADR-073)

**Definition of done (Phase 9)**
- [x] Clean Release build with `scripts\release\Build-ArchiveXRelease.ps1`: 0 warnings, 0 errors (see PROGRESS for the run)
- [x] All automated tests pass locally; [ ] CI passes after an approved push (not pushed)
- [x] Real-app verification with an isolated data directory and synthetic data (scope in PROGRESS)
- [x] ADRs for new decisions (ADR-067 … ADR-073); ARCHITECTURE §5.2, §8, §10.7, §11.7 updated; limitations stated
- [x] This checklist and `docs/PROGRESS.md` updated
- Optional deliverable not done: decoder worker-process prototype (ADR-073 plans it for Phase 13)

**Required tests.** Security regression suite on every build (synthetic, temporary directories); tests needing symlink
privileges are marked and their skip reason documented; malformed-input corpus tests; redaction tests.

**Deliverables.** Required: `docs/SECURITY.md`, `docs/PRIVACY.md`, ADRs, security regression suite, ARCHITECTURE §8 and
§10.7 updates. Optional: a decoder worker-process prototype.

---

## Phase 10 — Reliability and recovery 2.0
Status: `[x]` implemented on branch `phase-10-reliability-recovery` (2026-11-17); pushed and fast-forward merged into `main`
(approved); CI passed (run 44076161900). Record: `docs/PROGRESS.md`, `docs/BACKUP_RECOVERY.md`, ARCHITECTURE §11.9, ADR-074 … ADR-080.

**Objective.** Make failures recoverable without compromising archive integrity, and say clearly when something cannot be
recovered.

**Scope**
- Verified database backup and restore (restore drills, not only backup verification).
- Recovery of interrupted imports and background jobs; unexpected process termination.
- Disk-full handling (staging, database/WAL, backups, thumbnail cache).
- Corrupted-database detection; consistent recovery checkpoints; transaction boundaries and rollback.
- Idempotent recovery operations; data-integrity verification.
- Backup retention and restore policies.
- Restore of individual vault blobs from a user-designated backup copy, verified by SHA-256.
- Restore testing with synthetic archives; recovery reporting and user guidance.

**Workstreams**
1. Commit-point inventory: every multi-step write (import, scan batch, restore, job transitions) documented with its
   transaction boundary and recovery action.
2. Fault injection: termination and I/O failure at each commit point; disk-full simulation.
3. Corruption classification: recoverable (restore from verified backup, rebuild indexes/caches) vs. unrecoverable
   (missing or physically damaged data) with distinct states and messages.
4. Backup policy: retention, restore drills on synthetic archives, blob re-linking from a user-provided copy.
5. Recovery report on the Recovery page: what was recovered, what was not, what the user can do.

**Depends on.** Phase 6 (job engine, verified backups, staged restore ADR-050, Recovery page), Phase 3 (recovery journal),
Phase 9 (path validation for restore sources).

**Non-goals.** Recovering physically damaged or unavailable files; cloud backup; file version history; promises of
guaranteed recovery.

**Data safety and compatibility.** Recovery never deletes user data automatically; a corrupted database is never written
to; the last verified backup is never removed by retention. Existing backups stay restorable.

**Acceptance criteria**
- [x] Termination at every inventoried commit point leaves `integrity_check` and `foreign_key_check` clean and the journal
      resolved; running recovery twice gives the same state as once (inventory: ARCHITECTURE §11.9; in-process kills at every
      step, real `Process.Kill` at the main ones — `ProcessKillTests`, `BackupRestoreTests`, `StorageFailureTests`; rows marked
      "analysis" in §11.9 have no kill test)
- [x] Disk-full at each write stage leaves no partial blob, a database that is unchanged or rolled back, and an explained
      message (staging copy, journal start, verified mark, catalog commit with a real `SQLITE_FULL`, backup, blob restore;
      thumbnail-cache writes by analysis only)
- [x] A synthetically corrupted database is detected at startup, left untouched, and a restore from a verified backup is
      offered (`StartupIntegrityTests`; after a clean shutdown hidden page damage is found by the routine check and confirmed at
      the next start — ADR-076)
- [x] Retention never deletes the last verified backup; restore drills on synthetic archives succeed (retention is opt-in and
      confirmed, ADR-078)
- [x] A blob restored from a user copy is accepted only after SHA-256 verification (`BlobRestoreTests`, ADR-079)
- [x] Recovery reports distinguish recoverable from unrecoverable outcomes (start-up report and restore verification on the
      Recovery page; missing vault files vs. folders that are only unreachable)

**Definition of done (Phase 10)**
- [x] Clean Release build with `scripts\release\Build-ArchiveXRelease.ps1`: 0 warnings, 0 errors (see PROGRESS for the run)
- [x] All automated tests pass locally; [x] CI passes after the approved push (run 44076161900, after one fix — PROGRESS)
- [x] Real-app verification with an isolated data directory and synthetic data (scope in PROGRESS)
- [x] ADRs for new decisions (ADR-074 … ADR-080); ARCHITECTURE §4, §9, §11.1, §11.3, §11.8, §11.9, §12.3 updated; limitations
      stated (`docs/BACKUP_RECOVERY.md` §10)
- [x] This checklist and `docs/PROGRESS.md` updated
- Optional deliverable not done: scheduled automatic backups

**Required tests.** Fault-injection suite per commit point; disk-full simulation; corruption detection; idempotency tests;
restore drills; forced-kill checks in the real app (isolated data directory).

**Deliverables.** Required: commit-point inventory in ARCHITECTURE §11, ADRs, recovery and backup policy documentation,
updated Recovery page guidance (en-US/tr-TR). Optional: scheduled automatic backups.

---

## Independent Fable 5.2 audit (planned quality activity, after Phase 10)
Not a phase and not a milestone-completion requirement; it does not replace or renumber any phase.
- Independent code-quality and correctness audit by Fable 5.2 at normal reasoning effort, after Phase 10 is complete.
- Inspects the existing codebase and reports evidence-backed issues only (reproduction, test or code reference).
- Verified problems are fixed on a separate branch with regression tests; no unnecessary architectural rewrites.
- Relevant regression tests and the Release build are run; findings and fixes are recorded in `docs/PROGRESS.md`.
- Push and merge follow the normal approval rule.

**Result (2026-11-17).** Carried out on branch `audit/fable-5.2-post-phase-10`; report and findings register:
`docs/audits/FABLE_5_2_POST_PHASE_10.md` (29 entries: 15 fixed, 8 confirmed and open, 3 unverified, 3 informational). The open
and unverified entries stay in the register until each is fixed, disproved or explicitly accepted; they are not closed by this
checkpoint. The audit's first recommendation is carried into Phase 11 below.

---

## Phase 11 — UI/UX overhaul
Status: `[x]` implemented and verified on branch `phase-11-ui-ux-overhaul` (2026-11-17/18); Explorer → import drag
verified by tests and planner only (real Explorer drag left open). Merged to `main` 2026-11-18; CI run 44181119110 passed. See the criteria below.

**Objective.** Improve everyday usability and navigation while keeping Phase 8 responsiveness at a million records.

**Priority carried in from independent audit #1 — do this first.** The UI layer (`ArchiveX.App`: view models, pages,
`IncrementalCollection`, dialogs) has **no automated tests and no test host**. That is why a Phase 10 change of an exception type
(`DatabaseFullException` became an `IOException`) went unnoticed in ten view-model filters and ended the process on a full drive
(AUD-006), and why the audit's UI fixes (AUD-006…008, 010…013) could only be verified by reading and by build. Phase 11 rewrites
exactly this layer, so the test infrastructure comes before the redesign, not after it:
- A test project that can construct and exercise the view models (move them to a testable assembly, or host them with fakes for
  the dispatcher, localizer and dialogs) and that runs in CI.
- Regression tests for the audit's UI findings before any of that code is reshaped: disk-full and I/O errors surface as a
  message and never escape a handler (AUD-006); "Play" on a vanished file (AUD-007); a second dialog request (AUD-008);
  paging while a page is in flight (AUD-010); overlapping and late preview results (AUD-011); cancel of a scheduled restore that
  did not take effect (AUD-012).
- The open UI-side register entries are inputs to this phase: AUD-011 (rest), AUD-017, AUD-018, AUD-019, AUD-026.

**Scope**
- Consistent WinUI 3 visual language; improved dashboard and navigation.
- Optimized grid and list views; drag and drop (including onto collections); multi-selection.
- Batch actions with confirmation; keyboard shortcuts.
- Loading and progress indicators; clearer error reporting; empty states and onboarding.
- Editing item name and description in the UI; narrow-window layout.
- Preservation of selection, scroll and navigation state.
- UI responsiveness with million-record catalogs, with automated frame-time measurement.

**Workstreams**
1. Visual language and navigation (styles, spacing, dashboard layout, narrow windows).
2. Collection views: virtualized grid view next to the list, shared selection model.
3. Interaction: multi-select, drag and drop, batch actions with confirmation, shortcuts.
4. Feedback: progress, errors, empty states, first-run onboarding.
5. Performance: UI frame-time measurement harness; no catalog I/O on the UI thread.

**Depends on.** Phases 4 and 8 (library views, keyset paging, cancellation), Phase 10 (error and recovery states).

**Non-goals.** A new UI framework or architecture; custom theming engines; full accessibility verification (Phase 18,
but no regressions); power-user workflows (Phase 20).

**Data safety and compatibility.** Batch and drag-and-drop actions use the existing services and confirmation; nothing that
was confirmable becomes silent. Persisted settings and layout preferences migrate without loss.

**Acceptance criteria** (status 2026-11-17, branch `phase-11-ui-ux-overhaul`; details in `docs/PROGRESS.md`)
- [x] View models run under an automated test project in CI, with regression tests for audit findings AUD-006…008 and
      AUD-010…012 (priority carried in from audit #1; done before the views are redesigned) — `ArchiveX.Presentation.Tests`
      (ADR-081); it runs in the release script and therefore in CI, which has not run on this branch yet (not pushed)
- [x] First page, search and dashboard timings at 1M records are not slower than the Phase 8 values in
      `docs/PERFORMANCE.md` (beyond recorded measurement noise) — Phase 11 equals `main` within noise for every catalog
      scenario and the library first page improved (2.5 s → 120 ms); search and statistics are ≈ 2× the Phase 8 record on
      the benchmark host **on `main` and on the Phase 8 code as well**; cause verified as efficiency-core scheduling of the benchmark
      process (P-cores: 450 ms ≈ Phase 8 426 ms; real foreground app 559 ms incl. count) — `docs/PERFORMANCE.md` §14.4
- [x] Frame-time measurements for scrolling list and grid at 1M records recorded in `docs/PERFORMANCE.md` (§14.3)
- [x] No database call on the UI thread (enforced by test or instrumentation) — `UiThreadGuard` + `UiThreadDisciplineTests` (ADR-083)
- [x] Every batch action affecting more than one item shows a confirmation with the item count (ADR-085)
- [x] Selection and navigation state survive refresh, search change and back navigation (ADR-084; view-model tests)
- [x] Every page has an explained empty state and error state (list pages: empty text and next action; status pages: "not
      checked yet" / unavailable states; every page reports errors in an InfoBar)
- [x] Drag and drop including onto collections (milestone scope): onto collections verified in the real app; File Explorer → import
      verified by tests and planner, the real Explorer drag only up to the confirmation (see `docs/UI_UX.md` §9). (Real-app checks at 1M covered en-US/tr-TR and light/dark
      rendering, browsing and frame times; the full task walkthrough ran on a small sample library.)

**Required tests.** ViewModel tests for selection, batch actions and state preservation; frame-time harness; real-app
walkthrough at 1M synthetic records (en-US/tr-TR, light/dark).

**Deliverables.** Required: updated ARCHITECTURE §7, shortcut list, ADRs, performance numbers. Optional: customizable
dashboard tiles.

---

## Phase 12 — Advanced search and discovery
Status: `[x]` implemented and verified on branch `phase-12-advanced-search-discovery` (2026-11-18). Merged to `main` 2026-11-18
(fast-forward, approved); CI run 44252820468 passed.
Details: `docs/SEARCH_DISCOVERY.md`, ADR-086…090, `docs/PERFORMANCE.md` §15, `docs/PROGRESS.md`. Not done: new sort orders
(name / date added / size / relevance are unchanged), PDF and Office text, a visual condition builder, search history (optional).

**Objective.** Make complex discovery faster and more expressive without losing Phase 8 performance.

**Scope**
- Saved searches and smart collections extended (Phase 4 delivered the basics).
- Compound filters (AND / OR / NOT, grouping); advanced sorting; improved metadata search.
- Safe, bounded content search for supported document types (text extraction into `content.text`).
- Trigram or equivalent substring pre-filter, only where benchmarks justify it (ADR-063 follow-up).
- Faster counts for large referenced folders.
- Similar-file discovery by name, type, size and dates (media similarity is Phase 13).
- Search result explanations ("matched in name / tag / content").
- Efficient pagination; cancellation and query limits.

**Workstreams**
1. Query model: compound filter representation, versioned storage for saved searches.
2. Index: trigram pre-filter evaluation with index size, write cost, upgrade backfill time (as a job with progress).
3. Content extraction: bounded job (size, time, memory), supported types listed, online-only placeholders never read.
4. Discovery: similarity, explanations.
5. Limits: result caps, timeouts, cancellation end to end.

**Depends on.** Phases 4 and 8 (search, ADR-062/063), Phase 6 (job engine for extraction and backfill), Phase 9 (bounded
untrusted input), Phase 11 (UI for filters).

**Non-goals.** Semantic or vector search, natural-language queries (Phase 21 or later); OCR; remote search.

**Data safety and compatibility.** Saved searches from Phase 4 load unchanged (stored-filter migration tested). Extraction
only reads files and writes the catalog. A new index is additive and rebuildable.

**Acceptance criteria**
- [x] Phase 8 benchmarks show no unaccepted regression — 1M suite on this branch equals the Phase 8 record within noise; folder count 862 → 95 ms; the open+initialize row reflects the Phase 10 deep start-up check of the benchmark harness, not Phase 12 (PERFORMANCE §15.5)
- [x] If a trigram index is adopted: an ADR records index size, write cost and backfill time at 1M, and substring search
      meets the target set in that ADR; otherwise the rejection is recorded with numbers — ADR-087: +118 MiB, ≈ 9 µs per item, 22 s / 5.2 s backfill; target ≤ 50 ms met
- [x] Compound-filter results equal a reference evaluation in equivalence tests — `CompoundSearchTests` (300 random expressions, both name-search paths)
- [x] Every Phase 4 saved search returns the same results after upgrade — `Schema6MigrationTests`, `SavedSearchTests` (version 1 filters load unchanged)
- [x] Content extraction respects its limits, is cancellable and resumable, never opens online-only placeholders, and a
      failed extraction never fails search — `ContentIndexTests` (ADR-088)
- [x] Every query can be cancelled; result limits are enforced — SQLite interrupt (tests, 1M benchmark: 31 ms); page size, expression and similarity limits

**Required tests.** Equivalence tests for new query shapes; saved-search migration tests; extraction limit and failure
tests; benchmarks at 100k/1M.

**Deliverables.** Required: ADRs (query model, index decision, extraction), `docs/PERFORMANCE.md` update, ARCHITECTURE
search section. Optional: search history.

---

## Phase 13 — Media intelligence (non-AI)
Status: `[x]` done. Implemented on branch `phase-13-media-intelligence` (2026-11-18); decoder isolation in **Phase 13.1**
(`phase-13-1-decoder-isolation`, 2026-11-19, ADR-099…103, `docs/MEDIA_WORKER.md`, PERFORMANCE §17) — both merged to `main` on
2026-11-19. **Phase 13.2** (`phase-13-2-media-completion`, 2026-11-20, ADR-104…106, PERFORMANCE §18): video poster frames for every
copy (vault included), duration/size badges on list and grid rows, Matroska/WebM and ASF tags, EXIF/XMP inside HEIF/AVIF.
Details: `docs/MEDIA_INTELLIGENCE.md`, ADR-091…098, `docs/PERFORMANCE.md` §16, `docs/PROGRESS.md`. Not done: map display
(optional deliverable, not built); compressed PNG XMP and XMP sidecar files are not read.

**Objective.** Understand media better with deterministic local processing only. **This phase is explicitly non-AI.**

**Scope**
- Extended image metadata (EXIF, XMP, IPTC); video and audio technical metadata.
- Media grouping (for example bursts and date-based groups).
- Visual similarity with conventional algorithms (perceptual hashes, Hamming distance).
- Enhanced previews, including video frames and cover art for vault items.
- Corrupt and unsupported media detection; metadata-extraction failure handling.
- Cache and resource limits; performance with large media libraries.
- Decoder isolation, if accepted by the Phase 9 decision.

**Workstreams**
1. Extraction jobs writing recorded facts (bounded, resumable).
2. Grouping and perceptual-hash similarity with documented thresholds.
3. Previews for vault items through read-only named copies (ADR-042 rules kept).
4. Failure states and limits; optional decoder worker process.

**Depends on.** Phase 5 (preview engine, facts), Phase 6 (jobs), Phase 9 (untrusted input, decoder decision), Phase 12
(search over new metadata).

**Non-goals.** LLMs, generative AI, neural networks, face or object recognition, OCR, remote inference APIs, model
downloads; editing media; writing metadata back into files.

**Data safety and compatibility.** Source files are only read. GPS and similar personal metadata are shown locally only and
excluded from exports unless the user opts in. New facts are additive.

**Acceptance criteria**
- [x] Extraction never changes source files (hash, size, timestamps checked in tests) — `Analysis_never_changes_the_file`,
      `Analysis_is_on_by_default_records_facts_and_never_changes_files`, hostile corpus (snapshots of bytes, times and attributes; handles released)
- [x] Perceptual-hash similarity is deterministic; detection rate and false positives on a synthetic transformed-image set
      (resize, recompress, crop) are measured and documented — `MediaSimilarityMeasurements` (120 pictures: resize/recompress 100 %,
      crop 5 % 97.5 %, 10 % 72.5 %, 20 % 4.2 %; 0 / 7,140 false positives), MEDIA_INTELLIGENCE §5
- [x] A synthetic corrupt-media corpus causes no crash and records an explained state per file — `A_hostile_corpus_completes_with_an_explained_state_per_file`
- [x] Caches stay within configured limits; extraction throughput at 100k media items documented — 334 files/s first analysis,
      3,021 files/s unchanged re-run at 100k (PERFORMANCE §16.1); no new cache (thumbnail cache unchanged, generator v2); peak 219 MiB
- [x] No AI component, model file or inference dependency is added (dependency review) — DEPENDENCIES: no package added
- [x] Decoder isolation (in scope "if accepted by the Phase 9 decision"; ADR-073 accepted it) — Phase 13.1: images, audio/video,
      covers, GIF frames, PDF and media analysis decode in `ArchiveX.MediaWorker.exe` (Low integrity, job object, no child processes,
      handle passing, bounded protocol; ADR-099…103); verified with real processes (`WorkerContainmentTests`, `IsolatedProviderTests`,
      `IsolatedPdfPreviewTests`) and in the real app (unpackaged build). Remaining by decision: user-started playback in-process
      (ADR-102), no AppContainer (ADR-101). Not exercised: the worker inside an installed MSIX (installing was out of scope; the
      package contents are verified by `Test-ArchiveXPackage.ps1`)

**Required tests.** Extractor tests per format with synthetic files; similarity tests; corrupt-media corpus; limit and
cancellation tests; benchmark at 100k items.

**Deliverables.** Required: ADRs, ARCHITECTURE §10 update, `docs/DEPENDENCIES.md` update for any new library (license
reviewed). Optional: map display of GPS data without online tiles.

---

## Phase 14 — Automation engine
Status: `[x]` implemented and verified on branch `phase-14-automation-engine` (2026-11-21), **built after Phase 15** by the owner's decision
(the reversed order is recorded in `docs/PROGRESS.md`; Phase 14's own dependencies — Phases 3, 6, 10, 12 — were met). Branched from `main`
`f0b4b4b` (Phase 15 merged). Merged into `main` `f0b4b4b` → `efcd0c8` (fast-forward, owner-approved). Details: `docs/AUTOMATION_ENGINE.md`, ADR-112…118, PERFORMANCE §20, ARCHITECTURE §15.
Release validation passed on `7eaf528` (1,685 tests, 0 failed; unsigned MSIX verified, not installed). CI run 44902689859 on the branch and run 44909540122 on `main` passed (1,685 tests, 0 failed).

**Objective.** Safe, user-controlled automation for repetitive archive tasks.

**Scope**
- Rule-based classification and automatic tagging (conditions reuse the Phase 12 query model).
- Directory monitoring (FileSystemWatcher as a hint that triggers reconciliation).
- Scheduled scans while ArchiveX runs; missed schedules handled at next start.
- Rule execution history; dry-run previews; rule conflict handling.
- Cancellation and rollback where applicable; resource limits; recovery from interrupted automation.
- User approval for any destructive operation.

**Workstreams**
1. Rule model and deterministic evaluation order.
2. Triggers: manual, on import/scan, schedule, watcher.
3. Execution on the job engine with history in Activity and reversible metadata actions.
4. Dry run sharing the execution code path.

**Depends on.** Phase 6 (jobs, activity), Phase 12 (query model), Phase 3 (reconciliation), Phase 10 (interrupted-work
recovery).

**Non-goals.** A Windows service or running while ArchiveX is closed; scripting languages; file move, rename or delete
actions — these are added only after Phase 19 and only through its approved operation planner.

**Data safety and compatibility.** Phase 14 actions change catalog metadata only and can be reverted per run. A watcher
event never marks content missing by itself; reconciliation decides.

**Acceptance criteria**
- [x] A dry run lists exactly the changes a real run on the same state makes (test) — one job, one planner, planned rows vs conditional apply (ADR-114); `Dry_run_equals_real_run_on_the_same_state` (4 random catalogs of 1,300 items, 5 random rules: identical changes in order, conflicts and counts; `matches_preview`), `A_dry_run_changes_nothing`, `A_stale_plan_is_detected_and_explained`
- [x] Every rule run can be reverted; revert restores the previous metadata (test) — journal with each change, conditional undo (ADR-115): `Every_action_kind_is_reverted_exactly` (all six kinds, membership times, search documents), `Undo_is_idempotent_and_never_overwrites_later_changes`, `Undo_works_after_a_restart_and_after_the_rule_was_edited`, `An_undo_killed_midway_…`; later user changes are kept and reported (Partial)
- [x] No rule action type can modify, move or delete files (test) — six metadata kinds only (ADR-112): `Only_metadata_actions_exist`, `Rules_and_undo_never_touch_a_file` (bytes, times, attributes of originals, vault and cache), `Automation_code_has_no_file_process_or_network_capability`, hostile stored rules never run
- [x] Watcher buffer overflow or lost events fall back to a scan — overflow, watcher error and every (re)start request a scan (ADR-118): `Overflow_and_watcher_errors_fall_back_to_a_scan_and_restart_the_watcher`, real FileSystemWatcher overflow (`The_real_watcher_reports_changes_and_overflow`, 4 KiB buffer, blocked handler, 3,000 files), `The_real_watcher_drives_a_scan_that_finds_a_changed_file`
- [x] Conflicting rules resolve deterministically and the conflict is shown — precedence then id, pre-run state (ADR-113); conflict rows with winner, loser and reason in the preview: `Conflicts_resolve_by_precedence_and_are_recorded`, `AutomationPlannerTests`, `Dry_run_then_apply_then_undo_through_the_page`
- [x] An interrupted run resumes or reports without applying an action twice — cursor committed with each batch, ignored stale commits, start-up reconciliation (ADR-117): `AutomationRecoveryTests` (in-process termination after a batch, before a commit, after the last batch, during undo; real Process.Kill at the same four points; injected failure inside a batch; duplicated job; never-started runs)

**Required tests.** Rule evaluation, dry-run equivalence, revert, conflict, idempotent-resume, watcher-overflow and
resource-limit tests.

**Deliverables.** Required: ADRs, ARCHITECTURE section, rule documentation for users. Optional: rule templates.

---

## Phase 15 — Multi-storage support
Status: `[~]` implemented, **partially complete** (2026-11-21, branch `phase-15-multi-storage-support`, merged into `main` `f7c10ba`, CI passed). Built before
Phase 14 by the owner's decision; the section's own dependencies (Phases 3, 6, 8, 10) are met. ADR-107…111, `docs/MULTI_STORAGE.md`,
PERFORMANCE §19. Open: HDD and cold-cache measurements (no HDD and no cache purge on the test machine) and the manual check with a
real removable drive (no disposable test device was available; unplugging was simulated).

**Objective.** Support archives spread over several storage locations without misreading unavailability as deletion.

**Scope**
- External HDD/SSD, USB and removable storage, NAS and SMB shares.
- Offline-source states; reconnection detection; stable source identity; drive-letter changes.
- Inaccessible and disconnected locations; slow storage; retry and timeout policies.
- Duplicate source detection (same location via drive letter, UNC path or `subst`).
- Integrity preservation on unexpected disconnect.
- Carried over: pausable scans, file-ID based rename detection, unregistering a source with items, HDD / network /
  cold-cache measurements.

**Workstreams**
1. Source identity (volume GUID/serial, file IDs — reserved columns), without writing marker files to user storage by
   default.
2. Availability model and per-storage-class timeouts and retries.
3. Reconnection and drive-letter remapping; overlap detection across path forms.
4. Disconnect handling during scan, import and hashing.
5. Measurements on HDD, network share and cold cache.

**Depends on.** Phase 3 (sources, reconciliation), Phase 6 (ADR-048), Phase 8 (scan pipeline), Phase 10 (recovery).

**Non-goals.** Cloud provider APIs, FTP/WebDAV, credential storage (Windows handles share credentials), mounting volumes.

**Data safety and compatibility.** A disconnected source is never interpreted as deleted content. Existing sources keep
their identity after upgrade.

**Acceptance criteria**
- [x] Disconnecting a source during a scan marks no item missing or deleted (test) — scripted unplug and a real session-local drive
      mapping removed mid-walk (`MultiStorageTests`)
- [x] Reconnection returns items to available and reconciles only what changed — Offline lifted at once, queued scan adds/updates/
      marks missing only the differences (`Reconnection_returns_files_to_available_…`, monitor test)
- [x] A drive-letter change re-associates the source without duplicate items — automatic when the volume is found and verified,
      manual "Locate folder…" otherwise; resumable path rewrite (`A_drive_letter_change_…`, `An_interrupted_path_rewrite_…`)
- [x] The same location registered through two path forms is refused as overlapping — subst, loopback UNC, parent/child aliases and
      a disconnected drive's stored resolved path (`MultiStorageTests`)
- [x] Slow or unreachable storage never blocks the UI; timeouts are bounded and reported — class timeouts, joined in-flight probes,
      Unreachable/TimedOut states, no storage call on the UI thread (`A_hung_device_…`, `UiThreadDisciplineTests`)
- [~] HDD, network-share and cold-cache numbers recorded in `docs/PERFORMANCE.md` — network share (loopback SMB) and warm-cache SSD
      recorded (§19); HDD and cold cache not measurable on the test machine

Required tests: identity, remapping, overlap and disconnect tests on a filesystem abstraction and `subst` — done; loopback-share
tests — done (they skip with a stated reason where `\\localhost\C$` is not reachable); manual checks with a real removable drive —
**not done**.

**Required tests.** Identity, remapping, overlap and disconnect tests on a filesystem abstraction and `subst`; loopback-share
tests where available (skip reason documented); manual checks with a real removable drive.

**Deliverables.** Required: ADRs, ARCHITECTURE §5 update, performance numbers. Optional: per-source scan schedules.

---

## Phase 16 — Device sync and portability
Status: `[~]` implemented, **partially complete** (2026-11-21, branch `phase-16-device-sync-portability` from `main` `fc5fbca`, merged into `main` `fc5fbca` → `0765336` (fast-forward, owner-approved); CI runs 44939857425 (branch) and 44943607557 (`main`) passed: 1,774 tests, 0 failed). Schema 10, ADR-119 … ADR-127, `docs/DEVICE_SYNC.md`, `docs/PORTABLE_FORMAT.md`, SECURITY §18,
ARCHITECTURE §8 and §16, PERFORMANCE §21. Open: the **manual two-device LAN test** (no second authorized Windows device was available;
every LAN check ran between two isolated installations on one PC over loopback, which is not a two-device test). The two-PC test is planned in **Check #2** (owner decision, 2026-11-21); it may be done earlier when a second authorized PC is available.

**Objective.** User-controlled portability and synchronization between Windows devices without any mandatory cloud service.

**Scope**
- Catalog export and import; portable, versioned archive metadata; schema compatibility.
- Device identity (random, not a hardware fingerprint).
- Conflict detection and resolution.
- Optional LAN-based transfer, off by default.
- Resumable, verified transfers with SHA-256 validation.
- Partial synchronization and exclusion rules; transfer previews; cancellation and recovery.
- Explicit user approval for any file movement.

**Workstreams**
1. Portable format and export/import (metadata sync).
2. Conflict model: detection, display, resolution policies.
3. LAN transport: explicit pairing, authenticated and encrypted channel (ADR), no internet relay.
4. Physical file transfer: preview, approval, resumable, verified.

**Depends on.** Phase 15 (source identity), Phase 10 (recovery), Phase 9 (threat model update for network), Phase 12
(filters for partial sync).

**Non-goals.** Cloud sync services, accounts, WAN/internet transfer, automatic background file sync, mobile apps,
real-time collaboration.

**Data safety and compatibility.** Metadata sync and physical file sync are separate operations with separate approvals.
Personal files are never uploaded or synchronized to external services. A newer portable format is refused untouched.

**Acceptance criteria**
- [x] Export → import round trip on a synthetic catalog preserves all user metadata (compared by test) — `Round_trip_preserves_all_user_metadata`
      (items, names, descriptions, favorites, tags and colors, nested collections, memberships, smart filters compared row by row; media
      facts, extracted text, folder-relative locations), plus partial exports, privacy categories, idempotent re-import, determinism
- [x] Conflicts are never resolved silently; no edit is lost without being shown — three-way model with stored bases (ADR-121): one-sided
      changes are taken, everything else is a conflict that blocks the apply until decided (`SyncConflictTests`: concurrent edits, keep
      local remembered, accept incoming per field, set merges, no common base, stale packages, reverse order, deleted vs. changed in both
      directions, changed after the review, same-name tags); real-app walk (conflict shown with both values, applied after a decision)
- [x] An interrupted transfer resumes; the received file's SHA-256 matches the source — `An_interrupted_transfer_resumes_…` (relay cut
      after 12 MB of 20 MB, resumed from the flushed offset), disk full, receiver killed at five stages; real-app walk (2 GiB file cancelled
      mid-transfer, resumed, SHA-256 equal)
- [x] No file is copied or moved without a preview and approval — sender plan preview and confirmation, receiver offer dialog with
      destination (`Without_approval_nothing_is_written_…`, declines, refused destinations, completed offers refused again); sources never
      deleted or moved (`An_approved_transfer_arrives_…` compares bytes and times)
- [x] With LAN transfer disabled, ArchiveX opens no listening socket (test) — `With_LAN_transfer_disabled_or_idle_…` and
      `Starting_every_service_of_the_composition_…` (OS table of the process's listening sockets); real-app walk (`Get-NetTCPConnection`)
- [x] Threat model and ARCHITECTURE §8 updated for the network feature — SECURITY §18 (boundaries B12–B15, 19 threats mapped), ARCHITECTURE
      §8, PRIVACY §2f, ADR-124 … ADR-126

**Required tests.** Round-trip, compatibility, conflict, resume/verification and transport-security tests — done (`PortableMetadataTests`,
`SyncConflictTests`, `LanSecurityTests`, `FileTransferTests`, `Schema10MigrationTests`, `DeviceSyncViewModelTests`); two-device manual test on
a LAN — **not done** (no second authorized device; outstanding).

**Deliverables.** Required: format specification, ADRs, threat-model update, user documentation. Optional: scheduled
metadata sync between paired devices.

---

## Phase 17 — Plugin architecture and SDK
Status: `[x]` implemented and verified on branch `phase-17-plugin-architecture-sdk` from `main` `3ab00b7` (2026-11-22, pushed, CI run 44957717001 passed; fast-forward merged into `main` `3ab00b7` → `1f692f1` (owner-approved), main CI run 44960302146 passed: 1,964 tests, 0 failed). Schema 11, ADR-128 … ADR-135, `docs/PLUGIN_SDK.md`, `docs/PLUGIN_SECURITY.md`, SECURITY §19, PRIVACY §2g, ARCHITECTURE §17, PERFORMANCE §22. All plugins run out of process in a per-plugin AppContainer (no in-process mode, ADR-130). Not verified: plugin hosting inside an **installed** MSIX (no package was installed). Evidence: PROGRESS.md, Phase 17 entry.

**Objective.** A controlled extension platform with an honest security model.

**Scope**
- Versioned extension contracts; discovery and loading; capability declarations; permission boundaries.
- Lifecycle (install, enable, disable, update, remove); compatibility checks.
- Failure isolation; logging and diagnostics.
- Example plugins; SDK documentation; explicit security model for third-party code.

**Workstreams**
1. Contract package with versioning rules.
2. Loader and manifest (capabilities, permissions, version range); plugins stored in user data (the package is read-only).
3. Isolation: in-process only for trusted code; an out-of-process host (IPC, restricted token or AppContainer) evaluated for
   third-party plugins (ADR).
4. Management UI, diagnostics, examples, SDK docs.

**Depends on.** Phase 9 (threat model), Phases 12–14 (extension points: search, media, automation), Phase 10 (recovery).

**Non-goals.** A marketplace; remote download or auto-update of plugins; a scripting language.

**Data safety and compatibility.** Plugins are disabled until the user enables them. Plugin data is separate and removable.
In-process plugins are **not** described as sandboxed: interface boundaries are not a security boundary.

**Acceptance criteria**
- [x] A failing plugin (exception, hang, crash where out-of-process) cannot corrupt the catalog; behavior per isolation mode
      is documented and tested — `FailureIsolationTests` with real host processes (crash, hang, cancel, throw, invalid and oversized
      answers, protocol abuse, memory exhaustion, quarantine), database check clean after each; only the out-of-process mode exists
      (PLUGIN_SECURITY.md §2, §6)
- [x] A plugin cannot use an SDK capability it did not declare and the user did not grant (test), with the in-process limit
      stated — `PluginGate` at session open and every call (`GateTests`, `ContainmentTests`: undeclared extension, declared but
      ungranted permission, revoked tags, tampered grants); the host is OS-restricted, so it cannot reach around the SDK; in-process
      plugins are not offered because an interface is not a security boundary (ADR-130)
- [x] Incompatible contract versions are refused with an explanation — wrong major and newer minor refused at preview and
      never started, a sentence names both versions; start-up unaffected (`Incompatible_contract_versions_are_refused…`)
- [x] Removal unloads the plugin and, on request, removes its data — host ended, code deleted, data folder, labels and AppContainer
      profile on request; user items and files untouched; incomplete removals finished at the next start (`LifecycleTests`, real-app walk)
- [x] Two example plugins build against the SDK and pass their tests — `samples/ArchiveX.Sample.MetadataClassifier` and
      `samples/ArchiveX.Sample.MetadataExporter` (SDK-only references, architecture test), installed and run in the real host by
      `ExamplePluginTests`, `PluginsViewModelTests` and the real-app walk; a third plugin built outside the repository against the SDK DLL
      alone also ran

**Required tests.** Contract versioning, loader, permission, failure-isolation and lifecycle tests.

**Deliverables.** Required: SDK documentation, security model, ADRs, example plugins. Optional: plugin template project.

---

## Phase 18 — Accessibility and localization
Status: `[~]` implemented, **partially complete** (2026-11-22, branch `phase-18-accessibility-localization` from `main` `6477eac`, pushed, CI run 45067373296 passed; fast-forward merged into `main` `6477eac` → `14a180f`, main CI run 45069869675 passed: 2,096 tests, 0 failed). ADR-136 … ADR-141, `docs/ACCESSIBILITY.md`, `docs/LOCALIZATION.md`, ARCHITECTURE §18, SECURITY §20, PRIVACY §2h, PERFORMANCE §23. No schema change. Open: **200 % display scaling** — the test display (1920 × 1080) offers at most 175 %, which was tested; 200 % needs a higher-resolution display. Evidence: PROGRESS.md, Phase 18 entry.

**Objective.** Make ArchiveX accessible and practical for more users and languages.

**Scope**
- Full keyboard navigation and focus management; screen reader support; accessible labels and control semantics.
- High-contrast themes; DPI and display scaling; text resizing; reduced motion.
- Turkish and English translation review; infrastructure for additional languages; localization persistence.
- Automated and manual accessibility checks; right-to-left feasibility assessment.

**Workstreams**
1. Keyboard and focus across all pages.
2. Screen reader semantics (automation names, roles, live regions) checked with Narrator.
3. Visual adaptation: high contrast, 100–200 % scaling, text scaling, reduced motion.
4. Localization: en/tr review, pseudo-localization, resource fallback for new languages.
5. RTL assessment (ADR only).

**Depends on.** Phase 1 (localization infrastructure, parity tests), Phase 11 (UI), Phases 12–17 (new pages).

**Non-goals.** RTL implementation; shipping new languages beyond infrastructure (optional).

**Data safety and compatibility.** Existing language and theme preferences are preserved after upgrade.

**Acceptance criteria**
- [x] Every page is operable keyboard-only with visible focus (documented walkthrough: 18 pages, 20-step workflow, ACCESSIBILITY.md §3, §5)
- [x] Automated accessibility scan reports no errors on any page (Axe.Windows 2.4.2: 18 pages in English, Turkish, high contrast, 200 % text and 175 % display, plus dialogs and deep states; 9 errors found and fixed)
- [x] Narrator walkthrough of the core flows (add source, search, import, collections, recovery) succeeds (owner listened and confirmed, 2026-11-22)
- [~] High-contrast themes, 200 % display scaling and 200 % text scaling show no clipped or hidden controls on core pages (high contrast and 200 % text: yes, after fixing the sidebar and the library toolbar; display scaling: 175 % only, the maximum of the test display)
- [x] Pseudo-localization reveals no hard-coded strings; en/tr parity tests pass (three hard-coded strings found and fixed)
- [x] A stored language preference survives upgrade (test: settings files written by 0.1.0-preview, Phase 11 and Phase 17 code; MSIX upgrade itself not run)

**Required tests.** Automated accessibility checks per page, localization parity and pseudo-localization tests, preference
migration test, manual Narrator and keyboard checklists.

**Deliverables.** Required: accessibility checklist and results, localization guide, ADRs. Optional: one additional
language.

---

## Phase 19 — Advanced file operations
Status: `[~]` implemented, **partially complete** (2026-11-28, branch `phase-19-advanced-file-operations` from `main` `a3cb379`; pushed and
fast-forwarded into `main` at `812a1f2`; local release pipeline at `071139b` passed, 2,180 tests, 0 failed). Schema 12, ADR-143 … ADR-150, `docs/FILE_OPERATIONS.md`, ARCHITECTURE §19, SECURITY §21, PRIVACY §2i, PERFORMANCE §24.
Scope reconciled with the milestone (ADR-144): copy, move (rename on one volume; copy → SHA-256 → Recycle Bin across volumes) and
duplicate clean-up through a planned, previewed, approved and journaled job; comparison; background hashing. Rename and undo stay in
Phase 20. Open: the **manual cross-volume check with removable storage** — no second physical volume or removable device was available;
cross-volume moves were verified through the loopback share (real cross-device refusal, SMB copy) and in forced cross-volume mode on one
NTFS volume. Evidence: PROGRESS.md, Phase 19 entry.

**Objective.** Robust, safe workflows for relocating, comparing and cleaning up files.

**Scope**
- Safe file relocation; copy and move planning; source and destination validation.
- File and metadata comparison; duplicate review tools; conflict resolution.
- Operation previews; transaction-like operation records where practical.
- Recovery from partially completed operations; checksum verification; batch progress.
- Permission and storage error handling.
- Carried over: background hashing setting for referenced files.

**Workstreams**
1. Operation planner: plan → preview → approve → execute → verify → record.
2. Operation journal with per-step state for resume or compensation.
3. Cross-volume moves as copy → verify SHA-256 → remove source (Recycle Bin where available).
4. Comparison and duplicate review on top of Phase 6 detection.
5. Validation: free space, permissions, name collisions, path rules from Phase 9.

**Depends on.** Phases 9, 10 and 15 (path safety, recovery, storage availability), Phase 6 (duplicates, ADR-049).

**Non-goals.** Atomicity across volumes or network shares (not possible; documented instead); secure erase; editing file
contents; sync (Phase 16).

**Data safety and compatibility.** Original referenced files are never modified silently; every change to them needs an
approved plan. A source file is removed only after the copy is verified.

**Acceptance criteria**
- [x] Termination at any step of a cross-volume move leaves the source intact or a verified destination — never neither — per-row journal (ADR-145/146); real `Process.Kill` of the job process at copying, prepared, committed and source-removed, each followed by Resume and by Roll back after a restart (`FileOperationProcessKillTests`, 8 cases); in-process crashes at the same points with resume, roll-back, idempotent re-run and an interrupted recovery (`FileOperationRecoveryTests`). Cross-volume path: forced mode on one NTFS volume (same executor code) and a real cross-device move through `\\localhost\C$`; not with a physical second drive
- [x] A source is removed only after a matching SHA-256 at the destination (test) — `A_copy_that_does_not_verify_…` (one corrupted byte: source kept, nothing recycled), `A_destination_modified_after_it_was_verified_…` (Blocked, source kept), hook order copying → prepared → committed → source-removed, duplicate clean-up re-hashes both copies (`The_last_copy_is_never_recycled_…`)
- [x] No referenced file changes without an approved plan (test) — `Planning_and_discarding_change_nothing_on_disk` (all three kinds, fingerprints), `An_unapproved_or_discarded_plan_never_runs`, `Only_the_approved_rows_run_…`; plugins, automation and sync cannot reach file operations (`FileOperationBoundaryTests`)
- [x] An interrupted operation resumes or compensates according to its journal — the recovery and kill tests above; real app: an operation killed mid-run was resumed from the Operations page after a restart, and a cancelled one was rolled back (Turkish UI)
- [x] The preview matches the executed result for synthetic batches of 10k files — `PreviewEqualsResultCopyTests` (Keep both) and `PreviewEqualsResultMoveTests` (Skip) row by row: action, destination, outcome, issue, content hash, nothing else created; 10,000 files with `ARCHIVEX_STRESS=1` (both passed, PERFORMANCE §24), 1,000 in the default suite
- [x] Permission, disk-full and offline errors are reported per item without aborting unrelated items — `Permission_disk_full_lock_and_offline_errors_…`: a real ACL denial, a real exclusive lock, a real drive letter removed mid-plan (offline, not missing), injected disk full; the two other files completed and the batch is reported as partial

**Required tests.** Fault injection per step, verification, journal-resume, conflict and validation tests on synthetic
files; manual cross-volume check with removable storage. — Done except the manual check with removable storage (`[~]`, no device).

**Deliverables.** Required: ADRs, ARCHITECTURE section on operations, user documentation of guarantees and limits.
Optional: file-move rule actions for Phase 14 automation through the planner.

---

## Phase 20 — Power tools and advanced workflows
Status: `[~]` implemented, **partially complete** (2026-11-28, branch `phase-20-power-tools` from `main` `e783460`; pushed and fast-forwarded into `main` at
`40deaba`; local release pipeline at `f9b5e1e` passed, 2,293 tests, 0 failed; no CI run). All five acceptance criteria are met with automated and real-app evidence; two scope items are not implemented —
**customizable workspaces** and **cross-collection operations** — and workflows are single-step presets (no multi-step workflow). Also open: real-app checks of the
irreversibility check box on a copy, real key presses (Shift+F2, Ctrl+Z/Y), Narrator, high contrast and 200 % scaling of the new dialog;
the Phase 16 LAN test that failed once on a loopback socket bind under full-suite load.
Schema 13, ADR-151 … ADR-154, `docs/FILE_OPERATIONS.md` §16–§19, ARCHITECTURE §20, SECURITY §22, PRIVACY §2j, PERFORMANCE §25. Evidence:
PROGRESS.md, Phase 20 entry. Scope as built: bulk rename with naming templates (closed token set incl. capture date and counters),
find/replace and letter case, related files (RAW + JPEG, sidecars) kept together, collisions/chains/cycles found before execution;
undo/redo command model (rename and same-volume moves reversible; copies, Recycle Bin clean-ups and cross-volume moves declared
irreversible); operation history with undo states; versioned presets with built-in templates and strictly validated import/export;
Shift+F2, Ctrl+Z, Ctrl+Y; one off-by-default switch (progressive disclosure).

**Phase 20 completion (2026-12-14, branch `phase-20-completion` from `check-2-remediation` `cd44f35`; local only, not pushed, not
merged).** The open scope items are implemented: **cross-collection operations** (ADR-166), **copy/move presets in the copy and move
dialogs** (ADR-167), **multi-step workflows** (two to four previewed steps, preset format version 2, ADR-168) and **customizable
workspaces** (start page, hidden pane sections, library layout; ADR-169). All four are shown with power tools on only. Verified so far
on Linux only: Domain, Application and Presentation build; 58 new tests pass; the full Application and Presentation suites show no
failure beyond the known platform failures of a Linux run. **Not yet verified:** the WinUI app build (XAML and code-behind of the new
dialogs, Settings section and shell wiring), the Windows test run (including Infrastructure, database and resource-parity tests), a
real-app walk of the four features, Narrator, keyboard-only use and 200 % scaling of the new dialogs. Status stays `[~]` until the
release script and the Windows suite pass on this branch.

**Objective.** Advanced productivity for experienced users, discoverable without overwhelming casual users.

**Scope**
- Bulk renaming with previews; configurable naming templates.
- Advanced batch workflows; reusable operation presets; workflow templates.
- Customizable workspaces; cross-collection operations.
- Detailed operation history; undo/redo for supported operations.
- Advanced file relationship tools (for example RAW + JPEG pairs, sidecar files, versions).
- Power-user shortcuts; import/export of workflow configurations.
- Clear warnings for irreversible actions.

**Workstreams**
1. Rename engine (templates, metadata tokens, collision detection) executing through the Phase 19 planner.
2. Command model for undo/redo; each command declares whether it is reversible.
3. Workflows and presets: versioned, validated configuration, no executable content.
4. Workspaces and progressive disclosure of advanced features.

**Depends on.** Phase 19 (operation planner and journal), Phase 14 (rules), Phase 11 (UI), Phase 18 (accessible
shortcuts).

**Non-goals.** Scripting or macro languages; release, signing or distribution work (Check #2); AI features.

**Data safety and compatibility.** Undo is offered only where a tested reversal path exists; everything else is labelled
irreversible and confirmed. Imported configurations of an unknown version are refused.

**Acceptance criteria**
- [x] Every undoable operation has a test that performs, undoes and verifies catalog state and file hashes — the undoable kinds are bulk
  rename, same-volume move and undo itself (redo): `UndoTests.A_bulk_rename_is_undone_and_redone_…`, `…same_volume_move_…_is_undone_and_redone`,
  `A_rename_chain_is_undone_from_its_end` compare a snapshot of every file (path, SHA-256, file id) and its catalog entry (item id,
  display name, tags) before, after the operation, after the undo and after the redo, then scan; crash variants with resume and roll-back
  (in-process and real `Process.Kill`, `RenameProcessKillTests`); real app: rename → undo → redo from the Operations page
- [x] Operations without a reversal path show "cannot be undone" and need confirmation — `OperationCommands` declares it per kind and
  row; copies, Recycle Bin clean-ups and cross-volume moves cannot be undone (`Operations_without_a_reversal_path_cannot_be_undone`);
  with power tools on their preview says so and the approve button stays disabled until "I understand that this cannot be undone in
  ArchiveX" is ticked (`With_power_tools_on_an_operation_without_a_reversal_path_needs_an_acknowledgement`); with power tools off the
  Phase 19 "cannot be undone" sentence and the non-default approve button are the confirmation, as before (ADR-154)
- [x] Bulk rename of 10k synthetic files matches its preview; collisions are detected before execution — `Bulk_rename_of_a_large_batch_…`
  with `ARCHIVEX_STRESS=1` (10,000 files, 100 on-disk collisions found at planning; action, destination, outcome and issue equal row by
  row; nothing created or lost; two runs: plan 1.0 s, execute 9.0–9.2 s), 1,000 in the default suite; collision kinds tested: disk file,
  folder, catalogued Missing path, two rows one name, chains, cycles, Keep both, changes between preview and execution
- [x] Imported workflow configurations are validated and cannot contain code — closed schema, strict reader (`WorkflowConfigurationTests`:
  unknown versions, `$type`, `script`, `onRun`, unknown tokens, device and traversal paths, `replace` policy, comments, size, count and
  nesting refused; the complete property set is pinned); import validates the whole document before changing anything; a stored file
  that does not validate is set aside; presets only fill dialogs
- [x] With advanced features not enabled, the default UI is unchanged — `AdvancedFeaturesEnabled` off by default: no rename command,
  button or Shift+F2, no Undo/Redo, undo state or Ctrl+Z/Ctrl+Y, Phase 19 preview sentences unchanged (`With_power_tools_off_…`, real-app
  walk step 1). The one visible addition is the Settings → Power tools section that holds the switch (interpretation recorded in ADR-154)

**Required tests.** Undo/redo round trips, rename preview equivalence, configuration validation, history tests. — Done (PROGRESS,
Phase 20). Not done: Narrator and keyboard-only walk of the new dialog with real key presses; 200 % display scaling (Phase 18 gap).

**Deliverables.** Required: ADRs, user documentation of advanced features and undo limits. Optional: shareable workflow
templates.

---

## V1 UI Redesign — refinement of the shipped interface
Status: `[x]` implemented on branch `v1-ui-redesign` and fast-forwarded into `main` (2026-11-28, `bd222ee`). Added by the owner on 2026-11-28 between Phase 20 and
Check #2 so that Check #2 audits the interface that ships in V1. Not Phase 21 (reserved for local AI) and not a numbered phase.

**Scope.** A small design system (typography, spacing, colour, radii, component states, motion) in `Styles/Tokens.xaml` and
`Styles/Components.xaml`, applied to the shell and every page; most attention to the Library, a quieter Dashboard. Refinement of the
Phase 11/18 interface, not a reset: navigation, controls, texts, shortcuts, confirmations and data-safety wording stay.

**Acceptance criteria**
- [x] One token and component layer; pages use shared keys, not local styling (ADR-155, `docs/UI_UX.md` §2)
- [x] Library: more rows at the same window size, aligned column header, quieter icons, side-panel details (14 instead of 10 rows at 1440 × 900)
- [x] Dashboard: one overview strip; support information on demand
- [x] Each significant visual change documented with its usability reason (`docs/UI_UX.md` §2a)
- [x] No functional, view-model, shortcut, confirmation or wording change; en-US and tr-TR complete
- [x] Full test suite 0 failed; Axe.Windows 0 errors on all 19 pages; real-app screenshots (dark, light, narrow, grid) with synthetic data
- [x] Local release pipeline passes
- [ ] Narrator, keyboard-only walk, high contrast and 200 % text size of the redesigned pages, and visual verification of the Turkish UI — moved to the Check #2 accessibility verification

**Deliverables.** Design record `docs/superpowers/specs/2026-11-28-v1-ui-redesign-design.md`, ADR-155, `docs/UI_UX.md` §2/§2a,
`docs/ACCESSIBILITY.md` §12, `docs/images/v1-ui-redesign-before-after.png`, `docs/PROGRESS.md` entry.
## Check #2 — Independent final audit and release readiness
Status: `[~]` in progress (updated 2026-12-14). A separate checkpoint after Phase 20 and the V1 UI Redesign — not a phase and not part of
Phase 19 or 20. No release date is set; completion is not assumed.

Record so far: audit 2026-11-28 **NO-GO** (`docs/audits/CHECK_2_FABLE_5_2.md`, 37 findings, 4 High); final re-audit 2026-11-29 **NO-GO**
(`CHECK_2_FINAL_REAUDIT.md`); safety re-audit 2026-11-29 **NO-GO** on a narrower basis (`CHECK_2_SAFETY_REAUDIT.md`); targeted
verification 2026-11-30 **CONDITIONAL GO** (`CHECK_2_TARGETED_VERIFICATION.md`). Every finding is answered in
`docs/audits/CHECK_2_REMEDIATION.md` (rounds 1–6, branch `check-2-remediation`, PR #4). The last residual, TV-01 (Medium), is fixed in
`0144f25` (ADR-165) and has not been checked independently. Procedures for the environment checks: `docs/audits/CHECK_2_HANDOFF.md` §10.

**Purpose.** Decide, based on evidence, whether ArchiveX is ready for public distribution.

- [~] Comprehensive architecture review — trust boundaries and every subsystem assessed in the audit (§10–§18) and the re-audits; no
      open High finding
- [~] Independent code audit — audit and three re-audits done; the TV-01 fix (`0144f25`) still needs an independent check
- [~] Security and privacy assessment (threat model re-validated) — audit §10, SECURITY and PRIVACY corrected (CHECK2-031); open: worker
      and plugin isolation inside an installed MSIX (handoff §10 E)
- [~] Data-integrity verification on synthetic archives — auditor probes kept as regression tests, red→green evidence for every fix;
      open: real removable media (handoff §10 B) and real Recycle Bin settings (handoff §10 C)
- [~] Full regression and performance-regression testing (Phase 8 benchmarks and later baselines) — Release pipeline at `5dae395`:
      2,628 tests, 0 failed; full suite at `0144f25`: 2,636, 0 failed; CI on PR #4 at `0144f25` passed; open: Release pipeline after
      `0144f25` and a benchmark run after rounds 3–6 (last benchmark comparison in round 2)
- [ ] Clean Windows installation testing (clean VM; Windows 10 and 11) — handoff §10 A
- [ ] **Deferred to the update after v1.0 (ADR-170):** v1.0 ships with LAN transfer hidden; planned for 2026-12-15. Two-PC LAN test of device sync (carried over from Phase 16, synthetic data only): explicit pairing with the code confirmed on
      both PCs, encrypted metadata transfer and import review, previewed and approved file transfer, interruption and resume, final
      SHA-256 equal to the source, no unapproved transfer, revocation followed by refused requests, Windows Firewall behaviour on a
      private network (DEVICE_SYNC.md §9; handoff §10 D)
- [ ] Real USB-unplug test with a removable drive (carried over from Phases 15 and 19, added at the owner's request; synthetic data
      only; exFAT and NTFS): unplug the drive during a scan, during a cross-volume copy and during a cross-volume move, then plug it back
      in. Expected: no item is marked missing or deleted because the drive was away, the operation stops and can be resumed or rolled
      back, nothing is lost, every finished file's SHA-256 equals its source and an original is never removed before its copy is
      verified. Also: a *different* drive under the same letter is not taken for the unplugged one (handoff §10 B)
- [ ] Upgrade (from every earlier distributed version) and uninstall verification; Start-tile launch
- [~] Accessibility verification — Axe.Windows 0 errors on all 20 pages (en, tr), keyboard Tab walk 24/24 (round 4); open: Narrator,
      high contrast, 200 % text and 200 % display scaling, visual check of the Turkish UI (handoff §10 F)
- [~] Dependency and licensing review — no vulnerable or deprecated packages (audit §18); licenses last recorded in DEPENDENCIES.md on
      2026-11-16
- [~] Release signing and packaging review (production certificate, timestamping, protected CI signing, Actions pinned to
      commit SHAs) — self-contained MSIX (CHECK2-003), Actions pinned (CHECK2-029); open: production certificate, timestamping,
      protected CI signing
- [~] Documentation consistency — corrected in CHECK2-031; open: the About documentation link
- [ ] Final branding and artwork; distribution channel and update decision (ADR-059)
- [~] Version bump for any schema change since the last distributed package — development version 0.2.0-preview / package 0.2.0.0
      (CHECK2-018); the public version is the owner's decision
- [ ] Release candidate evaluation
- [ ] Go/no-go decision recorded with evidence — current decision CONDITIONAL GO; the final record follows the open items above

**Go/no-go.** Any open data-loss, security or data-integrity finding of high severity means no-go. A no-go lists the work
needed and Check #2 is repeated for the affected areas.

**Deliverables.** Audit report with findings and evidence, release-candidate results, go/no-go record in
`docs/PROGRESS.md`.

---

## Phase 21 — Local AI intelligence
Status: `[ ]` not started. Begins a new development stage after the non-AI roadmap and Check #2; not part of the
Phase 9–20 sequence.

**Objective.** A privacy-preserving, fully local and optional AI foundation inside ArchiveX.

**Scope**
- Optional local model runtime integration behind interfaces (ARCHITECTURE §8).
- Local model management; hardware capability detection; CPU/GPU execution strategy.
- Optional in-app assistant interface.
- Natural-language interaction with the existing search tools.
- Model resource and memory limits.
- No mandatory internet connection during inference; no external inference APIs.
- Explicit user control over model downloads and over file-content access.
- No autonomous destructive file operations.

**Workstreams**
1. Runtime evaluation and selection (ADR: runtime, license, hardware support, memory model).
2. Model manager: user-approved download (source, size, license, checksum shown), storage in user data, removal.
3. Assistant: translates requests into the existing query model and shows the query it runs.
4. Consent and limits: per-scope file-content access, memory and CPU/GPU caps, cancellation.

**Depends on.** Check #2 concluded; Phase 12 (query model), Phase 9 (threat model), Phase 17 (isolation options), Phase 18
(accessible assistant UI).

**Non-goals.** Semantic retrieval, embedding indexes, document question answering and automated classification — candidates
for later phases, not silent additions to Phase 21; cloud or remote inference; bundling model files in the base MSIX;
telemetry.

**Data safety and compatibility.** AI is off by default; with AI off, ArchiveX behaves as before and loads no model. The
assistant can only propose actions; any change goes through the existing confirmed flows. AI data is stored separately
and removable.

**Acceptance criteria**
- [ ] Inference works with the network disabled, and no network call happens during inference (test)
- [ ] No model is downloaded without explicit approval; a downloaded model is used only after checksum verification
- [ ] Memory and resource limits are enforced; a model that does not fit is refused with an explanation
- [ ] The assistant's tool surface contains no destructive operation (test)
- [ ] File contents are read only within a scope the user granted
- [ ] The base MSIX package contains no model files

**Required tests.** Offline inference, network-isolation, consent, limit and tool-surface tests; hardware-detection tests
with fakes.

**Deliverables.** Required: ADRs, threat-model and privacy updates, model-management documentation. Optional: GPU
acceleration on supported hardware.

**Later AI candidates (not scheduled):** semantic retrieval, document question answering, automated classification.
