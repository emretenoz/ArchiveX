using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>
/// Phase 12 compound searches (ADR-086): random AND/OR/NOT expressions over a varied catalog, compared with an independent
/// reference evaluation in C# (milestone criterion "compound-filter results equal a reference evaluation"). Full-text leaves
/// (text, content, description) take their matching set from the database; every other field is evaluated from the raw
/// catalog rows, and the boolean structure is always evaluated in C#. Both name-search paths (trigram and name-index scan) run.
/// </summary>
public class CompoundSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Words = ["rapor", "fatura", "tatil", "İstanbul", "ıslak", "çiçek", "şarkı", "proje", "ab", "notes", "Data", "x"];
    private static readonly string[] Extensions = ["pdf", "jpg", "png", "txt", "md", "json", "mp3", "zip", "bin", ""];

    private sealed record Fixture(TestLibrary Lib, Guid[] Tags, Guid[] Collections, Guid[] SmartCollections, Guid[] Sources, string[] Paths, Snapshot Snapshot);

    private sealed record ItemRow(Guid Id, string Name, string Extension, long Size, long AddedMs, bool Favorite, int Storage, int Availability, bool Trashed);

    private sealed record Snapshot(
        List<ItemRow> Items,
        Dictionary<Guid, HashSet<Guid>> TagsOf,
        Dictionary<Guid, HashSet<Guid>> MembersOf,
        Dictionary<Guid, Guid?> ParentOf,
        Dictionary<Guid, List<(string PathKey, Guid? Source)>> LocationsOf);

    [Fact]
    public async Task Random_compound_expressions_equal_the_reference_evaluation()
    {
        var fx = await CreateFixtureAsync();
        using var _ = fx.Lib;
        var rnd = new Random(20261118);
        var active = fx.Snapshot.Items.Count(i => !i.Trashed);
        var partial = 0;
        for (var round = 0; round < 2; round++)
        {
            SetTrigramReady(fx.Lib, round == 0);
            for (var i = 0; i < 150; i++)
            {
                var expression = RandomExpression(rnd, fx, depth: 0);
                var sort = (ItemSortField)rnd.Next(3);
                var query = new ItemQuery { Where = expression, Sort = sort, Descending = rnd.Next(2) == 0 };
                var expected = await ReferenceAsync(fx, expression);
                var actual = await AllPagesAsync(fx.Lib, query);
                Assert.True(expected.SetEquals(actual.Select(x => x.Id)),
                    $"round {round}, #{i}: {SearchSyntax.Format(expression)} expected {expected.Count}, got {actual.Count}");
                AssertOrdered(actual, sort, query.Descending);
                partial += expected.Count > 0 && expected.Count < active ? 1 : 0;
            }
        }

        // The generator must produce discriminating searches, not only "nothing" or "everything".
        Assert.True(partial > 150, $"only {partial} of 300 expressions matched a proper subset");
    }

    [Fact]
    public async Task Flat_filters_and_the_same_conditions_as_an_expression_return_the_same_rows()
    {
        var fx = await CreateFixtureAsync();
        using var _ = fx.Lib;
        var rnd = new Random(7);
        foreach (var ready in new[] { true, false })
        {
            SetTrigramReady(fx.Lib, ready);
            for (var i = 0; i < 80; i++)
            {
                var flat = new ItemQuery
                {
                    Text = rnd.Next(3) == 0 ? Words[rnd.Next(Words.Length)] : null,
                    Kind = rnd.Next(3) == 0 ? (FileKind)rnd.Next(6) : null,
                    TagId = rnd.Next(4) == 0 ? fx.Tags[rnd.Next(fx.Tags.Length)] : null,
                    CollectionId = rnd.Next(4) == 0 ? fx.Collections[rnd.Next(fx.Collections.Length)] : null,
                    IncludeSubcollections = rnd.Next(2) == 0,
                    SourceId = rnd.Next(4) == 0 ? fx.Sources[rnd.Next(fx.Sources.Length)] : null,
                    FavoritesOnly = rnd.Next(4) == 0,
                    Storage = rnd.Next(4) == 0 ? (StoragePresence)rnd.Next(1, 4) : StoragePresence.None,
                    MinSizeBytes = rnd.Next(4) == 0 ? rnd.Next(0, 5000) : null,
                    AddedWithinDays = rnd.Next(5) == 0 ? rnd.Next(1, 60) : null,
                };
                if (flat.CollectionId is null)
                {
                    flat = flat with { IncludeSubcollections = false };
                }

                var expression = ItemQueryExpression.FromFilters(flat);
                var asExpression = new ItemQuery { Where = expression };
                var a = (await AllPagesAsync(fx.Lib, flat)).Select(x => x.Id).ToHashSet();
                var b = (await AllPagesAsync(fx.Lib, asExpression)).Select(x => x.Id).ToHashSet();
                Assert.True(a.SetEquals(b), $"#{i} ready={ready}: {(expression is null ? "(none)" : SearchSyntax.Format(expression))}");
            }
        }
    }

    [Fact]
    public async Task Text_and_name_conditions_agree_with_or_without_the_trigram_table()
    {
        var fx = await CreateFixtureAsync();
        using var _ = fx.Lib;
        string[] needles = ["r", "ra", "rap", "RAPOR", "ıs", "ısl", "IŞL", "İst", "istanbul", "çiç", "-0", ".pdf", "a\"b", "zz", "x", "ab", "ta l"];
        foreach (var needle in needles)
        {
            var results = new List<HashSet<Guid>>();
            foreach (var ready in new[] { true, false })
            {
                SetTrigramReady(fx.Lib, ready);
                results.Add((await AllPagesAsync(fx.Lib, new ItemQuery { Text = needle })).Select(x => x.Id).ToHashSet());
                results.Add((await AllPagesAsync(fx.Lib, new ItemQuery { Where = Term(SearchField.Name, needle) })).Select(x => x.Id).ToHashSet());
            }

            Assert.True(results[0].SetEquals(results[2]), "text " + needle);
            Assert.True(results[1].SetEquals(results[3]), "name " + needle);
            var expectedNames = fx.Snapshot.Items.Where(i => !i.Trashed && i.Name.ToUpperInvariant().Contains(needle.Trim().ToUpperInvariant(), StringComparison.Ordinal)).Select(i => i.Id).ToHashSet();
            Assert.True(expectedNames.SetEquals(results[1]), "reference name " + needle);
        }
    }

    [Fact]
    public async Task Hostile_values_are_bound_as_data()
    {
        var fx = await CreateFixtureAsync();
        using var _ = fx.Lib;
        string[] hostile = ["'; DROP TABLE LibraryItems; --", "\" OR 1=1 --", "NEAR(a b)", "a*", "{name}: x", "^x", "\0", "%", "_", "\\", "[x]"];
        foreach (var value in hostile)
        {
            foreach (var field in new[] { SearchField.Text, SearchField.Name, SearchField.Path, SearchField.Content, SearchField.Description })
            {
                var query = new ItemQuery { Where = Term(field, value) };
                Assert.Null(await Record.ExceptionAsync(() => fx.Lib.Catalog.QueryItemsAsync(query, Ct)));
                Assert.Null(await Record.ExceptionAsync(() => fx.Lib.Catalog.CountItemsAsync(query, Ct)));
            }
        }

        Assert.True(await fx.Lib.Catalog.CountItemsAsync(new ItemQuery(), Ct) > 0); // the table is still there
    }

    [Fact]
    public async Task Invalid_expressions_are_rejected_before_any_query_runs()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tooMany = SearchExpression.All(Enumerable.Range(0, SearchExpression.MaxTerms + 1).Select(i => Term(SearchField.Name, "n" + i)));
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Catalog.QueryItemsAsync(new ItemQuery { Where = tooMany }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Catalog.CountItemsAsync(new ItemQuery { Where = tooMany }, Ct));
        var unresolved = SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Text = "no id" });
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Catalog.QueryItemsAsync(new ItemQuery { Where = unresolved }, Ct));
    }

    [Fact]
    public async Task A_query_with_conditions_can_be_cancelled()
    {
        var fx = await CreateFixtureAsync();
        using var _ = fx.Lib;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fx.Lib.Catalog.QueryItemsAsync(new ItemQuery { Where = Term(SearchField.Name, "rapor") }, cts.Token));
    }

    [Fact]
    public async Task Folder_only_count_equals_the_general_count()
    {
        var fx = await CreateFixtureAsync();
        using var _ = fx.Lib;
        foreach (var source in fx.Sources)
        {
            var folderOnly = await fx.Lib.Catalog.CountItemsAsync(new ItemQuery { SourceId = source }, Ct);
            var general = await fx.Lib.Catalog.CountItemsAsync(new ItemQuery { SourceId = source, Where = SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.GreaterOrEqual) { Number = 0 }) }, Ct);
            var reference = fx.Snapshot.Items.Count(i => !i.Trashed && fx.Snapshot.LocationsOf[i.Id].Any(l => l.Source == source));
            Assert.Equal(reference, folderOnly);
            Assert.Equal(reference, general);
            Assert.True(reference > 0);
        }
    }

    // ------------------------------------------------------------------ fixture

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var lib = await TestLibrary.CreateAsync();
        var rnd = new Random(42);
        var sources = lib.Get<ISourceService>();
        var folderA = Directory.CreateDirectory(lib.Directory.Combine("Arşiv A")).FullName;
        var folderB = Directory.CreateDirectory(lib.Directory.Combine("B")).FullName;
        var a = await sources.RegisterAsync(folderA, null, Ct);
        var b = await sources.RegisterAsync(folderB, null, Ct);
        var tags = new[] { (await lib.Tags.CreateAsync("Önemli", null, Ct)).Id, (await lib.Tags.CreateAsync("Vergi", null, Ct)).Id, (await lib.Tags.CreateAsync("aile", null, Ct)).Id };
        var parent = await lib.Collections.CreateAsync("Ev", null, null, Ct);
        var child = await lib.Collections.CreateAsync("Tapu", parent.Id, null, Ct);
        var grandchild = await lib.Collections.CreateAsync("2026", child.Id, null, Ct);
        var other = await lib.Collections.CreateAsync("Diğer", null, null, Ct);
        var manual = new[] { parent.Id, child.Id, grandchild.Id, other.Id };

        var ids = new List<Guid>();
        for (var i = 0; i < 70; i++)
        {
            lib.Clock.UtcNow = lib.Clock.UtcNow.AddHours(rnd.Next(1, 30));
            var ext = Extensions[rnd.Next(Extensions.Length)];
            var name = $"{Words[rnd.Next(Words.Length)]}{(rnd.Next(2) == 0 ? "-" : " ")}{Words[rnd.Next(Words.Length)]}{i:D2}{(ext.Length > 0 ? "." + ext : string.Empty)}";
            var size = (long)Math.Pow(2, rnd.Next(0, 22)) + rnd.Next(100);
            var description = rnd.Next(5) == 0 ? "açıklama " + Words[rnd.Next(Words.Length)] : null;
            var kind = rnd.Next(4);
            LibraryItem item;
            if (kind == 0)
            {
                var hash = ContentHash.Parse(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(i))));
                await lib.Catalog.RegisterBlobAsync(new ManagedBlob { Hash = hash, SizeBytes = size, RelativePath = ManagedBlob.RelativePathFor(hash), StoredUtc = lib.Clock.UtcNow }, Ct);
                item = await lib.Catalog.AddItemAsync(new NewLibraryItem(name, size) { Description = description, ContentHash = hash }, new NewManagedLocation(hash), Ct);
                if (rnd.Next(2) == 0)
                {
                    await lib.Catalog.AddLocationAsync(item.Id, new NewReferencedLocation(Path.Combine(folderB, "copy" + i), size) { SourceId = b.Id }, Ct);
                }
            }
            else
            {
                var (folder, source) = kind switch { 1 => (folderA, (Guid?)a.Id), 2 => (folderB, b.Id), _ => (lib.Directory.Combine("loose"), null) };
                item = await lib.Catalog.AddItemAsync(new NewLibraryItem(name, size) { Description = description },
                    new NewReferencedLocation(Path.Combine(folder, "f" + i + "." + ext), size) { SourceId = source }, Ct);
            }

            ids.Add(item.Id);
        }

        foreach (var id in ids)
        {
            if (rnd.Next(3) == 0)
            {
                await lib.Tags.AssignAsync(tags[rnd.Next(tags.Length)], [id], Ct);
            }

            if (rnd.Next(3) == 0)
            {
                await lib.Collections.AddItemsAsync(manual[rnd.Next(manual.Length)], [id], Ct);
            }
        }

        await lib.Catalog.SetFavoriteAsync(ids.Where((_, i) => i % 5 == 0).ToArray(), true, Ct);
        var locations = await lib.Catalog.GetLocationsAsync(ids[3], Ct);
        await lib.Catalog.SetLocationAvailabilityAsync(locations[0].Id, AvailabilityStatus.Offline, null, Ct);
        locations = await lib.Catalog.GetLocationsAsync(ids[8], Ct);
        await lib.Catalog.SetLocationAvailabilityAsync(locations[0].Id, AvailabilityStatus.Missing, null, Ct);
        await lib.Catalog.MoveToTrashAsync([ids[1], ids[2], ids[30]], Ct);

        // Extracted text for some items (what content indexing stores), then reindex so the content column is searchable.
        using (var c = lib.Connections.Open())
        {
            for (var i = 0; i < ids.Count; i += 4)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO Metadata (item_id, key, value) VALUES ($i, 'content.text', $v)";
                cmd.Parameters.AddWithValue("$i", ids[i].ToString("D"));
                cmd.Parameters.AddWithValue("$v", $"Bu belge {Words[i % Words.Length]} hakkında; toplam {i} lira. ÖZET");
                cmd.ExecuteNonQuery();
            }
        }

        await lib.Search.RebuildIndexAsync(Ct);

        var smartDocs = await lib.Collections.CreateSmartAsync("Belgeler", new ItemQuery { Kind = FileKind.Document }, null, null, Ct);
        var smartRef = await lib.Collections.CreateSmartAsync("Belgeler veya favoriler", new ItemQuery
        {
            Where = SearchExpression.Any(
                SearchExpression.Of(new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = smartDocs.Id }),
                SearchExpression.Of(new SearchTerm(SearchField.Favorite, SearchComparison.Equals) { Number = 1 })),
        }, null, null, Ct);

        var paths = new[] { "ARŞIV A", "\\B\\", "LOOSE", "copy1", "f1", ".PDF", "nothing-here" };
        return new Fixture(lib, tags, [.. manual, Guid.CreateVersion7()], [smartDocs.Id, smartRef.Id], [a.Id, b.Id], paths, Load(lib));
    }

    private static Snapshot Load(TestLibrary lib)
    {
        using var c = lib.Connections.Open();
        var items = new List<ItemRow>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, display_name, extension, size_bytes, added_utc, is_favorite, storage_presence, availability, trashed_utc FROM LibraryItems";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                items.Add(new ItemRow(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5) == 1, (int)r.GetInt64(6), (int)r.GetInt64(7), !r.IsDBNull(8)));
            }
        }

        var tagsOf = items.ToDictionary(i => i.Id, _ => new HashSet<Guid>());
        foreach (var (item, tag) in Pairs(c, "SELECT item_id, tag_id FROM ItemTags"))
        {
            tagsOf[item].Add(tag);
        }

        var membersOf = new Dictionary<Guid, HashSet<Guid>>();
        var parentOf = new Dictionary<Guid, Guid?>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, parent_id FROM Collections";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                parentOf[Guid.Parse(r.GetString(0))] = r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1));
            }
        }

        foreach (var (collection, item) in Pairs(c, "SELECT collection_id, item_id FROM CollectionItems"))
        {
            (membersOf.TryGetValue(collection, out var set) ? set : membersOf[collection] = []).Add(item);
        }

        var locationsOf = items.ToDictionary(i => i.Id, _ => new List<(string, Guid?)>());
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT item_id, path_key, source_id FROM FileLocations WHERE kind = 2";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                locationsOf[Guid.Parse(r.GetString(0))].Add((r.GetString(1), r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2))));
            }
        }

        return new Snapshot(items, tagsOf, membersOf, parentOf, locationsOf);
    }

    private static List<(Guid, Guid)> Pairs(SqliteConnection c, string sql)
    {
        var list = new List<(Guid, Guid)>();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add((Guid.Parse(r.GetString(0)), Guid.Parse(r.GetString(1))));
        }

        return list;
    }

    private static void SetTrigramReady(TestLibrary lib, bool ready)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE Settings SET value = $v WHERE key = 'search.trigram.state'";
        cmd.Parameters.AddWithValue("$v", ready ? "ready" : "pending");
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    // ------------------------------------------------------------------ generator

    private static SearchExpression Term(SearchField field, string text) =>
        SearchExpression.Of(new SearchTerm(field, field == SearchField.Extension ? SearchComparison.Equals : SearchComparison.Contains) { Text = text });

    private static SearchExpression RandomExpression(Random rnd, Fixture fx, int depth)
    {
        var roll = rnd.Next(10);
        if (depth < 3 && roll < 3)
        {
            var children = Enumerable.Range(0, rnd.Next(2, 4)).Select(_ => RandomExpression(rnd, fx, depth + 1)).ToArray();
            return roll == 0 ? SearchExpression.Any(children) : SearchExpression.All(children);
        }

        if (depth < 3 && roll == 3)
        {
            return SearchExpression.Not(RandomExpression(rnd, fx, depth + 1));
        }

        return SearchExpression.Of(RandomTerm(rnd, fx));
    }

    private static SearchTerm RandomTerm(Random rnd, Fixture fx)
    {
        var items = fx.Snapshot.Items;
        var sample = items[rnd.Next(items.Count)];
        var comparisons = new[] { SearchComparison.Less, SearchComparison.LessOrEqual, SearchComparison.Greater, SearchComparison.GreaterOrEqual, SearchComparison.Equals };
        switch (rnd.Next(15))
        {
            case 0:
                return new SearchTerm(SearchField.Text, SearchComparison.Contains) { Text = Words[rnd.Next(Words.Length)] };
            case 1:
                var start = rnd.Next(sample.Name.Length);
                var length = rnd.Next(1, Math.Min(6, sample.Name.Length - start) + 1);
                var piece = sample.Name.Substring(start, length);
                return new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = string.IsNullOrWhiteSpace(piece) ? "a" : (rnd.Next(2) == 0 ? piece.ToLowerInvariant() : piece) };
            case 2:
                var ext = Extensions[rnd.Next(Extensions.Length)];
                return new SearchTerm(SearchField.Extension, SearchComparison.Equals) { Text = ext.Length == 0 ? "pdf" : ext };
            case 3:
                return new SearchTerm(SearchField.Kind, SearchComparison.Equals) { Number = rnd.Next(6) };
            case 4:
                return new SearchTerm(SearchField.Path, SearchComparison.Contains) { Text = fx.Paths[rnd.Next(fx.Paths.Length)] };
            case 5:
                return new SearchTerm(SearchField.Size, comparisons[rnd.Next(comparisons.Length)]) { Number = rnd.Next(3) == 0 ? sample.Size : (long)Math.Pow(2, rnd.Next(22)) };
            case 6:
                return rnd.Next(3) == 0
                    ? new SearchTerm(SearchField.Added, SearchComparison.WithinDays) { Number = rnd.Next(1, 60) }
                    : new SearchTerm(SearchField.Added, comparisons[rnd.Next(comparisons.Length)]) { Number = sample.AddedMs };
            case 7:
                return new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = rnd.Next(6) == 0 ? Guid.CreateVersion7() : fx.Tags[rnd.Next(fx.Tags.Length)] };
            case 8:
                return new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = fx.Collections[rnd.Next(fx.Collections.Length)], IncludeDescendants = rnd.Next(2) == 0 };
            case 9:
                return new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = fx.SmartCollections[rnd.Next(fx.SmartCollections.Length)] };
            case 10:
                return new SearchTerm(SearchField.Source, SearchComparison.Equals) { Id = fx.Sources[rnd.Next(fx.Sources.Length)] };
            case 11:
                return new SearchTerm(SearchField.Storage, SearchComparison.Equals) { Number = rnd.Next(1, 4) };
            case 12:
                return new SearchTerm(SearchField.Favorite, SearchComparison.Equals) { Number = rnd.Next(2) };
            case 13:
                return new SearchTerm(SearchField.Availability, SearchComparison.Equals) { Number = new[] { 1, 2, 3 }[rnd.Next(3)] };
            default:
                return rnd.Next(2) == 0
                    ? new SearchTerm(SearchField.Content, SearchComparison.Contains) { Text = Words[rnd.Next(Words.Length)] + (rnd.Next(3) == 0 ? " lira" : string.Empty) }
                    : new SearchTerm(SearchField.Description, SearchComparison.Contains) { Text = rnd.Next(2) == 0 ? "açıklama" : Words[rnd.Next(Words.Length)] };
        }
    }

    // ------------------------------------------------------------------ reference evaluation

    private static async Task<HashSet<Guid>> ReferenceAsync(Fixture fx, SearchExpression expression)
    {
        var cache = new Dictionary<SearchTerm, HashSet<Guid>>();
        foreach (var term in expression.Terms().Where(t => t.Field is SearchField.Text or SearchField.Content or SearchField.Description).Distinct())
        {
            // Full-text leaves: their set comes from the database; the composition below is evaluated here.
            cache[term] = (await AllPagesAsync(fx.Lib, new ItemQuery { Where = SearchExpression.Of(term) })).Select(i => i.Id).ToHashSet();
        }

        foreach (var smart in fx.SmartCollections)
        {
            var filter = (await fx.Lib.Collections.GetSmartFilterAsync(smart, Ct))!;
            var inner = ItemQueryExpression.FromFilters(filter)!;
            foreach (var term in inner.Terms().Where(t => t.Field is SearchField.Text or SearchField.Content or SearchField.Description))
            {
                cache.TryAdd(term, (await AllPagesAsync(fx.Lib, new ItemQuery { Where = SearchExpression.Of(term) })).Select(i => i.Id).ToHashSet());
            }
        }

        var smartFilters = new Dictionary<Guid, SearchExpression>();
        foreach (var smart in fx.SmartCollections)
        {
            smartFilters[smart] = ItemQueryExpression.FromFilters((await fx.Lib.Collections.GetSmartFilterAsync(smart, Ct))!)!;
        }

        var now = fx.Lib.Clock.UtcNow;
        return fx.Snapshot.Items.Where(i => !i.Trashed && Eval(expression, i)).Select(i => i.Id).ToHashSet();

        bool Eval(SearchExpression e, ItemRow item) => e.Kind switch
        {
            SearchExpressionKind.All => e.Children.All(c => Eval(c, item)),
            SearchExpressionKind.Any => e.Children.Any(c => Eval(c, item)),
            SearchExpressionKind.Not => !Eval(e.Children[0], item),
            _ => Leaf(e.Term!, item),
        };

        bool Leaf(SearchTerm t, ItemRow item)
        {
            switch (t.Field)
            {
                case SearchField.Text or SearchField.Content or SearchField.Description:
                    return cache[t].Contains(item.Id);
                case SearchField.Name:
                    return item.Name.ToUpperInvariant().Contains(t.Text!.Trim().ToUpperInvariant(), StringComparison.Ordinal);
                case SearchField.Extension:
                    return item.Extension == t.Text;
                case SearchField.Kind:
                    return FileKinds.Of(item.Extension) == (FileKind)t.Number!.Value;
                case SearchField.Path:
                    var needle = SearchExpressionSql.PathNeedle(t.Text);
                    return fx.Snapshot.LocationsOf[item.Id].Any(l => l.PathKey.Contains(needle, StringComparison.Ordinal));
                case SearchField.Size:
                    return Compare(item.Size, t.Comparison, t.Number!.Value);
                case SearchField.Added:
                    return t.Comparison == SearchComparison.WithinDays
                        ? item.AddedMs >= now.AddDays(-t.Number!.Value).ToUnixTimeMilliseconds()
                        : Compare(item.AddedMs, t.Comparison, t.Number!.Value);
                case SearchField.Tag:
                    return fx.Snapshot.TagsOf[item.Id].Contains(t.Id!.Value);
                case SearchField.Source:
                    return fx.Snapshot.LocationsOf[item.Id].Any(l => l.Source == t.Id);
                case SearchField.Storage:
                    return t.Number == 3 ? item.Storage == 3 : item.Storage == t.Number || item.Storage == 3;
                case SearchField.Favorite:
                    return item.Favorite == (t.Number == 1);
                case SearchField.Availability:
                    return item.Availability == t.Number;
                case SearchField.Collection:
                    if (smartFilters.TryGetValue(t.Id!.Value, out var smartExpression))
                    {
                        return Eval(smartExpression, item);
                    }

                    var scope = new HashSet<Guid> { t.Id!.Value };
                    if (t.IncludeDescendants)
                    {
                        bool grew;
                        do
                        {
                            grew = false;
                            foreach (var (child, parent) in fx.Snapshot.ParentOf)
                            {
                                if (parent is { } p && scope.Contains(p) && scope.Add(child))
                                {
                                    grew = true;
                                }
                            }
                        }
                        while (grew);
                    }

                    return scope.Any(s => fx.Snapshot.MembersOf.TryGetValue(s, out var members) && members.Contains(item.Id));
                default:
                    throw new InvalidOperationException("Unknown field " + t.Field);
            }
        }
    }

    private static bool Compare(long value, SearchComparison c, long bound) => c switch
    {
        SearchComparison.Less => value < bound,
        SearchComparison.LessOrEqual => value <= bound,
        SearchComparison.Greater => value > bound,
        SearchComparison.GreaterOrEqual => value >= bound,
        _ => value == bound,
    };

    private static async Task<List<LibraryItem>> AllPagesAsync(TestLibrary lib, ItemQuery query)
    {
        var all = new List<LibraryItem>();
        string? cursor = null;
        do
        {
            var page = await lib.Catalog.QueryItemsAsync(query with { Cursor = cursor, PageSize = 7 }, Ct);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(all.Count, all.Select(i => i.Id).Distinct().Count());
        Assert.Equal(all.Count, await lib.Catalog.CountItemsAsync(query, Ct));
        return all;
    }

    private static void AssertOrdered(List<LibraryItem> items, ItemSortField sort, bool descending)
    {
        for (var i = 1; i < items.Count; i++)
        {
            var (a, b) = (items[i - 1], items[i]);
            var cmp = sort switch
            {
                ItemSortField.Added => a.AddedUtc.CompareTo(b.AddedUtc),
                ItemSortField.Size => a.SizeBytes.CompareTo(b.SizeBytes),
                _ => string.CompareOrdinal(a.DisplayName.ToUpperInvariant(), b.DisplayName.ToUpperInvariant()),
            };
            if (cmp == 0)
            {
                cmp = string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D"));
            }

            Assert.True(descending ? cmp > 0 : cmp < 0, $"rows {i - 1} and {i} are out of order");
        }
    }
}
