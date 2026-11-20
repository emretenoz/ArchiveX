-- ArchiveX library schema, version 8 (Phase 15, multi-storage support). Additive only: no column, table or row from versions 1-7
-- is changed or removed, and no existing value is reinterpreted. Sources registered before this version start with
-- storage_state 0 (Unknown) and no recorded identity; the first check adopts what it finds (ADR-107), exactly as a schema-7 build
-- would have trusted the path.
--
-- Sources gain the storage facts the availability model needs (ADR-107, ADR-108):
--   storage_state    SourceState: 0 Unknown, 1 Available, 2 Offline, 3 Unreachable, 4 AccessDenied, 5 FolderMissing,
--                    6 IdentityMismatch, 7 Removed. Never "deleted": a state only explains why files cannot be reached.
--   storage_class    StorageClass: 0 Unknown, 1 Fixed, 2 Removable, 3 Network, 4 Optical, 5 Virtual (from GetDriveType).
--   volume_serial    serial of the folder's volume (64-bit where reported, stored as the signed reinterpretation).
--   root_file_id     file ID of the registered folder itself on that volume (32 hex digits).
--   volume_guid      \\?\Volume{...}\ of a local volume (used only to find where that volume is mounted now).
--   file_system      NTFS, ReFS, exFAT, FAT32, ... as reported.
--   mount_point      the volume root the folder was reached through (E:\, C:\Mount\Usb\, \\server\share\); with root_path it
--                    gives the folder's path on its volume, used to look for it under another drive letter.
--   resolved_key     PathKey of the final path Windows resolved the root to (subst, mapped drives, junctions): lets overlap checks
--                    compare against a source whose storage is not connected.
--   state_detail     short reason (error code / text) for the last state; never credentials.
--   checked_utc, total_bytes, free_bytes, is_read_only: last check and capacity facts (NULL = not reported).
--   candidate_path   where the registered storage (or an unverified look-alike) was found, offered to the user.
--   relocating_from / relocating_from_key: set while catalogued paths are rewritten after a drive-letter change (resumable).
--   removed_utc      set when the user removed the folder while it had catalogued files (they went to Trash; files untouched).
ALTER TABLE Sources ADD COLUMN storage_state INTEGER NOT NULL DEFAULT 0 CHECK (storage_state BETWEEN 0 AND 7);
ALTER TABLE Sources ADD COLUMN storage_class INTEGER NOT NULL DEFAULT 0 CHECK (storage_class BETWEEN 0 AND 5);
ALTER TABLE Sources ADD COLUMN volume_serial INTEGER;
ALTER TABLE Sources ADD COLUMN root_file_id TEXT CHECK (root_file_id IS NULL OR length(root_file_id) = 32);
ALTER TABLE Sources ADD COLUMN volume_guid TEXT;
ALTER TABLE Sources ADD COLUMN file_system TEXT;
ALTER TABLE Sources ADD COLUMN resolved_key TEXT;
ALTER TABLE Sources ADD COLUMN mount_point TEXT;
ALTER TABLE Sources ADD COLUMN state_detail TEXT;
ALTER TABLE Sources ADD COLUMN checked_utc INTEGER;
ALTER TABLE Sources ADD COLUMN total_bytes INTEGER CHECK (total_bytes IS NULL OR total_bytes >= 0);
ALTER TABLE Sources ADD COLUMN free_bytes INTEGER CHECK (free_bytes IS NULL OR free_bytes >= 0);
ALTER TABLE Sources ADD COLUMN is_read_only INTEGER CHECK (is_read_only IS NULL OR is_read_only IN (0, 1));
ALTER TABLE Sources ADD COLUMN candidate_path TEXT;
ALTER TABLE Sources ADD COLUMN relocating_from TEXT;
ALTER TABLE Sources ADD COLUMN relocating_from_key TEXT;
ALTER TABLE Sources ADD COLUMN removed_utc INTEGER;

-- FileLocations.volume_serial / file_id were reserved in schema 1 (IX_FileLocations_FileId exists). Phase 15 fills them during scans
-- of local NTFS folders and uses them to recognise a renamed or moved file (ADR-110). This index finds the copies of one item per
-- source quickly when a source's availability changes (set-based refresh in batches, ADR-108).
CREATE INDEX IX_FileLocations_SourceAvailability ON FileLocations (source_id, availability, item_id) WHERE kind = 2;
