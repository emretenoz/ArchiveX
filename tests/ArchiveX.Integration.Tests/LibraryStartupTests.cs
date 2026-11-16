using ArchiveX.Application;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Integration.Tests;

/// <summary>Exercises the library exactly as the desktop app composes it at startup.</summary>
public class LibraryStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider Build(string root)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(new AppPaths(root)).AddArchiveXApplication().AddArchiveXStorage();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public async Task Startup_creates_database_and_catalog_survives_restart_with_collections()
    {
        using var dir = new TestDirectory();
        Guid itemId;
        Guid collectionId;

        await using (var first = Build(dir.Path))
        {
            var db = first.GetRequiredService<ILibraryDatabase>();
            await db.InitializeAsync(Ct);
            Assert.Equal(DatabaseState.Ready, db.State);
            Assert.True(File.Exists(first.GetRequiredService<Application.Abstractions.IAppPaths>().DatabaseFile));

            var catalog = first.GetRequiredService<ILibraryCatalog>();
            var item = await catalog.AddItemAsync(new NewLibraryItem("contract.pdf", 10), new NewReferencedLocation(dir.Combine("contract.pdf"), 10), Ct);
            var collection = await first.GetRequiredService<ICollectionService>().CreateAsync("Legal", null, null, Ct);
            await first.GetRequiredService<ICollectionService>().AddItemsAsync(collection.Id, [item.Id], Ct);
            itemId = item.Id;
            collectionId = collection.Id;
        }

        SqliteConnection.ClearAllPools();

        await using var second = Build(dir.Path);
        await second.GetRequiredService<ILibraryDatabase>().InitializeAsync(Ct);
        var page = await second.GetRequiredService<ILibraryCatalog>().QueryItemsAsync(new ItemQuery { CollectionId = collectionId }, Ct);
        Assert.Equal(itemId, Assert.Single(page.Items).Id);
        var stats = await second.GetRequiredService<ICatalogStatistics>().GetAsync(Ct);
        Assert.Equal(1, stats.ItemCount);
        Assert.Equal(1, stats.CollectionCount);
        Assert.True((await second.GetRequiredService<ILibraryDatabase>().CheckIntegrityAsync(Ct)).IsHealthy);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Catalog_is_unavailable_before_initialization()
    {
        using var dir = new TestDirectory();
        await using var provider = Build(dir.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<ICatalogStatistics>().GetAsync(Ct));
    }
}
