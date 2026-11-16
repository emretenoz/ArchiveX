-- ArchiveX library schema, version 4: background job engine, integrity results, activity history, content hashes
-- of referenced files. Additive only: no column, table or row from versions 1-3 is removed or reinterpreted.
-- BackgroundJobs, IntegrityChecks and ActivityLog were reserved by version 1; BackgroundJobs and IntegrityChecks were
-- never written before this version.

-- ---------------------------------------------------------------- Background jobs
-- job_type   : JobKind name (pinned by tests).
-- dedup_key  : at most one active (Pending/Running/Paused/Interrupted) job per key (partial unique index below).
-- checkpoint : small JSON written by the handler after each unit of work; a resumed job continues from it.
-- state_reason: human-readable explanation of the current state (why it is paused, interrupted, failed...).
ALTER TABLE BackgroundJobs ADD COLUMN priority         INTEGER NOT NULL DEFAULT 1 CHECK (priority BETWEEN 0 AND 2);
ALTER TABLE BackgroundJobs ADD COLUMN resource_class   INTEGER NOT NULL DEFAULT 0 CHECK (resource_class IN (0, 1));
ALTER TABLE BackgroundJobs ADD COLUMN dedup_key        TEXT;
-- subject: short display text (for example a folder name). Local data: omitted from diagnostic exports.
ALTER TABLE BackgroundJobs ADD COLUMN subject          TEXT;
ALTER TABLE BackgroundJobs ADD COLUMN checkpoint_json  TEXT;
ALTER TABLE BackgroundJobs ADD COLUMN result_json      TEXT;
ALTER TABLE BackgroundJobs ADD COLUMN state_reason     TEXT;
ALTER TABLE BackgroundJobs ADD COLUMN items_done       INTEGER NOT NULL DEFAULT 0 CHECK (items_done >= 0);
ALTER TABLE BackgroundJobs ADD COLUMN items_total      INTEGER CHECK (items_total IS NULL OR items_total >= 0);
ALTER TABLE BackgroundJobs ADD COLUMN bytes_done       INTEGER NOT NULL DEFAULT 0 CHECK (bytes_done >= 0);
ALTER TABLE BackgroundJobs ADD COLUMN bytes_total      INTEGER CHECK (bytes_total IS NULL OR bytes_total >= 0);
ALTER TABLE BackgroundJobs ADD COLUMN max_attempts     INTEGER NOT NULL DEFAULT 3 CHECK (max_attempts BETWEEN 1 AND 20);
ALTER TABLE BackgroundJobs ADD COLUMN next_attempt_utc INTEGER;
ALTER TABLE BackgroundJobs ADD COLUMN pause_requested  INTEGER NOT NULL DEFAULT 0 CHECK (pause_requested IN (0, 1));
ALTER TABLE BackgroundJobs ADD COLUMN cancel_requested INTEGER NOT NULL DEFAULT 0 CHECK (cancel_requested IN (0, 1));
ALTER TABLE BackgroundJobs ADD COLUMN updated_utc      INTEGER;
ALTER TABLE BackgroundJobs ADD COLUMN acknowledged_utc INTEGER;

CREATE UNIQUE INDEX UX_BackgroundJobs_Dedup ON BackgroundJobs (dedup_key)
    WHERE dedup_key IS NOT NULL AND state IN (0, 1, 2, 6);
CREATE INDEX IX_BackgroundJobs_Queue ON BackgroundJobs (state, priority DESC, created_utc, id);
CREATE INDEX IX_BackgroundJobs_Finished ON BackgroundJobs (finished_utc DESC, id) WHERE finished_utc IS NOT NULL;

-- Structured failure records (one per failed attempt or per failed unit inside a job).
CREATE TABLE JobErrors (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    job_id       TEXT    NOT NULL REFERENCES BackgroundJobs (id) ON DELETE CASCADE,
    attempt      INTEGER NOT NULL CHECK (attempt >= 0),
    occurred_utc INTEGER NOT NULL,
    -- 0 = transient (retried), 1 = permanent, 2 = item-level (the job continued)
    severity     INTEGER NOT NULL CHECK (severity BETWEEN 0 AND 2),
    code         TEXT    NOT NULL,
    message      TEXT    NOT NULL,
    target       TEXT
) STRICT;
CREATE INDEX IX_JobErrors_Job ON JobErrors (job_id, id);

