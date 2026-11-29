-- ArchiveX library schema, version 16 (Check #2 final re-audit, RA-03 / CHECK2-007 residual, ADR-163). Additive only: three new
-- tables, two triggers and one new column with a default; no existing table, column or stored value changes.
--
-- Why: the base of a field (the value this catalog last agreed on) was one row per item, whoever it was agreed with. A package from
-- device X that merely repeated the current value moved it, and a package from device Y could then take a new value without a
-- conflict; likewise the export ledger said "this catalog exported that value", not to whom. An agreement is now kept per peer
-- device: a package from X compares against the bases agreed with X and the exports delivered to X, and nothing else.
--
-- SyncPeerItemState / SyncPeerObjectState: the per-peer bases. They start as a copy of the existing bases, each under the device that
-- set it (origin), which is exactly the device it was agreed with. SyncItemState / SyncObjectState stay as they are: the newest
-- agreement with any device, which an export reports to the other side as its base (that side never trusts it alone).
-- details_hash: hash of the placeholder details (folder-relative locations, media facts, extracted text) last taken from that peer for
-- an item without a copy here, so an unchanged repeat is not listed in the review again.
CREATE TABLE SyncPeerItemState (
    item_id      TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    peer         TEXT    NOT NULL,
    name_hash    TEXT,
    desc_hash    TEXT,
    favorite     INTEGER CHECK (favorite IS NULL OR favorite IN (0, 1)),
    tags         TEXT,
    collections  TEXT,
    details_hash TEXT,
    origin_seq   INTEGER NOT NULL,
    seen         TEXT,
    synced_utc   INTEGER NOT NULL,
    PRIMARY KEY (item_id, peer)
) STRICT, WITHOUT ROWID;

INSERT INTO SyncPeerItemState (item_id, peer, name_hash, desc_hash, favorite, tags, collections, details_hash, origin_seq, seen, synced_utc)
SELECT item_id, origin, name_hash, desc_hash, favorite, tags, collections, NULL, origin_seq, seen, synced_utc FROM SyncItemState;

CREATE TABLE SyncPeerObjectState (
    record_key TEXT    NOT NULL,
    peer       TEXT    NOT NULL,
    hash       TEXT    NOT NULL,
    origin_seq INTEGER NOT NULL,
    synced_utc INTEGER NOT NULL,
    PRIMARY KEY (record_key, peer)
) STRICT, WITHOUT ROWID;

INSERT INTO SyncPeerObjectState (record_key, peer, hash, origin_seq, synced_utc)
SELECT record_key, origin, hash, origin_seq, synced_utc FROM SyncObjectState;

CREATE TRIGGER TR_Sync_TagDeletedPeerBases AFTER DELETE ON Tags
BEGIN
    DELETE FROM SyncPeerObjectState WHERE record_key = 't:' || OLD.id;
END;

CREATE TRIGGER TR_Sync_CollectionDeletedPeerBases AFTER DELETE ON Collections
BEGIN
    DELETE FROM SyncPeerObjectState WHERE record_key = 'c:' || OLD.id;
END;

-- The export ledger per peer: the values of an export, bound to the device it was delivered to (sent over the LAN to that paired
-- device, or exported for that device). Rows of SyncExportLedger are not copied: nobody knows whom those exports reached, so a reply
-- to them asks (a conflict) instead of taking values — the safe direction.
CREATE TABLE SyncPeerExportLedger (
    item_id     TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    peer        TEXT    NOT NULL,
    name_hash   TEXT,
    desc_hash   TEXT,
    favorite    INTEGER CHECK (favorite IS NULL OR favorite IN (0, 1)),
    tags        TEXT,
    collections TEXT,
    package_id  TEXT    NOT NULL,
    bound_utc   INTEGER NOT NULL,
    PRIMARY KEY (item_id, peer)
) STRICT, WITHOUT ROWID;

-- A reviewed change is applied only after the review page has shown it (1). Rows of an analysis made before schema 16 count as not
-- shown: the page shows them again before they can be applied.
ALTER TABLE SyncImportChanges ADD COLUMN shown INTEGER NOT NULL DEFAULT 0 CHECK (shown IN (0, 1));
