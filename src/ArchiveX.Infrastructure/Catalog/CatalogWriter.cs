using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Catalog write primitives that run inside a caller-owned transaction, shared by the catalog,
/// the scan persistence and the import journal so that each of them can commit atomically.
/// </summary>
internal static class CatalogWriter
{
    public const int MaxDisplayNameLength = 1024;
    public const int MaxDescriptionLength = 10_000;

    public static Guid AddItem(SqliteConnection c, SqliteTransaction tx, IClock clock, NewLibraryItem item, NewLocation location, long? seenScan = null)
    {
        var name = NormalizeDisplayName(item.DisplayName);
        var description = NormalizeDescription(item.Description);
        ArgumentOutOfRangeException.ThrowIfNegative(item.SizeBytes);

        var id = Guid.CreateVersion7();
        var now = clock.UtcNow.ToDb();

        // Phase 8: a new item has exactly this one location, no tags, collections or metadata, so its derived state and
        // its search document are computed here instead of read back (RefreshDerivedState + Reindex: ~10 statements per
        // file during a scan). The values are the ones those methods produce for a one-location item.
        var (presence, status, referencedPath) = location switch
        {
            NewReferencedLocation r => (StoragePresence.Referenced, r.Availability, r.Path.Trim()),
            NewManagedLocation => (StoragePresence.Managed, AvailabilityStatus.Available, string.Empty),
            _ => throw new ArgumentException($"Unsupported location type {location.GetType().Name}.", nameof(location)),
        };
        var extension = LibraryItem.ExtensionOf(name);
        c.Execute(tx, """
            INSERT INTO LibraryItems (id, display_name, sort_name, extension, description, size_bytes, content_hash, storage_presence, availability, added_utc, modified_utc)
            VALUES ($id, $name, $sort, $ext, $desc, $size, $hash, $sp, $av, $now, $now)
            """,
            ("$id", id.ToDb()), ("$name", name), ("$sort", SortKey(name)), ("$ext", extension),
            ("$desc", description), ("$size", item.SizeBytes),
            ("$hash", item.ContentHash.IsEmpty ? null : item.ContentHash.Value),
            ("$sp", (int)presence), ("$av", (int)Availability.Combine([status])), ("$now", now));

        InsertLocation(c, tx, clock, id, location, seenScan);
        SearchIndexWriter.IndexNewItem(c, tx, id, name, extension, description, referencedPath, clock);
        return id;
    }

    public static Guid InsertLocation(SqliteConnection c, SqliteTransaction tx, IClock clock, Guid itemId, NewLocation location, long? seenScan = null)
    {
        var id = Guid.CreateVersion7();
        var now = clock.UtcNow.ToDb();
        switch (location)
        {
            case NewReferencedLocation r:
            {
                ArgumentOutOfRangeException.ThrowIfNegative(r.SizeBytes);
                var key = PathKey.From(r.Path);
                var dirKey = DirectoryKey(r.Path);
                if (r.SourceId is { } sourceId &&
                    c.Scalar<long>(tx, "SELECT count(*) FROM Sources WHERE id = $s", ("$s", sourceId.ToDb())) == 0)
                {
                    throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                }

                try
                {
                    c.Execute(tx, """
                        INSERT INTO FileLocations (id, item_id, kind, source_id, path, path_key, dir_key, availability, size_bytes, last_write_utc, last_seen_utc, seen_scan, added_utc, volume_serial, file_id)
                        VALUES ($id, $item, 2, $src, $path, $key, $dir, $a, $size, $lw, $now, $scan, $now, $vs, $fid)
                        """,
                        ("$id", id.ToDb()), ("$item", itemId.ToDb()), ("$src", r.SourceId?.ToDb()), ("$path", r.Path.Trim()),
                        ("$key", key), ("$dir", dirKey), ("$a", (int)r.Availability), ("$size", r.SizeBytes),
                        ("$lw", r.LastWriteUtc?.ToDb()), ("$now", now), ("$scan", seenScan), ("$vs", r.VolumeSerial), ("$fid", r.FileId));
                }
                catch (SqliteException ex) when (ex.IsUniqueViolation())
                {
                    throw new CatalogConflictException($"The file '{r.Path}' is already in the library.", ex);
                }

                break;
            }

            case NewManagedLocation m:
            {
                if (m.BlobHash.IsEmpty)
                {
                    throw new ArgumentException("Managed location needs a blob hash.", nameof(location));
                }

                var size = c.Scalar<long?>(tx, "SELECT size_bytes FROM ManagedBlobs WHERE hash = $h", ("$h", m.BlobHash.Value))
                    ?? throw new CatalogNotFoundException($"Blob {m.BlobHash} is not registered in the managed store.");
                c.Execute(tx, """
                    INSERT INTO FileLocations (id, item_id, kind, blob_hash, availability, size_bytes, last_seen_utc, added_utc)
                    VALUES ($id, $item, 1, $h, $a, $size, $now, $now)
                    """,
                    ("$id", id.ToDb()), ("$item", itemId.ToDb()), ("$h", m.BlobHash.Value),
                    ("$a", (int)AvailabilityStatus.Available), ("$size", size), ("$now", now));
                break;
            }

            default:
                throw new ArgumentException($"Unsupported location type {location.GetType().Name}.", nameof(location));
        }

        return id;
    }

