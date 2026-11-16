using ArchiveX.Application.Abstractions;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Explicit full-text index synchronization. Every catalog change that affects an item's searchable
/// text calls <see cref="Reindex"/> for that item inside the same transaction, so the index can never
/// commit out of step with the source rows. <see cref="RebuildAll"/> regenerates the whole index.
/// </summary>
internal static class SearchIndexWriter
{
    public static void Reindex(SqliteConnection connection, SqliteTransaction transaction, Guid itemId, IClock clock)
    {
        string name, extension;
        string? description;
        using (var command = connection.Command(transaction,
            "SELECT display_name, extension, description FROM LibraryItems WHERE id = $id", ("$id", itemId.ToDb())))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
            {
                return;
            }

            name = reader.GetString(0);
            extension = reader.GetString(1);
            description = reader.GetNullableString(2);
        }

        var paths = JoinColumn(connection, transaction,
            "SELECT path FROM FileLocations WHERE item_id = $id AND kind = 2 ORDER BY path", itemId);
        var tags = JoinColumn(connection, transaction,
            "SELECT t.name FROM ItemTags it JOIN Tags t ON t.id = it.tag_id WHERE it.item_id = $id ORDER BY t.name", itemId);
        var collections = JoinColumn(connection, transaction,
            "SELECT c.name FROM CollectionItems ci JOIN Collections c ON c.id = ci.collection_id WHERE ci.item_id = $id ORDER BY c.name", itemId);
        var content = connection.Scalar<string>(transaction,
            "SELECT value FROM Metadata WHERE item_id = $id AND key = 'content.text'", ("$id", itemId.ToDb()));

        var docId = connection.Scalar<long?>(transaction,
            "SELECT doc_id FROM IndexDocuments WHERE item_id = $id", ("$id", itemId.ToDb()));
        if (docId is { } existing)
        {
            connection.Execute(transaction, "DELETE FROM ItemSearch WHERE rowid = $d", ("$d", existing));
            connection.Execute(transaction, "UPDATE IndexDocuments SET indexed_utc = $t WHERE doc_id = $d",
                ("$t", clock.UtcNow.ToDb()), ("$d", existing));
        }
        else
        {
            docId = connection.Scalar<long>(transaction,
                "INSERT INTO IndexDocuments (item_id, indexed_utc) VALUES ($id, $t) RETURNING doc_id",
                ("$id", itemId.ToDb()), ("$t", clock.UtcNow.ToDb()));
        }

        connection.Execute(transaction,
            "INSERT INTO ItemSearch (rowid, name, extension, path, description, tags, collections, content) " +
            "VALUES ($d, $name, $ext, $path, $desc, $tags, $cols, $content)",
            ("$d", docId),
            ("$name", SearchText.Normalize(name)),
            ("$ext", SearchText.Normalize(extension)),
            ("$path", SearchText.Normalize(paths)),
            ("$desc", SearchText.Normalize(description)),
            ("$tags", SearchText.Normalize(tags)),
            ("$cols", SearchText.Normalize(collections)),
            ("$content", SearchText.Normalize(content)));
    }

    /// <summary>
    /// Search document of an item created in this transaction with one location and nothing else (no tags, collections,
    /// metadata): the same row <see cref="Reindex"/> would write, without reading it back. <paramref name="referencedPath"/>
    /// is the path of a referenced location, or empty for a managed one.
    /// </summary>
    public static void IndexNewItem(SqliteConnection connection, SqliteTransaction transaction, Guid itemId, string name, string extension, string? description, string referencedPath, IClock clock)
    {
        var docId = connection.Scalar<long>(transaction,
            "INSERT INTO IndexDocuments (item_id, indexed_utc) VALUES ($id, $t) RETURNING doc_id",
            ("$id", itemId.ToDb()), ("$t", clock.UtcNow.ToDb()));
        connection.Execute(transaction,
            "INSERT INTO ItemSearch (rowid, name, extension, path, description, tags, collections, content) " +
            "VALUES ($d, $name, $ext, $path, $desc, $tags, $cols, $content)",
            ("$d", docId),
            ("$name", SearchText.Normalize(name)),
            ("$ext", SearchText.Normalize(extension)),
            ("$path", SearchText.Normalize(referencedPath)),
            ("$desc", SearchText.Normalize(description)),
            ("$tags", SearchText.Normalize(string.Empty)),
            ("$cols", SearchText.Normalize(string.Empty)),
            ("$content", SearchText.Normalize((string?)null)));
    }

    public static void ReindexMany(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<Guid> itemIds, IClock clock)
    {
        foreach (var id in itemIds.Distinct())
        {
            Reindex(connection, transaction, id, clock);
        }
    }

    public static List<Guid> ItemIds(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object?)[] parameters)
    {
        var ids = new List<Guid>();
        using var command = connection.Command(transaction, sql, parameters);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0).ToGuid());
        }

        return ids;
    }

    public static int RebuildAll(SqliteConnection connection, SqliteTransaction transaction, IClock clock)
    {
        connection.Execute(transaction, "DELETE FROM ItemSearch");
        connection.Execute(transaction, "DELETE FROM IndexDocuments");
        var ids = ItemIds(connection, transaction, "SELECT id FROM LibraryItems");
        ReindexMany(connection, transaction, ids, clock);
        return ids.Count;
    }

    private static string JoinColumn(SqliteConnection connection, SqliteTransaction transaction, string sql, Guid itemId)
    {
        var values = new List<string>();
        using var command = connection.Command(transaction, sql, ("$id", itemId.ToDb()));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return string.Join(" | ", values);
    }
}
