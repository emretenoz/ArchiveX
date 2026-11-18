using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 12 schema 6 (migration 0006): an existing schema-5 library — rows written the way Phase 8-11 wrote them, including a
/// Phase 4 saved search — upgrades additively, keeps every result, and fills its name index afterwards.
/// </summary>
public class Schema6MigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A schema-5 library with three items, a full-text index and a version 1 smart collection.</summary>
    private static Guid CreateSchema5Library(TestDirectory dir, bool withItems)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(5, runner.Run(EmbeddedMigrations.All.Take(5).ToList()).ToVersion);
        var smart = Guid.CreateVersion7();
        using (var c = factory.Open())
        {
            if (withItems)
            {
                var n = 0;
                foreach (var name in new[] { "Yıllık Rapor 2025.pdf", "yillikrapor2024.docx", "tatil.jpg" })
                {
                    n++;
                    var id = Guid.CreateVersion7().ToString("D");
                    var ext = LibraryItem.ExtensionOf(name);
                    var path = dir.Combine("files", name);
                    Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, extension, size_bytes, storage_presence, availability, added_utc, modified_utc) VALUES ($id, $n, $s, $e, 2000, 2, 1, $t, $t)",
                        ("$id", id), ("$n", name), ("$s", name.ToUpperInvariant()), ("$e", ext), ("$t", TestLibrary.Start.AddMinutes(n).ToUnixTimeMilliseconds()));
                    Exec(c, "INSERT INTO FileLocations (id, item_id, kind, path, path_key, availability, size_bytes, added_utc) VALUES ($l, $id, 2, $p, $k, 1, 2000, 0)",
                        ("$l", Guid.CreateVersion7().ToString("D")), ("$id", id), ("$p", path), ("$k", PathKey.From(path)));
                    Exec(c, "INSERT INTO IndexDocuments (doc_id, item_id, indexed_utc) VALUES ($d, $id, 0)", ("$d", n), ("$id", id));
                    Exec(c, "INSERT INTO ItemSearch (rowid, name, extension, path, description, tags, collections, content) VALUES ($d, $n, $e, $p, '', '', '', '')",
                        ("$d", n), ("$n", SearchText.Normalize(name)), ("$e", ext), ("$p", SearchText.Normalize(path)));
                }
            }

            Exec(c, "INSERT INTO Collections (id, name, is_smart, smart_query_json, created_utc, modified_utc) VALUES ($id, 'Raporlar', 1, $j, 0, 0)",
                ("$id", smart.ToString("D")), ("$j", "{\"version\":1,\"text\":\"rapor\",\"kind\":4,\"sort\":0}"));
        }

        SqliteConnection.ClearAllPools();
        return smart;
    }

    [Fact]
    public async Task A_schema_5_library_upgrades_and_keeps_its_saved_search_results()
    {
        using var dir = new TestDirectory();
        var smart = CreateSchema5Library(dir, withItems: true);

        using var lib = await TestLibrary.CreateAsync(dir);

        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion); // 6, plus later migrations (Phase 13: 7)
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(lib.Paths.DatabaseFile)!, "backups"))); // pre-migration backup
        using (var c = lib.Connections.Open())
        {
            Assert.Equal(1, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_FileLocations_SourceItem'"));
            Assert.Equal(1, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'ItemNameTrigram'"));
            Assert.Equal(0, Scalar(c, "SELECT count(*) FROM ItemNameTrigram"));
        }

        var state = await lib.Get<ISearchIndexMaintenance>().GetStateAsync(Ct);
        Assert.False(state.TrigramReady); // filled later by a background job
        var filter = (await lib.Collections.GetSmartFilterAsync(smart, Ct))!;
        Assert.Equal(new ItemQuery { Text = "rapor", Kind = FileKind.Document }, filter);
        string[] expected = ["Yıllık Rapor 2025.pdf", "yillikrapor2024.docx"];
        Assert.Equal(expected, (await lib.Catalog.QueryItemsAsync(filter, Ct)).Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal));

        // After the backfill the same search gives the same rows through the trigram table.
        var index = lib.Get<ISearchIndexMaintenance>();
        long after = 0;
        while (await index.BackfillTrigramBatchAsync(after, 2, Ct) is { } last)
        {
            after = last;
        }

        await index.CompleteAsync(Ct);
        Assert.True((await index.GetStateAsync(Ct)).TrigramReady);
        Assert.Equal(expected, (await lib.Catalog.QueryItemsAsync(filter, Ct)).Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal));
        Assert.Equal(3, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task An_empty_schema_5_library_needs_no_backfill()
    {
        using var dir = new TestDirectory();
        CreateSchema5Library(dir, withItems: false);
        using var lib = await TestLibrary.CreateAsync(dir);
        Assert.True((await lib.Get<ISearchIndexMaintenance>().GetStateAsync(Ct)).TrigramReady);
    }

    [Fact]
    public void Migration_0006_is_additive()
    {
        var lines = EmbeddedMigrations.All.Single(m => m.Version == 6).Sql.ReplaceLineEndings("\n").Split('\n');
        var sql = string.Join('\n', lines.Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        foreach (var forbidden in new[] { "DROP ", "ALTER TABLE", "DELETE FROM", "UPDATE " })
        {
            Assert.DoesNotContain(forbidden, sql, StringComparison.OrdinalIgnoreCase);
        }
    }
}
