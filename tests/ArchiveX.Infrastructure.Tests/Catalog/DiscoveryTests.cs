using ArchiveX.Application.Catalog;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>Phase 12 similar-file discovery (ADR-089) and search result explanations.</summary>
public class DiscoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ContentHash Hash(char c) => ContentHash.Parse(new string(c, 64));

    private static async Task<LibraryItem> ManagedAsync(TestLibrary lib, string name, ContentHash hash, long size = 1000)
    {
        if (await lib.Catalog.GetBlobAsync(hash, Ct) is null)
        {
            await lib.Catalog.RegisterBlobAsync(new ManagedBlob { Hash = hash, SizeBytes = size, RelativePath = ManagedBlob.RelativePathFor(hash), StoredUtc = lib.Clock.UtcNow }, Ct);
        }

        lib.Clock.UtcNow = lib.Clock.UtcNow.AddSeconds(1);
        return await lib.Catalog.AddItemAsync(new NewLibraryItem(name, size) { ContentHash = hash }, new NewManagedLocation(hash), Ct);
    }

    private static void SetContent(TestLibrary lib, Guid item, string text)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO Metadata (item_id, key, value) VALUES ($i, 'content.text', $v)";
        cmd.Parameters.AddWithValue("$i", item.ToString("D"));
        cmd.Parameters.AddWithValue("$v", text);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Identical_content_is_exact_and_listed_before_approximate_matches()
    {
        using var lib = await TestLibrary.CreateAsync();
        var original = await ManagedAsync(lib, "sozlesme.pdf", Hash('a'));
        var copy = await ManagedAsync(lib, "tamamen-farkli-ad.pdf", Hash('a'));
        var renamed = await ManagedAsync(lib, "sozlesme (2).pdf", Hash('b'));
        var trashed = await ManagedAsync(lib, "sozlesme-eski.pdf", Hash('a'));
        await lib.Catalog.MoveToTrashAsync([trashed.Id], Ct);

        var similar = await lib.Get<ISimilarItemsService>().FindAsync(original.Id, Ct);

        var exact = Assert.Single(similar, s => s.IsExact);
        Assert.Equal(copy.Id, exact.Item.Id);
        Assert.Equal(SimilarityKind.IdenticalContent, exact.Kind);
        Assert.Equal(1.0, exact.Score);
        var name = Assert.Single(similar, s => s.Item.Id == renamed.Id);
        Assert.Equal(SimilarityKind.SimilarName, name.Kind); // a similar name is never reported as identical content
        Assert.False(name.IsExact);
        Assert.DoesNotContain(similar, s => s.Item.Id == trashed.Id || s.Item.Id == original.Id);
        Assert.Equal(similar.Count, similar.Select(s => s.Item.Id).Distinct().Count()); // each item once, strongest reason
    }

    [Fact]
    public async Task A_referenced_copy_hash_counts_only_while_the_file_is_unchanged()
    {
        using var lib = await TestLibrary.CreateAsync();
        var a = await lib.AddReferencedAsync("a.bin", size: 500);
        var b = await lib.AddReferencedAsync("b.bin", size: 500);
        using (var c = lib.Connections.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE FileLocations SET content_hash = $h, hashed_size = size_bytes, hashed_write_utc = last_write_utc WHERE kind = 2;
                UPDATE FileLocations SET hashed_size = 1 WHERE item_id = $b;
                """;
            cmd.Parameters.AddWithValue("$h", new string('c', 64));
            cmd.Parameters.AddWithValue("$b", b.Id.ToString("D"));
            cmd.ExecuteNonQuery();
        }

        var similar = await lib.Get<ISimilarItemsService>().FindAsync(a.Id, Ct);
        Assert.DoesNotContain(similar, s => s.IsExact); // b's hash is stale (size changed since hashing)
    }

    [Theory]
    [InlineData("Yıllık Rapor 2025.pdf", "yillik rapor 2025")]
    [InlineData("rapor - Copy (2).docx", "rapor")]
    [InlineData("Kopyası rapor_final_3.txt", "rapor")]
    [InlineData("IMG_1234.JPG", "img 1234")]
    public void Name_keys_fold_case_turkish_letters_and_copy_markers(string name, string key) =>
        Assert.Equal(key, SqliteSimilarItemsService.NameKey(name));

    [Fact]
    public async Task Similar_names_properties_and_folder_are_labelled_approximate()
    {
        using var lib = await TestLibrary.CreateAsync();
        var target = await lib.AddReferencedAsync("tatil-plani-2025.xlsx", size: 100_000);
        var nameLike = await lib.AddReferencedAsync("tatil plani 2024.xlsx", size: 5);
        var unrelatedName = await lib.AddReferencedAsync("tatil.jpg", size: 9_999_999);
        var props = await lib.AddReferencedAsync("butce.xlsx", size: 102_000);
        var otherType = await lib.AddReferencedAsync("butce.pdf", size: 100_000);
        lib.Clock.UtcNow = lib.Clock.UtcNow.AddDays(30);
        var tooLate = await lib.AddReferencedAsync("gider.xlsx", size: 100_000);

        var similar = await lib.Get<ISimilarItemsService>().FindAsync(target.Id, Ct);

        Assert.Equal(SimilarityKind.SimilarName, similar.Single(s => s.Item.Id == nameLike.Id).Kind);
        Assert.Equal(SimilarityKind.SimilarProperties, similar.Single(s => s.Item.Id == props.Id).Kind);
        Assert.DoesNotContain(similar, s => s.Item.Id == otherType.Id && s.Kind == SimilarityKind.SimilarProperties);
        Assert.DoesNotContain(similar, s => s.Item.Id == tooLate.Id && s.Kind == SimilarityKind.SimilarProperties);
        Assert.All(similar.Where(s => s.Kind != SimilarityKind.IdenticalContent), s => Assert.False(s.IsExact));
        // Every file here sits in the same folder, so the rest is "related: same folder".
        Assert.Equal(SimilarityKind.SameFolder, similar.Single(s => s.Item.Id == tooLate.Id).Kind);
        Assert.True(similar.Single(s => s.Item.Id == nameLike.Id).Score >= SqliteSimilarItemsService.NameThreshold);
        _ = unrelatedName;
    }

    [Fact]
    public async Task Results_are_bounded_per_kind()
    {
        using var lib = await TestLibrary.CreateAsync();
        var target = await lib.AddReferencedAsync("seri-0000.txt", size: 10);
        for (var i = 1; i <= 60; i++)
        {
            await lib.AddReferencedAsync($"seri-{i:D4}.txt", size: 10);
        }

        var similar = await lib.Get<ISimilarItemsService>().FindAsync(target.Id, Ct);
        Assert.All(similar.GroupBy(s => s.Kind), g => Assert.True(g.Count() <= ISimilarItemsService.MaxPerKind));
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Get<ISimilarItemsService>().FindAsync(Guid.CreateVersion7(), Ct));
    }

    [Fact]
    public async Task Explanations_name_the_matching_fields_and_snippets_come_from_the_right_file()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("fatura", null, Ct);
        var byName = await lib.AddReferencedAsync("fatura-ocak.pdf");
        var byTag = await lib.AddReferencedAsync("belge.pdf");
        await lib.Tags.AssignAsync(tag.Id, [byTag.Id], Ct);
        var byContent = await lib.AddReferencedAsync("notlar.txt");
        var otherContent = await lib.AddReferencedAsync("baska.txt");
        SetContent(lib, byContent.Id, "Bu dosyada elektrik faturası ve abone numarası yazıyor. MAVİ-KALEM");
        SetContent(lib, otherContent.Id, "Hiç ilgisi olmayan bir metin. KIRMIZI-DEFTER");
        await lib.Search.RebuildIndexAsync(Ct);

        var explanations = await lib.Get<IMatchExplainer>().ExplainAsync("fatura", [byName.Id, byTag.Id, byContent.Id, otherContent.Id], Ct);

        Assert.True(explanations[byName.Id].Fields.HasFlag(MatchFields.Name));
        Assert.True(explanations[byTag.Id].Fields.HasFlag(MatchFields.Tags));
        Assert.False(explanations[byTag.Id].Fields.HasFlag(MatchFields.Name));
        var content = explanations[byContent.Id];
        Assert.Equal(MatchFields.Content, content.Fields);
        Assert.Contains(MatchExplanation.HighlightStart + "faturası" + MatchExplanation.HighlightEnd, content.Snippet, StringComparison.Ordinal);
        Assert.Contains("MAVİ", content.Snippet!, StringComparison.Ordinal);
        Assert.DoesNotContain("KIRMIZI", content.Snippet!, StringComparison.Ordinal);
        Assert.False(explanations.ContainsKey(otherContent.Id));
        Assert.Null(explanations[byName.Id].Snippet);
        Assert.Empty(await lib.Get<IMatchExplainer>().ExplainAsync("   ", [byName.Id], Ct));
    }
}
