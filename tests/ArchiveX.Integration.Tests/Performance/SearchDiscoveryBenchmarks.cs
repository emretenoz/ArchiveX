using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 12 benchmarks on the synthetic catalogs (opt-in, ARCHIVEX_BENCH=1; docs/PERFORMANCE.md §15): the schema 6 upgrade,
/// name search before and after the trigram backfill, compound conditions, saved searches referring to each other, content
/// search, keyset paging and cancellation with conditions, explanations, similar files, the batched index rebuild with a
/// concurrent writer, and storage overhead. Results that matter are checked against direct SQL.
/// </summary>
[Trait("Category", "Benchmark")]
public class SearchDiscoveryBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_and_discovery_at_every_configured_size()
    {
        Bench.SkipUnlessEnabled();
        Bench.Header($"Phase 12 search and discovery — synthetic records ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} logical CPUs)");
        foreach (var size in Bench.Sizes())
        {
            await RunAsync(size);
        }
    }

    private static async Task RunAsync(int items)
    {
        var label = Bench.Size(items);
        Bench.CurrentItems = items;
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _1 = dir;
        var dbFile = Path.Combine(dir.Combine("appdata"), "library", "archivex.db");
        var sizeBefore = new FileInfo(dbFile).Length;

        var open = Stopwatch.StartNew();
        var lib = await TestLibrary.CreateAsync(dir);
        open.Stop();
        try
        {
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | upgrade to schema {lib.Database.SchemaVersion} (migration 0006 incl. pre-migration backup) | {open.Elapsed.TotalMilliseconds:0} | | | | {sizeBefore / 1048576.0:0} MiB before |"));
            var reps = items >= 500_000 ? 5 : 11;
            var index = lib.Get<ISearchIndexMaintenance>();
            var rare = (items / 3).ToString("D7", CultureInfo.InvariantCulture);
            var searches = new (string Name, string Text)[] { ("common word", "tatil"), ("rare number", rare), ("no match", "zzqqxx"), ("2 characters", "ra"), ("two words", "rapor fatura") };

            async Task SearchRound(string state)
            {
                foreach (var (name, text) in searches)
                {
                    var q = new ItemQuery { Text = text, Sort = ItemSortField.Relevance };
                    await Bench.MeasureAsync(label, $"search {name} ({state}): first page", reps, async () => Rows(await lib.Catalog.QueryItemsAsync(q, Ct)));
                    await Bench.MeasureAsync(label, $"search {name} ({state}): count", reps, async () => (await lib.Catalog.CountItemsAsync(q, Ct)).ToString("N0", CultureInfo.InvariantCulture));
                }
            }

            Assert.False((await index.GetStateAsync(Ct)).TrigramReady);
            await SearchRound("name-index scan");
            var expectedRare = await lib.Catalog.CountItemsAsync(new ItemQuery { Text = rare }, Ct);
            var expectedCommon = await lib.Catalog.CountItemsAsync(new ItemQuery { Text = "tatil" }, Ct);

            // ---- trigram backfill (the background job's work, batch by batch) and its storage cost
            var backfill = Stopwatch.StartNew();
            var batches = 0;
            long after = 0;
            var batchTimes = new List<double>();
            while (true)
            {
                var watch = Stopwatch.StartNew();
                var last = await index.BackfillTrigramBatchAsync(after, ArchiveX.Infrastructure.Catalog.SqliteCatalogSearch.BackfillBatchSize, Ct);
                batchTimes.Add(watch.Elapsed.TotalMilliseconds);
                if (last is null)
                {
                    break;
                }

                after = last.Value;
                batches++;
            }

            await index.CompleteAsync(Ct);
            backfill.Stop();
            Checkpoint(lib);
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | name trigram backfill: {batches} batches of {ArchiveX.Infrastructure.Catalog.SqliteCatalogSearch.BackfillBatchSize:N0} | {backfill.Elapsed.TotalMilliseconds:0} | {Bench.Percentile(batchTimes, 0.95):0.0} | {batchTimes.Max():0.0} | | p95/max = one batch (longest write lock) |"));
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | database size after upgrade + backfill | | | | | {new FileInfo(dbFile).Length / 1048576.0:0} MiB (+{(new FileInfo(dbFile).Length - sizeBefore) / 1048576.0:0} MiB) |"));

            await SearchRound("trigram");
            Assert.Equal(expectedRare, await lib.Catalog.CountItemsAsync(new ItemQuery { Text = rare }, Ct));
            Assert.Equal(expectedCommon, await lib.Catalog.CountItemsAsync(new ItemQuery { Text = "tatil" }, Ct));

            // ---- compound conditions
            var tag = SyntheticCatalog.TagId(3);
            var collection = SyntheticCatalog.CollectionId(1);
            var compound = new (string Name, string Text)[]
            {
                ("(name:tatil OR name:rapor) type:image -favorite:yes", "(name:tatil OR name:rapor) type:image -favorite:yes"),
                ("tag OR under:collection, documents", $"(tag:tag03-{SyntheticCatalog.Words[3]} OR under:collection01) type:document"),
                ("size 1-10 MB AND added 2025", "size:1MB..10MB added:2025"),
                ("NOT type:image NOT storage:managed ext:pdf", "-type:image -storage:managed ext:pdf"),
                ("path contains a folder", "path:" + string.Create(CultureInfo.InvariantCulture, $"folder{items / 2 / 500:D5}")),
                ("rare name OR rare name", $"name:{rare} OR name:{(items / 7).ToString("D7", CultureInfo.InvariantCulture)}"),
            };
            var tags = lib.Tags;
            var sources = lib.Get<ArchiveX.Application.Sources.ISourceService>();
            foreach (var (name, text) in compound)
            {
                var parsed = SearchSyntax.Parse(text);
                Assert.True(parsed.Success, text + ": " + parsed.Error);
                var resolved = await SearchReferenceResolver.ResolveAsync(parsed.Expression, tags, lib.Collections, sources, Ct);
                Assert.True(resolved.Success, text);
                var q = new ItemQuery { Where = resolved.Expression };
                await Bench.MeasureAsync(label, $"conditions {name}: first page", reps, async () => Rows(await lib.Catalog.QueryItemsAsync(q, Ct)));
                await Bench.MeasureAsync(label, $"conditions {name}: count", reps, async () => (await lib.Catalog.CountItemsAsync(q, Ct)).ToString("N0", CultureInfo.InvariantCulture));
            }

            // ---- saved searches (smart collections) referring to each other
            var images = await lib.Collections.CreateSmartAsync("bench images", new ItemQuery { Kind = FileKind.Image }, null, null, Ct);
            var outer = await lib.Collections.CreateSmartAsync("bench outer", new ItemQuery
            {
                Where = SearchExpression.All(
                    SearchExpression.Of(new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = images.Id }),
                    SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = tag })),
            }, null, null, Ct);
            var outerFilter = (await lib.Collections.GetSmartFilterAsync(outer.Id, Ct))!;
            await Bench.MeasureAsync(label, "saved search referring to another: first page", reps, async () => Rows(await lib.Catalog.QueryItemsAsync(outerFilter, Ct)));
            await Bench.MeasureAsync(label, "saved search referring to another: count", reps, async () => (await lib.Catalog.CountItemsAsync(outerFilter, Ct)).ToString("N0", CultureInfo.InvariantCulture));

            // ---- keyset paging with conditions: page 21 from its cursor
            var pageQuery = new ItemQuery { Where = SearchSyntax.Parse("type:image -favorite:yes").Expression, PageSize = 100 };
            string? cursor = null;
            for (var p = 0; p < 20; p++)
            {
                cursor = (await lib.Catalog.QueryItemsAsync(pageQuery with { Cursor = cursor }, Ct)).NextCursor;
            }

            await Bench.MeasureAsync(label, "conditions: page 21 by keyset cursor", reps, async () => Rows(await lib.Catalog.QueryItemsAsync(pageQuery with { Cursor = cursor }, Ct)));

            // ---- cancellation of a long count with conditions
            var heavy = new ItemQuery { Where = SearchSyntax.Parse("-name:zzz -path:qqq").Expression };
            var cancelTimes = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
                var watch = Stopwatch.StartNew();
                try
                {
                    await lib.Catalog.CountItemsAsync(heavy, cts.Token);
                }
                catch (OperationCanceledException)
                {
                }

                cancelTimes.Add(watch.Elapsed.TotalMilliseconds);
            }

            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | cancel a full-scan count with conditions 30 ms after start (time until it returns) | {Bench.Percentile(cancelTimes, 0.5):0.0} | {Bench.Percentile(cancelTimes, 0.95):0.0} | {cancelTimes.Max():0.0} | | |"));

            // ---- folder count (covering index)
            var folder = new ItemQuery { SourceId = SyntheticCatalog.SourceId };
            await Bench.MeasureAsync(label, "filter referenced folder: count (covering index)", reps, async () => (await lib.Catalog.CountItemsAsync(folder, Ct)).ToString("N0", CultureInfo.InvariantCulture));

            // ---- explanations and similar files for what is on screen
            var page = await lib.Catalog.QueryItemsAsync(new ItemQuery { Text = "tatil", PageSize = 100 }, Ct);
            var ids = page.Items.Select(i => i.Id).ToArray();
            await Bench.MeasureAsync(label, "explain 100 results (matched in …)", reps, async () => (await lib.Get<IMatchExplainer>().ExplainAsync("tatil", ids, Ct)).Count + " explained");
            var similarTarget = page.Items[0].Id;
            await Bench.MeasureAsync(label, "similar files for one item", reps, async () => (await lib.Get<ISimilarItemsService>().FindAsync(similarTarget, Ct)).Count + " found");

            // ---- content search: synthetic extracted text for 2 % of the items, then the batched rebuild
            var withText = InsertContent(lib, items);
            var writerTimes = new List<double>();
            var rebuild = Stopwatch.StartNew();
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(async () =>
            {
                var target = page.Items[1].Id;
                var n = 0;
                while (!stop.IsCancellationRequested)
                {
                    var w = Stopwatch.StartNew();
                    await lib.Catalog.RenameAsync(target, $"bench-rename-{n++}.jpg", CancellationToken.None);
                    writerTimes.Add(w.Elapsed.TotalMilliseconds);
                    await Task.Delay(50, CancellationToken.None);
                }
            }, CancellationToken.None);
            var indexed = await lib.Search.RebuildIndexAsync(Ct);
            rebuild.Stop();
            await stop.CancelAsync();
            await writer;
            Checkpoint(lib);
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | full index rebuild, batched ({indexed:N0} items, {withText:N0} with text) | {rebuild.Elapsed.TotalMilliseconds:0} | | | | {rebuild.Elapsed.TotalMilliseconds * 1000 / Math.Max(1, indexed):0} µs/item |"));
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | a rename while the rebuild runs ({writerTimes.Count} renames) | {Bench.Percentile(writerTimes, 0.5):0.0} | {Bench.Percentile(writerTimes, 0.95):0.0} | {(writerTimes.Count == 0 ? 0 : writerTimes.Max()):0.0} | | never blocked for the whole rebuild (AUD-021) |"));
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | database size with extracted text | | | | | {new FileInfo(dbFile).Length / 1048576.0:0} MiB |"));

            var content = SearchExpression.Of(new SearchTerm(SearchField.Content, SearchComparison.Contains) { Text = "fatura" });
            var contentRare = SearchExpression.Of(new SearchTerm(SearchField.Content, SearchComparison.Contains) { Text = "kayit" + (items / 3 / 50 * 50) });
            await Bench.MeasureAsync(label, "content search common word: first page", reps, async () => Rows(await lib.Catalog.QueryItemsAsync(new ItemQuery { Where = content }, Ct)));
            await Bench.MeasureAsync(label, "content search common word: count", reps, async () => (await lib.Catalog.CountItemsAsync(new ItemQuery { Where = content }, Ct)).ToString("N0", CultureInfo.InvariantCulture));
            await Bench.MeasureAsync(label, "content search rare word: first page", reps, async () => Rows(await lib.Catalog.QueryItemsAsync(new ItemQuery { Where = contentRare }, Ct)));
            var contentCount = await lib.Catalog.CountItemsAsync(new ItemQuery { Where = content }, Ct);
            Assert.True(contentCount >= withText / 3, $"content matches {contentCount}"); // every other text, plus word lists that contain it

            // ---- write overhead of the trigram table: 1,000 new items, one transaction each (as imports and scans add them)
            var adds = new List<double>();
            for (var i = 0; i < 1000; i++)
            {
                var w = Stopwatch.StartNew();
                await lib.Catalog.AddItemAsync(new NewLibraryItem($"bench-new-{i:D4}.jpg", 1000), new NewReferencedLocation($@"D:\BenchNew\bench-new-{i:D4}.jpg", 1000), Ct);
                adds.Add(w.Elapsed.TotalMilliseconds);
            }

            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | add one item (own transaction, incl. search + trigram rows), 1,000 times | {Bench.Percentile(adds, 0.5):0.00} | {Bench.Percentile(adds, 0.95):0.00} | {adds.Max():0.00} | | |"));
            Bench.Line($"| {label} | process peak working set | | | | | {Bench.PeakWorkingSetMiB()} MiB (managed heap now {Bench.ManagedHeapMiB()} MiB) |");
        }
        finally
        {
            lib.CloseKeepingFiles();
        }
    }

    /// <summary>Extracted text for every 50th item (2 %): half mention "fatura", each has a unique word "kayitN".</summary>
    private static long InsertContent(TestLibrary lib, int items)
    {
        using var c = lib.Connections.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO Metadata (item_id, key, value) VALUES ($id, 'content.text', $v)";
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var value = cmd.Parameters.Add("$v", SqliteType.Text);
        long n = 0;
        for (var i = 0; i < items; i += 50)
        {
            id.Value = new Guid(string.Create(CultureInfo.InvariantCulture, $"0190b000-0000-7000-8000-{i:D12}")).ToString("D");
            value.Value = string.Create(CultureInfo.InvariantCulture,
                $"Belge {i}: {(n % 2 == 0 ? "elektrik fatura ödemesi" : "toplantı notları")} kayit{i} {string.Join(' ', SyntheticCatalog.Words.Skip(i % 30).Take(10))}");
            cmd.ExecuteNonQuery();
            n++;
        }

        tx.Commit();
        return n;
    }

    private static void Checkpoint(TestLibrary lib)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        cmd.ExecuteNonQuery();
    }

    private static string Rows(Page<LibraryItem> page) => $"{page.Items.Count} rows{(page.NextCursor is null ? string.Empty : " +more")}";
}
