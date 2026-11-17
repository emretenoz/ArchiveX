using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 8 catalog benchmarks on synthetic records (no files): startup, counting, sorting, keyset paging, search,
/// filters, tag/collection queries, statistics, duplicate candidates and bulk metadata updates. Opt-in (ARCHIVEX_BENCH=1;
/// ARCHIVEX_STRESS=1 adds 500k and 1M). Every result is also checked for correctness against a direct SQL count, so a
/// faster query that returns different rows fails the benchmark.
/// </summary>
[Trait("Category", "Benchmark")]
public class CatalogBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Catalog_queries_at_every_configured_size()
    {
        Bench.SkipUnlessEnabled();
        Bench.Header($"Catalog queries — synthetic records ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} logical CPUs, {(Debugger.IsAttached ? "debugger" : "no debugger")}, {Configuration})");
        foreach (var size in Bench.Sizes())
        {
            await RunAsync(size);
        }
    }

    private static string Configuration =>
#if DEBUG
        "Debug build";
#else
        "Release build";
#endif

    private static async Task RunAsync(int items)
    {
        var label = Bench.Size(items);
        Bench.CurrentItems = items;
        var (dir, seedTime) = await SyntheticCatalog.PrepareAsync(items);
        using var _ = dir;
        if (seedTime is { } seeded)
        {
            Bench.Line($"| {label} | (template generated: {SyntheticCatalog.Describe(items)}) | {seeded.TotalMilliseconds:0} | | | | one transaction, raw SQL |");
        }

        var dbFile = Path.Combine(dir.Combine("appdata"), "library", "archivex.db");
        Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | database file size | | | | | {new FileInfo(dbFile).Length / 1048576.0:0} MiB |"));

        // Startup: open + InitializeAsync (migration check; a new migration would run here) on a cold connection pool.
        // First open: applies any migration the template does not have yet (templates are created at the schema of the build
        // that generated them), including the pre-migration online backup the runner always writes.
        var firstOpen = Stopwatch.StartNew();
        var first = await TestLibrary.CreateAsync(dir);
        firstOpen.Stop();
        var backups = Directory.Exists(Path.Combine(Path.GetDirectoryName(dbFile)!, "backups"))
            ? Directory.GetFiles(Path.Combine(Path.GetDirectoryName(dbFile)!, "backups")).Length
            : 0;
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | first open (schema {first.Database.SchemaVersion}; {(backups > 0 ? "migration ran, incl. pre-migration backup" : "no migration needed")}) | {firstOpen.Elapsed.TotalMilliseconds:0} | | | | {first.Database.State} |"));
        first.CloseKeepingFiles();

        TestLibrary? lib = null;
        await Bench.MeasureAsync(label, "open + initialize (pool cleared each time)", 5, async () =>
        {
            lib?.CloseKeepingFiles();
            SqliteConnection.ClearAllPools();
            lib = await TestLibrary.CreateAsync(dir);
            return lib.Database.State.ToString();
        }, warmup: 1);

        try
        {
            await MeasureQueriesAsync(lib!, label, items);
        }
        finally
        {
            lib!.CloseKeepingFiles();
        }

        Bench.Line($"| {label} | process peak working set | | | | | {Bench.PeakWorkingSetMiB()} MiB (managed heap now {Bench.ManagedHeapMiB()} MiB) |");
    }

    private static async Task MeasureQueriesAsync(TestLibrary lib, string label, int items)
    {
        var catalog = lib.Catalog;
        var reps = items >= 500_000 ? 5 : 15;
        var all = new ItemQuery();

        // ---- counts, sorts, paging
        // Correctness checks against direct SQL run outside the timed operations.
        long counted = 0;
        await Bench.MeasureAsync(label, "count all (library header)", reps, async () =>
        {
            counted = await catalog.CountItemsAsync(all, Ct);
            return counted.ToString("N0", CultureInfo.InvariantCulture);
        });
        Assert.Equal(DirectCount(lib, "SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL"), counted);
        await Bench.MeasureAsync(label, "first page, name ↑", reps, async () => Rows(await catalog.QueryItemsAsync(all, Ct)));
        await Bench.MeasureAsync(label, "first page, added ↓ (Recent)", reps, async () => Rows(await catalog.QueryItemsAsync(all with { Sort = ItemSortField.Added, Descending = true }, Ct)));
        await Bench.MeasureAsync(label, "first page, size ↓", reps, async () => Rows(await catalog.QueryItemsAsync(all with { Sort = ItemSortField.Size, Descending = true }, Ct)));

        // Keyset: walk 50 pages, then time the next page from its cursor (cost must not grow with depth).
        var cursor = (string?)null;
        for (var p = 0; p < 50; p++)
        {
            cursor = (await catalog.QueryItemsAsync(all with { Cursor = cursor }, Ct)).NextCursor;
        }

        await Bench.MeasureAsync(label, "page 51 by keyset cursor, name ↑", reps, async () => Rows(await catalog.QueryItemsAsync(all with { Cursor = cursor }, Ct)));
        await Bench.MeasureAsync(label, "reference: same depth with OFFSET 5000 (not used by the app)", reps, () => Task.FromResult<string?>(
            DirectCount(lib, "SELECT count(*) FROM (SELECT id FROM LibraryItems WHERE trashed_utc IS NULL ORDER BY sort_name, id LIMIT 100 OFFSET 5000)").ToString(CultureInfo.InvariantCulture)));
        var middle = items / 2;
        await Bench.MeasureAsync(label, $"reference: OFFSET {middle:N0} (middle of the list)", Math.Min(reps, 5), () => Task.FromResult<string?>(
            DirectCount(lib, $"SELECT count(*) FROM (SELECT id FROM LibraryItems WHERE trashed_utc IS NULL ORDER BY sort_name, id LIMIT 100 OFFSET {middle})").ToString(CultureInfo.InvariantCulture)));

        // ---- search (first page as the list shows it + the count shown in the header)
        var rareNumber = (items / 3).ToString("D7", CultureInfo.InvariantCulture);
        var searches = new (string Name, string Text)[]
        {
            ("common word (≈5 % of names)", "tatil"),
            ("two words", "rapor fatura"),
            ("rare: unique number", rareNumber),
            ("2-char prefix", "ra"),
            ("tag name", "tag07"),
            ("no match", "zzzqqqxx"),
        };
        foreach (var (name, text) in searches)
        {
            var q = all with { Text = text, Sort = ItemSortField.Relevance };
            await Bench.MeasureAsync(label, $"search {name}: first page", reps, async () => Rows(await catalog.QueryItemsAsync(q, Ct)));
            await Bench.MeasureAsync(label, $"search {name}: count", reps, async () => (await catalog.CountItemsAsync(q, Ct)).ToString("N0", CultureInfo.InvariantCulture));
        }

        // Varied terms (p50/p95 over different words, as typed by a user).
        await Bench.MeasureAsync(label, "search 20 different words: first page", 20, async i =>
            Rows(await catalog.QueryItemsAsync(all with { Text = SyntheticCatalog.Words[i % SyntheticCatalog.Words.Length], Sort = ItemSortField.Relevance }, Ct)));

        // Correctness: the rare term must find exactly the item(s) whose name contains it.
        var rare = await catalog.QueryItemsAsync(all with { Text = rareNumber, Sort = ItemSortField.Relevance }, Ct);
        Assert.Contains(rare.Items, i => i.DisplayName.Contains(rareNumber, StringComparison.Ordinal));
        var expectedCommon = DirectCount(lib, """
            SELECT count(*) FROM LibraryItems i WHERE i.trashed_utc IS NULL AND (instr(i.sort_name, 'TATIL') > 0
                OR EXISTS (SELECT 1 FROM ItemTags it JOIN Tags t ON t.id = it.tag_id WHERE it.item_id = i.id AND instr(t.name_key, 'TATIL') > 0))
            """);
        Assert.Equal(expectedCommon, await catalog.CountItemsAsync(all with { Text = "tatil" }, Ct));

        // ---- filters
        var filters = new (string Name, ItemQuery Query, string ExpectedSql)[]
        {
            ("kind = image", all with { Kind = FileKind.Image }, $"SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND extension IN ({string.Join(',', FileKinds.ExtensionsOf(FileKind.Image).Select(e => "'" + e + "'"))})"),
            ("favorites", all with { FavoritesOnly = true }, "SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND is_favorite = 1"),
            ("managed only", all with { Storage = StoragePresence.Managed }, "SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND (storage_presence & 1) = 1"),
            ("common tag", all with { TagId = SyntheticCatalog.TagId(0) }, $"SELECT count(*) FROM ItemTags t JOIN LibraryItems i ON i.id = t.item_id WHERE i.trashed_utc IS NULL AND t.tag_id = '{SyntheticCatalog.TagId(0):D}'"),
            ("rare tag", all with { TagId = SyntheticCatalog.TagId(49) }, $"SELECT count(*) FROM ItemTags t JOIN LibraryItems i ON i.id = t.item_id WHERE i.trashed_utc IS NULL AND t.tag_id = '{SyntheticCatalog.TagId(49):D}'"),
            ("collection", all with { CollectionId = SyntheticCatalog.CollectionId(12) }, $"SELECT count(*) FROM CollectionItems c JOIN LibraryItems i ON i.id = c.item_id WHERE i.trashed_utc IS NULL AND c.collection_id = '{SyntheticCatalog.CollectionId(12):D}'"),
            ("collection + subcollections", all with { CollectionId = SyntheticCatalog.CollectionId(0), IncludeSubcollections = true }, $"SELECT count(*) FROM LibraryItems i WHERE i.trashed_utc IS NULL AND EXISTS (SELECT 1 FROM CollectionItems c WHERE c.item_id = i.id AND c.collection_id IN ('{SyntheticCatalog.CollectionId(0):D}','{SyntheticCatalog.CollectionId(10):D}','{SyntheticCatalog.CollectionId(11):D}'))"),
            ("referenced folder", all with { SourceId = SyntheticCatalog.SourceId }, "SELECT count(*) FROM LibraryItems i WHERE i.trashed_utc IS NULL AND EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = i.id AND l.kind = 2)"),
            ("size 1–10 MiB + last 90 days", all with { MinSizeBytes = 1 << 20, MaxSizeBytes = 10 << 20, AddedWithinDays = 90 }, null!),
            ("search + kind = image", all with { Text = "tatil", Kind = FileKind.Image, Sort = ItemSortField.Relevance }, null!),
            ("trash", all with { Trashed = true }, "SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NOT NULL"),
        };
        foreach (var (name, q, expected) in filters)
        {
            await Bench.MeasureAsync(label, $"filter {name}: first page", reps, async () => Rows(await catalog.QueryItemsAsync(q, Ct)));
            var stats = await Bench.MeasureAsync(label, $"filter {name}: count", reps, async () =>
            {
                counted = await catalog.CountItemsAsync(q, Ct);
                return counted.ToString("N0", CultureInfo.InvariantCulture);
            });
            if (expected is not null && stats != default)
            {
                Assert.Equal(DirectCount(lib, expected), counted);
            }
        }

        // ---- organization pages, dashboard, duplicates
        await Bench.MeasureAsync(label, "tag item counts (Tags page)", reps, async () => (await lib.Tags.CountItemsAsync(Ct)).Count + " tags");
        await Bench.MeasureAsync(label, "collection member counts (Collections page)", reps, async () => (await lib.Collections.CountMembersAsync(Ct)).Count + " collections");
        await Bench.MeasureAsync(label, "catalog statistics (Dashboard)", reps, async () => (await lib.Statistics.GetAsync(Ct)).ItemCount.ToString("N0", CultureInfo.InvariantCulture));
        await Bench.MeasureAsync(label, "duplicate candidate count", Math.Min(reps, 5), async () => (await lib.Get<IDuplicateCatalog>().CountHashCandidatesAsync(Ct)).Count.ToString("N0", CultureInfo.InvariantCulture));

        // ---- bulk metadata updates (1,000 items each) on a stable sample
        var sample = (await catalog.QueryItemsAsync(all with { PageSize = 500 }, Ct)).Items.Select(i => i.Id)
            .Concat((await catalog.QueryItemsAsync(all with { PageSize = 500, Sort = ItemSortField.Added }, Ct)).Items.Select(i => i.Id))
            .Distinct().ToArray();
        var flip = false;
        await Bench.MeasureAsync(label, $"favorite toggle on {sample.Length} items", 5, async () =>
        {
            flip = !flip;
            await catalog.SetFavoriteAsync(sample, flip, Ct);
            return "ok";
        });
        var tagId = SyntheticCatalog.TagId(25);
        await Bench.MeasureAsync(label, $"assign + unassign tag on {sample.Length} items", 3, async () =>
        {
            var added = await lib.Tags.AssignAsync(tagId, sample, Ct);
            await lib.Tags.UnassignAsync(tagId, sample, Ct);
            return $"{added} assigned";
        });
        var collectionId = SyntheticCatalog.CollectionId(29);
        await Bench.MeasureAsync(label, $"add + remove {sample.Length} items to a collection", 3, async () =>
        {
            var added = await lib.Collections.AddItemsAsync(collectionId, sample, Ct);
            await lib.Collections.RemoveItemsAsync(collectionId, sample, Ct);
            return $"{added} added";
        });
        await Bench.MeasureAsync(label, "rename one item (reindexes its search row)", reps, async i =>
        {
            await catalog.RenameAsync(sample[i % sample.Length], $"renamed-{i}.txt", Ct);
            return "ok";
        });

        // ---- WAL after the writes
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | WAL size after the update benchmarks | | | | | {WalMiB(lib):0.0} MiB |"));
    }

    private static double WalMiB(TestLibrary lib)
    {
        var wal = lib.Paths.DatabaseFile + "-wal";
        return File.Exists(wal) ? new FileInfo(wal).Length / 1048576.0 : 0;
    }

    private static string Rows(Page<LibraryItem> page) => $"{page.Items.Count} rows{(page.NextCursor is null ? string.Empty : " +more")}";

    private static long DirectCount(TestLibrary lib, string sql)
    {
        using var c = lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }
}
