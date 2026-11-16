-- ArchiveX library schema, version 2: scan reconciliation support.
-- dir_key   : PathKey of the parent directory, so a scan can load known files one directory at a time.
-- seen_scan : number of the last scan that saw this location; anything lower after a full scan was not found.
-- Rows created before this migration get dir_key the next time their source is scanned
-- (Phase 2 had no source registration, so referenced rows without a source are unaffected).

ALTER TABLE FileLocations ADD COLUMN dir_key TEXT;
ALTER TABLE FileLocations ADD COLUMN seen_scan INTEGER;
ALTER TABLE Sources ADD COLUMN scan_number INTEGER NOT NULL DEFAULT 0;

CREATE INDEX IX_FileLocations_SourceDir ON FileLocations (source_id, dir_key) WHERE kind = 2;
CREATE INDEX IX_FileLocations_SourceSeen ON FileLocations (source_id, seen_scan, id) WHERE kind = 2;
