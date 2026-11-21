-- ArchiveX library schema, version 10 (Phase 16, device sync and portability). Additive only: no column, table or row from versions
-- 1-9 is changed or removed, and no existing value is reinterpreted. Nothing here is read as an instruction to touch a file; nothing
-- here holds a key, a certificate or a pairing (those live in the device folder, outside the catalog and its backups, ADR-120).
--
-- Sync base (ADR-121): the value this catalog last agreed on with another device, per field, so a later import is a three-way
-- comparison (base, local, incoming) instead of a timestamp race. Scalars are stored as hashes (SyncHash), sets as the sorted id list
-- (a set merge needs the elements). origin/origin_seq: the device and package sequence that set the base (stale-package detection).
-- seen: per device, the newest package sequence of that device whose state of this item was incorporated ("device:seq,..."; a
-- version vector that only decides between two values that are each a known agreement).

CREATE TABLE SyncItemState (
    item_id     TEXT    NOT NULL PRIMARY KEY REFERENCES LibraryItems (id) ON DELETE CASCADE,
    name_hash   TEXT,
    desc_hash   TEXT,
    favorite    INTEGER CHECK (favorite IS NULL OR favorite IN (0, 1)),
    tags        TEXT,
    collections TEXT,
    origin      TEXT    NOT NULL,
    origin_seq  INTEGER NOT NULL,
    seen        TEXT,
    synced_utc  INTEGER NOT NULL
) STRICT;

-- Tags ('t:<id>') and collections ('c:<id>'): one hash of the whole definition.
CREATE TABLE SyncObjectState (
    record_key TEXT    NOT NULL PRIMARY KEY,
    hash       TEXT    NOT NULL,
    origin     TEXT    NOT NULL,
    origin_seq INTEGER NOT NULL,
    synced_utc INTEGER NOT NULL
) STRICT, WITHOUT ROWID;

-- Tombstones: permanent deletions of items, tags and collections, so another device can tell "deleted here" from "never existed".
-- Written by triggers (every code path that deletes is covered). value_json keeps the deleted definition of a tag or collection, so
-- the exporter can say which version was deleted (deleted-versus-modified detection). Items: id only. Deleting a tombstone never
-- deletes anything.
CREATE TABLE SyncTombstones (
    record_key  TEXT    NOT NULL PRIMARY KEY,
    deleted_utc INTEGER NOT NULL,
    value_json  TEXT
) STRICT, WITHOUT ROWID;

CREATE TRIGGER TR_Sync_TagDeleted AFTER DELETE ON Tags
BEGIN
    INSERT OR REPLACE INTO SyncTombstones (record_key, deleted_utc, value_json)
    VALUES ('t:' || OLD.id, CAST(unixepoch('subsec') * 1000 AS INTEGER), json_object('name', OLD.name, 'color', OLD.color));
    DELETE FROM SyncObjectState WHERE record_key = 't:' || OLD.id;
END;

CREATE TRIGGER TR_Sync_CollectionDeleted AFTER DELETE ON Collections
BEGIN
    INSERT OR REPLACE INTO SyncTombstones (record_key, deleted_utc, value_json)
    VALUES ('c:' || OLD.id, CAST(unixepoch('subsec') * 1000 AS INTEGER),
            json_object('parent', OLD.parent_id, 'name', OLD.name, 'description', OLD.description, 'smart', OLD.is_smart, 'filter', OLD.smart_query_json));
    DELETE FROM SyncObjectState WHERE record_key = 'c:' || OLD.id;
END;

CREATE TRIGGER TR_Sync_ItemDeleted AFTER DELETE ON LibraryItems
BEGIN
    INSERT OR REPLACE INTO SyncTombstones (record_key, deleted_utc, value_json)
    VALUES ('i:' || OLD.id, CAST(unixepoch('subsec') * 1000 AS INTEGER), NULL);
END;