    /// <summary>Records a blob. Idempotent for an identical record; conflicting records are rejected.</summary>
    public static void RegisterBlob(SqliteConnection c, SqliteTransaction tx, ManagedBlob blob)
    {
        using (var command = c.Command(tx, "SELECT size_bytes, relative_path FROM ManagedBlobs WHERE hash = $h", ("$h", blob.Hash.Value)))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetInt64(0) != blob.SizeBytes || !string.Equals(reader.GetString(1), blob.RelativePath, StringComparison.Ordinal))
                {
                    throw new CatalogConflictException($"Blob {blob.Hash} is already registered with different size or path.");
                }

                c.Execute(tx, "UPDATE ManagedBlobs SET last_verified_utc = coalesce($v, last_verified_utc) WHERE hash = $h",
                    ("$v", blob.LastVerifiedUtc?.ToDb()), ("$h", blob.Hash.Value));
                return;
            }
        }

        c.Execute(tx, """
            INSERT INTO ManagedBlobs (hash, size_bytes, relative_path, stored_utc, last_verified_utc)
            VALUES ($h, $s, $p, $t, $v)
            """,
            ("$h", blob.Hash.Value), ("$s", blob.SizeBytes), ("$p", blob.RelativePath),
            ("$t", blob.StoredUtc.ToDb()), ("$v", blob.LastVerifiedUtc?.ToDb()));
    }

    /// <summary>Recomputes the denormalized storage presence and availability of an item from its locations.</summary>
    public static void RefreshDerivedState(SqliteConnection c, SqliteTransaction tx, Guid itemId)
    {
        var presence = StoragePresence.None;
        var statuses = new List<AvailabilityStatus>();
        using (var command = c.Command(tx, "SELECT kind, availability FROM FileLocations WHERE item_id = $id", ("$id", itemId.ToDb())))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                presence |= (StorageKind)reader.GetInt32(0) == StorageKind.Managed ? StoragePresence.Managed : StoragePresence.Referenced;
                statuses.Add((AvailabilityStatus)reader.GetInt32(1));
            }
        }

        c.Execute(tx, "UPDATE LibraryItems SET storage_presence = $p, availability = $a WHERE id = $id",
            ("$p", (int)presence), ("$a", (int)Availability.Combine(statuses)), ("$id", itemId.ToDb()));
    }

    public static string DirectoryKey(string path)
    {
        var full = Path.GetFullPath(path.Trim().Replace('/', '\\'));
        var directory = Path.GetDirectoryName(full) ?? Path.GetPathRoot(full)!;
        return PathKey.From(directory);
    }

    /// <summary>Case-insensitive sort key (ordinal comparison of invariant upper case).</summary>
    public static string SortKey(string displayName) => displayName.ToUpperInvariant();

    public static string NormalizeDisplayName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxDisplayNameLength)
        {
            throw new ArgumentException($"Display name must be 1-{MaxDisplayNameLength} characters.", nameof(name));
        }

        return trimmed;
    }

    public static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var trimmed = description.Trim();
        return trimmed.Length > MaxDescriptionLength
            ? throw new ArgumentException($"Description must be at most {MaxDescriptionLength} characters.", nameof(description))
            : trimmed;
    }
}
