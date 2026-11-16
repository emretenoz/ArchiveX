using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;

namespace ArchiveX.Integration.Tests.Hybrid;

public class SourceServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Register_validates_the_folder()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var sources = lib.Get<ISourceService>();

        await Assert.ThrowsAsync<ArgumentException>(() => sources.RegisterAsync(@"relative\folder", null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sources.RegisterAsync(lib.Directory.Combine("does-not-exist"), null, Ct));
        Assert.Empty(await sources.ListAsync(Ct));
    }

    [Fact]
    public async Task Overlapping_folders_are_rejected()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var sources = lib.Get<ISourceService>();
        var parent = Directory.CreateDirectory(lib.Directory.Combine("Arşiv")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(parent, "Alt")).FullName;
        var sibling = Directory.CreateDirectory(lib.Directory.Combine("Arşiv2")).FullName;

        var registered = await sources.RegisterAsync(parent, null, Ct);

        Assert.Equal("Arşiv", registered.DisplayName);
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(parent.ToUpperInvariant(), null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(child, null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(lib.Directory.Path, null, Ct));
        await sources.RegisterAsync(sibling, "Second", Ct); // shares a name prefix but does not overlap
        Assert.Equal(2, (await sources.ListAsync(Ct)).Count);
    }

    [Fact]
    public async Task ArchiveX_data_and_vault_cannot_be_registered()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var sources = lib.Get<ISourceService>();
        var vault = await lib.Get<IManagedStorageLocation>().GetRootAsync(Ct);
        Directory.CreateDirectory(vault);

        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(lib.Paths.Root, null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(vault, null, Ct));
    }

    [Fact]
    public async Task Remove_refuses_while_items_exist_and_never_touches_files()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var sources = lib.Get<ISourceService>();
        var root = Directory.CreateDirectory(lib.Directory.Combine("src")).FullName;
        var file = HybridFixture.WriteFile(Path.Combine(root, "keep.txt"), 10);
        var source = await sources.RegisterAsync(root, null, Ct);
        await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RemoveAsync(source.Id, Ct));
        Assert.True(File.Exists(file));

        var empty = await sources.RegisterAsync(Directory.CreateDirectory(lib.Directory.Combine("empty")).FullName, null, Ct);
        await sources.RemoveAsync(empty.Id, Ct);

        Assert.Null(await sources.GetAsync(empty.Id, Ct));
        Assert.True(Directory.Exists(lib.Directory.Combine("empty")));
    }
}
