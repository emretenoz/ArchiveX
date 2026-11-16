-- ArchiveX library schema, version 1.
-- Conventions:
--   * Identifiers are UUID text (lowercase, 'D' format). Time is INTEGER Unix milliseconds (UTC).
--   * Enum columns store the pinned numeric values of the Domain enums (see EnumContractTests).
--   * Deleting rows that describe user content is RESTRICTed; only join rows cascade.
--   * Migrations must never be edited after release: the runner verifies checksums.

-- ---------------------------------------------------------------- Sources (referenced folders)
CREATE TABLE Sources (
    id              TEXT    NOT NULL PRIMARY KEY,
    root_path       TEXT    NOT NULL,
    root_key        TEXT    NOT NULL UNIQUE,
    display_name    TEXT    NOT NULL,
    is_enabled      INTEGER NOT NULL DEFAULT 1 CHECK (is_enabled IN (0, 1)),
    availability    INTEGER NOT NULL DEFAULT 0 CHECK (availability BETWEEN 0 AND 5),
    exclusions_json TEXT,
    added_utc       INTEGER NOT NULL,
    last_scan_utc   INTEGER
) STRICT;

-- ---------------------------------------------------------------- Logical items
CREATE TABLE LibraryItems (
    id               TEXT    NOT NULL PRIMARY KEY,
    display_name     TEXT    NOT NULL CHECK (length(display_name) > 0),
    sort_name        TEXT    NOT NULL,
    extension        TEXT    NOT NULL DEFAULT '',
    description      TEXT,
    is_favorite      INTEGER NOT NULL DEFAULT 0 CHECK (is_favorite IN (0, 1)),
    size_bytes       INTEGER NOT NULL DEFAULT 0 CHECK (size_bytes >= 0),
    content_hash     TEXT    CHECK (content_hash IS NULL OR length(content_hash) = 64),
    -- Denormalized from FileLocations by the catalog for indexable filtering.
    storage_presence INTEGER NOT NULL DEFAULT 0 CHECK (storage_presence BETWEEN 0 AND 3),
    availability     INTEGER NOT NULL DEFAULT 0 CHECK (availability BETWEEN 0 AND 5),
    added_utc        INTEGER NOT NULL,
    modified_utc     INTEGER NOT NULL,
    trashed_utc      INTEGER
) STRICT;

CREATE INDEX IX_LibraryItems_Name  ON LibraryItems (trashed_utc, sort_name, id);
CREATE INDEX IX_LibraryItems_Added ON LibraryItems (trashed_utc, added_utc, id);
CREATE INDEX IX_LibraryItems_Size  ON LibraryItems (trashed_utc, size_bytes, id);
CREATE INDEX IX_LibraryItems_Hash  ON LibraryItems (content_hash) WHERE content_hash IS NOT NULL;
CREATE INDEX IX_LibraryItems_Favorite ON LibraryItems (is_favorite) WHERE is_favorite = 1;

-- ---------------------------------------------------------------- Managed blobs (content-addressed)
CREATE TABLE ManagedBlobs (
    hash              TEXT    NOT NULL PRIMARY KEY CHECK (length(hash) = 64),
    size_bytes        INTEGER NOT NULL CHECK (size_bytes >= 0),
    relative_path     TEXT    NOT NULL UNIQUE,
    stored_utc        INTEGER NOT NULL,
    last_verified_utc INTEGER
) STRICT;

-- ---------------------------------------------------------------- Physical locations
CREATE TABLE FileLocations (
    id             TEXT    NOT NULL PRIMARY KEY,
    item_id        TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE RESTRICT,
    kind           INTEGER NOT NULL CHECK (kind IN (1, 2)),
    source_id      TEXT    REFERENCES Sources (id) ON DELETE RESTRICT,
    path           TEXT,
    path_key       TEXT,
    blob_hash      TEXT    REFERENCES ManagedBlobs (hash) ON DELETE RESTRICT,
    availability   INTEGER NOT NULL DEFAULT 0 CHECK (availability BETWEEN 0 AND 5),
    size_bytes     INTEGER NOT NULL DEFAULT 0 CHECK (size_bytes >= 0),
    last_write_utc INTEGER,
    last_seen_utc  INTEGER,
    -- File identity for rename/move detection (filled by the scanner in Phase 3).
    volume_serial  INTEGER,
    file_id        TEXT,
    added_utc      INTEGER NOT NULL,
    CHECK (
        (kind = 1 AND blob_hash IS NOT NULL AND path IS NULL AND path_key IS NULL AND source_id IS NULL)
     OR (kind = 2 AND blob_hash IS NULL AND path IS NOT NULL AND path_key IS NOT NULL)
    )
) STRICT;

CREATE INDEX IX_FileLocations_Item ON FileLocations (item_id);
CREATE UNIQUE INDEX UX_FileLocations_PathKey ON FileLocations (path_key) WHERE kind = 2;
CREATE INDEX IX_FileLocations_Blob ON FileLocations (blob_hash) WHERE kind = 1;
CREATE INDEX IX_FileLocations_Source ON FileLocations (source_id) WHERE source_id IS NOT NULL;
CREATE INDEX IX_FileLocations_FileId ON FileLocations (volume_serial, file_id) WHERE file_id IS NOT NULL;

-- ---------------------------------------------------------------- Retained versions (future feature)
CREATE TABLE FileVersions (
    id          TEXT    NOT NULL PRIMARY KEY,
    item_id     TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE RESTRICT,
    blob_hash   TEXT    NOT NULL REFERENCES ManagedBlobs (hash) ON DELETE RESTRICT,
    created_utc INTEGER NOT NULL,
    note        TEXT
) STRICT;

