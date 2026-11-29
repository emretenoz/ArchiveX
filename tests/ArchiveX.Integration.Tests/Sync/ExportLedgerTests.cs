using System.Text.Json.Nodes;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 (CHECK2-007): a package's base may vouch for the local value only when this catalog exported exactly that value
/// (SyncExportLedger, schema 14). Two real catalogs, the production export/analysis/apply path, packages edited only where stated.
/// </summary>
public class ExportLedgerTests
{
    private static async Task<(TestLibrary A, TestLibrary B, Seeded Seed)> PairAsync()
    {
        var a = await TestLibrary.CreateAsync();
        var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 6);
        await ImportReceivedAsync(b, await ExportAsync(a), a); // SR-04: paired devices, received over the LAN
        return (a, b, seed);
    }

    /// <summary>Rewrites one item's description and the description hash of its base in a real package.</summary>
    private static void Forge(string package, Guid item, string value, string baseValue) =>
        PortableMetadataTests.RewriteRecords(package, lines => lines.Select(line =>
        {
            if (!line.Contains(item.ToString("D"), StringComparison.Ordinal) || !line.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal))
            {
                return line;
            }

            var node = JsonNode.Parse(line)!.AsObject();
            node["desc"] = value;
            if (node["base"] is JsonObject b)
            {
                b["desc"] = SyncHash.Text(baseValue);
            }

            return node.ToJsonString();
        }).ToList(), null);

    [Fact]
    public async Task A_package_naming_the_local_value_as_its_base_cannot_overwrite_it_silently()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            // A edits locally and never exports that value.
            await a.Catalog.SetDescriptionAsync(seed.Items[0], "A'nın yerel notu", Ct);

            // A package received from paired B (SR-04: the one path where bases and the ledger count) claims A's current value as its
            // agreed base.
            var package = await ExportAsync(b);
            Forge(package, seed.Items[0], "Kötü değer", baseValue: "A'nın yerel notu");
            var review = await OpenReceivedAsync(a, package, b);

            var conflict = Assert.Single(await AllConflictsAsync(a, review.Import.Id), c => c.Field == ConflictField.Description);
            Assert.NotNull(conflict);
            Assert.Equal("A'nın yerel notu", (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description); // nothing applied
        }
    }

    [Fact]
    public async Task After_a_real_export_the_same_value_as_base_is_trusted_again()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetDescriptionAsync(seed.Items[0], "A dışa aktardı", Ct);
            // A exports the value for B (RA-03: the ledger entry is bound to B), B takes it and records it as its base.
            await ImportReceivedAsync(b, await ExportForAsync(a, b), a);
            await b.Catalog.SetDescriptionAsync(seed.Items[0], "B düzeltti", Ct);

            var (review, _) = await ImportReceivedAsync(a, await ExportAsync(b), b); // SR-04: received over the LAN

            Assert.Equal(0, review.Counters.Conflicts);
            Assert.Equal("B düzeltti", (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);
        }
    }

    [Fact]
    public async Task A_failed_export_records_nothing_in_the_ledger()
    {
        using var a = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 3);
        a.Exporter().AfterWriteHook = _ => throw new IOException("simulated failure after writing");
        var path = a.Directory.Combine("başarısız" + PortableFormat.FileExtension);
        await Assert.ThrowsAsync<IOException>(() => a.Exporter().ExportAsync(new ExportRequest { Categories = All }, path, overwrite: false, null, Ct));
        a.Exporter().AfterWriteHook = null;

        Assert.False(File.Exists(path));
        Assert.Equal("0|0", Dump(a, "SELECT (SELECT count(*) FROM SyncExportLedger) || '|' || (SELECT count(*) FROM SyncExportStaging)"));

        await ExportAsync(a);
        Assert.Equal("3|0", Dump(a, "SELECT (SELECT count(*) FROM SyncExportLedger) || '|' || (SELECT count(*) FROM SyncExportStaging)"));
    }
}
