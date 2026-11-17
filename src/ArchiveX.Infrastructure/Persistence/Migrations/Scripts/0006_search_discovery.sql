-- ArchiveX library schema, version 6 (Phase 12, advanced search and discovery). Additive only: no column, table or row from
-- versions 1-5 is changed or removed. Everything added here is derived data that can be rebuilt from the catalog tables.
--
-- ItemNameTrigram: substring pre-filter for "name contains" (ADR-087). rowid = IndexDocuments.doc_id (an INTEGER PRIMARY KEY,
-- stable across VACUUM), name = LibraryItems.sort_name (upper-invariant display name). case_sensitive 1 because sort_name is
-- already upper-cased, so a trigram phrase match is exactly instr(sort_name, needle) > 0. Written by SearchIndexWriter in the
-- same transaction as the item's ItemSearch row (ADR-014). Measured at 1,000,000 synthetic items: +118 MiB, 22 s to fill,
-- ~9 us per new item; "name contains" candidate set 100 ms -> 0.0-44 ms (docs/PERFORMANCE.md section 15).
CREATE VIRTUAL TABLE ItemNameTrigram USING fts5 (name, tokenize = 'trigram case_sensitive 1');

-- The trigram table of an existing library is filled by a background job (progress, cancellable, resumable); until it reports
-- 'ready', name search keeps scanning the name index, so results are complete at every moment. A new library has nothing to fill.
INSERT OR REPLACE INTO Settings (key, value)
VALUES ('search.trigram.state', CASE WHEN EXISTS (SELECT 1 FROM IndexDocuments) THEN 'pending' ELSE 'ready' END);

-- Counting the items of one referenced folder (Phase 8 follow-up, docs/PERFORMANCE.md section 11): a covering index of the
-- folder's referenced copies, so the count no longer reads every location row. Measured at 1,000,000 items, one folder holding
-- 90 %: 880 ms -> 100 ms; 1.4 s to create. One entry per referenced copy.
CREATE INDEX IX_FileLocations_SourceItem ON FileLocations (source_id, item_id) WHERE kind = 2;
