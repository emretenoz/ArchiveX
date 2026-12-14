using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sync;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Catalog side of device sync (ADR-121…123, schema 10). Reads are bounded: id lists are passed as one JSON parameter
/// (<c>json_each</c>), never interpolated into SQL. Each import batch is one transaction that also moves the import cursor.
/// Nothing here opens, scans or registers a file or folder.
/// </summary>
public sealed partial class SqliteSyncCatalog : ISyncCatalog
{
    private const string TextKey = "content.text";

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteSyncCatalog(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    private static string Json(IEnumerable<Guid> ids) => JsonSerializer.Serialize(ids.Select(i => i.ToString("D")));

    private static string JsonText(IEnumerable<string> values) => JsonSerializer.Serialize(values);

    // ================================================================== export
    /// <summary>The selection as SQL: <c>SELECT i.id FROM … WHERE …</c> with exclusions (no ORDER/LIMIT).</summary>
    private (StringBuilder Sql, List<(string, object?)> Parameters) Selection(SqliteConnection c, ExportRequest request)
    {
        StringBuilder sql;
        var parameters = new List<(string, object?)>();
        if (request.Filter is { } filter)
        {
            var builder = ItemQuerySql.Create(SmartFilterJson.FilterOnly(filter) with { Trashed = false }, _clock.UtcNow, ItemQueryContext.Load(c));
            sql = builder.Build("i.id");
            parameters.AddRange(builder.Parameters);
        }
        else
        {
            // Keyset paging by id: the primary-key index keeps every page O(page) (another index would re-sort the catalog per page).
            sql = new StringBuilder("SELECT i.id FROM LibraryItems i INDEXED BY sqlite_autoindex_LibraryItems_1 WHERE +i.trashed_utc IS NULL");
        }

        if (request.ItemIds is { } ids)
        {
            sql.Append(" AND i.id IN (SELECT value FROM json_each($sel_ids))");
            parameters.Add(("$sel_ids", Json(ids)));
        }

        if (request.ExcludeSources.Count > 0)
        {
            sql.Append(" AND NOT EXISTS (SELECT 1 FROM FileLocations xs WHERE xs.item_id = i.id AND xs.kind = 2 AND xs.source_id IN (SELECT value FROM json_each($sel_xs)))");
            parameters.Add(("$sel_xs", Json(request.ExcludeSources)));
        }

        if (request.ExcludeExtensions.Count > 0)
        {
            sql.Append(" AND i.extension NOT IN (SELECT value FROM json_each($sel_xe))");
            parameters.Add(("$sel_xe", JsonText(request.ExcludeExtensions.Select(e => e.Trim().TrimStart('.').ToLowerInvariant()))));
        }

        if (request.ExcludeCollections.Count > 0)
        {
            sql.Append("""
                 AND NOT EXISTS (SELECT 1 FROM CollectionItems xc WHERE xc.item_id = i.id AND xc.collection_id IN (
                    WITH RECURSIVE sub(id) AS (SELECT value FROM json_each($sel_xc) UNION SELECT cc.id FROM Collections cc JOIN sub ON cc.parent_id = sub.id)
                    SELECT id FROM sub))
                """);
            parameters.Add(("$sel_xc", Json(request.ExcludeCollections)));
        }

        if (request.ExcludeUnavailable)
        {
            sql.Append(" AND i.availability = 1");
        }

        return (sql, parameters);
    }

    public Task<long> CountExportItemsAsync(ExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _db.ReadAsync(
            c =>
            {
                var (sql, parameters) = Selection(c, request);
                return c.Scalar<long>(null, "SELECT count(*) FROM (" + sql + ")", parameters.ToArray());
            },
            cancellationToken);
    }

    public Task<(long ContentText, long MediaLocation)> CountSensitiveAsync(ExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _db.ReadAsync(
            c =>
            {
                var (sql, parameters) = Selection(c, request);
                var p = parameters.ToArray();
                var content = c.Scalar<long>(null, $"SELECT count(*) FROM ({sql}) s WHERE EXISTS (SELECT 1 FROM Metadata m WHERE m.item_id = s.id AND m.key = '{TextKey}')", p);
                var gps = c.Scalar<long>(null, $"SELECT count(*) FROM ({sql}) s WHERE EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = s.id AND m.latitude IS NOT NULL)", p);
                return (content, gps);
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<ExportItemRef>> ReadExportRefsAsync(ExportRequest request, Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.ReadAsync<IReadOnlyList<ExportItemRef>>(
            c =>
            {
                var ids = request.Filter is null ? PageIds(c, request, afterId, limit) : WindowedIds(c, request, afterId, limit);
                return RefsFor(c, ids);
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<ExportItemRef>> ReadRefsAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _db.ReadAsync<IReadOnlyList<ExportItemRef>>(c => RefsFor(c, ids), cancellationToken);
    }

    /// <summary>The whole selection (sorted ids, 16 bytes each) in one statement: filtered exports page through this spool.</summary>
    public Task<long> WriteSelectionAsync(ExportRequest request, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);
        return _db.ReadAsync(
            c =>
            {
                var (sql, parameters) = Selection(c, request);
                sql.Append(" ORDER BY i.id");
                long count = 0;
                Span<byte> buffer = stackalloc byte[16];
                using var command = c.Command(null, sql.ToString(), parameters.ToArray());
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    reader.GetString(0).ToGuid().TryWriteBytes(buffer, bigEndian: true, out _);
                    output.Write(buffer);
                    count++;
                }

                return count;
            },
            cancellationToken);
    }

    private static List<ExportItemRef> RefsFor(SqliteConnection c, IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var json = Json(ids);
        var tags = Group(c, "SELECT item_id, tag_id FROM ItemTags WHERE item_id IN (SELECT value FROM json_each($ids))", json);
        var cols = Group(c, """
            SELECT ci.item_id, ci.collection_id FROM CollectionItems ci JOIN Collections col ON col.id = ci.collection_id AND col.is_smart = 0
            WHERE ci.item_id IN (SELECT value FROM json_each($ids))
            """, json);
        var sources = Group(c, "SELECT DISTINCT item_id, source_id FROM FileLocations WHERE kind = 2 AND source_id IS NOT NULL AND item_id IN (SELECT value FROM json_each($ids))", json);
        return ids.Select(id => new ExportItemRef(id, tags.GetValueOrDefault(id) ?? [], cols.GetValueOrDefault(id) ?? [], sources.GetValueOrDefault(id) ?? [])).ToList();
    }

    private const int SelectionWindow = 4000;

    private List<Guid> PageIds(SqliteConnection c, ExportRequest request, Guid? afterId, int limit)
    {
        var (sql, parameters) = Selection(c, request);
        sql.Append(" AND i.id > $sel_after ORDER BY i.id LIMIT $sel_limit");
        parameters.Add(("$sel_after", afterId?.ToDb() ?? string.Empty));
        parameters.Add(("$sel_limit", limit));
        return ReadIds(c, sql.ToString(), parameters);
    }

    /// <summary>
    /// A filtered selection is paged by walking the primary key in windows of <see cref="SelectionWindow"/> ids and applying the filter
    /// to each window: every id is looked at once per export pass. (Appending "id &gt; after ORDER BY id LIMIT n" to a filter query lets
    /// the planner evaluate the whole filter for every page — measured quadratic: 1M catalog, tag filter, 520 s for one pass.)
    /// </summary>
    private List<Guid> WindowedIds(SqliteConnection c, ExportRequest request, Guid? afterId, int limit)
    {
        var result = new List<Guid>(limit);
        var after = afterId?.ToDb() ?? string.Empty;
        while (result.Count < limit)
        {
            var window = ReadIds(c, "SELECT id FROM LibraryItems INDEXED BY sqlite_autoindex_LibraryItems_1 WHERE id > $a ORDER BY id LIMIT $n",
                [("$a", after), ("$n", SelectionWindow)]);
            if (window.Count == 0)
            {
                break;
            }

            var (sql, parameters) = Selection(c, request);
            sql.Append(" AND i.id IN (SELECT value FROM json_each($sel_window)) ORDER BY i.id");
            parameters.Add(("$sel_window", Json(window)));
            foreach (var id in ReadIds(c, sql.ToString(), parameters))
            {
                if (result.Count == limit)
                {
                    return result;
                }

                result.Add(id);
            }

            after = window[^1].ToDb();
        }

        return result;
    }

    private static List<Guid> ReadIds(SqliteConnection c, string sql, List<(string, object?)> parameters)
    {
        var ids = new List<Guid>();
        using var command = c.Command(null, sql, parameters.ToArray());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0).ToGuid());
        }

        return ids;
    }

    private static Dictionary<Guid, List<Guid>> Group(SqliteConnection c, string sql, string json)
    {
        var map = new Dictionary<Guid, List<Guid>>();
        using var command = c.Command(null, sql, ("$ids", json));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0).ToGuid();
            if (!map.TryGetValue(key, out var list))
            {
                map[key] = list = [];
            }

            list.Add(reader.GetString(1).ToGuid());
        }

        foreach (var list in map.Values)
        {
            list.Sort((a, b) => string.CompareOrdinal(a.ToDb(), b.ToDb()));
        }

