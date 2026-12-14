using ArchiveX.Application.Catalog;
using ArchiveX.Application.Storage;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>ADR-165: the other places a user chooses to write to refuse system folders too, also through a junction.</summary>
[Collection(FileOperationTestGroup.Name)]
public sealed class ProtectedWritePathTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_vault_and_the_metadata_export_refuse_a_system_folder()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var windows = Path.Combine(s.A, "system", "Windows");
        Directory.CreateDirectory(windows);
        var link = Path.Combine(s.Outside, "link");
        FileLinks.CreateJunction(link, windows);
        var vault = s.Library.Get<IManagedStorageLocation>();
        var export = s.Library.Get<MetadataExportService>();

        foreach (var folder in new[] { windows, link })
        {
            await Assert.ThrowsAsync<CatalogConflictException>(() => vault.SetRootAsync(Path.Combine(folder, "vault"), Ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(
                () => export.ExportAsync(new ExportRequest(), Path.Combine(folder, "x.axmeta"), overwrite: true, cancellationToken: Ct));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(windows));
    }
}
