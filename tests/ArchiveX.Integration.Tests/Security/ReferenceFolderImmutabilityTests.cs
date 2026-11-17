using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Recovery;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Security;

/// <summary>
/// Phase 9 acceptance: a referenced folder is never changed by ArchiveX. Every read-side feature (scan and rescan, previews,
/// thumbnails, details, duplicate hashing, vault verification, integrity overview, temporary-data cleanup, cache maintenance,
/// import into the vault, preparing "open with", database checks and backups) runs over a synthetic folder, and afterwards
/// every file has the same SHA-256, size, write time, creation time and attributes, and no file was added or removed.
/// </summary>
public class ReferenceFolderImmutabilityTests
{
    [Fact]
    public async Task Every_feature_leaves_a_referenced_folder_byte_for_byte_and_timestamp_for_timestamp_unchanged()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("Referans Klasörü");
        HybridFixture.WriteFile(Path.Combine(root, "Belgeler", "rapor.txt"), 2000, 1);
        HybridFixture.WriteFile(Path.Combine(root, "Belgeler", "kopya.txt"), 2000, 1);           // duplicate content
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "bozuk.jpg"), 3000, 2);        // random bytes named .jpg
        File.WriteAllText(Path.Combine(root, "notlar.md"), "# Başlık\n\nmetin\n");
        File.WriteAllBytes(Path.Combine(root, "readonly.bin"), [1, 2, 3]);
        File.SetAttributes(Path.Combine(root, "readonly.bin"), FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(root, "notlar.md"), FileAttributes.Hidden);
        var before = FileLinks.Fingerprint(root);
        var entriesBefore = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await lib.RunAsync(JobRequests.Scan(source.Id, "ref"));
        await lib.RunAsync(JobRequests.Scan(source.Id, "ref"));
        var items = (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items;
        Assert.Equal(5, items.Count);

        var preview = lib.Get<IPreviewService>();
        var thumbnails = lib.Get<IThumbnailService>();
        foreach (var item in items)
        {
            await preview.DescribeAsync(item.Id, Ct);
            var opened = await preview.OpenAsync(item.Id, PreviewOptions.Default, Ct);
            await using (opened.Session)
            {
                if (opened.Session is ITextPreviewSession text)
                {
                    while (await text.LoadMoreAsync(Ct) > 0)
                    {
                    }
                }
            }

            await thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);
            await thumbnails.GetAsync(item.Id, ThumbnailSize.Large, Ct);
            try
            {
                await preview.PrepareExternalOpenAsync(item.Id, Ct); // returns the path; nothing is launched in tests
            }
            catch (PreviewException)
            {
                // refused types are fine
            }
        }

        await lib.RunAsync(JobRequests.AnalyzeDuplicates());
        var import = Path.Combine(root, "Belgeler", "rapor.txt");
        await lib.RunAsync(JobRequests.Import([new ImportBatchFile(import)], "import"));
        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        await lib.RunAsync(JobRequests.CheckDatabase(JobPriority.User, DatabaseCheckLevel.Full));
        await lib.RunAsync(JobRequests.CacheMaintenance());
        await lib.Get<IDatabaseHealth>().CreateVerifiedBackupAsync("security", Ct);
        await lib.Get<IntegrityOverviewService>().GetAsync(Ct);
        var artifacts = lib.Get<TemporaryArtifactService>();
        await artifacts.DeleteAsync(await artifacts.FindAsync(Ct), Ct);
        await lib.Get<IThumbnailCache>().ClearAsync(Ct);
        await lib.RunAsync(JobRequests.Scan(source.Id, "ref"));

        Assert.Equal(before, FileLinks.Fingerprint(root));
        Assert.Equal(entriesBefore, Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories),
            f => Path.GetFileName(f) is "Thumbs.db" or "desktop.ini" || f.EndsWith(".partial", StringComparison.OrdinalIgnoreCase));
    }
}
