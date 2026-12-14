-- ArchiveX library schema, version 17 (ADR-165: folder exclusions). Additive only: one new table and three new columns with
-- defaults; no existing table, column or stored value changes. Existing folders keep default_exclusions = 0, so nothing they
-- already index is left out by the update.
--
-- SourceExclusions: folders the user leaves out of a registered folder, by path relative to its root (so they survive a
-- relocation) and by folder file id (so a renamed folder is followed and another folder at the same path is not taken for it).
CREATE TABLE SourceExclusions (
    id        TEXT PRIMARY KEY,
    source_id TEXT NOT NULL REFERENCES Sources (id) ON DELETE CASCADE,
    rel_path  TEXT NOT NULL,
    rel_key   TEXT NOT NULL,
    file_id   TEXT,
    UNIQUE (source_id, rel_key)
) STRICT;

-- Bit set of the default exclusions that apply: 1 Windows, 2 Program Files, 4 ProgramData, 8 AppData.
ALTER TABLE Sources ADD COLUMN default_exclusions INTEGER NOT NULL DEFAULT 0;

-- Why a location is left out: the SourceExclusions id, or 'sys:<bit>' for a default exclusion. NULL = indexed. The file on disk
-- is never touched.
ALTER TABLE FileLocations ADD COLUMN excluded_by TEXT;

-- 1 = the item is in ArchiveX Trash only because every copy of it is excluded (not because someone removed it). Removing the
-- exclusion brings it back with its tags, collections, favorite and description. Anything that ever empties the Trash must skip
-- these rows.
ALTER TABLE LibraryItems ADD COLUMN exclusion_trashed INTEGER NOT NULL DEFAULT 0 CHECK (exclusion_trashed IN (0, 1));

CREATE INDEX IX_FileLocations_Excluded ON FileLocations (source_id, excluded_by) WHERE excluded_by IS NOT NULL;