-- Per-file import journal rows created by an import job point back to it (idempotent resume after a crash).
ALTER TABLE ImportJobs ADD COLUMN background_job_id TEXT REFERENCES BackgroundJobs (id) ON DELETE SET NULL;
CREATE INDEX IX_ImportJobs_BackgroundJob ON ImportJobs (background_job_id) WHERE background_job_id IS NOT NULL;

-- ---------------------------------------------------------------- Integrity results
-- last_verified_utc (version 1) stays "last successful verification"; these record the latest result of any kind.
ALTER TABLE ManagedBlobs ADD COLUMN verify_status    INTEGER NOT NULL DEFAULT 0 CHECK (verify_status BETWEEN 0 AND 6);
ALTER TABLE ManagedBlobs ADD COLUMN last_checked_utc INTEGER;
ALTER TABLE ManagedBlobs ADD COLUMN verify_detail    TEXT;
CREATE INDEX IX_ManagedBlobs_Verify ON ManagedBlobs (verify_status);
CREATE INDEX IX_ManagedBlobs_Size ON ManagedBlobs (size_bytes);

ALTER TABLE IntegrityChecks ADD COLUMN job_id      TEXT;
ALTER TABLE IntegrityChecks ADD COLUMN started_utc INTEGER;
CREATE INDEX IX_IntegrityChecks_Target ON IntegrityChecks (target_kind, checked_utc DESC, id DESC);

-- ---------------------------------------------------------------- Content hashes of referenced files
-- Only written by user-initiated duplicate analysis. A hash is valid only while the location's size and
-- last_write_utc still equal hashed_size / hashed_write_utc.
ALTER TABLE FileLocations ADD COLUMN content_hash     TEXT CHECK (content_hash IS NULL OR length(content_hash) = 64);
ALTER TABLE FileLocations ADD COLUMN hashed_size      INTEGER;
ALTER TABLE FileLocations ADD COLUMN hashed_write_utc INTEGER;
ALTER TABLE FileLocations ADD COLUMN hashed_utc       INTEGER;
CREATE INDEX IX_FileLocations_ContentHash ON FileLocations (content_hash) WHERE content_hash IS NOT NULL;
CREATE INDEX IX_FileLocations_RefSize ON FileLocations (size_bytes, id) WHERE kind = 2;

-- ---------------------------------------------------------------- Activity history
ALTER TABLE ActivityLog ADD COLUMN category INTEGER NOT NULL DEFAULT 0 CHECK (category BETWEEN 0 AND 10);
ALTER TABLE ActivityLog ADD COLUMN result   INTEGER NOT NULL DEFAULT 0 CHECK (result BETWEEN 0 AND 4);
ALTER TABLE ActivityLog ADD COLUMN job_id   TEXT;

UPDATE ActivityLog SET
    category = CASE
        WHEN kind LIKE 'import.%' THEN 3
        WHEN kind LIKE 'source.%' THEN 1
        WHEN kind LIKE 'vault.%' THEN 10
        WHEN kind LIKE 'item.%' THEN 9
        ELSE 0 END,
    result = CASE
        WHEN kind IN ('import.completed', 'source.registered', 'source.removed', 'vault.relocated') THEN 1
        WHEN kind = 'import.failed' THEN 3
        WHEN kind = 'import.cancelled' THEN 4
        WHEN kind = 'import.interrupted' THEN 2
        ELSE 0 END;

CREATE INDEX IX_ActivityLog_Category ON ActivityLog (category, id);
CREATE INDEX IX_ActivityLog_Result ON ActivityLog (result, id);
CREATE INDEX IX_ActivityLog_Job ON ActivityLog (job_id) WHERE job_id IS NOT NULL;
