# Backup and recovery

Status: Phase 10 (Reliability and recovery 2.0), 2026-11-17. Decisions: ADR-074 … ADR-080 (`docs/DECISIONS.md`). Commit-point
inventory: `docs/ARCHITECTURE.md` §11.9.

ArchiveX is designed so that a crash, a full drive or a damaged file does not silently lose or change your data, and so that it
says plainly what it could and could not recover. It cannot promise that data can never be lost: a failing drive, files that
were deleted or are unreachable, and damage that happened before the last good backup can make recovery impossible.

## 1. What a backup contains

| Kind | Contains | Does **not** contain | Where |
|---|---|---|---|
| **Catalog backup** (database backup) | The library database: items, file locations, managed-blob records, tags, collections, smart-collection filters, metadata (incl. extracted document text and, since Phase 13, media-analysis records — with GPS coordinates only if you chose to store them), settings stored in the library, job/activity/integrity history | The bytes of any file — neither files in the managed vault nor files in your referenced folders; `settings.json`; logs; the thumbnail cache | `<data>\library\backups\archivex-v<schema>-<reason>-<UTC>.db` + `.db.manifest.json` |
| **Vault content** | — (no full archive backup exists in ArchiveX) | — | Your own copy of the vault folder (`<data>\vault` or the folder you chose), made with a backup tool you trust |

A catalog backup lets you return the catalog to an earlier state. It cannot bring back a file whose bytes are gone. For managed
(vault) files, keep your own copy of the vault folder; ArchiveX can then put individual damaged or missing vault files back
from that copy (§6). A **full archive backup** (catalog + vault bytes in one operation) is out of scope for Phase 10 (§10).

### 1.1 Backup files
- `*.db` — a single self-contained SQLite file (rollback-journal mode; no `-wal`/`-shm` companions).
- `*.db.manifest.json` — format 1: `content = "archivex-catalog-database"`, `includesFileContent = false`, file name, SHA-256,
  size, schema version, ArchiveX version, origin (`Manual`, `BeforeMigration`, `BeforeIndexRebuild`, `BeforeRestore`), created
  time, validation time (null when written but not validated, e.g. before a migration) and row counts. A manifest is used only
  when it names the file it sits next to and its size still matches; it never makes a backup restorable on its own.
- `*.db.partial` — a backup being written. Never listed, never restorable; one left by a killed process is removed by the
  next backup.

## 2. Creating a backup

Recovery page → **Create backup** (progress bar, **Cancel**). Backups are also written automatically before every schema
migration, before a search-index rebuild, and as a safety copy before a scheduled restore. Steps (ADR-074):

1. SQLite's online backup API copies the live database page by page (1024 pages per step: bounded memory, cancellable, correct
   with WAL — copying the `.db` file alone would miss committed transactions still in the WAL) into `<name>.db.partial`.
2. The copy is switched to rollback-journal mode and flushed to disk.
3. It is validated read-only: `integrity_check`, `foreign_key_check`, ArchiveX migration history and checksums against this
   build, schema not newer than this build, row counts, SHA-256.
4. Only a copy that validated is renamed to `<name>.db` (never over an existing file) and described by its manifest.

Cancelled, failed (e.g. disk full) or interrupted backups leave **no** backup; the attempt is recorded in Activity
(`database.backup.cancelled`, `database.backup.failed`, `database.backup.invalid`).

## 3. Inventory and validation

The Recovery page lists every regular `.db` file of the backups folder (links and partial files are never listed), newest
first, with size, age, origin, status and schema:

| Status | Meaning |
|---|---|
| verified | its manifest records a successful validation and the size still matches |
| not verified yet | written but never validated (pre-migration backups), or a backup without a manifest (older ArchiveX, or placed by you) |
| changed since it was written | the file size no longer matches its manifest |
| needs a newer ArchiveX | its schema is newer than this build supports |
| failed verification | the last validation in this session failed |

The newest verified backup is marked **protected**. Listing never reads or hashes a backup; **Validate** does (and records a
successful validation of a pre-migration backup in its manifest).