        return map;
    }

    public Task<IReadOnlyList<PortableTag>> ReadTagsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _db.ReadAsync<IReadOnlyList<PortableTag>>(
            c =>
            {
                var list = new List<PortableTag>();
                using var command = c.Command(null, """
                    SELECT t.id, t.name, t.color, b.hash FROM Tags t LEFT JOIN SyncObjectState b ON b.record_key = 't:' || t.id
                    WHERE t.id IN (SELECT value FROM json_each($ids)) ORDER BY t.id
                    """, ("$ids", Json(ids)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new PortableTag(r.GetString(0).ToGuid(), r.GetString(1), r.GetNullableString(2)) { BaseHash = r.GetNullableString(3) });
                }

                return list;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<PortableCollection>> ReadCollectionsAsync(IReadOnlyCollection<Guid> ids, bool includeFilters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _db.ReadAsync<IReadOnlyList<PortableCollection>>(
            c =>
            {
                var all = new Dictionary<Guid, PortableCollection>();
                using (var command = c.Command(null, """
                    SELECT c.id, c.parent_id, c.name, c.description, c.is_smart, c.smart_query_json, b.hash
                    FROM Collections c LEFT JOIN SyncObjectState b ON b.record_key = 'c:' || c.id
                    """))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var smart = r.GetInt64(4) == 1;
                        all[r.GetString(0).ToGuid()] = new PortableCollection(r.GetString(0).ToGuid(), r.GetNullableString(1)?.ToGuid(), r.GetString(2),
                            r.GetNullableString(3), smart, smart ? r.GetNullableString(5) : null)
                        { BaseHash = r.GetNullableString(6) };
                    }
                }

                // The requested collections and their ancestors, parents before children (depth, then id).
                var wanted = new HashSet<Guid>();
                foreach (var id in ids)
                {
                    for (Guid? current = id; current is { } cur && all.TryGetValue(cur, out var col) && wanted.Add(cur); current = col.ParentId)
                    {
                    }
                }

                int Depth(Guid id)
                {
                    var depth = 0;
                    for (var p = all[id].ParentId; p is { } parent && all.ContainsKey(parent) && depth < 10_000; p = all[parent].ParentId)
                    {
                        depth++;
                    }

                    return depth;
                }

                return wanted.Where(id => includeFilters || !all[id].IsSmart)
                    .Select(id => (Id: id, Depth: Depth(id)))
                    .OrderBy(x => x.Depth).ThenBy(x => x.Id.ToDb(), StringComparer.Ordinal)
                    .Select(x => all[x.Id])
                    .Where(col => col.ParentId is null || wanted.Contains(col.ParentId.Value))
                    .ToList();
            },
            cancellationToken);
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();

    public Task<IReadOnlyList<(Guid Id, IReadOnlyList<Guid> References)>> ReadSmartCollectionRefsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<(Guid, IReadOnlyList<Guid>)>>(
            c =>
            {
                var list = new List<(Guid, IReadOnlyList<Guid>)>();
                using var command = c.Command(null, "SELECT id, smart_query_json FROM Collections WHERE is_smart = 1 ORDER BY id");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var refs = GuidPattern().Matches(r.GetNullableString(1) ?? string.Empty).Select(m => Guid.Parse(m.Value)).Distinct().ToList();
                    list.Add((r.GetString(0).ToGuid(), refs));
                }

                return list;
            },
            cancellationToken);

    public Task<IReadOnlyList<PortableSource>> ReadSourcesAsync(IReadOnlyCollection<Guid> ids, bool includeRootPaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _db.ReadAsync<IReadOnlyList<PortableSource>>(
            c =>
            {
                var list = new List<PortableSource>();
                using var command = c.Command(null, "SELECT id, display_name, root_path FROM Sources WHERE id IN (SELECT value FROM json_each($ids)) ORDER BY id", ("$ids", Json(ids)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new PortableSource(r.GetString(0).ToGuid(), r.GetString(1), includeRootPaths ? r.GetString(2) : null));
                }

                return list;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<PortableItem>> ReadItemsAsync(IReadOnlyList<Guid> ids, PortableCategories categories, IReadOnlySet<Guid> collectionUniverse, IReadOnlySet<Guid> excludedSources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(collectionUniverse);
        ArgumentNullException.ThrowIfNull(excludedSources);
        return _db.ReadAsync<IReadOnlyList<PortableItem>>(
            c =>
            {
                var json = Json(ids);
                var tags = categories.HasFlag(PortableCategories.Tags) ? Group(c, "SELECT item_id, tag_id FROM ItemTags WHERE item_id IN (SELECT value FROM json_each($ids))", json) : [];
                var cols = categories.HasFlag(PortableCategories.Collections)
                    ? Group(c, "SELECT ci.item_id, ci.collection_id FROM CollectionItems ci WHERE ci.item_id IN (SELECT value FROM json_each($ids))", json)
                    : [];
                var aliases = Group(c, "SELECT local_id, foreign_id FROM SyncIdMap WHERE kind = 3 AND local_id IN (SELECT value FROM json_each($ids))", json);
                var locations = new Dictionary<Guid, List<PortableLocation>>();
                var hashes = new Dictionary<Guid, string>();
                using (var command = c.Command(null, """
                    SELECT l.item_id, l.source_id, l.path, l.size_bytes, l.last_write_utc, s.root_path, l.content_hash, l.hashed_size, l.hashed_write_utc
                    FROM FileLocations l LEFT JOIN Sources s ON s.id = l.source_id
                    WHERE l.kind = 2 AND l.item_id IN (SELECT value FROM json_each($ids))
                    ORDER BY l.item_id, l.path_key
                    """, ("$ids", json)))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var item = r.GetString(0).ToGuid();
                        if (r.GetNullableString(6) is { } h && r.GetNullableInt64(7) == r.GetInt64(3) && r.GetNullableInt64(8) == r.GetNullableInt64(4))
                        {
                            hashes.TryAdd(item, h);
                        }

                        if (!categories.HasFlag(PortableCategories.Locations) || r.GetNullableString(1) is not { } source || r.GetNullableString(5) is not { } root)
                        {
                            continue;
                        }

                        var sourceId = source.ToGuid();
                        if (excludedSources.Contains(sourceId) || RelativeTo(root, r.GetString(2)) is not { } relative)
                        {
                            continue;
                        }

                        if (!locations.TryGetValue(item, out var list))
                        {
                            locations[item] = list = [];
                        }

                        list.Add(new PortableLocation(sourceId, relative, r.GetInt64(3), r.GetNullableInt64(4)));
                    }
                }

                var media = categories.HasFlag(PortableCategories.Media) ? ReadMedia(c, json, categories.HasFlag(PortableCategories.MediaLocation)) : [];
                var content = new Dictionary<Guid, string>();
                if (categories.HasFlag(PortableCategories.ContentText))
                {
                    using var command = c.Command(null, $"SELECT item_id, value FROM Metadata WHERE key = '{TextKey}' AND value IS NOT NULL AND item_id IN (SELECT value FROM json_each($ids))", ("$ids", json));
                    using var r = command.ExecuteReader();
                    while (r.Read())
                    {
                        var text = r.GetString(1);
                        content[r.GetString(0).ToGuid()] = text.Length > PortableFormat.MaxContentTextLength ? text[..PortableFormat.MaxContentTextLength] : text;
                    }
                }

                var bases = ReadBases(c, json, null);
                var result = new List<PortableItem>(ids.Count);
                using (var command = c.Command(null, """
                    SELECT id, display_name, description, is_favorite, size_bytes, content_hash, added_utc
                    FROM LibraryItems WHERE id IN (SELECT value FROM json_each($ids)) ORDER BY id
                    """, ("$ids", json)))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var id = r.GetString(0).ToGuid();
                        var b = bases.GetValueOrDefault(id);
                        result.Add(new PortableItem(id, r.GetString(1))
                        {
                            Description = categories.HasFlag(PortableCategories.Descriptions) ? r.GetNullableString(2) : null,
                            Favorite = categories.HasFlag(PortableCategories.Favorites) && r.GetInt64(3) == 1,
                            SizeBytes = r.GetInt64(4),
                            ContentSha256 = r.GetNullableString(5) ?? hashes.GetValueOrDefault(id),
                            AddedUtcMs = r.GetInt64(6),
                            Tags = tags.GetValueOrDefault(id) ?? [],
                            Collections = (cols.GetValueOrDefault(id) ?? []).Where(collectionUniverse.Contains).ToList(),
                            Locations = locations.GetValueOrDefault(id) ?? [],
                            Media = media.GetValueOrDefault(id),
                            ContentText = content.GetValueOrDefault(id),
                            Aliases = aliases.GetValueOrDefault(id) ?? [],
                            Base = b is null ? null : new PortableItemBase
                            {
                                Origin = b.Origin,
                                Sequence = b.OriginSequence,
                                Seen = b.Seen,
                                NameHash = b.NameHash,
                                DescriptionHash = categories.HasFlag(PortableCategories.Descriptions) ? b.DescriptionHash : null,
                                Favorite = categories.HasFlag(PortableCategories.Favorites) ? b.Favorite : null,
                                Tags = categories.HasFlag(PortableCategories.Tags) ? b.Tags?.ToList() : null,
                                Collections = categories.HasFlag(PortableCategories.Collections) ? b.Collections?.Where(collectionUniverse.Contains).ToList() : null,
                            },
                        });
                    }
                }

                return result;
            },
            cancellationToken);
    }

    /// <summary>The path of a file relative to its folder's root, or null when it is not inside it (never an absolute path).</summary>
    internal static string? RelativeTo(string root, string path)
    {
        if (!PathPolicy.IsWithin(root, path, allowEqual: false))
        {
            return null;
        }

        var relative = Path.GetRelativePath(root, path);
        return Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal) ? null : relative;
    }

    private static Dictionary<Guid, PortableMedia> ReadMedia(SqliteConnection c, string json, bool withLocation)
    {
        var map = new Dictionary<Guid, PortableMedia>();
        using var command = c.Command(null, """
            SELECT item_id, category, format, width, height, duration_ms, taken_local, taken_offset_min, camera_make, camera_model, lens,
                   title, artist, album, genre, year, latitude, longitude, altitude_m
            FROM MediaInfo WHERE state = 0 AND item_id IN (SELECT value FROM json_each($ids))
            """, ("$ids", json));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            int? I(int o) => r.IsDBNull(o) ? null : r.GetInt32(o);
            double? D(int o) => r.IsDBNull(o) ? null : r.GetDouble(o);
            map[r.GetString(0).ToGuid()] = new PortableMedia
            {
                Category = I(1), Format = r.GetNullableString(2), Width = I(3), Height = I(4), DurationMs = r.GetNullableInt64(5),
                TakenLocalMs = r.GetNullableInt64(6), TakenOffsetMinutes = I(7), CameraMake = r.GetNullableString(8), CameraModel = r.GetNullableString(9),
                Lens = r.GetNullableString(10), Title = r.GetNullableString(11), Artist = r.GetNullableString(12), Album = r.GetNullableString(13),
                Genre = r.GetNullableString(14), Year = I(15),
                Latitude = withLocation ? D(16) : null, Longitude = withLocation ? D(17) : null, AltitudeM = withLocation ? D(18) : null,
            };
        }

        return map;
    }

    /// <summary>RA-03: the bases agreed with <paramref name="peer"/> only (SyncPeerItemState).</summary>
    /// <remarks>Without a peer (an export): the newest agreement with any device (SyncItemState), which a package reports as its base.</remarks>
    private static Dictionary<Guid, LocalItemBase> ReadBases(SqliteConnection c, string json, Guid? peer)
    {
        var map = new Dictionary<Guid, LocalItemBase>();
        using var command = peer is { } p
            ? c.Command(null, """
                SELECT item_id, peer, origin_seq, name_hash, desc_hash, favorite, tags, collections, seen, details_hash
                FROM SyncPeerItemState WHERE peer = $peer AND item_id IN (SELECT value FROM json_each($ids))
                """, ("$ids", json), ("$peer", p.ToDb()))
            : c.Command(null, """
                SELECT item_id, origin, origin_seq, name_hash, desc_hash, favorite, tags, collections, seen, NULL
                FROM SyncItemState WHERE item_id IN (SELECT value FROM json_each($ids))
                """, ("$ids", json));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0).ToGuid()] = new LocalItemBase(r.GetString(1).ToGuid(), r.GetInt64(2), r.GetNullableString(3), r.GetNullableString(4),
                r.IsDBNull(5) ? null : r.GetInt64(5) == 1,
                r.IsDBNull(6) ? null : SyncHash.ParseSet(r.GetString(6)),
                r.IsDBNull(7) ? null : SyncHash.ParseSet(r.GetString(7)))
            {
                Seen = ParseSeen(r.GetNullableString(8)),
                DetailsHash = r.GetNullableString(9),
            };
        }

        return map;
    }

    internal static string? SeenText(IReadOnlyDictionary<Guid, long> seen) =>
        seen.Count == 0 ? null : string.Join(',', seen.OrderBy(kv => kv.Key.ToDb(), StringComparer.Ordinal).Select(kv => kv.Key.ToDb() + ":" + kv.Value.ToString(CultureInfo.InvariantCulture)));

    internal static Dictionary<Guid, long> ParseSeen(string? text)
    {
        var map = new Dictionary<Guid, long>();
        foreach (var part in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = part.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && Guid.TryParseExact(part[..colon], "D", out var device) && long.TryParse(part[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
            {
                map[device] = seq;
            }
        }

        return map;
    }

    public Task<IReadOnlyList<PortableTombstone>> ReadTombstonesAsync(bool includeItems, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<PortableTombstone>>(
            c =>
            {
                var list = new List<PortableTombstone>();
                using var command = c.Command(null, "SELECT record_key, deleted_utc, value_json FROM SyncTombstones ORDER BY record_key");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var key = r.GetString(0);
                    if (key.Length < 3 || !Guid.TryParseExact(key[2..], "D", out var id))
                    {
                        continue;
                    }

                    var kind = key[0] switch { 't' => TombstoneKind.Tag, 'c' => TombstoneKind.Collection, _ => TombstoneKind.Item };
                    if (kind == TombstoneKind.Item && !includeItems)
                    {
                        continue;
                    }

                    list.Add(new PortableTombstone(id, kind, r.GetInt64(1), kind == TombstoneKind.Item ? null : ImportPlanner.DeletedHash(r.GetNullableString(2), kind)));
                }

                return list;
            },
            cancellationToken);

    // ================================================================== import: reads
    public Task<LocalDefinitions> ReadDefinitionsAsync(Guid origin, CancellationToken cancellationToken) =>
        _db.ReadAsync(
            c =>
            {
                var tags = new Dictionary<Guid, LocalTag>();
                var byName = new Dictionary<string, Guid>(StringComparer.Ordinal);
                using (var command = c.Command(null, "SELECT id, name, color, name_key FROM Tags"))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var id = r.GetString(0).ToGuid();
                        tags[id] = new LocalTag(id, r.GetString(1), r.GetNullableString(2));
                        byName[r.GetString(3)] = id;
                    }
                }

                var collections = new Dictionary<Guid, LocalCollection>();
                using (var command = c.Command(null, """
                    SELECT c.id, c.parent_id, c.name, c.description, c.is_smart, c.smart_query_json,
                           EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.collection_id = c.id),
                           EXISTS (SELECT 1 FROM Collections ch WHERE ch.parent_id = c.id)
                    FROM Collections c
                    """))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var id = r.GetString(0).ToGuid();
                        var smart = r.GetInt64(4) == 1;
                        collections[id] = new LocalCollection(id, r.GetNullableString(1)?.ToGuid(), r.GetString(2), r.GetNullableString(3), smart,
                            smart ? r.GetNullableString(5) : null, r.GetInt64(6) == 1, r.GetInt64(7) == 1);
                    }
                }

                var bases = new Dictionary<string, LocalObjectBase>(StringComparer.Ordinal);
                // RA-03: the definition bases agreed with this origin only.
                using (var command = c.Command(null, "SELECT record_key, hash, peer, origin_seq FROM SyncPeerObjectState WHERE peer = $o", ("$o", origin.ToDb())))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        bases[r.GetString(0)] = new LocalObjectBase(r.GetString(1), r.GetString(2).ToGuid(), r.GetInt64(3));
                    }
                }

                var tombstones = new Dictionary<string, string?>(StringComparer.Ordinal);
                using (var command = c.Command(null, "SELECT record_key, value_json FROM SyncTombstones WHERE record_key >= 'c:' AND record_key < 'u'"))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        var key = r.GetString(0);
                        if (key[0] is 't' or 'c')
                        {
                            tombstones[key] = r.GetNullableString(1);
                        }
                    }
                }

                var tagMap = new Dictionary<Guid, Guid>();
                using (var command = c.Command(null, "SELECT foreign_id, local_id FROM SyncIdMap WHERE kind = 1"))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        tagMap[r.GetString(0).ToGuid()] = r.GetString(1).ToGuid();
                    }
                }

                var sourceMap = new Dictionary<Guid, Guid>();
                using (var command = c.Command(null, "SELECT foreign_source_id, local_source_id FROM SyncSourceMap WHERE origin = $o", ("$o", origin.ToDb())))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        sourceMap[r.GetString(0).ToGuid()] = r.GetString(1).ToGuid();
                    }
                }

                return new LocalDefinitions(tags, byName, collections, bases, tombstones, tagMap, sourceMap)
                {
                    StoresMediaLocation = LibrarySettings.Get(c, null, "media.location.store") == "1", // as WriteMedia decides
                };
            },
            cancellationToken);

    public Task<IReadOnlyList<ItemMatch>> MatchItemsAsync(IReadOnlyList<ItemMatchQuery> queries, bool matchByContent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queries);
        return _db.ReadAsync<IReadOnlyList<ItemMatch>>(
            c =>
            {
                var roots = new Dictionary<Guid, string?>();
                var result = new List<ItemMatch>(queries.Count);
                foreach (var q in queries)
                {
                    result.Add(Match(c, q, matchByContent, roots));
                }

                return result;
            },
            cancellationToken);
    }

    private static ItemMatch Match(SqliteConnection c, ItemMatchQuery q, bool matchByContent, Dictionary<Guid, string?> roots)
    {
        if (ItemRows.ItemExists(c, null, q.IncomingId))
        {
            return new ItemMatch(q.IncomingId, q.IncomingId, ItemMatchKind.SameId, false);
        }

        if (c.Scalar<string>(null, "SELECT local_id FROM SyncIdMap WHERE kind = 3 AND foreign_id = $f", ("$f", q.IncomingId.ToDb())) is { } recorded
            && ItemRows.ItemExists(c, null, recorded.ToGuid()))
        {
            return new ItemMatch(q.IncomingId, recorded.ToGuid(), ItemMatchKind.RecordedMatch, false);
        }

        foreach (var alias in q.Aliases.Order())
        {
            if (ItemRows.ItemExists(c, null, alias))
            {
                return new ItemMatch(q.IncomingId, alias, ItemMatchKind.Alias, false);
            }
        }

        foreach (var (source, relative, size) in q.Paths)
        {
            if (!roots.TryGetValue(source, out var root))
            {
                roots[source] = root = c.Scalar<string>(null, "SELECT root_path FROM Sources WHERE id = $s AND storage_state <> 7", ("$s", source.ToDb()));
            }

            if (root is null)
            {
                continue;
            }

            var full = Path.Join(root, relative);
            if (!PathPolicy.IsWithin(root, full, allowEqual: false))
            {
                continue;
            }

            using var command = c.Command(null, "SELECT l.item_id, l.size_bytes FROM FileLocations l WHERE l.kind = 2 AND l.path_key = $k", ("$k", PathKey.From(full)));
            using var r = command.ExecuteReader();
            if (r.Read() && r.GetInt64(1) == size)
            {
                return new ItemMatch(q.IncomingId, r.GetString(0).ToGuid(), ItemMatchKind.MappedLocation, false);
            }
        }

        if (matchByContent && q.ContentSha256 is { } sha)
        {
            var candidates = new List<Guid>();
            using (var command = c.Command(null, """
                SELECT id FROM LibraryItems WHERE content_hash = $h AND trashed_utc IS NULL
                UNION
                SELECT l.item_id FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                WHERE l.content_hash = $h AND l.hashed_size = l.size_bytes AND l.hashed_write_utc IS l.last_write_utc AND i.trashed_utc IS NULL
                LIMIT 2
                """, ("$h", sha)))
            using (var r = command.ExecuteReader())
            {
                while (r.Read())
                {
                    candidates.Add(r.GetString(0).ToGuid());
                }
            }

            if (candidates.Count == 1)
            {
                return new ItemMatch(q.IncomingId, candidates[0], ItemMatchKind.ContentHash, false);
            }
        }

        var deleted = c.Scalar<long>(null, "SELECT count(*) FROM SyncTombstones WHERE record_key = $k", ("$k", "i:" + q.IncomingId.ToDb())) > 0;
        return new ItemMatch(q.IncomingId, null, ItemMatchKind.None, deleted);
    }

    public Task<IReadOnlyDictionary<Guid, LocalItem>> ReadLocalItemsAsync(IReadOnlyCollection<Guid> ids, Guid peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, LocalItem>>(new Dictionary<Guid, LocalItem>());
        }

        return _db.ReadAsync<IReadOnlyDictionary<Guid, LocalItem>>(c => ReadLocalItems(c, null, ids, peer), cancellationToken);
    }

    private static Dictionary<Guid, LocalItem> ReadLocalItems(SqliteConnection c, SqliteTransaction? tx, IReadOnlyCollection<Guid> ids, Guid peer)
    {
        var json = Json(ids);
        var tags = GroupTx(c, tx, "SELECT item_id, tag_id FROM ItemTags WHERE item_id IN (SELECT value FROM json_each($ids))", json);
        var cols = GroupTx(c, tx, """
            SELECT ci.item_id, ci.collection_id FROM CollectionItems ci JOIN Collections col ON col.id = ci.collection_id AND col.is_smart = 0
            WHERE ci.item_id IN (SELECT value FROM json_each($ids))
            """, json);
        var bases = tx is null ? ReadBases(c, json, peer) : [];
        var exported = tx is null ? ReadExported(c, json, peer) : [];
        var foreign = new Dictionary<Guid, List<PortableLocation>>();
        var media = new Dictionary<Guid, PortableMedia>();
        var content = new Dictionary<Guid, string>();
        if (tx is null)
        {
            // RA-03: the placeholder details a package from this device would replace, shown next to the incoming ones.
            using (var detailsCommand = c.Command(null, """
                SELECT f.item_id, f.source_id, f.relative_path, f.size_bytes, f.last_write_utc FROM SyncForeignLocations f
                WHERE f.origin = $peer AND f.item_id IN (SELECT value FROM json_each($ids))
                  AND NOT EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = f.item_id)
                """, ("$ids", json), ("$peer", peer.ToDb())))
            using (var dr = detailsCommand.ExecuteReader())
            {
                while (dr.Read())
                {
                    var item = dr.GetString(0).ToGuid();
                    if (!foreign.TryGetValue(item, out var list))
                    {
                        foreign[item] = list = [];
                    }

                    list.Add(new PortableLocation(dr.GetString(1).ToGuid(), dr.GetString(2), dr.GetInt64(3), dr.GetNullableInt64(4)));
                }
            }

            var placeholders = Json(SearchIndexWriter.ItemIds(c, null,
                "SELECT i.id FROM LibraryItems i WHERE i.id IN (SELECT value FROM json_each($ids)) AND NOT EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = i.id)",
                ("$ids", json)).ToList());
            media = ReadMedia(c, placeholders, withLocation: true);
            using (var detailsCommand = c.Command(null, $"SELECT item_id, value FROM Metadata WHERE key = '{TextKey}' AND value IS NOT NULL AND item_id IN (SELECT value FROM json_each($ids))",
                ("$ids", placeholders)))
            using (var dr = detailsCommand.ExecuteReader())
            {
                while (dr.Read())
                {
                    content[dr.GetString(0).ToGuid()] = dr.GetString(1);
                }
            }
        }

        var map = new Dictionary<Guid, LocalItem>();
        using var command = c.Command(tx, """
            SELECT i.id, i.display_name, i.description, i.is_favorite, i.trashed_utc, i.size_bytes,
                   EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = i.id)
            FROM LibraryItems i WHERE i.id IN (SELECT value FROM json_each($ids))
            """, ("$ids", json));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0).ToGuid();
            map[id] = new LocalItem
            {
                Id = id, Name = r.GetString(1), Description = r.GetNullableString(2), Favorite = r.GetInt64(3) == 1, Trashed = !r.IsDBNull(4),
                SizeBytes = r.GetInt64(5), HasLocations = r.GetInt64(6) == 1,
                Tags = (tags.GetValueOrDefault(id) ?? []).ToHashSet(), Collections = (cols.GetValueOrDefault(id) ?? []).ToHashSet(),
                Base = bases.GetValueOrDefault(id),
                Exported = exported.GetValueOrDefault(id),
                ForeignLocations = foreign.GetValueOrDefault(id) ?? [],
                Media = media.GetValueOrDefault(id),
                ContentText = content.GetValueOrDefault(id),
            };
        }

        return map;
    }

    /// <summary>CHECK2-007 / RA-03: the exported values delivered to <paramref name="peer"/> (SyncPeerExportLedger), per item.</summary>
    private static Dictionary<Guid, ExportedValues> ReadExported(SqliteConnection c, string json, Guid peer)
    {
        var map = new Dictionary<Guid, ExportedValues>();
        using var command = c.Command(null, """
            SELECT item_id, name_hash, desc_hash, favorite, tags, collections
            FROM SyncPeerExportLedger WHERE peer = $peer AND item_id IN (SELECT value FROM json_each($ids))
            """, ("$ids", json), ("$peer", peer.ToDb()));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0).ToGuid()] = new ExportedValues(r.GetNullableString(1), r.GetNullableString(2), r.IsDBNull(3) ? null : r.GetInt64(3) == 1,
                r.IsDBNull(4) ? null : SyncHash.ParseSet(r.GetString(4)), r.IsDBNull(5) ? null : SyncHash.ParseSet(r.GetString(5)));
        }

        return map;
    }

    public Task StageExportedAsync(Guid exportId, IReadOnlyList<(Guid ItemId, ExportedValues Values)> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items.Count == 0 ? Task.CompletedTask : _db.WriteAsync(
            (c, tx) =>
            {
                // One prepared statement per page (measured: a new command per row tripled the export time of a 10k catalog).
                using var command = c.Command(tx, """
                    INSERT OR REPLACE INTO SyncExportStaging (export_id, item_id, name_hash, desc_hash, favorite, tags, collections, staged_utc)
                    SELECT $e, $i, $n, $d, $f, $t, $c, $now WHERE EXISTS (SELECT 1 FROM LibraryItems WHERE id = $i)
                    """, ("$e", exportId.ToDb()), ("$i", null), ("$n", null), ("$d", null), ("$f", null), ("$t", null), ("$c", null),
                    ("$now", _clock.UtcNow.ToDb()));
                command.Prepare();
                foreach (var (itemId, v) in items)
                {
                    command.Parameters["$i"].Value = itemId.ToDb();
                    command.Parameters["$n"].Value = (object?)v.NameHash ?? DBNull.Value;
                    command.Parameters["$d"].Value = (object?)v.DescriptionHash ?? DBNull.Value;
                    command.Parameters["$f"].Value = v.Favorite is null ? DBNull.Value : v.Favorite.Value ? 1 : 0;
                    command.Parameters["$t"].Value = v.Tags is null ? DBNull.Value : SyncHash.SetText(v.Tags);
                    command.Parameters["$c"].Value = v.Collections is null ? DBNull.Value : SyncHash.SetText(v.Collections);
                    command.ExecuteNonQuery();
                }
            },
            cancellationToken);
    }

    public Task CommitExportedAsync(Guid exportId, Guid packageId, Guid? recipient, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                if (recipient is { } peer)
                {
                    // RA-03: an export made for one device is an agreement with that device only; fields not in it keep their value.
                    c.Execute(tx, """
                        INSERT INTO SyncPeerExportLedger (item_id, peer, name_hash, desc_hash, favorite, tags, collections, package_id, bound_utc)
                        SELECT item_id, $r, name_hash, desc_hash, favorite, tags, collections, $p, $now FROM SyncExportStaging WHERE export_id = $e AND true
                        ON CONFLICT (item_id, peer) DO UPDATE SET
                            name_hash = coalesce(excluded.name_hash, name_hash), desc_hash = coalesce(excluded.desc_hash, desc_hash),
                            favorite = coalesce(excluded.favorite, favorite), tags = coalesce(excluded.tags, tags),
                            collections = coalesce(excluded.collections, collections), package_id = excluded.package_id, bound_utc = excluded.bound_utc
                        """, ("$e", exportId.ToDb()), ("$r", peer.ToDb()), ("$p", packageId.ToDb()), ("$now", _clock.UtcNow.ToDb()));
                }

                // A field that was not part of this export keeps the value of the export that last carried it.
                c.Execute(tx, """
                    INSERT INTO SyncExportLedger (item_id, name_hash, desc_hash, favorite, tags, collections, package_id, exported_utc)
                    SELECT item_id, name_hash, desc_hash, favorite, tags, collections, $p, $now FROM SyncExportStaging WHERE export_id = $e AND true
                    ON CONFLICT (item_id) DO UPDATE SET
                        name_hash = coalesce(excluded.name_hash, name_hash), desc_hash = coalesce(excluded.desc_hash, desc_hash),
                        favorite = coalesce(excluded.favorite, favorite), tags = coalesce(excluded.tags, tags),
                        collections = coalesce(excluded.collections, collections), package_id = excluded.package_id, exported_utc = excluded.exported_utc
                    """, ("$e", exportId.ToDb()), ("$p", packageId.ToDb()), ("$now", _clock.UtcNow.ToDb()));
                c.Execute(tx, "DELETE FROM SyncExportStaging WHERE export_id = $e", ("$e", exportId.ToDb()));
            },
            cancellationToken);

    public Task<long> BindExportToPeerAsync(Guid packageId, Guid peer, PortableCategories categories, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                // RA-03: only items whose last export is still this package, and only the fields this package carried (a field the
                // ledger kept from an earlier export never reached this device with this package).
                bool Has(PortableCategories x) => categories.HasFlag(x);
                return (long)c.Execute(tx, $"""
                    INSERT INTO SyncPeerExportLedger (item_id, peer, name_hash, desc_hash, favorite, tags, collections, package_id, bound_utc)
                    SELECT item_id, $r, name_hash, {(Has(PortableCategories.Descriptions) ? "desc_hash" : "NULL")}, {(Has(PortableCategories.Favorites) ? "favorite" : "NULL")},
                           {(Has(PortableCategories.Tags) ? "tags" : "NULL")}, {(Has(PortableCategories.Collections) ? "collections" : "NULL")}, $p, $now
                    FROM SyncExportLedger WHERE package_id = $p AND true
                    ON CONFLICT (item_id, peer) DO UPDATE SET
                        name_hash = coalesce(excluded.name_hash, name_hash), desc_hash = coalesce(excluded.desc_hash, desc_hash),
                        favorite = coalesce(excluded.favorite, favorite), tags = coalesce(excluded.tags, tags),
                        collections = coalesce(excluded.collections, collections), package_id = excluded.package_id, bound_utc = excluded.bound_utc
                    """, ("$r", peer.ToDb()), ("$p", packageId.ToDb()), ("$now", _clock.UtcNow.ToDb()));
            },
            cancellationToken);

    public Task DiscardExportedAsync(Guid exportId, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, "DELETE FROM SyncExportStaging WHERE export_id = $e OR staged_utc < $old",
                ("$e", exportId.ToDb()), ("$old", (_clock.UtcNow - TimeSpan.FromDays(1)).ToDb())),
            cancellationToken);

    private static Dictionary<Guid, List<Guid>> GroupTx(SqliteConnection c, SqliteTransaction? tx, string sql, string json)
    {
        var map = new Dictionary<Guid, List<Guid>>();
        using var command = c.Command(tx, sql, ("$ids", json));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0).ToGuid();
            if (!map.TryGetValue(key, out var list))
            {
                map[key] = list = [];
            }

            list.Add(reader.GetString(1).ToGuid());
        }

        return map;
    }

    public Task<IReadOnlyList<LocalSourceInfo>> ListLocalSourcesAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<LocalSourceInfo>>(
            c =>
            {
                var list = new List<LocalSourceInfo>();
                using var command = c.Command(null, "SELECT id, display_name, root_path, storage_state FROM Sources WHERE storage_state <> 7 ORDER BY upper(display_name), id");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new LocalSourceInfo(r.GetString(0).ToGuid(), r.GetString(1), r.GetString(2), r.GetInt64(3) is 0 or 1));
                }

                return list;
            },
            cancellationToken);

    public string? NormalizeIncomingFilter(string filter, IReadOnlyDictionary<Guid, Guid> idMap)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(idMap);
        try
        {
            var mapped = GuidPattern().Replace(filter, m =>
                Guid.TryParse(m.Value, out var id) && idMap.TryGetValue(id, out var local) ? local.ToDb() : m.Value);
            var query = SmartFilterJson.Deserialize(mapped);
            ItemQuerySql.Validate(query);
            return SmartFilterJson.Serialize(query);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    // ================================================================== import records
    public Task CreateImportAsync(ImportRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        return _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                INSERT INTO SyncImports (id, package_id, package_path, package_sha256, origin, origin_label, sequence, state, options_json, created_utc)
                VALUES ($id, $p, $path, $sha, $o, $l, $s, $st, $opt, $now)
                """,
                ("$id", record.Id.ToDb()), ("$p", record.PackageId.ToDb()), ("$path", record.PackagePath), ("$sha", record.PackageSha256),
                ("$o", record.Origin.ToDb()), ("$l", record.OriginLabel), ("$s", record.Sequence), ("$st", (int)record.State),
                ("$opt", record.OptionsJson), ("$now", record.CreatedUtc.ToDb())),
            cancellationToken);
    }

    public Task UpdateImportAsync(Guid importId, ImportState state, string? summaryJson, long? cursor, long? conflicts, long? unresolved, string? errorMessage, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    UPDATE SyncImports SET state = $st, summary_json = coalesce($sum, summary_json), cursor = coalesce($cur, cursor),
                        conflicts = coalesce($con, conflicts), unresolved = coalesce($un, unresolved), error = $err,
                        applied_utc = CASE WHEN $st = 1 THEN coalesce(applied_utc, $now) ELSE applied_utc END,
                        finished_utc = CASE WHEN $st IN (2, 3, 4, 6) THEN $now ELSE finished_utc END
                    WHERE id = $id
                    """,
                    ("$st", (int)state), ("$sum", summaryJson), ("$cur", cursor), ("$con", conflicts), ("$un", unresolved),
                    ("$err", errorMessage is { Length: > 2000 } ? errorMessage[..2000] : errorMessage), ("$now", now), ("$id", importId.ToDb()));
            },
            cancellationToken);

    public Task UpdateImportOptionsAsync(Guid importId, string optionsJson, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "UPDATE SyncImports SET options_json = $o WHERE id = $id", ("$o", optionsJson), ("$id", importId.ToDb())), cancellationToken);

    private const string ImportColumns = "id, package_id, package_path, package_sha256, origin, origin_label, sequence, state, options_json, summary_json, cursor, conflicts, unresolved, error, created_utc, applied_utc, finished_utc, review_revision";

    private static ImportRecord ReadImport(SqliteDataReader r) => new()
    {
        Id = r.GetString(0).ToGuid(), PackageId = r.GetString(1).ToGuid(), PackagePath = r.GetString(2), PackageSha256 = r.GetString(3),
        Origin = r.GetString(4).ToGuid(), OriginLabel = r.GetString(5), Sequence = r.GetInt64(6), State = (ImportState)r.GetInt32(7),
        OptionsJson = r.GetNullableString(8), SummaryJson = r.GetNullableString(9), Cursor = r.GetInt64(10), Conflicts = r.GetInt64(11),
        Unresolved = r.GetInt64(12), Error = r.GetNullableString(13), CreatedUtc = r.GetInt64(14).ToTime(), AppliedUtc = r.GetNullableInt64(15)?.ToTime(),
        FinishedUtc = r.GetNullableInt64(16)?.ToTime(), ReviewRevision = r.GetInt64(17),
    };

    public Task<ImportRecord?> GetImportAsync(Guid importId, CancellationToken cancellationToken) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, $"SELECT {ImportColumns} FROM SyncImports WHERE id = $id", ("$id", importId.ToDb()));
                using var r = command.ExecuteReader();
                return r.Read() ? ReadImport(r) : null;
            },
            cancellationToken);

    public Task<IReadOnlyList<ImportRecord>> ListImportsAsync(int limit, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<ImportRecord>>(
            c =>
            {
                var list = new List<ImportRecord>();
                using var command = c.Command(null, $"SELECT {ImportColumns} FROM SyncImports ORDER BY created_utc DESC, id DESC LIMIT $l", ("$l", Math.Clamp(limit, 1, 1000)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadImport(r));
                }

                return list;
            },
            cancellationToken);

    public Task ClearConflictsAsync(Guid importId, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "DELETE FROM SyncImportConflicts WHERE import_id = $id", ("$id", importId.ToDb())), cancellationToken);

    public Task<long> StartAnalysisAsync(Guid importId, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                c.Execute(tx, "DELETE FROM SyncImportConflicts WHERE import_id = $id", ("$id", importId.ToDb()));
                c.Execute(tx, "DELETE FROM SyncImportChanges WHERE import_id = $id", ("$id", importId.ToDb()));
                c.Execute(tx, "UPDATE SyncImports SET review_revision = review_revision + 1 WHERE id = $id", ("$id", importId.ToDb()));
                return c.Scalar<long?>(tx, "SELECT review_revision FROM SyncImports WHERE id = $id", ("$id", importId.ToDb()))
                    ?? throw new InvalidOperationException($"Import {importId} does not exist.");
            },
            cancellationToken);

    public Task SaveChangesAsync(Guid importId, IReadOnlyList<SyncChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var seq = c.Scalar<long?>(tx, "SELECT max(seq) FROM SyncImportChanges WHERE import_id = $id", ("$id", importId.ToDb())) ?? 0;
                using var insert = c.Command(tx, """
                    INSERT OR IGNORE INTO SyncImportChanges (import_id, seq, record_key, field, kind, label, local_text, incoming_text, local_hash, incoming_hash)
                    VALUES ($id, $seq, $k, $f, $kind, $label, $lt, $it, $lh, $ih)
                    """,
                    ("$id", importId.ToDb()), ("$seq", 0L), ("$k", string.Empty), ("$f", 0), ("$kind", 0), ("$label", null), ("$lt", null), ("$it", null),
                    ("$lh", string.Empty), ("$ih", string.Empty));
                insert.Prepare();
                foreach (var x in changes)
                {
                    // A second change of the same record and field (two incoming records matched to one local item) is not recorded:
                    // applying it then finds no reviewed change for its values and leaves the field alone.
                    seq++;
                    insert.Parameters["$seq"].Value = seq;
                    insert.Parameters["$k"].Value = x.RecordKey;
                    insert.Parameters["$f"].Value = (int)x.Field;
                    insert.Parameters["$kind"].Value = (int)x.Kind;
                    insert.Parameters["$label"].Value = (object?)x.Label ?? DBNull.Value;
                    insert.Parameters["$lt"].Value = (object?)x.LocalText ?? DBNull.Value;
                    insert.Parameters["$it"].Value = (object?)x.IncomingText ?? DBNull.Value;
                    insert.Parameters["$lh"].Value = x.LocalHash;
                    insert.Parameters["$ih"].Value = x.IncomingHash;
                    insert.ExecuteNonQuery();
                }
            },
            cancellationToken);
    }

    private const string ChangeColumns = "seq, record_key, field, kind, label, local_text, incoming_text, local_hash, incoming_hash, shown";

    private static SyncChange ReadChange(SqliteDataReader r) => new()
    {
        Seq = r.GetInt64(0), RecordKey = r.GetString(1), Field = (ConflictField)r.GetInt32(2), Kind = (SyncChangeKind)r.GetInt32(3), Label = r.GetNullableString(4),
        LocalText = r.GetNullableString(5), IncomingText = r.GetNullableString(6), LocalHash = r.GetString(7), IncomingHash = r.GetString(8),
        Shown = r.GetInt64(9) == 1,
    };

    public Task MarkChangesShownAsync(Guid importId, IReadOnlyCollection<long> seqs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seqs);
        return _db.WriteAsync(
            (c, tx) => c.Execute(tx, "UPDATE SyncImportChanges SET shown = 1 WHERE import_id = $id AND shown = 0 AND seq IN (SELECT value FROM json_each($seqs))",
                ("$id", importId.ToDb()), ("$seqs", JsonSerializer.Serialize(seqs))),
            cancellationToken);
    }

    public Task<long> CountShownChangesAsync(Guid importId, CancellationToken cancellationToken) =>
        _db.ReadAsync(c => c.Scalar<long>(null, "SELECT count(*) FROM SyncImportChanges WHERE import_id = $id AND shown = 1", ("$id", importId.ToDb())), cancellationToken);

    public Task<IReadOnlyList<SyncChange>> ReadChangesAsync(Guid importId, ConflictField? field, long afterSeq, int limit, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<SyncChange>>(
            c =>
            {
                var list = new List<SyncChange>();
                using var command = c.Command(null, field is null
                        ? $"SELECT {ChangeColumns} FROM SyncImportChanges WHERE import_id = $id AND seq > $after ORDER BY seq LIMIT $l"
                        : $"SELECT {ChangeColumns} FROM SyncImportChanges WHERE import_id = $id AND field = $f AND seq > $after ORDER BY seq LIMIT $l",
                    ("$id", importId.ToDb()), ("$f", (int?)field), ("$after", afterSeq), ("$l", Math.Clamp(limit, 1, 1000)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadChange(r));
                }

                return list;
            },
            cancellationToken);

    public Task<IReadOnlyDictionary<ConflictField, long>> CountChangesAsync(Guid importId, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyDictionary<ConflictField, long>>(
            c =>
            {
                var map = new Dictionary<ConflictField, long>();
                using var command = c.Command(null, "SELECT field, count(*) FROM SyncImportChanges WHERE import_id = $id GROUP BY field", ("$id", importId.ToDb()));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    map[(ConflictField)r.GetInt32(0)] = r.GetInt64(1);
                }

                return map;
            },
            cancellationToken);

    public Task<IReadOnlyDictionary<(string RecordKey, ConflictField Field), SyncChange>> ReadChangesForAsync(Guid importId, IReadOnlyCollection<string> recordKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordKeys);
        return _db.ReadAsync<IReadOnlyDictionary<(string, ConflictField), SyncChange>>(
            c =>
            {
                var map = new Dictionary<(string, ConflictField), SyncChange>();
                using var command = c.Command(null, $"""
                    SELECT {ChangeColumns} FROM SyncImportChanges INDEXED BY UX_SyncImportChanges_Record
                    WHERE import_id = $id AND record_key IN (SELECT value FROM json_each($keys))
                    """, ("$id", importId.ToDb()), ("$keys", JsonText(recordKeys)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var change = ReadChange(r);
                    map[(change.RecordKey, change.Field)] = change;
                }

                return map;
            },
            cancellationToken);
    }

    public Task SaveConflictsAsync(Guid importId, IReadOnlyList<SyncConflict> conflicts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conflicts);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var seq = c.Scalar<long?>(tx, "SELECT max(seq) FROM SyncImportConflicts WHERE import_id = $id", ("$id", importId.ToDb())) ?? 0;
                foreach (var x in conflicts)
                {
                    seq++;
                    c.Execute(tx, """
                        INSERT OR IGNORE INTO SyncImportConflicts (import_id, seq, record_key, field, kind, label, local_text, incoming_text, local_hash, can_merge, resolution)
                        VALUES ($id, $seq, $k, $f, $kind, $label, $lt, $it, $lh, $m, 0)
                        """,
                        ("$id", importId.ToDb()), ("$seq", seq), ("$k", x.RecordKey), ("$f", (int)x.Field), ("$kind", (int)x.Kind), ("$label", x.Label),
                        ("$lt", x.LocalText), ("$it", x.IncomingText), ("$lh", x.LocalHash), ("$m", x.CanMerge ? 1 : 0));
                }
            },
            cancellationToken);
    }

    private const string ConflictColumns = "seq, record_key, field, kind, label, local_text, incoming_text, local_hash, can_merge, resolution";

    private static SyncConflict ReadConflict(SqliteDataReader r) => new()
    {
        Seq = r.GetInt64(0), RecordKey = r.GetString(1), Field = (ConflictField)r.GetInt32(2), Kind = (ConflictKind)r.GetInt32(3), Label = r.GetNullableString(4),
        LocalText = r.GetNullableString(5), IncomingText = r.GetNullableString(6), LocalHash = r.GetNullableString(7), CanMerge = r.GetInt64(8) == 1,
        Resolution = (ConflictResolution)r.GetInt32(9),
    };

    public Task<IReadOnlyList<SyncConflict>> ReadConflictsAsync(Guid importId, ConflictKind? kind, long afterSeq, int limit, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<SyncConflict>>(
            c =>
            {
                var list = new List<SyncConflict>();
                using var command = c.Command(null, kind is null
                        ? $"SELECT {ConflictColumns} FROM SyncImportConflicts WHERE import_id = $id AND seq > $after ORDER BY seq LIMIT $l"
                        : $"SELECT {ConflictColumns} FROM SyncImportConflicts WHERE import_id = $id AND kind = $k AND seq > $after ORDER BY seq LIMIT $l",
                    ("$id", importId.ToDb()), ("$k", (int?)kind), ("$after", afterSeq), ("$l", Math.Clamp(limit, 1, 1000)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadConflict(r));
                }

                return list;
            },
            cancellationToken);

    public Task<IReadOnlyDictionary<ConflictKind, (long Total, long Unresolved)>> CountConflictsAsync(Guid importId, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyDictionary<ConflictKind, (long, long)>>(
            c =>
            {
                var map = new Dictionary<ConflictKind, (long, long)>();
                using var command = c.Command(null, "SELECT kind, count(*), sum(resolution = 0) FROM SyncImportConflicts WHERE import_id = $id GROUP BY kind", ("$id", importId.ToDb()));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    map[(ConflictKind)r.GetInt32(0)] = (r.GetInt64(1), r.GetInt64(2));
                }

                return map;
            },
            cancellationToken);

    public Task<long> SetResolutionAsync(Guid importId, ConflictResolution resolution, ConflictKind? kind, IReadOnlyCollection<long>? seqs, bool onlyUnresolved, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(resolution))
        {
            throw new ArgumentOutOfRangeException(nameof(resolution));
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                // "Merge" only applies where a merge is possible (sets); elsewhere the conflict keeps its previous resolution.
                var sql = new StringBuilder("UPDATE SyncImportConflicts SET resolution = $r WHERE import_id = $id");
                var parameters = new List<(string, object?)> { ("$r", (int)resolution), ("$id", importId.ToDb()) };
                if (resolution == ConflictResolution.Merge)
                {
                    sql.Append(" AND can_merge = 1");
                }

                if (kind is { } k)
                {
                    sql.Append(" AND kind = $k");
                    parameters.Add(("$k", (int)k));
                }

                if (seqs is not null)
                {
                    sql.Append(" AND seq IN (SELECT value FROM json_each($seqs))");
                    parameters.Add(("$seqs", JsonSerializer.Serialize(seqs)));
                }

                if (onlyUnresolved)
                {
                    sql.Append(" AND resolution = 0");
                }

                return (long)c.Execute(tx, sql.ToString(), parameters.ToArray());
            },
            cancellationToken);
    }

    public Task<IReadOnlyDictionary<(string RecordKey, ConflictField Field), SyncConflict>> ReadConflictsForAsync(Guid importId, IReadOnlyCollection<string> recordKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordKeys);
        return _db.ReadAsync<IReadOnlyDictionary<(string, ConflictField), SyncConflict>>(
            c =>
            {
                var map = new Dictionary<(string, ConflictField), SyncConflict>();
                using var command = c.Command(null, $"""
                    SELECT {ConflictColumns} FROM SyncImportConflicts INDEXED BY UX_SyncImportConflicts_Record
                    WHERE import_id = $id AND record_key IN (SELECT value FROM json_each($keys))
                    """, ("$id", importId.ToDb()), ("$keys", JsonText(recordKeys)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var conflict = ReadConflict(r);
                    map[(conflict.RecordKey, conflict.Field)] = conflict;
                }

                return map;
            },
            cancellationToken);
    }

    public Task SetSourceMapAsync(Guid origin, Guid foreignSourceId, Guid? localSourceId, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                if (localSourceId is { } local)
                {
                    c.Execute(tx, "INSERT OR REPLACE INTO SyncSourceMap (origin, foreign_source_id, local_source_id, mapped_utc) VALUES ($o, $f, $l, $now)",
                        ("$o", origin.ToDb()), ("$f", foreignSourceId.ToDb()), ("$l", local.ToDb()), ("$now", _clock.UtcNow.ToDb()));
                }
                else
                {
                    c.Execute(tx, "DELETE FROM SyncSourceMap WHERE origin = $o AND foreign_source_id = $f", ("$o", origin.ToDb()), ("$f", foreignSourceId.ToDb()));
                }
            },
            cancellationToken);

    public Task RecordPeerAsync(Guid origin, string label, long sequence, Guid packageId, CancellationToken cancellationToken) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    INSERT INTO SyncPeers (device_id, label, first_seen_utc, last_import_utc, last_sequence, last_package_id)
                    VALUES ($d, $l, $now, $now, $s, $p)
                    ON CONFLICT (device_id) DO UPDATE SET label = excluded.label, last_import_utc = excluded.last_import_utc,
                        last_sequence = max(last_sequence, excluded.last_sequence), last_package_id = excluded.last_package_id
                    """, ("$d", origin.ToDb()), ("$l", label), ("$now", now), ("$s", sequence), ("$p", packageId.ToDb()));
            },
            cancellationToken);

    public Task<long> CountPlaceholdersAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync(c => c.Scalar<long>(null, PlaceholderCountSql), cancellationToken);

    /// <summary>Items imported from another device that have no copy here (shared with the database check).</summary>
    internal const string PlaceholderCountSql = """
        SELECT count(*) FROM SyncItemState s
        WHERE NOT EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = s.item_id)
        """;

    // ================================================================== import: apply
    public Task<long> ApplyBatchAsync(Guid importId, ImportBatch batch, long cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var now = _clock.UtcNow.ToDb();
                var reindex = new HashSet<Guid>();
                var leftAlone = new HashSet<string>(StringComparer.Ordinal); // RA-03: records changed here since the plan
                foreach (var (kind, foreign, local) in batch.IdMaps)
                {
                    c.Execute(tx, "INSERT OR REPLACE INTO SyncIdMap (kind, foreign_id, local_id, origin, mapped_utc) VALUES ($k, $f, $l, $o, $now)",
                        ("$k", (int)kind), ("$f", foreign.ToDb()), ("$l", local.ToDb()), ("$o", batch.Origin.ToDb()), ("$now", now));
                }

                foreach (var (key, expected) in batch.Expected)
                {
                    if (!string.Equals(CurrentHash(c, tx, key), expected, StringComparison.Ordinal))
                    {
                        leftAlone.Add(key);
                    }
                }

                ApplyTags(c, tx, batch, reindex, leftAlone);
                ApplyCollections(c, tx, batch, now, reindex, leftAlone);
                foreach (var (key, hash) in batch.ObjectBases)
                {
                    if (leftAlone.Contains(key))
                    {
                        continue; // RA-03: not written, so the base does not move either
                    }

                    if (!batch.PeerAuthenticated)
                    {
                        continue; // SR-04: a package opened from a file moves no agreement (the planner proposes none either)
                    }

                    c.Execute(tx, "INSERT OR REPLACE INTO SyncObjectState (record_key, hash, origin, origin_seq, synced_utc) VALUES ($k, $h, $o, $s, $now)",
                        ("$k", key), ("$h", hash), ("$o", batch.Origin.ToDb()), ("$s", batch.Sequence), ("$now", now));
                    c.Execute(tx, "INSERT OR REPLACE INTO SyncPeerObjectState (record_key, peer, hash, origin_seq, synced_utc) VALUES ($k, $o, $h, $s, $now)",
                        ("$k", key), ("$h", hash), ("$o", batch.Origin.ToDb()), ("$s", batch.Sequence), ("$now", now));
                }

                foreach (var change in batch.Items)
                {
                    if (!ApplyItem(c, tx, batch, change, now, reindex))
                    {
                        leftAlone.Add("i:" + change.LocalId.ToDb());
                    }
                }

                foreach (var tag in batch.TagsToDelete)
                {
                    if (leftAlone.Contains("t:" + tag.ToDb()))
                    {
                        continue;
                    }

                    reindex.UnionWith(SearchIndexWriter.ItemIds(c, tx, "SELECT item_id FROM ItemTags WHERE tag_id = $t", ("$t", tag.ToDb())));
                    c.Execute(tx, "DELETE FROM Tags WHERE id = $id", ("$id", tag.ToDb()));
                }

                foreach (var collection in batch.CollectionsToDelete)
                {
                    if (leftAlone.Contains("c:" + collection.ToDb()))
                    {
                        continue;
                    }

                    if (c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE parent_id = $id", ("$id", collection.ToDb())) > 0)
                    {
                        continue;
                    }

                    reindex.UnionWith(SearchIndexWriter.ItemIds(c, tx, "SELECT item_id FROM CollectionItems WHERE collection_id = $c", ("$c", collection.ToDb())));
                    c.Execute(tx, "DELETE FROM Collections WHERE id = $id", ("$id", collection.ToDb()));
                }

                foreach (var item in batch.ItemsToTrash)
                {
                    if (leftAlone.Contains("i:" + item.ToDb()))
                    {
                        continue;
                    }

                    c.Execute(tx, "UPDATE LibraryItems SET trashed_utc = $now, modified_utc = $now WHERE id = $id AND trashed_utc IS NULL", ("$now", now), ("$id", item.ToDb()));
                }

                reindex.RemoveWhere(id => !ItemRows.ItemExists(c, tx, id));
                SearchIndexWriter.ReindexMany(c, tx, reindex.Order(), _clock);
                c.Execute(tx, "UPDATE SyncImports SET cursor = max(cursor, $c) WHERE id = $id", ("$c", cursor), ("$id", importId.ToDb()));
                return (long)leftAlone.Count;
            },
            cancellationToken);
    }

    /// <summary>RA-03: the hash of a record's current value, as the planner computes it (tag/collection definition, item name).</summary>
    private static string? CurrentHash(SqliteConnection c, SqliteTransaction tx, string key)
    {
        if (key.Length < 3 || !Guid.TryParseExact(key[2..], "D", out var id))
        {
            return null;
        }

        switch (key[0])
        {
            case 't':
            {
                using var command = c.Command(tx, "SELECT name, color FROM Tags WHERE id = $id", ("$id", id.ToDb()));
                using var r = command.ExecuteReader();
                return r.Read() ? SyncHash.Tag(r.GetString(0), r.GetNullableString(1)) : null;
            }

            case 'c':
            {
                using var command = c.Command(tx, "SELECT parent_id, name, description, is_smart, smart_query_json FROM Collections WHERE id = $id", ("$id", id.ToDb()));
                using var r = command.ExecuteReader();
                if (!r.Read())
                {
                    return null;
                }

                var smart = r.GetInt64(3) == 1;
                return SyncHash.Collection(r.GetNullableString(0)?.ToGuid(), r.GetString(1), r.GetNullableString(2), smart, smart ? r.GetNullableString(4) : null);
            }

            default:
                return c.Scalar<string>(tx, "SELECT display_name FROM LibraryItems WHERE id = $id", ("$id", id.ToDb())) is { } name ? SyncHash.Text(name) : null;
        }
    }

    /// <summary>
    /// RA-03: true when every field <paramref name="change"/> writes still has the value it was planned from. A field it does not
    /// write is not compared (its base may move to an agreed value; a later local edit then differs from that base and is never lost).
    /// </summary>
    private static bool StillAsPlanned(SqliteConnection c, SqliteTransaction tx, ItemChange change)
    {
        if (change.Expected is not { } expected)
        {
            return true;
        }

        var id = change.LocalId.ToDb();
        using (var command = c.Command(tx, "SELECT display_name, description, is_favorite FROM LibraryItems WHERE id = $id", ("$id", id)))
        using (var r = command.ExecuteReader())
        {
            if (!r.Read())
            {
                return false;
            }

            if ((change.Name is not null && !string.Equals(r.GetString(0), expected.Name, StringComparison.Ordinal))
                || (change.DescriptionChanged && !string.Equals(r.GetNullableString(1), expected.Description, StringComparison.Ordinal))
                || (change.Favorite is not null && (r.GetInt64(2) == 1) != expected.Favorite))
            {
                return false;
            }
        }

        if (change.Tags is not null
            && !SearchIndexWriter.ItemIds(c, tx, "SELECT tag_id FROM ItemTags WHERE item_id = $i", ("$i", id)).ToHashSet().SetEquals(expected.Tags))
        {
            return false;
        }

        return change.Collections is null || SearchIndexWriter.ItemIds(c, tx,
            "SELECT ci.collection_id FROM CollectionItems ci JOIN Collections col ON col.id = ci.collection_id AND col.is_smart = 0 WHERE ci.item_id = $i", ("$i", id))
            .ToHashSet().SetEquals(expected.Collections);
    }

    private static void ApplyTags(SqliteConnection c, SqliteTransaction tx, ImportBatch batch, HashSet<Guid> reindex, HashSet<string> leftAlone)
    {
        foreach (var t in batch.Tags)
        {
            if (!t.Create && leftAlone.Contains("t:" + t.LocalId.ToDb()))
            {
                continue; // RA-03: changed here since the plan
            }

            var key = SqliteTagService.NameKey(t.Name);
            if (c.Scalar<string>(tx, "SELECT id FROM Tags WHERE name_key = $k", ("$k", key)) is { } holder && holder.ToGuid() != t.LocalId)
            {
                continue; // the name is taken by another tag here (reported by the planner as invalid when foreseeable)
            }

            if (t.Create)
            {
                c.Execute(tx, "INSERT OR IGNORE INTO Tags (id, name, name_key, color) VALUES ($id, $n, $k, $c)",
                    ("$id", t.LocalId.ToDb()), ("$n", t.Name), ("$k", key), ("$c", t.Color));
            }
            else if (c.Execute(tx, "UPDATE Tags SET name = $n, name_key = $k, color = $c WHERE id = $id",
                ("$n", t.Name), ("$k", key), ("$c", t.Color), ("$id", t.LocalId.ToDb())) > 0)
            {
                reindex.UnionWith(SearchIndexWriter.ItemIds(c, tx, "SELECT item_id FROM ItemTags WHERE tag_id = $t", ("$t", t.LocalId.ToDb())));
            }
        }
    }

    private static void ApplyCollections(SqliteConnection c, SqliteTransaction tx, ImportBatch batch, long now, HashSet<Guid> reindex, HashSet<string> leftAlone)
    {
        foreach (var col in batch.Collections)
        {
            if (!col.Create && leftAlone.Contains("c:" + col.LocalId.ToDb()))
            {
                continue; // RA-03: changed here since the plan
            }

            if (col.ParentId is { } parent)
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE id = $p", ("$p", parent.ToDb())) == 0 || WouldCycle(c, tx, col.LocalId, parent))
                {
                    continue;
                }
            }

            if (col.Create)
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE id = $id", ("$id", col.LocalId.ToDb())) > 0)
                {
                    continue;
                }

                c.Execute(tx, """
                    INSERT INTO Collections (id, parent_id, name, description, is_smart, smart_query_json, created_utc, modified_utc)
                    VALUES ($id, $p, $n, $d, $s, $f, $now, $now)
                    """,
                    ("$id", col.LocalId.ToDb()), ("$p", col.ParentId?.ToDb()), ("$n", col.Name), ("$d", col.Description),
                    ("$s", col.IsSmart ? 1 : 0), ("$f", col.IsSmart ? col.Filter : null), ("$now", now));
            }
            else
            {
                var renamed = c.Execute(tx, """
                    UPDATE Collections SET parent_id = $p, name = $n, description = $d, smart_query_json = CASE WHEN is_smart = 1 THEN $f ELSE smart_query_json END,
                        modified_utc = $now
                    WHERE id = $id AND is_smart = $s
                    """,
                    ("$p", col.ParentId?.ToDb()), ("$n", col.Name), ("$d", col.Description), ("$f", col.Filter), ("$now", now),
                    ("$id", col.LocalId.ToDb()), ("$s", col.IsSmart ? 1 : 0)) > 0;
                if (renamed)
                {
                    reindex.UnionWith(SearchIndexWriter.ItemIds(c, tx, "SELECT item_id FROM CollectionItems WHERE collection_id = $c", ("$c", col.LocalId.ToDb())));
                }
            }
        }
    }

    private static bool WouldCycle(SqliteConnection c, SqliteTransaction tx, Guid self, Guid parent)
    {
        var current = (Guid?)parent;
        for (var depth = 0; current is { } cur && depth < 10_000; depth++)
        {
            if (cur == self)
            {
                return true;
            }

            current = c.Scalar<string>(tx, "SELECT parent_id FROM Collections WHERE id = $id", ("$id", cur.ToDb()))?.ToGuid();
        }

        return false;
    }

    /// <summary>Writes one item change; false when the item changed here since the plan (RA-03) and nothing was written.</summary>
    private static bool ApplyItem(SqliteConnection c, SqliteTransaction tx, ImportBatch batch, ItemChange change, long now, HashSet<Guid> reindex)
    {
        var id = change.LocalId.ToDb();
        if (change.CreateFrom is { } p)
        {
            if (ItemRows.ItemExists(c, tx, change.LocalId))
            {
                return true;
            }

            var name = CatalogWriter.NormalizeDisplayName(p.Name);
            c.Execute(tx, """
                INSERT INTO LibraryItems (id, display_name, sort_name, extension, description, is_favorite, size_bytes, storage_presence, availability, added_utc, modified_utc)
                VALUES ($id, $n, $sort, $ext, $d, $fav, $size, 0, 0, $added, $now)
                """,
                ("$id", id), ("$n", name), ("$sort", CatalogWriter.SortKey(name)), ("$ext", LibraryItem.ExtensionOf(name)),
                ("$d", CatalogWriter.NormalizeDescription(p.Description)), ("$fav", p.Favorite ? 1 : 0), ("$size", p.SizeBytes),
                ("$added", Math.Clamp(p.AddedUtcMs, 0, 253_402_300_799_999)), ("$now", now));
            reindex.Add(change.LocalId);
        }
        else if (!ItemRows.ItemExists(c, tx, change.LocalId))
        {
            return true; // deleted since the batch was planned
        }
        else if (!StillAsPlanned(c, tx, change))
        {
            return false; // RA-03: compare-on-old-value; the local edit stays, the base does not move
        }

        if (change.Name is { } newName)
        {
            var name = CatalogWriter.NormalizeDisplayName(newName);
            c.Execute(tx, "UPDATE LibraryItems SET display_name = $n, sort_name = $s, extension = $e, modified_utc = $now WHERE id = $id",
                ("$n", name), ("$s", CatalogWriter.SortKey(name)), ("$e", LibraryItem.ExtensionOf(name)), ("$now", now), ("$id", id));
            reindex.Add(change.LocalId);
        }

        if (change.DescriptionChanged)
        {
            c.Execute(tx, "UPDATE LibraryItems SET description = $d, modified_utc = $now WHERE id = $id",
                ("$d", CatalogWriter.NormalizeDescription(change.Description)), ("$now", now), ("$id", id));
            reindex.Add(change.LocalId);
        }

        if (change.Favorite is { } favorite)
        {
            c.Execute(tx, "UPDATE LibraryItems SET is_favorite = $f, modified_utc = $now WHERE id = $id", ("$f", favorite ? 1 : 0), ("$now", now), ("$id", id));
        }

        if (change.Tags is { } tags)
        {
            var current = SearchIndexWriter.ItemIds(c, tx, "SELECT tag_id FROM ItemTags WHERE item_id = $i", ("$i", id)).ToHashSet();
            foreach (var removed in current.Except(tags))
            {
                c.Execute(tx, "DELETE FROM ItemTags WHERE item_id = $i AND tag_id = $t", ("$i", id), ("$t", removed.ToDb()));
            }

            foreach (var added in tags.Except(current).Order())
            {
                c.Execute(tx, "INSERT OR IGNORE INTO ItemTags (item_id, tag_id) SELECT $i, id FROM Tags WHERE id = $t", ("$i", id), ("$t", added.ToDb()));
            }

            reindex.Add(change.LocalId);
        }

        if (change.Collections is { } collections)
        {
            var current = SearchIndexWriter.ItemIds(c, tx,
                "SELECT ci.collection_id FROM CollectionItems ci JOIN Collections col ON col.id = ci.collection_id AND col.is_smart = 0 WHERE ci.item_id = $i", ("$i", id)).ToHashSet();
            foreach (var removed in current.Except(collections))
            {
                c.Execute(tx, "DELETE FROM CollectionItems WHERE item_id = $i AND collection_id = $c", ("$i", id), ("$c", removed.ToDb()));
            }

            foreach (var added in collections.Except(current).Order())
            {
                c.Execute(tx, "INSERT OR IGNORE INTO CollectionItems (collection_id, item_id, added_utc) SELECT id, $i, $now FROM Collections WHERE id = $c AND is_smart = 0",
                    ("$i", id), ("$now", now), ("$c", added.ToDb()));
            }

            reindex.Add(change.LocalId);
        }

        var placeholder = c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE item_id = $id", ("$id", id)) == 0;
        if (placeholder && change.ForeignLocations is { } foreign)
        {
            c.Execute(tx, "DELETE FROM SyncForeignLocations WHERE item_id = $id AND origin = $o", ("$id", id), ("$o", batch.Origin.ToDb()));
            foreach (var l in foreign)
            {
                c.Execute(tx, """
                    INSERT OR IGNORE INTO SyncForeignLocations (item_id, origin, source_id, relative_path, size_bytes, last_write_utc)
                    VALUES ($id, $o, $s, $r, $size, $w)
                    """, ("$id", id), ("$o", batch.Origin.ToDb()), ("$s", l.SourceId.ToDb()), ("$r", l.RelativePath), ("$size", l.SizeBytes), ("$w", l.LastWriteUtcMs));
            }
        }

        if (placeholder && change.Media is { } media)
        {
            WriteMedia(c, tx, change.LocalId, media, batch.Origin, now);
        }

        if (placeholder && change.ContentText is { Length: > 0 } text)
        {
            c.Execute(tx, "INSERT INTO Metadata (item_id, key, value) VALUES ($id, $k, $v) ON CONFLICT (item_id, key) DO UPDATE SET value = excluded.value",
                ("$id", id), ("$k", TextKey), ("$v", text));
            reindex.Add(change.LocalId);
        }

        if (change.NewBase is not { } b)
        {
            return true;
        }

        if (!batch.PeerAuthenticated)
        {
            // SR-04: a package opened from a file only marks the items it created as imported (metadata-only); it agrees on nothing.
            if (change.CreateFrom is not null)
            {
                c.Execute(tx, "INSERT OR IGNORE INTO SyncItemState (item_id, origin, origin_seq, synced_utc) VALUES ($id, $o, 0, $now)",
                    ("$id", id), ("$o", b.Origin.ToDb()), ("$now", now));
            }
        }
        else
        {
            c.Execute(tx, """
                INSERT OR REPLACE INTO SyncItemState (item_id, name_hash, desc_hash, favorite, tags, collections, origin, origin_seq, seen, synced_utc)
                VALUES ($id, $n, $d, $f, $t, $c, $o, $s, $seen, $now)
                """,
                ("$id", id), ("$n", b.NameHash), ("$d", b.DescriptionHash), ("$f", b.Favorite is null ? null : b.Favorite.Value ? 1 : 0),
                ("$t", b.Tags is null ? null : SyncHash.SetText(b.Tags)), ("$c", b.Collections is null ? null : SyncHash.SetText(b.Collections)),
                ("$o", b.Origin.ToDb()), ("$s", b.OriginSequence), ("$seen", SeenText(b.Seen)), ("$now", now));
            c.Execute(tx, """
                INSERT OR REPLACE INTO SyncPeerItemState (item_id, peer, name_hash, desc_hash, favorite, tags, collections, details_hash, origin_seq, seen, synced_utc)
                VALUES ($id, $o, $n, $d, $f, $t, $c, $dh, $s, $seen, $now)
                """,
                ("$id", id), ("$n", b.NameHash), ("$d", b.DescriptionHash), ("$f", b.Favorite is null ? null : b.Favorite.Value ? 1 : 0),
                ("$t", b.Tags is null ? null : SyncHash.SetText(b.Tags)), ("$c", b.Collections is null ? null : SyncHash.SetText(b.Collections)),
                ("$dh", b.DetailsHash), ("$o", b.Origin.ToDb()), ("$s", b.OriginSequence), ("$seen", SeenText(b.Seen)), ("$now", now));
        }

        return true;
    }

    private static void WriteMedia(SqliteConnection c, SqliteTransaction tx, Guid itemId, PortableMedia m, Guid origin, long now)
    {
        // The local privacy setting wins: coordinates are stored only where this library stores locations (Phase 13).
        if (LibrarySettings.Get(c, tx, "media.location.store") != "1")
        {
            m = m with { Latitude = null, Longitude = null, AltitudeM = null };
        }

        c.Execute(tx, """
            INSERT OR REPLACE INTO MediaInfo (item_id, state, stamp, analyzed_utc, category, format, width, height, duration_ms, taken_local, taken_offset_min,
                camera_make, camera_model, lens, title, artist, album, genre, year, has_location, latitude, longitude, altitude_m,
                camera_key, artist_key, album_key, genre_key)
            VALUES ($id, 0, $stamp, $now, $cat, $fmt, $w, $h, $dur, $tl, $to, $make, $model, $lens, $title, $artist, $album, $genre, $year, $hl, $lat, $lon, $alt,
                $ck, $ak, $alk, $gk)
            """,
            ("$id", itemId.ToDb()), ("$stamp", "import|" + origin.ToDb()), ("$now", now), ("$cat", m.Category), ("$fmt", m.Format), ("$w", m.Width), ("$h", m.Height),
            ("$dur", m.DurationMs), ("$tl", m.TakenLocalMs), ("$to", m.TakenOffsetMinutes), ("$make", m.CameraMake), ("$model", m.CameraModel), ("$lens", m.Lens),
            ("$title", m.Title), ("$artist", m.Artist), ("$album", m.Album), ("$genre", m.Genre), ("$year", m.Year),
            ("$hl", m.Latitude is null ? 0 : 1), ("$lat", m.Latitude), ("$lon", m.Longitude), ("$alt", m.AltitudeM),
            ("$ck", SqliteMediaCatalog.Key(string.Join(' ', new[] { m.CameraMake, m.CameraModel }.Where(s => !string.IsNullOrWhiteSpace(s))))),
            ("$ak", SqliteMediaCatalog.Key(m.Artist)), ("$alk", SqliteMediaCatalog.Key(m.Album)), ("$gk", SqliteMediaCatalog.Key(m.Genre)));
    }

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
