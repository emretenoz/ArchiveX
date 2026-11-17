using System.Security.Cryptography;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Indexing;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Preview;
using ArchiveX.Preview.Thumbnails;
using ArchiveX.Storage;
using ArchiveX.Storage.Vault;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Integration.Tests.Security;

/// <summary>
/// Phase 9 finding F-02 (medium): folders ArchiveX owns (vault staging/blobs/quarantine, "open with" copies, thumbnail cache,
/// backups, preserved databases) were written and deleted by path, so a junction placed there — before or during an
/// operation — redirected writes, moves and deletes outside ArchiveX's folders. Every test here plants junctions pointing at
/// a "victim" folder inside the same disposable test directory and proves nothing in it changes.
/// </summary>
public class OwnedFolderSecurityTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static Task<TestLibrary> CreateAsync() =>
        TestLibrary.CreateAsync(s => s.AddArchiveXStorage().AddArchiveXIndexing().AddArchiveXPreview());

    private static string Victim(TestLibrary lib)
    {
        var victim = lib.Directory.Combine("victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "precious.txt"), "user data");
        var partial = Path.Combine(victim, Guid.NewGuid().ToString("N") + ".partial");
        File.WriteAllText(partial, "looks like staging");
        File.SetAttributes(Path.Combine(victim, "precious.txt"), FileAttributes.ReadOnly);
        return victim;
    }

    private static string Source(TestLibrary lib, string name = "photo.jpg", int size = 4096)
    {
        var path = lib.Directory.Combine("originals", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // ------------------------------------------------------------------ vault

    [Theory]
    [InlineData("staging")]
    [InlineData("blobs")]
    public async Task A_junction_in_the_vault_layout_stops_the_import_and_nothing_escapes(string folder)
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        var vault = new VaultLayout(lib.Paths.DefaultVaultDirectory);
        Directory.CreateDirectory(vault.Root);
        FileLinks.CreateJunction(Path.Combine(vault.Root, folder), victim);
        var source = Source(lib);
        var original = FileLinks.Fingerprint(Path.GetDirectoryName(source)!);

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.UnsafePath, ex.Reason);
        Assert.Equal(before, FileLinks.Fingerprint(victim));
        Assert.Equal(original, FileLinks.Fingerprint(Path.GetDirectoryName(source)!));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task A_blob_bucket_swapped_for_a_junction_during_the_copy_is_refused_at_finalize()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        var source = Source(lib, size: 3 * 1024 * 1024);
        var hash = ContentHash.FromBytes(SHA256.HashData(File.ReadAllBytes(source)));
        var vault = new VaultLayout(lib.Paths.DefaultVaultDirectory);
        var bucket = Path.Combine(vault.Root, VaultLayout.BlobDirectoryOf(hash));
        Directory.CreateDirectory(bucket);
        var swapped = false;
        var progress = new SyncProgress<ImportProgress>(p =>
        {
            if (!swapped && p.Stage == ImportStage.Copying)
            {
                swapped = true;
                Directory.Delete(bucket);
                FileLinks.CreateJunction(bucket, victim); // the race an attacker would try to win
            }
        });

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), progress, Ct));

        Assert.True(swapped);
        Assert.Equal(ImportFailure.UnsafePath, ex.Reason);
        Assert.Equal(before, FileLinks.Fingerprint(victim));
        Assert.Empty(Directory.EnumerateFiles(vault.Staging)); // the staging copy was removed
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task The_staging_folder_cannot_be_swapped_while_an_import_runs()
    {
        using var lib = await CreateAsync();
        var source = Source(lib, size: 3 * 1024 * 1024);
        var vault = new VaultLayout(lib.Paths.DefaultVaultDirectory);
        Exception? swap = null;
        var progress = new SyncProgress<ImportProgress>(p =>
        {
            if (swap is null && p.Stage == ImportStage.Copying)
            {
                swap = Record.Exception(() => Directory.Move(vault.Staging, vault.Staging + "-moved"));
            }
        });

        var result = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), progress, Ct);

        Assert.IsAssignableFrom<IOException>(swap);
        Assert.True(File.Exists(vault.BlobPath(result.Hash)));
    }

    [Fact]
    public async Task A_junction_for_quarantine_leaves_the_damaged_blob_in_place()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        var source = Source(lib);
        var first = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);
        var vault = new VaultLayout(lib.Paths.DefaultVaultDirectory);
        var blob = vault.BlobPath(first.Hash);
        File.SetAttributes(blob, FileAttributes.Normal);
        File.WriteAllText(blob, "damaged");
        FileLinks.CreateJunction(vault.Quarantine, victim);

        await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(before, FileLinks.Fingerprint(victim));
        Assert.Equal("damaged", File.ReadAllText(blob)); // not moved, not overwritten
    }

    [Theory]
    [InlineData(@"..\..\victim\precious.txt")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("not-a-guid.partial")]
    [InlineData("0123456789abcdef0123456789abcdef.partial:stream")]
    public async Task Recovery_never_deletes_a_journal_path_that_ArchiveX_did_not_create(string recorded)
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var vault = new VaultLayout(lib.Paths.DefaultVaultDirectory);
        vault.EnsureCreated();
        var notGuid = Path.Combine(vault.Staging, "not-a-guid.partial");
        File.WriteAllText(notGuid, "x");
        var stagingPath = Path.IsPathFullyQualified(recorded) ? recorded : vault.Staging + "\\" + recorded;
        var before = FileLinks.Fingerprint(victim);

        await lib.Get<IImportJournal>().StartAsync(Source(lib), stagingPath, 1, Ct);
        var report = await lib.Get<IImportRecovery>().RecoverAsync(Ct);

        Assert.Equal(1, report.InterruptedJobs);
        Assert.Equal(before, FileLinks.Fingerprint(victim));
        Assert.True(File.Exists(notGuid));
        Assert.True(File.Exists(@"C:\Windows\win.ini") || !recorded.StartsWith(@"C:\Windows", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recovery_does_not_delete_through_a_staging_junction()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        var vault = new VaultLayout(lib.Paths.DefaultVaultDirectory);
        Directory.CreateDirectory(vault.Root);
        FileLinks.CreateJunction(vault.Staging, victim);
        var planted = Directory.EnumerateFiles(victim, "*.partial").Single();
        await lib.Get<IImportJournal>().StartAsync(Source(lib), planted.Replace(victim, vault.Staging, StringComparison.Ordinal), 1, Ct);

        var report = await lib.Get<IImportRecovery>().RecoverAsync(Ct);

        Assert.Equal(0, report.StagingFilesRemoved);
        Assert.Contains(report.Notes, n => n.Contains("staging folder", StringComparison.Ordinal));
        Assert.Equal(before, FileLinks.Fingerprint(victim));
    }

    // ------------------------------------------------------------------ open-with copies, cache, backups, restore

    [Fact]
    public async Task Open_with_copies_are_never_written_through_a_junction()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        var item = (await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(Source(lib, "notes.txt", 100)), null, Ct)).Item;
        var copies = lib.Get<TemporaryCopies>();
        Directory.CreateDirectory(Path.GetDirectoryName(copies.Root)!);
        FileLinks.CreateJunction(copies.Root, victim);

        await Assert.ThrowsAsync<PreviewException>(() => lib.Get<IPreviewService>().PrepareExternalOpenAsync(item.Id, Ct));

        Assert.Equal(before, FileLinks.Fingerprint(victim));
    }

    [Fact]
    public async Task A_copy_folder_swapped_for_a_junction_after_listing_is_not_emptied()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        var item = (await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(Source(lib, "notes.txt", 100)), null, Ct)).Item;
        var copy = await lib.Get<IPreviewService>().PrepareExternalOpenAsync(item.Id, Ct);
        var copies = lib.Get<TemporaryCopies>();
        var folder = Assert.Single(copies.ListOlderThan(TimeSpan.FromDays(-1))).Folder; // listed (user is shown it)

        File.SetAttributes(copy, FileAttributes.Normal);
        File.Delete(copy);
        Directory.Delete(folder);
        FileLinks.CreateJunction(folder, victim); // swapped before the confirmed delete runs

        Assert.False(copies.Delete(folder));
        Assert.Equal(0, copies.Cleanup(TimeSpan.Zero));
        Assert.Equal(before, FileLinks.Fingerprint(victim));
    }

    [Fact]
    public async Task Thumbnail_cache_buckets_that_are_junctions_are_neither_written_nor_cleared()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var cache = lib.Get<ThumbnailCache>();
        var key = new string('a', 64);
        File.WriteAllText(Path.Combine(victim, key + ".axt"), "named like an entry");
        var before = FileLinks.Fingerprint(victim);
        Directory.CreateDirectory(cache.Directory);
        FileLinks.CreateJunction(Path.Combine(cache.Directory, "aa"), victim);

        await Assert.ThrowsAnyAsync<IOException>(() => cache.StoreAsync(key, new ThumbnailCacheEntry(ThumbnailEntryKind.Failure, 0, 0, ReadOnlyMemory<byte>.Empty), Ct));
        await cache.ClearAsync(Ct);
        await cache.TrimAsync(Ct);

        Assert.Equal(before, FileLinks.Fingerprint(victim));
    }

    [Fact]
    public async Task A_backups_junction_stops_the_backup_and_nothing_is_written_through_it()
    {
        using var lib = await CreateAsync();
        var victim = Victim(lib);
        var before = FileLinks.Fingerprint(victim);
        if (Directory.Exists(lib.Paths.DatabaseBackupsDirectory))
        {
            Directory.Delete(lib.Paths.DatabaseBackupsDirectory, recursive: true);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(lib.Paths.DatabaseBackupsDirectory)!);
        FileLinks.CreateJunction(lib.Paths.DatabaseBackupsDirectory, victim);

        await Assert.ThrowsAnyAsync<IOException>(() => lib.Get<IDatabaseHealth>().CreateVerifiedBackupAsync("manual", Ct));

        Assert.Equal(before, FileLinks.Fingerprint(victim));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restore_marker_naming_a_file_outside_the_backups_folder_is_refused(bool viaTraversal)
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        var foreign = dir.Combine("foreign.db");
        await lib.Database.BackupAsync(foreign, Ct); // a perfectly valid database, just not one of ArchiveX's backups
        lib.CloseKeepingFiles();
        var liveBefore = DatabaseHealthService.Sha256Of(paths.DatabaseFile);
        var recorded = viaTraversal ? paths.DatabaseBackupsDirectory + @"\..\..\..\foreign.db" : foreign;
        DatabaseRestorer.WriteMarker(paths, new ScheduledRestore(recorded, DatabaseHealthService.Sha256Of(foreign), TestLibrary.Start));

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)!;

        Assert.False(outcome.Succeeded);
        Assert.Contains("backups folder", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(liveBefore, DatabaseHealthService.Sha256Of(paths.DatabaseFile));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(paths.DatabaseFile)!, "preserved")));
    }

    // ------------------------------------------------------------------ registration and import input

    [Fact]
    public async Task An_alias_of_the_vault_or_data_folder_cannot_be_registered_as_a_referenced_folder()
    {
        using var lib = await CreateAsync();
        var vault = lib.Paths.DefaultVaultDirectory;
        Directory.CreateDirectory(vault);
        var vaultAlias = lib.Directory.Combine("vault-alias");
        FileLinks.CreateJunction(vaultAlias, vault);
        var dataAlias = lib.Directory.Combine("data-alias");
        FileLinks.CreateJunction(dataAlias, lib.Paths.Root);
        var sources = lib.Get<ISourceService>();

        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(vaultAlias, null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(dataAlias, null, Ct));
        Assert.Empty(await sources.ListAsync(Ct));
    }

    [Theory]
    [InlineData(@"\\.\C:\Windows")]
    [InlineData(@"C:\Windows\..\Users")]
    [InlineData(@"C:\folder:stream")]
    [InlineData(@"C:\Users\CON")]
    public async Task Unsafe_folder_paths_are_refused_at_registration(string path)
    {
        using var lib = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Get<ISourceService>().RegisterAsync(path, null, Ct));
    }

    [Fact]
    public async Task A_vault_reached_through_a_junction_is_not_imported_into_itself()
    {
        using var lib = await CreateAsync();
        var first = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(Source(lib)), null, Ct);
        var alias = lib.Directory.Combine("alias");
        FileLinks.CreateJunction(alias, lib.Paths.DefaultVaultDirectory);
        var viaAlias = Path.Combine(alias, Path.GetRelativePath(lib.Paths.DefaultVaultDirectory, new VaultLayout(lib.Paths.DefaultVaultDirectory).BlobPath(first.Hash)));

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(viaAlias), null, Ct));

        Assert.Equal(ImportFailure.CatalogRejected, ex.Reason);
    }

    [Theory]
    [InlineData(":hidden")]
    [InlineData("::$DATA")]
    public async Task Alternate_data_streams_are_not_imported(string suffix)
    {
        using var lib = await CreateAsync();
        var source = Source(lib, "doc.txt", 10);
        File.WriteAllText(source + ":hidden", "secret stream");

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source + suffix), null, Ct));

        Assert.Equal(ImportFailure.UnsafePath, ex.Reason);
    }

    [Theory]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows\win.ini")]
    [InlineData(@"\\.\C:\Windows\win.ini")]
    public async Task Device_paths_are_not_imported(string path)
    {
        using var lib = await CreateAsync();

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(path), null, Ct));

        Assert.Equal(ImportFailure.UnsafePath, ex.Reason);
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task Over_long_paths_are_refused_before_anything_is_written()
    {
        using var lib = await CreateAsync();
        var tooLong = lib.Directory.Combine(string.Join('\\', Enumerable.Repeat(new string('a', 250), 140)), "f.txt"); // > 32,767
        var badComponent = lib.Directory.Combine(new string('b', 300), "f.txt");                                      // > 255

        foreach (var path in new[] { tooLong, badComponent })
        {
            var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(path), null, Ct));
            Assert.Equal(ImportFailure.UnsafePath, ex.Reason);
        }

        Assert.Empty(await lib.Get<IImportJournal>().GetUnfinishedAsync(Ct)); // not even a journal row
        Assert.False(Directory.Exists(new VaultLayout(lib.Paths.DefaultVaultDirectory).Staging));
    }

    [Fact]
    public async Task A_symbolic_link_is_not_imported()
    {
        using var lib = await CreateAsync();
        var target = Source(lib, "real.txt", 10);
        var link = lib.Directory.Combine("originals", "link.txt");
        if (!FileLinks.TryCreateFileSymlink(link, target))
        {
            Assert.Skip(FileLinks.SymlinkSkipReason);
        }

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(link), null, Ct));

        Assert.Equal(ImportFailure.UnsafePath, ex.Reason);
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\vault:stream")]
    [InlineData(@"\\.\C:\vault")]
    public async Task Unsafe_vault_locations_are_refused(string path)
    {
        using var lib = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Get<IManagedStorageLocation>().SetRootAsync(path, Ct));
        Assert.Equal(lib.Paths.DefaultVaultDirectory, await lib.Get<IManagedStorageLocation>().GetRootAsync(Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("library")]
    [InlineData("cache")]
    public async Task The_vault_cannot_mix_with_ArchiveX_data_folders(string relative)
    {
        using var lib = await CreateAsync();
        var location = lib.Get<IManagedStorageLocation>();

        await Assert.ThrowsAsync<CatalogConflictException>(() => location.SetRootAsync(Path.Combine(lib.Paths.Root, relative), Ct));
        await location.SetRootAsync(Path.Combine(lib.Paths.DefaultVaultDirectory, "inner"), Ct); // below the default is fine
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