## 4. Restoring the catalog

Restore is staged and reversible (ADR-050, extended by ADR-075):

1. **Preview** — the backup is validated now and compared with the current catalog: counts of both, whether it will be
   upgraded after the restore (older schema), and notes such as "the backup holds fewer items", "files imported into the vault
   after the backup stay in the vault and are reported as unregistered", "the current database cannot be read". Backups with a
   newer schema are refused.
2. **Confirmation** — a consequential dialog (default: Cancel) lists the consequences and states that a database backup
   restores the catalog only.
3. **Safety backup** — when the current database is open, a verified backup of it is written first (origin `BeforeRestore`).
4. **Scheduled** — `library\restore-pending.json` (backup path + SHA-256). Nothing changes while ArchiveX runs.
5. **At the next start**, before anything opens the database: the marker is re-checked (a regular `.db` file in the real backups
   folder, same SHA-256, `integrity_check`, migration history this build can open — ArchiveX may have been replaced by an older
   build meanwhile); `library\restore-journal.json` is written; the current `.db`/`-wal`/`-shm` are **moved** to
   `library\preserved\before-restore-<UTC>\`; the backup is copied in under `archivex.db.restoring`, flushed, verified and renamed
   into place. An error **before** that rename puts the moved files back and removes the temporary copy. The rename is the point
   of no return: once the restored copy is the live database the restore stands, and an error while the journal or the outcome
   file is updated (a full drive, for example) is only logged — the previous database's `-wal`/`-shm` are never moved back next
   to a different database file (independent audit, AUD-001). The marker is removed in every case (no restore loop).
6. **After the restore** the database is opened (and migrated if needed, with its own backup first), and the catalog is compared
   with storage in the background (§5). The Recovery page shows the outcome.

The previous database is never deleted by ArchiveX; delete `library\preserved\…` yourself when you no longer need it.

### 4.1 A restore that was interrupted
If ArchiveX is killed during step 5, the next start resolves the restore from the journal and the files actually present
**before** anything else may create a database:

| Evidence at the next start | Decision |
|---|---|
| Journal says committed | finished (success) |
| Live database present, original not moved yet | nothing had changed: current database kept |
| Live database present, original in `preserved\…` (renamed but journal not updated) | the restored copy is verified: kept if it verifies; otherwise set aside as `failed-restore-archivex.db` and the original goes back |
| Live database missing | the original files are moved back from `preserved\…` |
| Journal unreadable or naming anything but an ArchiveX `before-restore-<UTC>` folder | nothing is moved; if the live database is missing the library stays **closed** |

"The library stays closed" means ArchiveX shows the explanation and does not create a new, empty database. To recover by hand:
close ArchiveX, move `archivex.db` (and `-wal`/`-shm` if present) from the newest `library\preserved\before-restore-*` folder
back into `library\`, delete `library\restore-journal.json`, start ArchiveX.

## 5. Damaged databases

ADR-076. A damaged database is never written to — not by ArchiveX's migrations, not by its jobs, not even to record a check
result.

- **Every start** runs a cheap probe that never writes: file header, page count against the file size, a read of the schema.
- **A deep check** (`quick_check`, or `integrity_check` after a full-check finding) runs at start-up only when there is a reason:
  the previous session did not end cleanly (`library\session.json` was left behind — crash, kill, power loss) or an earlier
  check recorded damage (`library\database-health.json`). After a clean shutdown the start-up cost is unchanged; the daily
  maintenance quick check still runs in the background.
- **Damage found** (start-up probe or a later check): the record is written next to the database; at start-up the library stays
  closed with the explanation; the Recovery page offers **Restore newest verified backup…** — the restore moves the damaged
  file to `preserved\…` unchanged, for forensic recovery — or, if no backup exists, **Keep using it anyway…**, which first
  copies the damaged files to `library\preserved\damaged-<UTC>\` and then opens the library at the next start (checks keep
  reporting the damage).
- A damage record that a later deep check does not confirm is cleared (logged).
- Logical problems (foreign-key violations, a damaged search index) are reported in the Integrity Center but do not close the
  library; the search index can be rebuilt (verified backup first). Nothing is ever repaired automatically.
- A WAL file with torn or garbage frames is harmless: SQLite checks frame checksums and ignores invalid frames (tested). Data
  committed in frames that are lost with the WAL file itself cannot be recovered.

## 6. Restoring vault files from your copy

Recovery → **Restore vault files from a copy…** → pick the folder that holds your copy (a backup of the vault folder, or a folder
with the original files). ADR-079:

- Targets: registered blobs whose vault file is missing now, or whose last verification found different bytes.
- The folder is searched recursively, read-only; links are not followed; up to 2,000,000 files.
- Candidates are matched by size, then hashed; a file is used only when its SHA-256 equals the blob's address, and the staged
  copy is re-read and hashed again before it is put in place. A damaged blob being replaced goes to `vault\quarantine\`.
- Blobs without a matching copy are reported as **not recoverable from that folder**. A full vault drive stops the job.

## 7. Retention

ADR-078. **Off by default**: every backup is kept. Choosing "keep the newest N ArchiveX backups" only changes what **Clean up old
backups…** proposes; nothing is deleted automatically. The cleanup:

- lists exactly the files it would delete and needs a confirmation (default: Cancel);
- never proposes the newest verified backup, backups without an ArchiveX manifest (placed or kept by you), backups that changed,
  failed validation or need a newer ArchiveX, or the backup of a scheduled restore — and proposes nothing while no verified
  backup exists;
- re-plans at deletion time, re-validates the protected backup (bytes as in its manifest, integrity, history) and deletes
  nothing if it no longer validates, so at least one known-good backup remains;
- deletes by handle inside the real backups folder only (never through a link).

## 8. Interrupted operations, storage failures and crashes

| Situation | What happens |
|---|---|
| Killed during an import copy | staging copy removed at the next start, import marked Interrupted (re-import offered); original untouched |
| Killed after the vault copy was finalized, before the catalog commit | the verified copy stays in the vault and is reused by the next import of the file (no duplicate); reported as unregistered until then |
| Killed between catalog commits | every committed transaction survives (`synchronous=FULL`, WAL); the next start runs the deep check |
| Vault drive full during a copy | partial copy removed; batch stops; disk full is never retried automatically |
| Database drive full (`SQLITE_FULL`) | the transaction is rolled back (catalog unchanged); reported as "the drive that holds the library database is full" |
| Source file unreadable or drive removed mid-copy | import fails with an explanation; nothing left behind; "device not ready" is treated as transient |
| Locked source | the import fails with an explanation (retry later) |
| Failed flush or rename into the vault | import fails; only the staging file is removed; nothing else in the vault is deleted |
| Folder of a referenced source unreachable | items become Offline (drive absent, share silent, other device at the path) or Inaccessible (access denied); Missing only when the registered drive answers without the folder (Phase 15, ADR-108); never deleted; the restore comparison counts them as "not reachable now" (bounded check) |
| Killed during a scan (Phase 15) | the scan job resumes from its last checkpoint with the same scan number; nothing is redone or marked missing early (process-kill tested) |
| Killed during a drive-letter path rewrite (Phase 15) | the next scan finishes the rewrite (rows still under the old root are found by key range); no item is duplicated |
| Killed while removing a folder with items (Phase 15) | the removal job resumes; items move to Trash only once; files untouched |
| Killed during a backup | only a `.partial` file remains; never offered; removed by the next backup |
| Killed during a restore | resolved at the next start (§4.1) |
| Killed during thumbnail generation | entries are written to a temporary name and renamed; stray temporary files are removed (Phase 5) |
| Killed during vault verification | resumes from its checkpoint (Phase 6) |
| Repeated recovery | idempotent: a second recovery changes nothing (tested) |

## 9. Compatibility

- Phase 10 adds **no schema change** (schema 5, migrations 0001–0005 unchanged). All new state lives in files next to the
  database (`session.json`, `database-health.json`, `restore-journal.json`, manifests) and in the existing `Settings` table
  (`backup.retention.keep_newest`). Libraries and backups from Phases 7–9 open and restore unchanged; backups without manifests
  are listed as "not verified yet" and validated on demand.
- A backup is restorable by this build when its migration history matches the shipped scripts (checksums) and its schema is not
  newer; an older schema is upgraded after the restore (with a pre-migration backup). Newer schemas are refused — at preview,
  at scheduling and again at the start that would apply it.
- The data-compatibility record (ADR-056) still runs first: data written by a newer ArchiveX is not opened and a scheduled
  restore is not applied.
- `JobKind.BlobRestore = 8` is appended; existing persisted values are unchanged. An older build that meets such a job marks it
  Failed ("no handler"), as for any unknown kind.
- No application version change is required by Phase 10 itself (no schema or data-format change). The open item "version bump
  for the schema-5 release" (Phase 8) is unchanged: it must happen before any package is distributed.

- Phase 13 (schema 7, migration 0007, additive): a backup made by an earlier schema restores into this build and is upgraded after
  the restore (pre-migration backup first); its items then show as "not analysed yet" and are analysed again in the background. A
  schema-7 backup is refused by schema-6 builds. `JobKind.MediaAnalysis = 10` is appended (older builds mark such a job Failed,
  "no handler"). Restoring a backup brings back the media records (and any coordinates) it contained.

## 10. Guarantees and limitations

What the tests show (§11): every inventoried commit point leaves `integrity_check` and `foreign_key_check` clean and the journals
resolved after a kill; recovery is idempotent; disk full at each write stage leaves no partial blob and a rolled-back catalog; a
damaged database is detected at start-up after an unexpected end, left byte-for-byte untouched, and restored from a verified
backup; retention never removes the newest verified backup; a blob from a user copy is accepted only after SHA-256 verification.

Limitations:
- **Process kill ≠ power loss.** Tests terminate processes; the OS still writes its cache to disk. After a power cut, durability
  depends on the drive honouring flushes (`synchronous=FULL` and `FlushFileBuffers` are used); drives that lie about flushing
  can lose recent transactions or damage the file. Not tested (no fault-injecting storage available).
- Hidden damage after a **clean** shutdown is found by the daily background quick check (or a manual check), not at start-up.
- A catalog backup does not contain file bytes; there is no full archive backup, no scheduled automatic backup (optional item of
  the milestone, not done), no off-site copy and no file version history.
- A damaged backup can only be detected, not repaired. A backup is as old as its creation time: work after it is not in it.
- Restoring individual catalog records (rather than the whole catalog) is not supported.
- Real disk-full on the system drive was never produced; disk full is injected deterministically (SQLite `max_page_count`,
  failing streams).
- Thumbnail-cache write failures are handled in code (temporary file removed, treated as "not cached") but have no dedicated
  fault-injection test.
- The deep start-up check after a crash takes about 0.3 s per 100,000 items (≈3 s at 1,000,000, measured in Phase 6).

## 11. Test evidence

Ordinary suite (every build): `BackupRestoreTests`, `StartupIntegrityTests`, `StorageFailureTests`, `BlobRestoreTests`,
`ProcessKillTests` (real `Process.Kill` of `tests\Helpers\ArchiveX.CrashHelper`), `RecoverySecurityTests`, plus the Phase 6
`TerminationRecoveryTests` and `DatabaseHealthTests` and the Phase 9 security suite. Opt-in endurance (`ARCHIVEX_STRESS=1`,
`ARCHIVEX_RECOVERY_CYCLES`, default 25): `RecoveryEnduranceTests`. Results of the Phase 10 runs: `docs/PROGRESS.md`.

## 12. Deferred

Scheduled automatic backups; full archive (catalog + vault) backup and verified vault export; restoring backups from outside the
backups folder (import a backup file); per-record restore; power-loss testing on fault-injecting storage; a thumbnail-cache
disk-full test.

## 13. Multi-storage and restore (Phase 15)

- A backup is still **catalog only**: it never contains files from the vault, from any referenced folder, removable drive or
  network share. The Recovery page and this document say so; nothing in Phase 15 changes that.
- A restored catalog keeps every folder's recorded identity (schema 8 columns are part of the database). After the restart each
  folder is checked like at any start: a disconnected USB drive, a missing vault drive or a silent share shows as offline/unreachable,
  its items stay in the catalog with their metadata, and nothing is written to any drive.
- A drive whose letter changed since the backup is found and re-associated only when its identity is verified; otherwise the user is
  asked. A different device at the old letter is never scanned (identity mismatch).
- A backup taken before schema 8 restores into a build of this phase and is upgraded by the normal migration (with its pre-migration
  backup); its folders adopt their identity at the first check.

## 14. Device sync and transfers (Phase 16)

* **Backups** contain the catalog including the schema-10 sync tables (bases, tombstones, imports, transfer journal) — not the device
  folder (`<data>\device\`: identity, LAN key, pairings), not packages and not transferred files. Restoring a backup therefore never brings
  back an old identity or a revoked pairing; it can bring back older sync bases, which only makes the next import more conservative
  (more conflicts, never silent changes).
* **Interrupted import apply** (crash, cancel, disk full): every batch of 500 records was one transaction with the import cursor. At
  start-up an import left *applying* becomes *interrupted*; *Continue* applies the rest from the cursor with the same decisions (tested by
  killing the apply after the second batch and comparing with an uninterrupted import).
* **Interrupted transfer**: received bytes stay in `<destination>\.archivex-incoming-<id>\` and are never shown as files. At start-up,
  files whose bytes were verified are verified again, moved into place (without replacing anything) and recorded; files already moved are
  recorded if their hash still matches. Everything else resumes when the sender offers the same transfer again and the user approves; or
  *Discard partial files* removes the staged data. Tested by "killing" the receiver at each stage (transferring, received, verified,
  finalized, registered).
* **Export**: a failed or cancelled export leaves no file (temporary file next to the destination, removed; the destination is replaced
  only after a successful read-back).
* A copy of the data folder on another PC needs a new device identity there before it can sync (DEVICE_SYNC.md §1).

## 15. File operations and recovery (Phase 19)

An interrupted file operation is recovered from its own journal (FILE_OPERATIONS §9), not from a backup: Resume or Roll back on the
Operations page. Catalog backups include the journal tables. Restoring a backup taken **before** a move puts the catalog back at the old
paths while the files stay where the move put them; the next scan of both folders then reports the old paths Missing and catalogues the
new paths as new items (their tags and collections are not carried over). Restore therefore warns nothing new here, but this is why
ArchiveX does not offer "undo by restore". Files sent to the Recycle Bin by a move or clean-up are restored from the Windows Recycle Bin.

## Check #2 remediation (2026-11-28)
- **Restored approvals do not run by themselves (CHECK2-033):** during a restore, file-operation jobs that were approved but still
  Pending in the backup are set to Interrupted in the restored copy before it is verified and put in place. They wait on the Operations
  page for Resume (every file checked again first) or Roll back. Other jobs are unaffected.
- **ArchiveX Trash (CHECK2-001, ADR-156):** trashed items are listed on the Trash page and restored from there (catalog only). Adding a
  removed folder again restores the items its removal trashed.
See [CHECK_2_REMEDIATION.md](audits/CHECK_2_REMEDIATION.md).

### Round 2 (2026-11-28)
- **Missing database (CHECK2-035, AUD-028):** a missing or empty database file opens a new library only when no data-version marker and
  no database backup show that a library existed; otherwise Recovery offers the backups, and accepting there starts an empty library on
  purpose.
- **Migrations:** an invalid history row is a schema error; each migration runs `foreign_key_check` before commit; after a failed
  migration the earlier pre-migration backup is reused while the database is unchanged; WAL size limited to 64 MiB.
- **Jobs (CHECK2-036):** a cancel or pause asked by the user wins over a failure while stopping.
