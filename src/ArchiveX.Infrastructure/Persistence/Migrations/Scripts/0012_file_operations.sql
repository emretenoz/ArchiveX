-- ArchiveX library schema, version 12 (Phase 19, advanced file operations; ADR-143 … ADR-148). Additive only: no column, table or row
-- from versions 1-11 is changed or removed, and no existing value is reinterpreted.
--
-- A file operation is a plan the user previewed and approved (FileOperations) plus one journal row per file (FileOperationItems).
-- The rows are written when the plan is made, so the preview the user approves is exactly the list the job executes. Each row records
-- the facts the planner saw (size, write time, file id of the source; the final destination name) and the durable step it reached;
-- the job compares the disk with those facts before every change, and a restart resumes or rolls back from the step.
--
-- There are deliberately no foreign keys to LibraryItems, FileLocations or Sources: an item or source removed later must not delete
-- the record of what was done to its files, and the journal must never block a catalog change. Paths are stored because the job needs
-- them; the catalog already holds the same paths. Nothing here is exported by Device Sync (portable packages list their own tables).

CREATE TABLE FileOperations (
    id               TEXT    NOT NULL PRIMARY KEY,
    kind             INTEGER NOT NULL CHECK (kind IN (1, 2, 3)),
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
    summary_json     TEXT
) STRICT;

CREATE INDEX IX_FileOperations_Created ON FileOperations (created_utc DESC);

CREATE TABLE FileOperationItems (
    operation_id     TEXT    NOT NULL REFERENCES FileOperations (id) ON DELETE CASCADE,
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
    PRIMARY KEY (operation_id, seq)
) STRICT, WITHOUT ROWID;

-- The job walks unfinished rows in order; the result view counts outcomes.
CREATE INDEX IX_FileOperationItems_Outcome ON FileOperationItems (operation_id, outcome, seq);
