-- ArchiveX library schema, version 9 (Phase 14, automation engine). Additive only: no column, table or row from versions 1-8 is
-- changed or removed. Rules change catalog metadata only (tags, manual collection membership, favorite); nothing here refers to a
-- file path, and no table may be read as an instruction to touch a file (ADR-112).
--
-- AutomationRules: user rules. definition_json is a versioned document (condition = the Phase 12 stored-filter format, actions =
-- pinned numeric kinds with target ids); a definition that cannot be read is shown as invalid and never runs. Rules start disabled.
CREATE TABLE AutomationRules (
    id              TEXT    NOT NULL PRIMARY KEY,
    name            TEXT    NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
    description     TEXT    CHECK (description IS NULL OR length(description) <= 1000),
    is_enabled      INTEGER NOT NULL DEFAULT 0 CHECK (is_enabled IN (0, 1)),
    sort_order      INTEGER NOT NULL,
    triggers        INTEGER NOT NULL DEFAULT 0 CHECK (triggers BETWEEN 0 AND 3),
    definition_json TEXT    NOT NULL CHECK (length(definition_json) <= 65536),
    version         INTEGER NOT NULL DEFAULT 1 CHECK (version >= 1),
    created_utc     INTEGER NOT NULL,
    modified_utc    INTEGER NOT NULL,
    enabled_utc     INTEGER
) STRICT;

CREATE INDEX IX_AutomationRules_Order ON AutomationRules (sort_order, id);

-- AutomationRuns: one row per dry run or real run. rules_json freezes the rules used (definitions, names, versions): a resumed run
-- uses exactly them, and history and undo survive editing or deleting a rule. trigger_key ("scan:<job>", "import:<job>") makes a
-- triggered run unique per event. cursor is the last item id whose batch was committed (moved in the same transaction as the
-- batch: a resumed run never applies an action twice). Counts only: no file names, paths or contents.
CREATE TABLE AutomationRuns (
    id               TEXT    NOT NULL PRIMARY KEY,
    mode             INTEGER NOT NULL CHECK (mode IN (0, 1)),
    trigger_kind     INTEGER NOT NULL CHECK (trigger_kind BETWEEN 0 AND 2),
    trigger_key      TEXT,
    trigger_job_id   TEXT,
    scope_source_id  TEXT,
    scope_import_job TEXT,
    rules_json       TEXT    NOT NULL,
    state            INTEGER NOT NULL DEFAULT 0 CHECK (state BETWEEN 0 AND 5),
    cursor           TEXT,
    next_seq         INTEGER NOT NULL DEFAULT 1,
    items_matched    INTEGER NOT NULL DEFAULT 0,
    changes          INTEGER NOT NULL DEFAULT 0,
    stale            INTEGER NOT NULL DEFAULT 0,
    satisfied        INTEGER NOT NULL DEFAULT 0,
    duplicates       INTEGER NOT NULL DEFAULT 0,
    invalid_targets  INTEGER NOT NULL DEFAULT 0,
    conflicts        INTEGER NOT NULL DEFAULT 0,
    error            TEXT    CHECK (error IS NULL OR length(error) <= 2000),
    revert_state     INTEGER NOT NULL DEFAULT 0 CHECK (revert_state BETWEEN 0 AND 3),
    reverted         INTEGER NOT NULL DEFAULT 0,
    kept_changed     INTEGER NOT NULL DEFAULT 0,
    kept_gone        INTEGER NOT NULL DEFAULT 0,
    preview_run_id   TEXT,
    matches_preview  INTEGER CHECK (matches_preview IS NULL OR matches_preview IN (0, 1)),
    job_id           TEXT,
    created_utc      INTEGER NOT NULL,
    started_utc      INTEGER,
    finished_utc     INTEGER,
    reverted_utc     INTEGER
) STRICT;

CREATE UNIQUE INDEX UX_AutomationRuns_Trigger ON AutomationRuns (trigger_key) WHERE trigger_key IS NOT NULL;
CREATE INDEX IX_AutomationRuns_Open ON AutomationRuns (state) WHERE state IN (0, 1, 5);

-- AutomationChanges: the journal. One row per planned (dry run), applied or stale (real run) change, written in the same
-- transaction as the change. before/after are the slot values (tag present, member, favorite); before_added_utc keeps a removed
-- membership's original time so undo restores it exactly. item_id and target_id have no foreign key on purpose: the journal
-- must outlive a deleted item, tag or collection (undo then reports the entry as kept, never fails).
CREATE TABLE AutomationChanges (
    run_id           TEXT    NOT NULL REFERENCES AutomationRuns (id) ON DELETE CASCADE,
    seq              INTEGER NOT NULL,
    item_id          TEXT    NOT NULL,
    rule_id          TEXT    NOT NULL,
    action           INTEGER NOT NULL CHECK (action BETWEEN 1 AND 6),
    target_id        TEXT,
    before_value     INTEGER NOT NULL CHECK (before_value IN (0, 1)),
    after_value      INTEGER NOT NULL CHECK (after_value IN (0, 1)),
    before_added_utc INTEGER,
    state            INTEGER NOT NULL CHECK (state BETWEEN 0 AND 5),
    PRIMARY KEY (run_id, seq)
) STRICT, WITHOUT ROWID;

CREATE INDEX IX_AutomationChanges_State ON AutomationChanges (run_id, state, seq);

-- AutomationConflicts: rules that wanted opposite values for the same slot of one item, and which one won (precedence). At most
-- 10,000 rows per run are kept; AutomationRuns.conflicts always has the exact count.
CREATE TABLE AutomationConflicts (
    run_id         TEXT    NOT NULL REFERENCES AutomationRuns (id) ON DELETE CASCADE,
    seq            INTEGER NOT NULL,
    item_id        TEXT    NOT NULL,
    slot           INTEGER NOT NULL CHECK (slot BETWEEN 0 AND 2),
    target_id      TEXT,
    winner_rule_id TEXT    NOT NULL,
    winner_action  INTEGER NOT NULL CHECK (winner_action BETWEEN 1 AND 6),
    loser_rule_id  TEXT    NOT NULL,
    loser_action   INTEGER NOT NULL CHECK (loser_action BETWEEN 1 AND 6),
    PRIMARY KEY (run_id, seq)
) STRICT, WITHOUT ROWID;

-- AutomationSchedules: scans ArchiveX starts by itself while it runs. Times are UTC milliseconds; time_of_day is local wall-clock
-- minutes (re-evaluated with the current time zone at every check). last_result is a short code ("queued:2;offline:1 ..."), never a path.
CREATE TABLE AutomationSchedules (
    id             TEXT    NOT NULL PRIMARY KEY,
    kind           INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 3),
    interval_min   INTEGER NOT NULL DEFAULT 60 CHECK (interval_min BETWEEN 15 AND 10080),
    time_of_day    INTEGER NOT NULL DEFAULT 0 CHECK (time_of_day BETWEEN 0 AND 1439),
    days           INTEGER NOT NULL DEFAULT 127 CHECK (days BETWEEN 0 AND 127),
    source_id      TEXT,
    is_enabled     INTEGER NOT NULL DEFAULT 0 CHECK (is_enabled IN (0, 1)),
    created_utc    INTEGER NOT NULL,
    modified_utc   INTEGER NOT NULL,
    last_run_utc   INTEGER,
    last_result    TEXT    CHECK (last_result IS NULL OR length(last_result) <= 200)
) STRICT;
