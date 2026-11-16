using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>Column lists and row mapping shared by the catalog services.</summary>
internal static class ItemRows
{
    public const string Columns =
        "i.id, i.display_name, i.extension, i.description, i.is_favorite, i.size_bytes, i.content_hash, " +
        "i.storage_presence, i.availability, i.added_utc, i.modified_utc, i.trashed_utc";

    public const int ColumnCount = 12;

    public const string LocationColumns =
        "l.id, l.item_id, l.kind, l.source_id, l.path, l.blob_hash, l.availability, l.size_bytes, l.last_write_utc, l.last_seen_utc";

    public static LibraryItem ReadItem(SqliteDataReader r) => new()
    {
        Id = r.GetString(0).ToGuid(),
        DisplayName = r.GetString(1),
        Extension = r.GetString(2),
        Description = r.GetNullableString(3),
        IsFavorite = r.GetInt64(4) == 1,
        SizeBytes = r.GetInt64(5),
        ContentHash = r.GetNullableString(6) is { } h ? ContentHash.Parse(h) : default,
        Storage = (StoragePresence)r.GetInt32(7),
        Availability = (AvailabilityStatus)r.GetInt32(8),
        AddedUtc = r.GetInt64(9).ToTime(),
        ModifiedUtc = r.GetInt64(10).ToTime(),
        TrashedUtc = r.GetNullableInt64(11)?.ToTime(),
    };

    public static FileLocation ReadLocation(SqliteDataReader r) => new()
    {
        Id = r.GetString(0).ToGuid(),
        ItemId = r.GetString(1).ToGuid(),
        Kind = (StorageKind)r.GetInt32(2),
        SourceId = r.GetNullableString(3)?.ToGuid(),
        Path = r.GetNullableString(4),
        BlobHash = r.GetNullableString(5) is { } h ? ContentHash.Parse(h) : default,
        Availability = (AvailabilityStatus)r.GetInt32(6),
        SizeBytes = r.GetInt64(7),
        LastWriteUtc = r.GetNullableInt64(8)?.ToTime(),
        LastSeenUtc = r.GetNullableInt64(9)?.ToTime(),
    };

    public static LibraryItem? GetItem(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.Command(transaction, $"SELECT {Columns} FROM LibraryItems i WHERE i.id = $id", ("$id", id.ToDb()));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    public static bool ItemExists(SqliteConnection connection, SqliteTransaction? transaction, Guid id) =>
        connection.Scalar<long>(transaction, "SELECT count(*) FROM LibraryItems WHERE id = $id", ("$id", id.ToDb())) > 0;

    /// <summary>Throws <see cref="Application.Catalog.CatalogNotFoundException"/> unless every id exists.</summary>
    public static void RequireItems(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyCollection<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (!ItemExists(connection, transaction, id))
            {
                throw new Application.Catalog.CatalogNotFoundException($"Item {id} does not exist.");
            }
        }
    }
}
