using System.Diagnostics;
using System.Globalization;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 12 measurement behind ADR-087: name-substring search as the catalog runs it (scan of the covering name index with
/// <c>instr</c>) against an FTS5 trigram pre-filter over the same upper-cased names, on a copy of the synthetic catalog.
/// Records build time, database growth, query latency per needle length and checks that both return identical rows.
/// Opt-in (ARCHIVEX_BENCH=1). Works on raw SQL so it measures the index alone, independent of the code that adopts it.
/// </summary>
[Trait("Category", "Benchmark")]
public class TrigramEvaluation
{
    [Fact]
    public async Task Trigram_prefilter_against_name_scan()
    {
        Bench.SkipUnlessEnabled();
        Bench.Header($"Trigram evaluation — raw SQL on synthetic records ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        foreach (var size in Bench.Sizes())
        {
            await RunAsync(size);
        }
    }

    private static async Task RunAsync(int items)
    {
        var label = Bench.Size(items);
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _1 = dir;
        var dbFile = Path.Combine(dir.Combine("appdata"), "library", "archivex.db");
        var before = new FileInfo(dbFile).Length;
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Pooling = false }.ToString());
        c.Open();
        Exec(c, "PRAGMA journal_mode = WAL");
        Exec(c, "PRAGMA synchronous = FULL");

        var build = Stopwatch.StartNew();
        Exec(c, "CREATE VIRTUAL TABLE Tri USING fts5 (name, tokenize = 'trigram case_sensitive 1')");
        using (var tx = c.BeginTransaction())
        {
            Exec(c, "INSERT INTO Tri (rowid, name) SELECT d.doc_id, i.sort_name FROM IndexDocuments d JOIN LibraryItems i ON i.id = d.item_id", tx);
            tx.Commit();
        }

        build.Stop();
        Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)");
        var after = new FileInfo(dbFile).Length;
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | build trigram (one transaction, detail=full) | {build.Elapsed.TotalMilliseconds:0} | | | | +{(after - before) / 1048576.0:0} MiB ({before / 1048576.0:0} → {after / 1048576.0:0}) |"));

        // Write cost per item: insert + delete of one trigram row (what a rename or a new item adds).
        var write = Stopwatch.StartNew();
        using (var tx = c.BeginTransaction())
        {
            for (var i = 0; i < 1000; i++)
            {
                Exec(c, $"INSERT INTO Tri (rowid, name) VALUES ({100_000_000 + i}, 'YENI-DOSYA-{i:D7}.JPG')", tx);
            }

            tx.Commit();
        }

        write.Stop();
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | 1,000 trigram row inserts (one transaction) | {write.Elapsed.TotalMilliseconds:0.0} | | | | {write.Elapsed.TotalMilliseconds:0.000} ms total |"));
        Exec(c, "DELETE FROM Tri WHERE rowid >= 100000000");

        var rare = (items / 3).ToString("D7", CultureInfo.InvariantCulture);
        foreach (var needle in new[] { "TAT", "TATIL", "RAPOR-FATURA", rare, rare[2..], "ZZQ", "ARAP", "-00" })
        {
            // Candidate generation as the search's "m" set uses it: item ids only; trash is applied by the outer query.
            const string Scan = "SELECT count(*) FROM LibraryItems INDEXED BY IX_LibraryItems_Name WHERE trashed_utc IS NULL AND instr(sort_name, $n) > 0";
            const string ScanTrash = "SELECT count(*) FROM LibraryItems INDEXED BY IX_LibraryItems_Name WHERE trashed_utc IS NOT NULL AND instr(sort_name, $n) > 0";
            const string Tri = "SELECT count(*) FROM Tri JOIN IndexDocuments d ON d.doc_id = Tri.rowid WHERE Tri MATCH $q";
            long scanCount = 0, triCount = 0;
            await Bench.MeasureAsync(label, $"name contains '{needle}' ({needle.Length} chars): index scan", 7, () =>
            {
                scanCount = Count(c, Scan, ("$n", needle));
                return Task.FromResult<string?>(scanCount.ToString("N0", CultureInfo.InvariantCulture));
            });
            await Bench.MeasureAsync(label, $"name contains '{needle}' ({needle.Length} chars): trigram phrase, ids only", 7, () =>
            {
                triCount = Count(c, Tri, ("$q", "\"" + needle + "\""));
                return Task.FromResult<string?>(triCount.ToString("N0", CultureInfo.InvariantCulture));
            });
            scanCount += Count(c, ScanTrash, ("$n", needle)); // the trigram set also holds trashed items
            Assert.Equal(scanCount, triCount);
        }

        c.Close();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// "Faster counts for large referenced folders" (milestone): the folder count as Phase 8 runs it against the same count
    /// with a covering (source_id, item_id) index for referenced locations.
    /// </summary>
    [Fact]
    public async Task Folder_count_with_covering_index()
    {
        Bench.SkipUnlessEnabled();
        Bench.Header($"Folder count evaluation — raw SQL on synthetic records ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        foreach (var size in Bench.Sizes())
        {
            var label = Bench.Size(size);
            var (dir, _) = await SyntheticCatalog.PrepareAsync(size);
            using var _1 = dir;
            var dbFile = Path.Combine(dir.Combine("appdata"), "library", "archivex.db");
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Pooling = false }.ToString());
            c.Open();
            const string Phase8 = """
                WITH m(id) AS MATERIALIZED (SELECT DISTINCT item_id FROM FileLocations WHERE source_id = $src AND kind = 2)
                SELECT count(*) FROM m CROSS JOIN LibraryItems i WHERE i.id = m.id AND i.trashed_utc IS NULL
                """;
            const string Covering = """
                WITH m(id) AS MATERIALIZED (SELECT DISTINCT item_id FROM FileLocations INDEXED BY IX_Eval_SourceItem WHERE source_id = $src AND kind = 2)
                SELECT count(*) FROM m CROSS JOIN LibraryItems i WHERE i.id = m.id AND i.trashed_utc IS NULL
                """;
            const string Subtract = """
                SELECT (SELECT count(DISTINCT item_id) FROM FileLocations INDEXED BY IX_Eval_SourceItem WHERE source_id = $src AND kind = 2)
                     - (SELECT count(DISTINCT fl.item_id) FROM LibraryItems i INDEXED BY IX_LibraryItems_Name
                        CROSS JOIN FileLocations fl ON fl.item_id = i.id
                        WHERE i.trashed_utc IS NOT NULL AND fl.kind = 2 AND fl.source_id = $src)
                """;
            var src = SyntheticCatalog.SourceId.ToString("D");
            long expected = 0;
            await Bench.MeasureAsync(label, "folder count, Phase 8 statement", 5, () =>
            {
                expected = Count(c, Phase8, ("$src", src));
                return Task.FromResult<string?>(expected.ToString("N0", CultureInfo.InvariantCulture));
            });
            var build = Stopwatch.StartNew();
            Exec(c, "CREATE INDEX IX_Eval_SourceItem ON FileLocations (source_id, item_id) WHERE kind = 2");
            build.Stop();
            Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | build covering index | {build.Elapsed.TotalMilliseconds:0} | | | | |"));
            await Bench.MeasureAsync(label, "folder count, covering index", 5, () =>
            {
                var n = Count(c, Covering, ("$src", src));
                Assert.Equal(expected, n);
                return Task.FromResult<string?>(n.ToString("N0", CultureInfo.InvariantCulture));
            });
            await Bench.MeasureAsync(label, "folder count, covering index minus trashed members", 5, () =>
            {
                var n = Count(c, Subtract, ("$src", src));
                Assert.Equal(expected, n);
                return Task.FromResult<string?>(n.ToString("N0", CultureInfo.InvariantCulture));
            });
            c.Close();
            SqliteConnection.ClearAllPools();
        }
    }

    private static long Count(SqliteConnection c, string sql, params (string, object)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (long)cmd.ExecuteScalar()!;
    }

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
