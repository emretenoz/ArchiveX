# Phase 6 — Reliability, Integrity & Diagnostics: implementation plan

Date: 2026-11-16 · Branch: `phase-6-reliability-diagnostics` (from `main` @ `d894502`).
Integration baseline verified: Phase 5 (`b7f858a`, `d894502`) is on `main` and `origin/main` (checked with
`git ls-remote`); the local `phase-5-preview-media` branch no longer exists.
Baseline: `dotnet build --no-incremental` 0 warnings / 0 errors; `dotnet test` 438 total, 437 passed, 1 skipped
(`Symbolic_links_are_not_followed`: no symlink privilege on this machine), 0 failed.

## What already exists (reused, not rewritten)

| Existing | Use in Phase 6 |
|---|---|
| `BackgroundJobs`, `IntegrityChecks`, `ActivityLog` tables (migration 0001, unused so far) | Extended by migration 0004 and used for the job engine, integrity history and activity |
| `JobState` enum (pinned 0–6) | Job states (Pending, Running, Paused, Completed, Failed, Cancelled, Interrupted) |
| `ImportJobs` journal + `ImportRecovery` | Stays the per-file crash journal; import *batches* become background jobs that reference it |
| `ManagedImporter` (staging, verify, quarantine) | Called by the import job handler; gains a per-blob gate shared with verification |
| `ManagedBlobs.last_verified_utc` | Last *successful* verification; new columns store the last result |
| `ILibraryDatabase.CheckIntegrityAsync` / `BackupAsync` | Deep check and online backup used by the database health service |
| `MigrationRunner` checksum logic | Exposed for read-only history verification |
| `IFolderScanner` (idempotent, commits in batches) | Called by the scan job handler |
| `IThumbnailCache`, `TemporaryCopies` | Cache maintenance and "clear disposable cache" |

## Architectural limitations found at baseline

- Scans and imports run inside view models (`SourcesViewModel`, `LibraryViewModel`): lost on navigation or crash
  (imports are journaled per file, but a multi-file batch is not), no queue, no concurrency limits.
- `BackgroundJobs`/`IntegrityChecks` are never written; `ActivityLog` only by imports and trash/restore, with no
  category/result columns, no pagination API and English-only messages.
- No managed blob verification after import; no database check UI; backups only before migrations, never validated.
- No hashes for referenced files (`FileLocations` has no hash column), so duplicates cannot be detected.
- `IntegrityCenter`, `Activity`, `Duplicates` are placeholders; no diagnostics page.

## Key decisions (ADR-044 … ADR-053 when implemented)

1. **In-process persistent job engine** (`Application/Jobs`): SQLite is the source of truth, an in-memory dispatcher
   with bounded workers executes jobs. No message broker, no extra threads beyond the pool slots.
2. **Explicit state machine** in Domain (`JobTransitions`); every transition is a conditional `UPDATE … WHERE state = $expected`
   so cancel/complete races resolve to exactly one winner.
3. **Resource classes and locks**: `Disk` (default 1 slot) and `Cpu` (default 2) slots plus exclusive *lock keys*
   (`vault`, `source:<id>`, `database`) so conflicting jobs never overlap. A per-blob async gate protects a blob while it
   is finalized by an import or read by verification.
4. **Checkpoints, pause and resume**: handlers save a small JSON checkpoint after units of work; pause is cooperative at
   checkpoints. Maintenance jobs auto-resume after a crash; interrupted imports wait for the user (Recovery page).
5. **Retry policy**: transient failures (sharing violations, locked files, busy database, offline volume when it
   reappears) retry with exponential backoff (2 s · 2ⁿ, capped at 5 min) up to a per-kind maximum (default 3);
   permanent failures (disk full, invalid data, access denied) fail immediately. Every failure is a structured row in `JobErrors`.
6. **Deduplication** by `dedup_key` with a partial unique index over active states.
7. **Which work is durable**: folder scan, managed import batch, blob verification, database check, duplicate analysis
   (includes hashing referenced files), search index rebuild, cache maintenance → durable jobs. Thumbnail generation
   stays on demand (the cache is disposable and generations are already deduplicated and cancellable); metadata/text
   extraction is deferred (no extractor exists yet). Their job kinds are not added until they exist.
8. **Blob verification** never writes to the vault; results go to new `ManagedBlobs.verify_*` columns and a run row in
   `IntegrityChecks`. Offline vault volume → run result Unknown, no blob marked missing.
9. **Referenced file hashes** live on `FileLocations` with the size and write time they were computed for; a hash is
   only trusted while both still match. Hashing happens only in duplicate analysis (user-initiated).
10. **Database restore** is staged: validate backup → user confirms → marker file → applied at the next start before the
    database is opened, preserving the current database in `library/preserved/`. Never automatic.
11. **Diagnostics export** is redacted by default (paths replaced by placeholders, no file names, no contents); absolute
    paths only with an explicit opt-in. Never uploaded.

## Work order

1. Domain: `JobKind`, `JobPriority`, `JobResourceClass`, `JobTransitions`, `HealthStatus`, `BlobVerificationStatus`,
   `ActivityCategory`, `ActivityResult` (pinned values).
2. Migration 0004: `BackgroundJobs` columns, `JobErrors`, `ActivityLog` columns, `ManagedBlobs.verify_*`,
   `FileLocations.content_hash` (+ size/time stamps), `ImportJobs.background_job_id`, indexes.
3. Application ports + engine: `IJobStore`, `IJobHandler`, `JobContext`, `IJobScheduler`/`JobScheduler`, `RetryPolicy`,
   `IActivityLog`, `IIntegrityStore`, `IDatabaseHealth`, `IDuplicateCatalog`, `IDiagnosticsService`, `Redactor`.
4. Infrastructure: `SqliteJobStore`, `SqliteActivityLog`, `SqliteIntegrityStore`, `DatabaseHealthService`
   (quick/full/FK/migrations/backup validation/staged restore), `SqliteDuplicateCatalog`.
5. Storage: `BlobGate`, `ManagedBlobVerifier` + handler, import batch handler, duplicate analysis handler (hashing),
   temporary artifact scanner/cleaner. Indexing: scan handler. Infrastructure: database check, search rebuild handlers.
6. App: start scheduler after recovery, graceful stop; route scans/imports through jobs; pages: Background Tasks,
   Integrity Center, Duplicates, Activity, Recovery, Diagnostics; en-US + tr-TR strings.
7. Failure-injection tests (termination, races, retry exhaustion, disk full, ACLs, locked files, corruption, FK
   violations, offline volumes, same-size/different-content files, redaction, cleanup, backups, large streams).
8. Measurements, real-app verification (isolated data dir, synthetic files, process kill), docs, local commit.