-- A record that comes back (re-created by an import with the same id) is no longer deleted.
CREATE TRIGGER TR_Sync_TagRestored AFTER INSERT ON Tags
BEGIN
    DELETE FROM SyncTombstones WHERE record_key = 't:' || NEW.id;
END;

CREATE TRIGGER TR_Sync_CollectionRestored AFTER INSERT ON Collections
BEGIN
    DELETE FROM SyncTombstones WHERE record_key = 'c:' || NEW.id;
END;

CREATE TRIGGER TR_Sync_ItemRestored AFTER INSERT ON LibraryItems
BEGIN
    DELETE FROM SyncTombstones WHERE record_key = 'i:' || NEW.id;
END;

-- Devices whose packages were imported (provenance; not a trust list — pairing trust is in the device folder).
CREATE TABLE SyncPeers (
    device_id        TEXT    NOT NULL PRIMARY KEY,
    label            TEXT    NOT NULL CHECK (length(label) BETWEEN 1 AND 100),
    first_seen_utc   INTEGER NOT NULL,
    last_import_utc  INTEGER,
    last_sequence    INTEGER NOT NULL DEFAULT 0,
    last_package_id  TEXT
) STRICT;

-- Records of another device that were matched to a different local record (tag by name, item by mapped location or content hash).
CREATE TABLE SyncIdMap (
    kind       INTEGER NOT NULL CHECK (kind BETWEEN 1 AND 3),
    foreign_id TEXT    NOT NULL,
    local_id   TEXT    NOT NULL,
    origin     TEXT    NOT NULL,
    mapped_utc INTEGER NOT NULL,
    PRIMARY KEY (kind, foreign_id)
) STRICT, WITHOUT ROWID;

CREATE INDEX IX_SyncIdMap_Local ON SyncIdMap (kind, local_id);

-- A folder of another device mapped by the user to a folder registered here (ADR-123). Never created automatically; a mapping is
-- only ever used to look up catalogued paths, never to scan.
CREATE TABLE SyncSourceMap (
    origin            TEXT    NOT NULL,
    foreign_source_id TEXT    NOT NULL,
    local_source_id   TEXT    NOT NULL REFERENCES Sources (id) ON DELETE CASCADE,
    mapped_utc        INTEGER NOT NULL,
    PRIMARY KEY (origin, foreign_source_id)
) STRICT, WITHOUT ROWID;

-- Where an imported metadata-only item lives on the device it came from: unresolved until a matching local copy exists. Not a
-- FileLocation: it never makes an item look present.
CREATE TABLE SyncForeignLocations (
    item_id        TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    origin         TEXT    NOT NULL,
    source_id      TEXT    NOT NULL,
    relative_path  TEXT    NOT NULL CHECK (length(relative_path) BETWEEN 1 AND 32767),
    size_bytes     INTEGER NOT NULL CHECK (size_bytes >= 0),
    last_write_utc INTEGER,
    PRIMARY KEY (item_id, origin, source_id, relative_path)
) STRICT, WITHOUT ROWID;

-- One row per import of a portable package: analysis, review and the resumable apply (cursor = last record applied, committed with
-- its batch). options_json: user choices (folder mappings, unmatched items). Counts only; no record contents.
CREATE TABLE SyncImports (
    id             TEXT    NOT NULL PRIMARY KEY,
    package_id     TEXT    NOT NULL,
    package_path   TEXT    NOT NULL,
    package_sha256 TEXT    NOT NULL CHECK (length(package_sha256) = 64),
    origin         TEXT    NOT NULL,
    origin_label   TEXT    NOT NULL,
    sequence       INTEGER NOT NULL,
    state          INTEGER NOT NULL CHECK (state BETWEEN 0 AND 6),
    options_json   TEXT,
    summary_json   TEXT,
    cursor         INTEGER NOT NULL DEFAULT 0,
    conflicts      INTEGER NOT NULL DEFAULT 0,
    unresolved     INTEGER NOT NULL DEFAULT 0,
    error          TEXT    CHECK (error IS NULL OR length(error) <= 2000),
    created_utc    INTEGER NOT NULL,
    applied_utc    INTEGER,
    finished_utc   INTEGER
) STRICT;

