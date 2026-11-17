using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>
/// Phase 9 security regression suite: values typed by the user or read back from the database are data, never SQL. Stored
/// filters that were tampered with are refused with an error, never executed or trusted.
/// </summary>
public class PersistentInputSecurityTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly string[] Payloads =
    [
        "'; DROP TABLE LibraryItems; --",
        "\" OR 1=1 --",
        "x'); DELETE FROM Tags; --",
        "Robert'); UPDATE Settings SET value='C:\\' WHERE key='storage.vault_root'; --",
        "ItemSearch MATCH '*'",
    ];

    [Fact]
    public async Task Sql_in_tag_and_collection_names_is_stored_and_matched_literally()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("rapor.pdf");
        var keep = await lib.Tags.CreateAsync("keep", null, Ct);

        foreach (var payload in Payloads)
        {
            var tag = await lib.Tags.CreateAsync(payload, null, Ct);
            var collection = await lib.Collections.CreateAsync(payload, null, payload, Ct);
            await lib.Tags.AssignAsync(tag.Id, [item.Id], Ct);
            await lib.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);

            Assert.Equal(payload, tag.Name);
            Assert.Equal(payload, (await lib.Collections.GetAsync(collection.Id, Ct))!.Name);
            Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { TagId = tag.Id }, Ct));
        }

        Assert.Equal(Payloads.Length + 1, (await lib.Tags.ListAsync(Ct)).Count);
        Assert.Contains(await lib.Tags.ListAsync(Ct), t => t.Id == keep.Id);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(lib.Paths.DefaultVaultDirectory, LibraryVaultSetting(lib) ?? lib.Paths.DefaultVaultDirectory);
    }

    [Fact]
    public async Task Over_long_and_many_term_searches_are_bounded_and_harmless()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("rapor.pdf");

        var many = string.Join(' ', Enumerable.Range(0, 5000).Select(i => "t" + i));
        var huge = new string('r', 1_000_000);
        var nul = "rap" + (char)0 + "or";
        foreach (var text in new[] { many, huge, nul, string.Concat(Enumerable.Repeat("\" OR ", 2000)) })
        {
            Assert.Null(await Record.ExceptionAsync(() => lib.Search.SearchAsync(new SearchRequest(text), Ct)));
            Assert.Null(await Record.ExceptionAsync(() => lib.Catalog.CountItemsAsync(new ItemQuery { Text = text }, Ct)));
        }

        var match = SqliteCatalogSearch.BuildMatchExpression(many)!;
        Assert.True(match.Split(' ').Length <= SearchRequest.MaxTerms);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"v\":99}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"v\":1,\"sort\":12345}")]
    [InlineData("{\"v\":1,\"kind\":-7}")]
    [InlineData("{\"v\":1,\"minSize\":-1}")]
    [InlineData("{\"v\":1,\"days\":2147483647}")]
    [InlineData("{\"v\":1,\"text\":\"'; DROP TABLE LibraryItems; --\"}")]
    public async Task A_tampered_smart_filter_is_refused_or_treated_as_data(string storedJson)
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("rapor.pdf");
        var smart = await lib.Collections.CreateSmartAsync("smart", new ItemQuery { Text = "rapor" }, null, null, Ct);
        using (var connection = lib.Connections.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Collections SET smart_query_json = $j WHERE id = $id";
            command.Parameters.AddWithValue("$j", storedJson);
            command.Parameters.AddWithValue("$id", smart.Id.ToDb());
            command.ExecuteNonQuery();
        }

        var outcome = await Record.ExceptionAsync(async () =>
        {
            var filter = await lib.Collections.GetSmartFilterAsync(smart.Id, Ct);
            await lib.Catalog.CountItemsAsync(filter ?? new ItemQuery(), Ct);
        });

        Assert.True(outcome is null or FormatException or ArgumentException, outcome?.ToString());
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        using var check = lib.Connections.Open();
        using var quick = check.CreateCommand();
        quick.CommandText = "PRAGMA quick_check";
        Assert.Equal("ok", (string)quick.ExecuteScalar()!);
    }

    [Theory]
    [InlineData(@"..\secret")]
    [InlineData(@"C:\Windows")]
    [InlineData("a:b")]
    [InlineData("x/y")]
    public async Task Exclusion_patterns_cannot_name_paths(string pattern)
    {
        using var lib = await TestLibrary.CreateAsync();
        var root = Directory.CreateDirectory(lib.Directory.Combine("src")).FullName;
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Get<ISourceService>().SetExclusionsAsync(source.Id, [pattern], Ct));
    }

    [Fact]
    public async Task Sql_in_exclusion_patterns_is_stored_as_data()
    {
        using var lib = await TestLibrary.CreateAsync();
        var root = Directory.CreateDirectory(lib.Directory.Combine("src")).FullName;
        var sources = lib.Get<ISourceService>();
        var source = await sources.RegisterAsync(root, null, Ct);
        var patterns = new[] { "'; DROP TABLE Sources; --", "\"]}{\"" };

        await sources.SetExclusionsAsync(source.Id, patterns, Ct);

        Assert.Equal(patterns, await sources.GetExclusionsAsync(source.Id, Ct));
        Assert.Single(await sources.ListAsync(Ct));
    }

    private static string? LibraryVaultSetting(TestLibrary lib)
    {
        using var connection = lib.Connections.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM Settings WHERE key = 'storage.vault_root'";
        return command.ExecuteScalar() as string;
    }
}
