-- ArchiveX library schema, version 5 (Phase 8, performance): one additive index. No table, column or row changes.
--
-- IX_LibraryItems_Presence serves "items with a managed / referenced copy" (Managed Archive view, storage filter, dashboard
-- counts). Before, every such count read every catalog row (measured on synthetic data: 163 ms at 100,000 items, 1.7 s at
-- 1,000,000). The queries now test storage_presence IN (...) - the same rows as the former bit mask, because the column only
-- holds 0-3 (CHECK constraint).
-- Cost: one more index entry per item; storage_presence changes only when copies are added or lost.
CREATE INDEX IX_LibraryItems_Presence ON LibraryItems (trashed_utc, storage_presence);
