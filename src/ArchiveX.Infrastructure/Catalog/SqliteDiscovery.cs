using System.Globalization;
using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Similar-file discovery (ADR-089). Four bounded queries, each served by an index and limited to a few hundred candidates:
/// identical content (item and verified referenced-copy hashes), similar names (full-text name candidates, then a character
/// trigram similarity of the normalized names), similar properties (same extension, size ±5 % from the size index, added within
/// 7 days) and the same referenced folder (path-key range). No file is opened.
/// </summary>
public sealed class SqliteSimilarItemsService : ISimilarItemsService
{
    public const double NameThreshold = 0.5;
    private const int CandidateLimit = 300;

    private readonly SqliteExecutor _db;

    public SqliteSimilarItemsService(SqliteExecutor db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<IReadOnlyList<SimilarItem>> FindAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<SimilarItem>>(
            c =>
            {
                var item = ItemRows.GetItem(c, null, itemId) ?? throw new CatalogNotFoundException($"Item {itemId} does not exist.");
                var seen = new HashSet<Guid> { itemId };
                var results = new List<SimilarItem>();
                Add(results, seen, Identical(c, item), SimilarityKind.IdenticalContent);
                Add(results, seen, VisuallySimilar(c, item), SimilarityKind.VisuallySimilar);
                Add(results, seen, SameBurst(c, item), SimilarityKind.SameBurst);
                Add(results, seen, SimilarNames(c, item), SimilarityKind.SimilarName);
                Add(results, seen, SimilarProperties(c, item), SimilarityKind.SimilarProperties);
                Add(results, seen, SameFolder(c, item), SimilarityKind.SameFolder);
                return results;
            },
            cancellationToken);

    private static void Add(List<SimilarItem> results, HashSet<Guid> seen, IEnumerable<(LibraryItem Item, double Score)> found, SimilarityKind kind)
    {
        foreach (var (item, score) in found.OrderByDescending(f => f.Score).ThenBy(f => f.Item.DisplayName, StringComparer.Ordinal).ThenBy(f => f.Item.Id))
        {
            if (results.Count(r => r.Kind == kind) >= ISimilarItemsService.MaxPerKind)
            {
                break;
            }

            if (seen.Add(item.Id))
            {
                results.Add(new SimilarItem(item, kind, Math.Round(score, 3)));
            }
        }
    }

    private static List<(LibraryItem, double)> Identical(SqliteConnection c, LibraryItem item)
    {
        // A referenced copy's hash counts only while its size and write time still equal what was hashed (ADR-049).
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        if (!item.ContentHash.IsEmpty)
        {
            hashes.Add(item.ContentHash.ToString());
        }

        using (var command = c.Command(null, """
            SELECT content_hash FROM FileLocations
            WHERE item_id = $id AND kind = 2 AND content_hash IS NOT NULL AND hashed_size = size_bytes AND hashed_write_utc IS last_write_utc
            """, ("$id", item.Id.ToDb())))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                hashes.Add(reader.GetString(0));
            }
        }

        var found = new List<(LibraryItem, double)>();
        foreach (var hash in hashes)
        {
            found.AddRange(Items(c, $"""
                SELECT {ItemRows.Columns} FROM LibraryItems i
                WHERE i.trashed_utc IS NULL AND i.id <> $self AND (
                    i.content_hash = $h
                    OR i.id IN (SELECT fl.item_id FROM FileLocations fl INDEXED BY IX_FileLocations_ContentHash
                                WHERE fl.content_hash = $h AND fl.kind = 2 AND fl.hashed_size = fl.size_bytes AND fl.hashed_write_utc IS fl.last_write_utc))
                LIMIT $limit
                """, ("$self", item.Id.ToDb()), ("$h", hash), ("$limit", CandidateLimit)).Select(i => (i, 1.0)));
        }

