-- ArchiveX library schema, version 14 (Check #2 remediation, CHECK2-007, ADR-159). Additive only: two new tables, no existing table,
-- column or stored value changes.
--
-- Why: an imported metadata package carries the exporter's "last agreed" values (bases). A local value that equals such a base counted as
-- unchanged since an agreement, so a package could name the current local value as its base and overwrite it without a conflict. A
-- package base may now vouch for a local value only when this catalog itself exported exactly that value: the ledger records, per item,
-- the values of the last export that was completed (written, read back and moved into place).
--
-- SyncExportStaging holds the values of an export while it is being written (in batches, so memory stays bounded); they are promoted to
-- SyncExportLedger in one transaction only after the package file is in place, and deleted when the export fails. Rows left by a crash
-- are never read and are removed by the next export.
CREATE TABLE SyncExportLedger (
    item_id      TEXT    NOT NULL PRIMARY KEY REFERENCES LibraryItems (id) ON DELETE CASCADE,
    name_hash    TEXT,
    desc_hash    TEXT,
    favorite     INTEGER CHECK (favorite IS NULL OR favorite IN (0, 1)),
    tags         TEXT,
    collections  TEXT,
    package_id   TEXT    NOT NULL,
    exported_utc INTEGER NOT NULL
) STRICT, WITHOUT ROWID;

CREATE TABLE SyncExportStaging (
    export_id    TEXT    NOT NULL,
    item_id      TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    name_hash    TEXT,
    desc_hash    TEXT,
    favorite     INTEGER CHECK (favorite IS NULL OR favorite IN (0, 1)),
    tags         TEXT,
    collections  TEXT,
    staged_utc   INTEGER NOT NULL,
    PRIMARY KEY (export_id, item_id)
) STRICT, WITHOUT ROWID;

CREATE INDEX IX_SyncExportStaging_Item ON SyncExportStaging (item_id);