CREATE INDEX IX_SyncImports_State ON SyncImports (state, created_utc);

-- Conflicts found by an analysis, with the user's resolution (0 = unresolved; nothing is applied while one is unresolved).
-- local_hash: the local value at analysis time; a record changed since then is reported and not applied (stale review).
CREATE TABLE SyncImportConflicts (
    import_id      TEXT    NOT NULL REFERENCES SyncImports (id) ON DELETE CASCADE,
    seq            INTEGER NOT NULL,
    record_key     TEXT    NOT NULL,
    field          INTEGER NOT NULL CHECK (field BETWEEN 0 AND 9),
    kind           INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 9),
    label          TEXT,
    local_text     TEXT,
    incoming_text  TEXT,
    local_hash     TEXT,
    can_merge      INTEGER NOT NULL DEFAULT 0 CHECK (can_merge IN (0, 1)),
    resolution     INTEGER NOT NULL DEFAULT 0 CHECK (resolution BETWEEN 0 AND 4),
    PRIMARY KEY (import_id, seq)
) STRICT, WITHOUT ROWID;

CREATE UNIQUE INDEX UX_SyncImportConflicts_Record ON SyncImportConflicts (import_id, record_key, field);
CREATE INDEX IX_SyncImportConflicts_Kind ON SyncImportConflicts (import_id, kind, seq);

-- Physical file transfers (ADR-124). direction 0 = sending, 1 = receiving. plan_sha256 identifies the exact approved file list: a
-- resumed transfer must present the same list. destination: the folder the receiving user chose. No file content, ever.
CREATE TABLE SyncTransfers (
    id            TEXT    NOT NULL PRIMARY KEY,
    direction     INTEGER NOT NULL CHECK (direction IN (0, 1)),
    peer_device   TEXT    NOT NULL,
    peer_label    TEXT    NOT NULL,
    state         INTEGER NOT NULL CHECK (state BETWEEN 0 AND 7),
    plan_sha256   TEXT    NOT NULL CHECK (length(plan_sha256) = 64),
    destination   TEXT,
    file_count    INTEGER NOT NULL CHECK (file_count >= 0),
    total_bytes   INTEGER NOT NULL CHECK (total_bytes >= 0),
    error         TEXT    CHECK (error IS NULL OR length(error) <= 2000),
    protocol      INTEGER NOT NULL,
    created_utc   INTEGER NOT NULL,
    approved_utc  INTEGER,
    finished_utc  INTEGER
) STRICT;

CREATE INDEX IX_SyncTransfers_State ON SyncTransfers (state, created_utc);

-- Per file: expected size and SHA-256, verified bytes on disk (the resume point, written only after the bytes are flushed), state
-- (0 Pending, 1 Receiving/Sending, 2 Received, 3 Verified, 4 Finalized, 5 Registered, 6 Failed, 7 Skipped).
CREATE TABLE SyncTransferFiles (
    transfer_id    TEXT    NOT NULL REFERENCES SyncTransfers (id) ON DELETE CASCADE,
    idx            INTEGER NOT NULL CHECK (idx >= 0),
    item_id        TEXT,
    name           TEXT    NOT NULL CHECK (length(name) BETWEEN 1 AND 255),
    size_bytes     INTEGER NOT NULL CHECK (size_bytes >= 0),
    sha256         TEXT    NOT NULL CHECK (length(sha256) = 64),
    local_path     TEXT,
    last_write_utc INTEGER,
    done_bytes     INTEGER NOT NULL DEFAULT 0 CHECK (done_bytes >= 0),
    state          INTEGER NOT NULL DEFAULT 0 CHECK (state BETWEEN 0 AND 7),
    final_path     TEXT,
    error          TEXT    CHECK (error IS NULL OR length(error) <= 1000),
    PRIMARY KEY (transfer_id, idx)
) STRICT, WITHOUT ROWID;