        return found;
    }

    private static List<(LibraryItem, double)> SimilarNames(SqliteConnection c, LibraryItem item)
    {
        var stem = NameKey(item.DisplayName);
        var tokens = stem.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length >= 2).Distinct(StringComparer.Ordinal).Take(8).ToArray();
        if (tokens.Length == 0)
        {
            return [];
        }

        // Candidates: names sharing a word prefix (full-text name column, best first), then scored by trigram similarity.
        var match = "name : (" + string.Join(" OR ", tokens.Select(t => "\"" + t + "\"*")) + ")";
        var target = Trigrams(stem);
        return Items(c, $"""
                SELECT {ItemRows.Columns} FROM (
                    SELECT d.item_id FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid
                    WHERE ItemSearch MATCH $q ORDER BY bm25(ItemSearch) LIMIT $limit) hits
                CROSS JOIN LibraryItems i ON i.id = hits.item_id
                WHERE i.trashed_utc IS NULL AND i.id <> $self
                """, ("$q", match), ("$limit", CandidateLimit), ("$self", item.Id.ToDb()))
            .Select(i => (i, Similarity(target, Trigrams(NameKey(i.DisplayName)))))
            .Where(p => p.Item2 >= NameThreshold)
            .ToList();
    }

    private static List<(LibraryItem, double)> SimilarProperties(SqliteConnection c, LibraryItem item)
    {
        var tolerance = Math.Max(1024, item.SizeBytes / 20);
        var week = TimeSpan.FromDays(7).TotalMilliseconds;
        var added = item.AddedUtc.ToUnixTimeMilliseconds();
        return Items(c, $"""
                SELECT {ItemRows.Columns} FROM LibraryItems i INDEXED BY IX_LibraryItems_Size
                WHERE i.trashed_utc IS NULL AND i.size_bytes BETWEEN $lo AND $hi AND i.id <> $self
                  AND i.extension = $ext AND i.added_utc BETWEEN $from AND $to
                LIMIT $limit
                """,
                ("$lo", Math.Max(0, item.SizeBytes - tolerance)), ("$hi", item.SizeBytes + tolerance), ("$self", item.Id.ToDb()),
                ("$ext", item.Extension), ("$from", added - (long)week), ("$to", added + (long)week), ("$limit", CandidateLimit))
            .Select(i =>
            {
                var size = Math.Abs(i.SizeBytes - item.SizeBytes) / (double)tolerance;
                var days = Math.Abs((i.AddedUtc - item.AddedUtc).TotalMilliseconds) / week;
                return (i, 1.0 - 0.5 * Math.Min(1, size) - 0.5 * Math.Min(1, days));
            })
            .ToList();
    }

    /// <summary>
    /// Phase 13 (ADR-093): pictures whose perceptual fingerprints are close. Candidates come from the four pHash band indexes
    /// (each probed with the 137 band values within distance 2), then both distances are checked exactly. No file is opened.
    /// </summary>
    private static List<(LibraryItem, double)> VisuallySimilar(SqliteConnection c, LibraryItem item)
    {
        ulong phash;
        ulong? dhash;
        using (var command = c.Command(null, "SELECT phash, dhash FROM MediaInfo WHERE item_id = $id AND state = 0 AND phash IS NOT NULL", ("$id", item.Id.ToDb())))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
            {
                return [];
            }

            phash = Application.Media.PerceptualHash.FromStored(reader.GetInt64(0));
            dhash = reader.IsDBNull(1) ? null : Application.Media.PerceptualHash.FromStored(reader.GetInt64(1));
        }

        string Probes(int band) => "[" + string.Join(",", Application.Media.PerceptualHash.BandNeighbors(Application.Media.PerceptualHash.Band(phash, band))) + "]";
        var candidates = new Dictionary<Guid, (ulong P, ulong? D)>();
        using (var command = c.Command(null, """
            SELECT item_id, phash, dhash FROM MediaInfo WHERE +state = 0 AND +item_id <> $self AND rowid IN (
                SELECT rowid FROM (SELECT rowid FROM MediaInfo INDEXED BY IX_MediaInfo_PBand0 WHERE pband0 IN (SELECT value FROM json_each($b0)) LIMIT 1000)
                UNION SELECT rowid FROM (SELECT rowid FROM MediaInfo INDEXED BY IX_MediaInfo_PBand1 WHERE pband1 IN (SELECT value FROM json_each($b1)) LIMIT 1000)
                UNION SELECT rowid FROM (SELECT rowid FROM MediaInfo INDEXED BY IX_MediaInfo_PBand2 WHERE pband2 IN (SELECT value FROM json_each($b2)) LIMIT 1000)
                UNION SELECT rowid FROM (SELECT rowid FROM MediaInfo INDEXED BY IX_MediaInfo_PBand3 WHERE pband3 IN (SELECT value FROM json_each($b3)) LIMIT 1000))
            LIMIT $limit
            """, ("$self", item.Id.ToDb()), ("$b0", Probes(0)), ("$b1", Probes(1)), ("$b2", Probes(2)), ("$b3", Probes(3)), ("$limit", CandidateLimit * 10)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var p = Application.Media.PerceptualHash.FromStored(reader.GetInt64(1));
                ulong? d = reader.IsDBNull(2) ? null : Application.Media.PerceptualHash.FromStored(reader.GetInt64(2));
                if (Application.Media.PerceptualHash.AreSimilar(phash, p, dhash, d))
                {
                    candidates[reader.GetString(0).ToGuid()] = (p, d);
                }
            }
        }

        return ItemsById(c, candidates.Keys.OrderBy(id => Application.Media.PerceptualHash.Distance(phash, candidates[id].P)).ThenBy(id => id).Take(CandidateLimit))
            .Select(i => (i, Application.Media.PerceptualHash.Score(phash, candidates[i.Id].P)))
            .ToList();
    }

    /// <summary>Phase 13 (ADR-095): other pictures of the same burst (same camera, taken seconds apart) — related, not similar.</summary>
    private static List<(LibraryItem, double)> SameBurst(SqliteConnection c, LibraryItem item) =>
        Items(c, $"""
                SELECT {ItemRows.Columns} FROM LibraryItems i
                WHERE i.trashed_utc IS NULL AND i.id <> $self AND i.id IN (
                    SELECT m.item_id FROM MediaInfo m INDEXED BY IX_MediaInfo_BurstGroup
                    WHERE m.burst_group = (SELECT burst_group FROM MediaInfo WHERE item_id = $self) LIMIT $limit)
                """, ("$self", item.Id.ToDb()), ("$limit", CandidateLimit))
            .Select(i => (i, 0.5))
            .ToList();

    private static List<LibraryItem> ItemsById(SqliteConnection c, IEnumerable<Guid> ids)
    {
        var list = new List<LibraryItem>();
        foreach (var id in ids)
        {
            if (ItemRows.GetItem(c, null, id) is { TrashedUtc: null } found)
            {
                list.Add(found);
            }
        }

        return list;
    }

    private static List<(LibraryItem, double)> SameFolder(SqliteConnection c, LibraryItem item)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        using (var command = c.Command(null, "SELECT path_key FROM FileLocations WHERE item_id = $id AND kind = 2", ("$id", item.Id.ToDb())))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var slash = key.LastIndexOf('\\');
                if (slash > 0)
                {
                    folders.Add(key[..(slash + 1)]);
                }
            }
        }

        var found = new List<(LibraryItem, double)>();
        foreach (var prefix in folders)
        {
            // Direct children of the folder only, read from the path-key index as one range.
            found.AddRange(Items(c, $"""
                SELECT {ItemRows.Columns} FROM LibraryItems i
                WHERE i.trashed_utc IS NULL AND i.id <> $self AND i.id IN (
                    SELECT fl.item_id FROM FileLocations fl INDEXED BY UX_FileLocations_PathKey
                    WHERE fl.kind = 2 AND fl.path_key >= $lo AND fl.path_key < $hi AND instr(substr(fl.path_key, $n), '\') = 0
                    LIMIT $limit)
                """,
                ("$self", item.Id.ToDb()), ("$lo", prefix), ("$hi", prefix[..^1] + "]"), ("$n", prefix.Length + 1), ("$limit", CandidateLimit))
                .Select(i => (i, 0.5)));
        }

        return found;
    }

    /// <summary>
    /// Name without extension, folded like search text (Turkish ı/İ, case), with copy markers ("(1)", "- Copy", "kopya",
    /// "copy of") and punctuation turned into spaces.
    /// </summary>
    internal static string NameKey(string displayName)
    {
        var name = Path.GetFileNameWithoutExtension(displayName);
        var folded = SearchText.Normalize(name).ToLowerInvariant();
        var sb = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        }

        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("copy" or "kopya" or "kopyasi" or "kopyası" or "of" or "final" or "son"))
            .ToList();
        // A trailing copy counter ("rapor 2", "rapor (3)") is not part of the name.
        if (words.Count > 1 && words[^1].Length <= 2 && words[^1].All(char.IsAsciiDigit))
        {
            words.RemoveAt(words.Count - 1);
        }

        return string.Join(' ', words);
    }

    internal static HashSet<string> Trigrams(string key)
    {
        var padded = "  " + key + " ";
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 3 <= padded.Length; i++)
        {
            set.Add(padded.Substring(i, 3));
        }

        return set;
    }

    /// <summary>Jaccard similarity of two trigram sets (0–1).</summary>
    internal static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var common = a.Count(b.Contains);
        return common / (double)(a.Count + b.Count - common);
    }

    private static List<LibraryItem> Items(SqliteConnection c, string sql, params (string, object?)[] parameters)
    {
        var list = new List<LibraryItem>();
        using var command = c.Command(null, sql, parameters);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ItemRows.ReadItem(reader));
        }

        return list;
    }
}

