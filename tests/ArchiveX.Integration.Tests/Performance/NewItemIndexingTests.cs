using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 8: new items get their derived state and search document computed directly instead of read back. This proves the
/// rows are exactly what the general paths (<c>RefreshDerivedState</c>, <c>Reindex</c> / a full index rebuild) produce, for
/// items added by a scan, by a managed import and through the catalog API.
/// </summary>
public class NewItemIndexingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_rows_and_derived_state_of_new_items_equal_a_full_rebuild()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var root = lib.Directory.Combine("tree");
        SyntheticCatalog.WriteFileTree(root, 300, filesPerFolder: 20, nestedDepth: 5);
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "İstanbul Tatili.JPG"), 64, 1);
        HybridFixture.WriteFile(Path.Combine(root, "no-extension"), 10, 2);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        var original = HybridFixture.WriteFile(lib.Directory.Combine("originals", "Rapor 2026.pdf"), 4096, 3);
        await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(original), null, Ct);
        await lib.Catalog.AddItemAsync(new NewLibraryItem("  Notlar.txt ", 5) { Description = " açıklama " }, new NewReferencedLocation(lib.PathFor("Notlar.txt"), 5), Ct);

        using var c = lib.Connections.Open();
        var before = SearchRows(c);
        var derivedBefore = Derived(c);
        Assert.True(before.Count >= 303);

        await lib.Search.RebuildIndexAsync(Ct);
        Assert.Equal(before, SearchRows(c));

        // Derived state recomputed by the general method from the locations.
        using (var tx = c.BeginTransaction())
        {
            foreach (var id in derivedBefore.Keys)
            {
                Infrastructure.Catalog.CatalogWriter.RefreshDerivedState(c, tx, Guid.Parse(id));
            }

            Assert.Equal(derivedBefore, Derived(c, tx));
            tx.Rollback();
        }
    }

    private static Dictionary<string, string> SearchRows(SqliteConnection c)
    {
        using var command = c.CreateCommand();
        command.CommandText = """
            SELECT d.item_id, s.name, s.extension, s.path, s.description, s.tags, s.collections, s.content
            FROM ItemSearch s JOIN IndexDocuments d ON d.doc_id = s.rowid
            """;
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            rows[r.GetString(0)] = string.Join("\u001f", Enumerable.Range(1, 7).Select(i => r.IsDBNull(i) ? "<null>" : r.GetValue(i).ToString()));
        }

        return rows;
    }

    private static Dictionary<string, (int Presence, int Availability)> Derived(SqliteConnection c, SqliteTransaction? tx = null)
    {
        using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT id, storage_presence, availability FROM LibraryItems";
        var rows = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            rows[r.GetString(0)] = (r.GetInt32(1), r.GetInt32(2));
        }

        return rows;
    }
}
