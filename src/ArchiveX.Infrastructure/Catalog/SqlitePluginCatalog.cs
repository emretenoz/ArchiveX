using System.Text.Json;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Plugin;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Catalog access for plugin features (schema 11, ADR-135). Item pages are keyset-paged over the primary-key index (constant cost per
/// page at any catalog size) and carry only the fields of <see cref="CatalogItem"/>: no paths, folders, content text, descriptions or
/// GPS. Label writes go through fixed statements with parameters; nothing a plugin returned is ever part of SQL text.
/// </summary>
public sealed class SqlitePluginCatalog : IPluginCatalog
{
    private const int Pending = 0;
    private const int Current = 1;

    private readonly SqliteExecutor _db;

    public SqlitePluginCatalog(SqliteExecutor db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    private static (string Where, (string, object?)[] Parameters) Scope(PluginItemScope scope)
    {
        if (scope.CollectionId is { } collection)
        {
            return (" AND i.id IN (SELECT item_id FROM CollectionItems WHERE collection_id = $scope)", [("$scope", collection.ToDb())]);
        }

        if (scope.TagId is { } tag)
        {
            return (" AND EXISTS (SELECT 1 FROM ItemTags t WHERE t.item_id = i.id AND t.tag_id = $scope)", [("$scope", tag.ToDb())]);
        }

        return (string.Empty, []);
    }

    public Task<long> CountItemsAsync(PluginItemScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var (where, parameters) = Scope(scope);
        return _db.ReadAsync(c => c.Scalar<long>(null, "SELECT count(*) FROM LibraryItems i WHERE i.trashed_utc IS NULL" + where, parameters), cancellationToken);
    }

    public Task<IReadOnlyList<CatalogItem>> ReadItemsAsync(PluginItemScope scope, Guid? afterId, int limit, bool includeTags, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, ClassifierLimits.MaxItemsPerRequest);
        var (where, scopeParameters) = Scope(scope);
        return _db.ReadAsync<IReadOnlyList<CatalogItem>>(c =>
        {
            var rows = new List<(Guid Id, string Name, string Ext, long Size, long Added, long Modified, bool Favorite)>(limit);
            var parameters = scopeParameters.Concat([("$after", (object?)(afterId?.ToDb() ?? string.Empty)), ("$limit", limit)]).ToArray();
            using (var command = c.Command(null,
                       "SELECT i.id, i.display_name, i.extension, i.size_bytes, i.added_utc, i.modified_utc, i.is_favorite FROM LibraryItems i INDEXED BY sqlite_autoindex_LibraryItems_1 " +
                       "WHERE i.id > $after AND +i.trashed_utc IS NULL" + where + " ORDER BY i.id LIMIT $limit", parameters))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    rows.Add((reader.GetString(0).ToGuid(), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6) == 1));
                }
            }

            Dictionary<Guid, List<string>>? tags = null;
            if (includeTags && rows.Count > 0)
            {
                tags = [];
                using var command = c.Command(null,
                    "SELECT it.item_id, t.name FROM ItemTags it JOIN Tags t ON t.id = it.tag_id WHERE it.item_id IN (SELECT value FROM json_each($ids)) ORDER BY it.item_id, t.name_key",
                    ("$ids", JsonSerializer.Serialize(rows.Select(r => r.Id.ToDb()))));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0).ToGuid();
                    if (!tags.TryGetValue(id, out var list))
                    {
                        tags[id] = list = [];
                    }

                    if (list.Count < 100)
                    {
                        list.Add(reader.GetString(1));
                    }
                }
            }

            return [.. rows.Select(r => new CatalogItem(r.Id, r.Name, r.Ext.ToLowerInvariant(), KindName(FileKinds.Of(r.Ext)), r.Size, r.Added.ToTime(), r.Modified.ToTime(), r.Favorite,
                tags is null ? null : tags.TryGetValue(r.Id, out var t) ? t : []))];
        }, cancellationToken);
    }

    private static string KindName(FileKind kind) => kind switch
    {
        FileKind.Image => "image",
        FileKind.Video => "video",
        FileKind.Audio => "audio",
        FileKind.Document => "document",
        FileKind.Archive => "archive",
        _ => "other",
    };

    public Task StartLabelRunAsync(string pluginId, Guid runId, DateTimeOffset utc, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "INSERT INTO PluginLabelRuns (run_id, plugin_id, state, started_utc) VALUES ($run, $plugin, 0, $utc)",
            ("$run", runId.ToDb()), ("$plugin", pluginId), ("$utc", utc.ToDb())), cancellationToken);

    public Task AddLabelsAsync(string pluginId, Guid runId, IReadOnlyList<ItemLabels> labels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(labels);
        return _db.WriteAsync((c, tx) =>
        {
            if (c.Scalar<long>(tx, "SELECT count(*) FROM PluginLabelRuns WHERE run_id = $run AND plugin_id = $plugin AND state = 0", ("$run", runId.ToDb()), ("$plugin", pluginId)) != 1)
            {
                throw new InvalidOperationException("The label run is not pending.");
            }

            // Items deleted since the page was read are skipped (no row, no error): the join keeps the write consistent.
            using var command = c.Command(tx,
                "INSERT OR IGNORE INTO PluginLabels (run_id, item_id, label) SELECT $run, id, $label FROM LibraryItems WHERE id = $item",
                ("$run", runId.ToDb()), ("$item", string.Empty), ("$label", string.Empty));
            foreach (var entry in labels)
            {
                foreach (var label in entry.Labels)
                {
                    command.Parameters["$item"].Value = entry.ItemId.ToDb();
                    command.Parameters["$label"].Value = label;
                    command.ExecuteNonQuery();
                }
            }
        }, cancellationToken);
    }

    public Task CompleteLabelRunAsync(string pluginId, Guid runId, DateTimeOffset utc, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) =>
        {
            c.Execute(tx, "DELETE FROM PluginLabelRuns WHERE plugin_id = $plugin AND state = 1", ("$plugin", pluginId));
            if (c.Execute(tx, "UPDATE PluginLabelRuns SET state = 1, finished_utc = $utc WHERE run_id = $run AND plugin_id = $plugin AND state = 0",
                    ("$run", runId.ToDb()), ("$plugin", pluginId), ("$utc", utc.ToDb())) != 1)
            {
                throw new InvalidOperationException("The label run is not pending.");
            }
        }, cancellationToken);

    public Task DiscardLabelRunAsync(Guid runId, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "DELETE FROM PluginLabelRuns WHERE run_id = $run AND state = 0", ("$run", runId.ToDb())), cancellationToken);

    public Task<int> DiscardPendingRunsAsync(CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "DELETE FROM PluginLabelRuns WHERE state = 0"), cancellationToken);

    public Task DeletePluginLabelsAsync(string pluginId, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "DELETE FROM PluginLabelRuns WHERE plugin_id = $plugin", ("$plugin", pluginId)), cancellationToken);

    public Task<(long Items, IReadOnlyList<PluginLabelCount> Top)> ReadLabelSummaryAsync(string pluginId, int top, CancellationToken cancellationToken) =>
        _db.ReadAsync<(long, IReadOnlyList<PluginLabelCount>)>(c =>
        {
            var run = c.Scalar<string>(null, "SELECT run_id FROM PluginLabelRuns WHERE plugin_id = $plugin AND state = 1", ("$plugin", pluginId));
            if (run is null)
            {
                return (0, []);
            }

            var items = c.Scalar<long>(null, "SELECT count(DISTINCT item_id) FROM PluginLabels WHERE run_id = $run", ("$run", run));
            var list = new List<PluginLabelCount>();
            using var command = c.Command(null, "SELECT label, count(*) AS n FROM PluginLabels WHERE run_id = $run GROUP BY label ORDER BY n DESC, label LIMIT $top",
                ("$run", run), ("$top", Math.Clamp(top, 1, 100)));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new PluginLabelCount(reader.GetString(0), reader.GetInt64(1)));
            }

            return (items, list);
        }, cancellationToken);

    public Task<IReadOnlyList<ItemPluginLabel>> ReadItemLabelsAsync(Guid itemId, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<ItemPluginLabel>>(c =>
        {
            var list = new List<ItemPluginLabel>();
            using var command = c.Command(null,
                "SELECT r.plugin_id, l.label FROM PluginLabels l JOIN PluginLabelRuns r ON r.run_id = l.run_id AND r.state = 1 WHERE l.item_id = $item ORDER BY r.plugin_id, l.label LIMIT 200",
                ("$item", itemId.ToDb()));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new ItemPluginLabel(reader.GetString(0), reader.GetString(1)));
            }

            return list;
        }, cancellationToken);
}