/// <summary>
/// Search result explanations (milestone: "matched in name / tag / content"). For each item on screen, one full-text lookup by
/// the item's own document id tells which columns contain the search terms (FTS5 <c>highlight</c>) and returns a snippet of
/// that item's content column only — a snippet can never come from another file. Plus the name-substring test.
/// </summary>
public sealed class SqliteMatchExplainer : IMatchExplainer
{
    private static readonly string Start = MatchExplanation.HighlightStart.ToString();
    private static readonly string End = MatchExplanation.HighlightEnd.ToString();

    private static readonly MatchFields[] Columns =
        [MatchFields.Name, MatchFields.Extension, MatchFields.Path, MatchFields.Description, MatchFields.Tags, MatchFields.Collections, MatchFields.Content];

    private readonly SqliteExecutor _db;

    public SqliteMatchExplainer(SqliteExecutor db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<IReadOnlyDictionary<Guid, MatchExplanation>> ExplainAsync(string text, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var match = SqliteCatalogSearch.BuildMatchExpression(text);
        var needle = ItemQuerySql.NameNeedle(text);
        if (needle is null || itemIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, MatchExplanation>>(new Dictionary<Guid, MatchExplanation>());
        }

        var ids = itemIds.Distinct().Take(IMatchExplainer.MaxItems).ToArray();
        return _db.ReadAsync<IReadOnlyDictionary<Guid, MatchExplanation>>(
            c =>
            {
                var result = new Dictionary<Guid, MatchExplanation>(ids.Length);
                var highlight = string.Join(", ", Enumerable.Range(0, Columns.Length).Select(k =>
                    string.Create(CultureInfo.InvariantCulture, $"instr(highlight(ItemSearch, {k}, $s, $e), $s) > 0")));
                foreach (var id in ids)
                {
                    var fields = MatchFields.None;
                    string? snippet = null;
                    if (c.Scalar<long>(null, "SELECT instr(sort_name, $n) > 0 FROM LibraryItems WHERE id = $id", ("$n", needle), ("$id", id.ToDb())) == 1)
                    {
                        fields |= MatchFields.Name;
                    }

                    if (match is not null)
                    {
                        using var command = c.Command(null, $"""
                            SELECT {highlight}, highlight(ItemSearch, 6, $s, $e), (SELECT value FROM Metadata WHERE item_id = $id AND key = 'content.text')
                            FROM ItemSearch
                            WHERE ItemSearch MATCH $q AND ItemSearch.rowid = (SELECT doc_id FROM IndexDocuments WHERE item_id = $id)
                            """, ("$q", match), ("$id", id.ToDb()), ("$s", Start), ("$e", End));
                        using var reader = command.ExecuteReader();
                        if (reader.Read())
                        {
                            for (var k = 0; k < Columns.Length; k++)
                            {
                                if (reader.GetInt64(k) == 1)
                                {
                                    fields |= Columns[k];
                                }
                            }

                            if ((fields & MatchFields.Content) != 0 && reader.GetNullableString(Columns.Length) is { } marked
                                && reader.GetNullableString(Columns.Length + 1) is { } original)
                            {
                                snippet = Snippet(marked, original);
                            }
                        }
                    }

                    if (fields != MatchFields.None)
                    {
                        result[id] = new MatchExplanation(id, fields, snippet);
                    }
                }

                return result;
            },
            cancellationToken);
    }

    /// <summary>Characters shown before the first match and after it.</summary>
    private const int Before = 60;
    private const int After = 140;

    /// <summary>
    /// A short excerpt of <paramref name="original"/> (the item's stored text) with the ranges FTS5 marked in
    /// <paramref name="marked"/> (the same text after <see cref="Domain.Search.SearchText.Normalize"/>, which maps characters one to
    /// one) — so the excerpt shows the original letters (ı, İ) while the highlight follows the search semantics.
    /// </summary>
    internal static string? Snippet(string marked, string original)
    {
        var ranges = new List<(int Start, int End)>();
        var pos = 0;
        var open = -1;
        foreach (var ch in marked)
        {
            if (ch == MatchExplanation.HighlightStart)
            {
                open = pos;
            }
            else if (ch == MatchExplanation.HighlightEnd)
            {
                if (open >= 0)
                {
                    ranges.Add((open, pos));
                }

                open = -1;
            }
            else
            {
                pos++;
            }
        }

        if (ranges.Count == 0 || pos != original.Length)
        {
            return null; // the stored text and the index disagree: show no excerpt rather than a wrong one
        }

        var first = ranges[0].Start;
        var start = Math.Max(0, first - Before);
        var end = Math.Min(original.Length, ranges[0].End + After);
        while (start > 0 && start < first && !char.IsWhiteSpace(original[start - 1]))
        {
            start++;
        }

        while (end < original.Length && end > ranges[0].End && !char.IsWhiteSpace(original[end - 1]))
        {
            end--;
        }

        var sb = new StringBuilder(end - start + 16);
        if (start > 0)
        {
            sb.Append('…');
        }

        var cursor = start;
        foreach (var (s, e) in ranges.Where(r => r.Start >= start && r.End <= end))
        {
            sb.Append(original, cursor, s - cursor).Append(MatchExplanation.HighlightStart).Append(original, s, e - s).Append(MatchExplanation.HighlightEnd);
            cursor = e;
        }

        sb.Append(original, cursor, end - cursor);
        if (end < original.Length)
        {
            sb.Append('…');
        }

        return sb.ToString();
    }
}
