-- ArchiveX library schema, version 11 (Phase 17, plugin architecture). Additive only: no column, table or row from versions 1-10 is
-- changed or removed, and no existing value is reinterpreted. The catalog holds only what plugins *produced* (labels, ADR-135); which
-- plugins are installed, enabled or granted lives in plugins\registry.json outside the catalog and its backups (ADR-134), so restoring a
-- backup never re-enables a plugin or re-grants a permission. Nothing here references plugin code; a catalog whose plugins are gone
-- opens and works exactly as before (the labels are then shown with the plugin id they came from, or deleted with the plugin's data).
--
-- A classifier run writes its labels under a pending run (state 0). Completing the run is one transaction: the run becomes the plugin's
-- current run (state 1) and the previous current run is deleted (its labels with it, by cascade). A failed, cancelled or interrupted run
-- is deleted with its labels, so visible labels always come from one complete run.

CREATE TABLE PluginLabelRuns (
    run_id       TEXT    NOT NULL PRIMARY KEY,
    plugin_id    TEXT    NOT NULL CHECK (length(plugin_id) BETWEEN 3 AND 64),
    state        INTEGER NOT NULL CHECK (state IN (0, 1)),
    started_utc  INTEGER NOT NULL,
    finished_utc INTEGER
) STRICT;

CREATE UNIQUE INDEX UX_PluginLabelRuns_Current ON PluginLabelRuns (plugin_id) WHERE state = 1;

CREATE TABLE PluginLabels (
    run_id  TEXT NOT NULL REFERENCES PluginLabelRuns (run_id) ON DELETE CASCADE,
    item_id TEXT NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    label   TEXT NOT NULL CHECK (length(label) BETWEEN 1 AND 64),
    PRIMARY KEY (run_id, item_id, label)
) STRICT, WITHOUT ROWID;

CREATE INDEX IX_PluginLabels_Item ON PluginLabels (item_id);
