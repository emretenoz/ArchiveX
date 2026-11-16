-- ArchiveX library schema, version 3: search filters and smart collections.
-- Additive only: no column, table or row from versions 1-2 is changed or removed.
--
-- Smart collections reuse the Collections.is_smart / smart_query_json columns that version 1 reserved.
-- A smart collection's members are computed from its stored filter, so it can never have manual
-- members, and its filter must be present. SQLite cannot add CHECK constraints to an existing table,
-- so the rules are enforced with triggers (existing rows already satisfy them: is_smart was always 0).

CREATE INDEX IX_LibraryItems_Extension ON LibraryItems (trashed_utc, extension);
CREATE INDEX IX_Collections_Smart ON Collections (is_smart);

CREATE TRIGGER TR_Collections_SmartFilter_Insert
BEFORE INSERT ON Collections
WHEN NEW.is_smart = 1 AND (NEW.smart_query_json IS NULL OR length(NEW.smart_query_json) = 0)
BEGIN
    SELECT RAISE(ABORT, 'smart collection requires a filter');
END;

CREATE TRIGGER TR_Collections_SmartFilter_Update
BEFORE UPDATE OF is_smart, smart_query_json ON Collections
WHEN NEW.is_smart = 1 AND (NEW.smart_query_json IS NULL OR length(NEW.smart_query_json) = 0)
BEGIN
    SELECT RAISE(ABORT, 'smart collection requires a filter');
END;

CREATE TRIGGER TR_Collections_SmartHasNoMembers
BEFORE UPDATE OF is_smart ON Collections
WHEN NEW.is_smart = 1 AND EXISTS (SELECT 1 FROM CollectionItems WHERE collection_id = NEW.id)
BEGIN
    SELECT RAISE(ABORT, 'smart collection cannot have manual members');
END;

CREATE TRIGGER TR_CollectionItems_NotSmart
BEFORE INSERT ON CollectionItems
WHEN (SELECT is_smart FROM Collections WHERE id = NEW.collection_id) = 1
BEGIN
    SELECT RAISE(ABORT, 'smart collection cannot have manual members');
END;