CREATE INDEX IX_FileVersions_Item ON FileVersions (item_id, created_utc);
CREATE INDEX IX_FileVersions_Blob ON FileVersions (blob_hash);

-- ---------------------------------------------------------------- Key/value metadata
CREATE TABLE Metadata (
    item_id TEXT NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    key     TEXT NOT NULL,
    value   TEXT,
    PRIMARY KEY (item_id, key)
) STRICT, WITHOUT ROWID;

-- ---------------------------------------------------------------- Collections
CREATE TABLE Collections (
    id               TEXT    NOT NULL PRIMARY KEY,
    parent_id        TEXT    REFERENCES Collections (id) ON DELETE RESTRICT,
    name             TEXT    NOT NULL CHECK (length(name) > 0),
    description      TEXT,
    is_smart         INTEGER NOT NULL DEFAULT 0 CHECK (is_smart IN (0, 1)),
    smart_query_json TEXT,
    created_utc      INTEGER NOT NULL,
    modified_utc     INTEGER NOT NULL,
    CHECK (parent_id IS NULL OR parent_id <> id)
) STRICT;

CREATE INDEX IX_Collections_Parent ON Collections (parent_id);

CREATE TABLE CollectionItems (
    collection_id TEXT    NOT NULL REFERENCES Collections (id) ON DELETE CASCADE,
    item_id       TEXT    NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    added_utc     INTEGER NOT NULL,
    PRIMARY KEY (collection_id, item_id)
) STRICT, WITHOUT ROWID;

CREATE INDEX IX_CollectionItems_Item ON CollectionItems (item_id);

-- ---------------------------------------------------------------- Tags
CREATE TABLE Tags (
    id    TEXT NOT NULL PRIMARY KEY,
    name  TEXT NOT NULL CHECK (length(name) > 0),
    name_key TEXT NOT NULL UNIQUE,
    color TEXT CHECK (color IS NULL OR (length(color) = 7 AND substr(color, 1, 1) = '#'))
) STRICT;

CREATE TABLE ItemTags (
    item_id TEXT NOT NULL REFERENCES LibraryItems (id) ON DELETE CASCADE,
    tag_id  TEXT NOT NULL REFERENCES Tags (id) ON DELETE CASCADE,
    PRIMARY KEY (item_id, tag_id)
) STRICT, WITHOUT ROWID;

CREATE INDEX IX_ItemTags_Tag ON ItemTags (tag_id);

-- ---------------------------------------------------------------- Full-text index (IndexDocuments)
-- IndexDocuments maps each item to an integer doc_id, which is the rowid of its ItemSearch row.
-- ItemSearch holds normalized text (see Domain SearchText). The catalog writes both tables
-- explicitly in the same transaction as the source rows (see SearchIndexWriter);
-- ICatalogSearch.RebuildIndexAsync regenerates everything from the source tables.
CREATE TABLE IndexDocuments (
    doc_id      INTEGER PRIMARY KEY,
    item_id     TEXT    NOT NULL UNIQUE REFERENCES LibraryItems (id) ON DELETE CASCADE,
    indexed_utc INTEGER NOT NULL
) STRICT;

CREATE VIRTUAL TABLE ItemSearch USING fts5 (
    name,
    extension,
    path,
    description,
    tags,
    collections,
    content,
    tokenize = 'unicode61 remove_diacritics 2',
    prefix = '2 3'
);

-- ---------------------------------------------------------------- Jobs and recovery journal
CREATE TABLE ImportJobs (
    id            TEXT    NOT NULL PRIMARY KEY,
    state         INTEGER NOT NULL CHECK (state BETWEEN 0 AND 6),
    source_path   TEXT    NOT NULL,
    staging_path  TEXT,
    expected_size INTEGER,
    content_hash  TEXT,
    item_id       TEXT    REFERENCES LibraryItems (id) ON DELETE SET NULL,
    bytes_done    INTEGER NOT NULL DEFAULT 0,
    error         TEXT,
    created_utc   INTEGER NOT NULL,
    updated_utc   INTEGER NOT NULL
) STRICT;

CREATE INDEX IX_ImportJobs_State ON ImportJobs (state);

CREATE TABLE BackgroundJobs (
    id           TEXT    NOT NULL PRIMARY KEY,
    job_type     TEXT    NOT NULL,
    state        INTEGER NOT NULL CHECK (state BETWEEN 0 AND 6),
    payload_json TEXT,
    progress     REAL    NOT NULL DEFAULT 0,
    attempt      INTEGER NOT NULL DEFAULT 0,
    error        TEXT,
    created_utc  INTEGER NOT NULL,
    started_utc  INTEGER,
    finished_utc INTEGER
) STRICT;

CREATE INDEX IX_BackgroundJobs_State ON BackgroundJobs (state, created_utc);

CREATE TABLE IntegrityChecks (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    target_kind TEXT    NOT NULL,
    target_id   TEXT,
    result      INTEGER NOT NULL,
    details     TEXT,
    checked_utc INTEGER NOT NULL
) STRICT;

CREATE TABLE ActivityLog (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    occurred_utc INTEGER NOT NULL,
    kind         TEXT    NOT NULL,
    item_id      TEXT,
    message      TEXT    NOT NULL,
    details_json TEXT
) STRICT;

CREATE INDEX IX_ActivityLog_Time ON ActivityLog (occurred_utc);

-- ---------------------------------------------------------------- Library-scoped settings
CREATE TABLE Settings (
    key   TEXT NOT NULL PRIMARY KEY,
    value TEXT
) STRICT, WITHOUT ROWID;
