using ArchiveX.Application.Abstractions;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Explicit full-text index synchronization. Every catalog change that affects an item's searchable
/// text calls <see cref="Reindex"/> for that item inside the same transaction, so the index can never
/// commit out of step with the source rows. Phase 12: the same calls keep the name trigram table
/// (<c>ItemNameTrigram</c>, ADR-087) in step. A full rebuild runs in short batches (<see cref="BeginRebuild"/>,
/// <see cref="IndexBatch"/>, <see cref="CompleteRebuild"/>) instead of one long write transaction (audit AUD-021).
/// </summary>
internal static class SearchIndexWriter
{
    /// <summary><c>Settings</c> key: <c>ready</c> when every search document has its trigram row, otherwise <c>pending</c>.</summary>
    public const string TrigramStateKey = "search.trigram.state";

    /// <summary><c>Settings</c> key present while a full rebuild is in progress (value: the last item id indexed, or empty).</summary>
    public const string RebuildStateKey = "search.rebuild.after";

    public const string Ready = "ready";
    public const string Pending = "pending";

    // Must stay identical to the definitions in migrations 0001 and 0006 (SearchIndexRebuildTests compare them).
    internal const string ItemSearchDefinition = """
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
        )
        """;

    internal const string TrigramDefinition = "CREATE VIRTUAL TABLE ItemNameTrigram USING fts5 (name, tokenize = 'trigram case_sensitive 1')";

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
            connection.Execute(transaction, "DELETE FROM ItemNameTrigram WHERE rowid = $d", ("$d", existing));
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
        InsertTrigram(connection, transaction, docId.Value, name);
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
        InsertTrigram(connection, transaction, docId, name);
    }

    private static void InsertTrigram(SqliteConnection connection, SqliteTransaction transaction, long docId, string displayName) =>
        connection.Execute(transaction, "INSERT INTO ItemNameTrigram (rowid, name) VALUES ($d, $n)",
            ("$d", docId), ("$n", CatalogWriter.SortKey(displayName)));

    public static void ReindexMany(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<Guid> itemIds, IClock clock)
    {
        foreach (var id in itemIds.Distinct())
        {
            Reindex(connection, transaction, id, clock);
        }
    }

    public static List<Guid> ItemIds(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string, object?)[] parameters)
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

    /// <summary>True when name search may use the trigram table (every search document has its trigram row).</summary>
    public static bool TrigramReady(SqliteConnection connection, SqliteTransaction? transaction) =>
        LibrarySettings.Get(connection, transaction, TrigramStateKey) == Ready;

    /// <summary>
    /// First step of a full rebuild: drops and recreates both full-text tables (a damaged FTS index cannot always be emptied
    /// row by row, and dropping is instant at any size), removes the document map and records that a rebuild is in progress.
    /// Until <see cref="CompleteRebuild"/>, full-text results are incomplete while name search falls back to the name index.
    /// </summary>
    public static void BeginRebuild(SqliteConnection connection, SqliteTransaction transaction)
    {
        connection.Execute(transaction, "DROP TABLE IF EXISTS ItemSearch");
        connection.Execute(transaction, "DROP TABLE IF EXISTS ItemNameTrigram");
        connection.Execute(transaction, ItemSearchDefinition);
        connection.Execute(transaction, TrigramDefinition);
        connection.Execute(transaction, "DELETE FROM IndexDocuments");
        LibrarySettings.Set(connection, transaction, TrigramStateKey, Pending);
        LibrarySettings.Set(connection, transaction, RebuildStateKey, string.Empty);
    }

    /// <summary>Indexes up to <paramref name="limit"/> items with an id greater than <paramref name="after"/> (keyset order).</summary>
    /// <returns>The last id indexed, or null when no item was left.</returns>
    public static Guid? IndexBatch(SqliteConnection connection, SqliteTransaction transaction, Guid? after, int limit, IClock clock)
    {
        var ids = ItemIds(connection, transaction,
            "SELECT id FROM LibraryItems WHERE id > $after ORDER BY id LIMIT $limit",
            ("$after", after?.ToDb() ?? string.Empty), ("$limit", limit));
        ReindexMany(connection, transaction, ids, clock);
        if (ids.Count > 0)
        {
            LibrarySettings.Set(connection, transaction, RebuildStateKey, ids[^1].ToDb());
        }

        return ids.Count == 0 ? null : ids[^1];
    }

    /// <summary>Ends a rebuild or a trigram backfill: name search may use the trigram table again.</summary>
    public static void CompleteRebuild(SqliteConnection connection, SqliteTransaction transaction)
    {
        connection.Execute(transaction, "DELETE FROM Settings WHERE key = $k", ("$k", RebuildStateKey));
        LibrarySettings.Set(connection, transaction, TrigramStateKey, Ready);
    }

    /// <summary>
    /// Trigram backfill after the schema 6 upgrade: adds the missing trigram rows of up to <paramref name="limit"/> search
    /// documents with a doc id greater than <paramref name="afterDoc"/>.
    /// </summary>
    /// <returns>The last doc id examined, or null when none was left.</returns>
    public static long? BackfillTrigramBatch(SqliteConnection connection, SqliteTransaction transaction, long afterDoc, int limit)
    {
        var last = connection.Scalar<long?>(transaction,
            "SELECT max(doc_id) FROM (SELECT doc_id FROM IndexDocuments WHERE doc_id > $after ORDER BY doc_id LIMIT $limit)",
            ("$after", afterDoc), ("$limit", limit));
        if (last is null)
        {
            return null;
        }

        connection.Execute(transaction, """
            INSERT INTO ItemNameTrigram (rowid, name)
            SELECT d.doc_id, i.sort_name FROM IndexDocuments d JOIN LibraryItems i ON i.id = d.item_id
            WHERE d.doc_id > $after AND d.doc_id <= $last
              AND NOT EXISTS (SELECT 1 FROM ItemNameTrigram t WHERE t.rowid = d.doc_id)
            """,
            ("$after", afterDoc), ("$last", last));
        return last;
    }

    /// <summary>Whole rebuild in one transaction — kept for small catalogs and tests; the job uses the batched steps.</summary>
    public static int RebuildAll(SqliteConnection connection, SqliteTransaction transaction, IClock clock)
    {
        BeginRebuild(connection, transaction);
        var ids = ItemIds(connection, transaction, "SELECT id FROM LibraryItems");
        ReindexMany(connection, transaction, ids, clock);
        CompleteRebuild(connection, transaction);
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
