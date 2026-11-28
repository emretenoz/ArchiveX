-- ArchiveX library schema, version 13 (Phase 20, power tools; ADR-151 … ADR-154). Only the two Phase 19 journal tables change; no
-- catalog, organization, media, automation, sync or plugin table is touched, and no stored value is reinterpreted.
--
-- Why a rebuild: the kind CHECK of FileOperations (schema 12) allows only 1-3, and SQLite cannot alter a CHECK. Migrations run with
-- foreign keys on and inside one transaction, and FileOperationItems references FileOperations with ON DELETE CASCADE, so dropping the
-- old parent first would delete every journal row. The new tables are therefore created and filled first, the old child is dropped
-- before the old parent, and the new tables are renamed into place (SQLite rewrites the child's foreign key to the new name).
--
-- New:
--   FileOperations.kind 4 (bulk rename) and 5 (undo; an undo of an undo is redo).
--   FileOperations.reverses_operation_id: the operation an undo reverses. At most one live (not discarded) undo per operation (unique
--     index), so two undos of the same operation can never both run. Only undo operations carry it (CHECK).
--   FileOperationItems.destination_source_id: the registered folder a row's file lands in. Phase 19 plans had one destination per
--     operation (FileOperations.destination_source_id, still used when this column is NULL); renames and undos have one per row.

CREATE TABLE FileOperations_v13 (
    id               TEXT    NOT NULL PRIMARY KEY,
    kind             INTEGER NOT NULL CHECK (kind IN (1, 2, 3, 4, 5)),
    state            INTEGER NOT NULL CHECK (state IN (0, 1, 2, 3)),
    conflict_policy  INTEGER NOT NULL CHECK (conflict_policy IN (0, 1)),
    destination      TEXT,
    destination_source_id TEXT,
    item_count       INTEGER NOT NULL CHECK (item_count >= 0),
    bytes_planned    INTEGER NOT NULL DEFAULT 0 CHECK (bytes_planned >= 0),
    created_utc      INTEGER NOT NULL,
    approved_utc     INTEGER,
    finished_utc     INTEGER,
    job_id           TEXT,
    rollback_requested INTEGER NOT NULL DEFAULT 0 CHECK (rollback_requested IN (0, 1)),
    summary_json     TEXT,
    reverses_operation_id TEXT CHECK (reverses_operation_id IS NULL OR kind = 5),
    CHECK (kind <> 5 OR reverses_operation_id IS NOT NULL)
) STRICT;

INSERT INTO FileOperations_v13 (id, kind, state, conflict_policy, destination, destination_source_id, item_count, bytes_planned, created_utc,
    approved_utc, finished_utc, job_id, rollback_requested, summary_json)
SELECT id, kind, state, conflict_policy, destination, destination_source_id, item_count, bytes_planned, created_utc,
    approved_utc, finished_utc, job_id, rollback_requested, summary_json
FROM FileOperations;

CREATE TABLE FileOperationItems_v13 (
    operation_id     TEXT    NOT NULL REFERENCES FileOperations_v13 (id) ON DELETE CASCADE,
    seq              INTEGER NOT NULL CHECK (seq >= 0),
    item_id          TEXT,
    location_id      TEXT,
    display_name     TEXT    NOT NULL,
    action           INTEGER NOT NULL CHECK (action BETWEEN 0 AND 4),
    planned_issue    INTEGER NOT NULL DEFAULT 0,
    renamed          INTEGER NOT NULL DEFAULT 0 CHECK (renamed IN (0, 1)),
    source_path      TEXT,
    source_source_id TEXT,
    source_size      INTEGER,
    source_write_utc INTEGER,
    source_file_id   TEXT,
    source_volume_serial INTEGER,
    destination_path TEXT,
    keep_path        TEXT,
    expected_hash    TEXT    CHECK (expected_hash IS NULL OR length(expected_hash) = 64),
    step             INTEGER NOT NULL DEFAULT 0 CHECK (step BETWEEN 0 AND 4),
    content_hash     TEXT    CHECK (content_hash IS NULL OR length(content_hash) = 64),
    destination_file_id TEXT,
    outcome          INTEGER NOT NULL DEFAULT 0 CHECK (outcome BETWEEN 0 AND 7),
    issue            INTEGER NOT NULL DEFAULT 0,
    detail           TEXT    CHECK (detail IS NULL OR length(detail) <= 1000),
    finished_utc     INTEGER,
    destination_source_id TEXT,
    PRIMARY KEY (operation_id, seq)
) STRICT, WITHOUT ROWID;

INSERT INTO FileOperationItems_v13 (operation_id, seq, item_id, location_id, display_name, action, planned_issue, renamed, source_path,
    source_source_id, source_size, source_write_utc, source_file_id, source_volume_serial, destination_path, keep_path, expected_hash, step,
    content_hash, destination_file_id, outcome, issue, detail, finished_utc)
SELECT operation_id, seq, item_id, location_id, display_name, action, planned_issue, renamed, source_path,
    source_source_id, source_size, source_write_utc, source_file_id, source_volume_serial, destination_path, keep_path, expected_hash, step,
    content_hash, destination_file_id, outcome, issue, detail, finished_utc
FROM FileOperationItems;

DROP TABLE FileOperationItems;
DROP TABLE FileOperations;

ALTER TABLE FileOperations_v13 RENAME TO FileOperations;
ALTER TABLE FileOperationItems_v13 RENAME TO FileOperationItems;

CREATE INDEX IX_FileOperations_Created ON FileOperations (created_utc DESC);
CREATE UNIQUE INDEX UX_FileOperations_Reverses ON FileOperations (reverses_operation_id) WHERE reverses_operation_id IS NOT NULL AND state <> 3;
CREATE INDEX IX_FileOperationItems_Outcome ON FileOperationItems (operation_id, outcome, seq);
