-- ArchiveX library schema, version 15 (Check #2 remediation, CHECK2-007, ADR-161). Additive only: one new table and one new column
-- with a default; no existing table, column or stored value changes.
--
-- Why: the import review showed counts of the changes an import would make, never the values. The analysis now records every change
-- it would apply without a conflict (field updates, merges, new records and deletions), with the current and the incoming value as
-- the review shows them and the hashes of both. Applying changes a field only when exactly that change (same local value, same
-- incoming value) is in this list; anything else is "changed since the review" and left alone. review_revision grows with every
-- analysis, so a review screen showing an older analysis cannot apply the newer one.
ALTER TABLE SyncImports ADD COLUMN review_revision INTEGER NOT NULL DEFAULT 0;

-- kind: 0 = update a field, 1 = merge a set, 2 = create a record, 3 = delete (move items to the Trash) a record.
-- local_text / incoming_text: display text (at most 500 characters plus an ellipsis), like SyncImportConflicts.
CREATE TABLE SyncImportChanges (
    import_id     TEXT    NOT NULL REFERENCES SyncImports (id) ON DELETE CASCADE,
    seq           INTEGER NOT NULL,
    record_key    TEXT    NOT NULL,
    field         INTEGER NOT NULL CHECK (field BETWEEN 0 AND 9),
    kind          INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 9),
    label         TEXT,
    local_text    TEXT,
    incoming_text TEXT,
    local_hash    TEXT    NOT NULL,
    incoming_hash TEXT    NOT NULL,
    PRIMARY KEY (import_id, seq)
) STRICT, WITHOUT ROWID;

CREATE UNIQUE INDEX UX_SyncImportChanges_Record ON SyncImportChanges (import_id, record_key, field);
