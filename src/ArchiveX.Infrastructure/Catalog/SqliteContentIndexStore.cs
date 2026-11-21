using ArchiveX.Application.Search;
using ArchiveX.Application.Abstractions;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Catalog side of content indexing (ADR-088). Extracted text lives in <c>Metadata</c> (<c>content.text</c>, reserved since
/// schema 1 and already read by <see cref="SearchIndexWriter"/>) with <c>content.state</c> (outcome name) and
/// <c>content.stamp</c> (identity of the bytes read). Nothing else is written; item rows and files are never changed.
/// </summary>
public sealed class SqliteContentIndexStore : IContentIndexStore
{
    public const string EnabledKey = "content.index.enabled";
    public const string TextKey = "content.text";
    public const string StateKey = "content.state";
    public const string StampKey = "content.stamp";

    private static readonly string ExtensionList = ItemQuerySql.ExtensionList(ContentFormats.Extensions);

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteContentIndexStore(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.Get(c, null, EnabledKey) == "1", cancellationToken);

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => LibrarySettings.Set(c, tx, EnabledKey, enabled ? "1" : "0"), cancellationToken);

    public Task<IReadOnlyList<ContentCandidate>> GetCandidatesAsync(Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.ReadAsync<IReadOnlyList<ContentCandidate>>(
            c =>
            {
                var list = new List<ContentCandidate>(limit);
                using var command = c.Command(null, $"""
                    SELECT i.id, i.extension, m.value
                    FROM LibraryItems i
                    LEFT JOIN Metadata m ON m.item_id = i.id AND m.key = '{StampKey}'
                    WHERE i.id > $after AND i.trashed_utc IS NULL AND i.extension IN ({ExtensionList})
                    ORDER BY i.id
                    LIMIT $limit
                    """,
                    ("$after", after?.ToDb() ?? string.Empty), ("$limit", limit));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new ContentCandidate(reader.GetString(0).ToGuid(), reader.GetString(1), reader.GetNullableString(2)));
                }

                return list;
            },
            cancellationToken);
    }

    public Task SaveAsync(IReadOnlyList<ContentResult> results, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
        {
            return Task.CompletedTask;
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                foreach (var r in results)
                {
                    if (c.Scalar<long>(tx, "SELECT count(*) FROM LibraryItems WHERE id = $id", ("$id", r.ItemId.ToDb())) == 0)
                    {
                        continue;
                    }

                    var hadText = c.Scalar<long>(tx, "SELECT count(*) FROM Metadata WHERE item_id = $id AND key = $k", ("$id", r.ItemId.ToDb()), ("$k", TextKey)) > 0;
                    Set(c, tx, r.ItemId, StateKey, r.Outcome.ToString());
                    if (ContentLimits.IsTransient(r.Outcome))
                    {
                        continue; // keep the last good text and stamp; try again next time
                    }

                    // Phase 16: a metadata-only item imported from another device has no copy here, so "missing" says nothing about
                    // its text: the imported text is kept until a local copy exists.
                    if (r.Outcome == ContentOutcome.Missing && hadText
                        && c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE item_id = $id", ("$id", r.ItemId.ToDb())) == 0)
                    {
                        continue;
                    }

                    Set(c, tx, r.ItemId, StampKey, r.Stamp);
                    if (r.Outcome == ContentOutcome.Indexed && !string.IsNullOrEmpty(r.Text))
                    {
                        Set(c, tx, r.ItemId, TextKey, r.Text.Length > ContentLimits.MaxCharacters ? r.Text[..ContentLimits.MaxCharacters] : r.Text);
                        SearchIndexWriter.Reindex(c, tx, r.ItemId, _clock);
                    }
                    else if (hadText)
                    {
                        c.Execute(tx, "DELETE FROM Metadata WHERE item_id = $id AND key = $k", ("$id", r.ItemId.ToDb()), ("$k", TextKey));
                        SearchIndexWriter.Reindex(c, tx, r.ItemId, _clock);
                    }
                }
            },
            cancellationToken);
    }

    public Task<Guid?> ClearBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.WriteAsync<Guid?>(
            (c, tx) =>
            {
                var ids = SearchIndexWriter.ItemIds(c, tx,
                    "SELECT DISTINCT item_id FROM Metadata WHERE item_id > $after AND key IN ($t, $s, $p) ORDER BY item_id LIMIT $limit",
                    ("$after", after?.ToDb() ?? string.Empty), ("$t", TextKey), ("$s", StateKey), ("$p", StampKey), ("$limit", limit));
                foreach (var id in ids)
                {
                    var hadText = c.Execute(tx, "DELETE FROM Metadata WHERE item_id = $id AND key = $k", ("$id", id.ToDb()), ("$k", TextKey)) > 0;
                    c.Execute(tx, "DELETE FROM Metadata WHERE item_id = $id AND key IN ($s, $p)", ("$id", id.ToDb()), ("$s", StateKey), ("$p", StampKey));
                    if (hadText)
                    {
                        SearchIndexWriter.Reindex(c, tx, id, _clock);
                    }
                }

                return ids.Count == 0 ? null : ids[^1];
            },
            cancellationToken);
    }

    public Task<ContentIndexCounts> CountAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var candidates = c.Scalar<long>(null, $"SELECT count(*) FROM LibraryItems INDEXED BY IX_LibraryItems_Extension WHERE trashed_utc IS NULL AND extension IN ({ExtensionList})");
                var withText = c.Scalar<long>(null, "SELECT count(*) FROM Metadata WHERE key = $k", ("$k", TextKey));
                long indexed = 0, skipped = 0, failed = 0;
                using var command = c.Command(null, "SELECT value, count(*) FROM Metadata WHERE key = $k GROUP BY value", ("$k", StateKey));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var n = reader.GetInt64(1);
                    if (!Enum.TryParse<ContentOutcome>(reader.GetNullableString(0), out var outcome))
                    {
                        failed += n;
                    }
                    else if (outcome == ContentOutcome.Indexed)
                    {
                        indexed += n;
                    }
                    else if (outcome is ContentOutcome.Empty or ContentOutcome.TooLarge or ContentOutcome.Binary)
                    {
                        skipped += n;
                    }
                    else
                    {
                        failed += n;
                    }
                }

                return new ContentIndexCounts(candidates, indexed, withText, skipped, failed);
            },
            cancellationToken);

    private static void Set(SqliteConnection c, SqliteTransaction tx, Guid itemId, string key, string? value) =>
        c.Execute(tx, "INSERT INTO Metadata (item_id, key, value) VALUES ($id, $k, $v) ON CONFLICT (item_id, key) DO UPDATE SET value = excluded.value",
            ("$id", itemId.ToDb()), ("$k", key), ("$v", value));
}
