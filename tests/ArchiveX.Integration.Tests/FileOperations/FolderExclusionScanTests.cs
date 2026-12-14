using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>ADR-165: registration around ArchiveX's own data, and what scans and watchers leave out.</summary>
[Collection(FileOperationTestGroup.Name)]
public sealed class FolderExclusionScanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ExclusionSettings Folders(params string[] relative) => new(SystemExclusions.None, [.. relative.Select(r => new ExcludedFolder(r))]);

    private static async Task<bool> CataloguedAsync(FileOperationSetup s, string path) => await s.Library.Catalog.FindByPathAsync(path, Ct) is not null;

    [Fact]
    public async Task A_folder_around_the_data_folder_is_accepted_and_the_data_folder_is_never_catalogued()
    {
        var directory = new TestDirectory();
        using var library = await TestLibrary.CreateAsync(directory, s => ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s));
        var photo = FileOperationSetup.Write(directory.Combine("photo.bin"), 64, 1);
        var own = FileOperationSetup.Write(Path.Combine(library.Paths.Root, "note.bin"), 64, 2);
        var vault = FileOperationSetup.Write(Path.Combine(library.Paths.DefaultVaultDirectory, "blob.bin"), 64, 3);
        var sources = library.Get<ISourceService>();

        var source = await sources.RegisterAsync(directory.Path, "all", Ct);
        await library.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        await library.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        Assert.NotNull(await library.Catalog.FindByPathAsync(photo, Ct));
        Assert.Null(await library.Catalog.FindByPathAsync(own, Ct));
        Assert.Null(await library.Catalog.FindByPathAsync(vault, Ct));
        Assert.Equal(SystemExclusions.All, (await sources.GetExclusionSettingsAsync(source.Id, Ct)).Defaults);
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(library.Paths.Root, null, Ct));
        Directory.CreateDirectory(library.Paths.LogsDirectory);
        await Assert.ThrowsAsync<CatalogConflictException>(() => sources.RegisterAsync(library.Paths.LogsDirectory, null, Ct));
    }

    [Fact]
    public async Task System_folders_are_left_out_by_default_and_can_be_included()
    {
        var directory = new TestDirectory();
        using var library = await TestLibrary.CreateAsync(directory, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            var root = directory.Combine("disk");
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.Replace(s,
                Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton(new SystemFolders(Path.Combine(root, "Windows"),
                    Path.Combine(root, "Program Files"), Path.Combine(root, "Program Files (x86)"), Path.Combine(root, "ProgramData"),
                    Path.Combine(root, "Users"), Path.Combine(root, "Local"))));
        });
        var disk = directory.Combine("disk");
        var windows = FileOperationSetup.Write(Path.Combine(disk, "Windows", "a.bin"), 64, 1);
        var appData = FileOperationSetup.Write(Path.Combine(disk, "Users", "kim", "AppData", "Local", "b.bin"), 64, 2);
        var photo = FileOperationSetup.Write(Path.Combine(disk, "Users", "kim", "Pictures", "c.bin"), 64, 3);
        var sources = library.Get<ISourceService>();
        var source = await sources.RegisterAsync(disk, null, Ct);

        await library.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        Assert.NotNull(await library.Catalog.FindByPathAsync(photo, Ct));
        Assert.Null(await library.Catalog.FindByPathAsync(windows, Ct));
        Assert.Null(await library.Catalog.FindByPathAsync(appData, Ct));

        await sources.SetExclusionSettingsAsync(source.Id, ExclusionSettings.None, Ct);
        await library.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        Assert.NotNull(await library.Catalog.FindByPathAsync(windows, Ct));
        Assert.NotNull(await library.Catalog.FindByPathAsync(appData, Ct));
    }

    [Fact]
    public async Task A_renamed_excluded_folder_stays_excluded()
    {
        using var s = await FileOperationSetup.CreateAsync();
        FileOperationSetup.Write(Path.Combine(s.A, "private", "a.bin"), 64, 1);
        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        Directory.Move(Path.Combine(s.A, "private"), Path.Combine(s.A, "renamed"));

        await s.ScanAsync(s.SourceA);

        Assert.False(await CataloguedAsync(s, Path.Combine(s.A, "renamed", "a.bin")));
    }

    [Fact]
    public async Task Another_folder_at_an_excluded_path_is_not_taken_for_it_and_is_not_indexed_until_confirmed()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var folder = Path.Combine(s.A, "private");
        var old = FileOperationSetup.Write(Path.Combine(folder, "a.bin"), 64, 1);
        await s.ScanAsync(s.SourceA);
        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        Directory.Move(folder, Path.Combine(s.Outside, "gone"));
        var other = FileOperationSetup.Write(Path.Combine(folder, "b.bin"), 64, 2);

        await s.ScanAsync(s.SourceA);

        Assert.False(await CataloguedAsync(s, other));

        // Saving the same settings again (an unrelated change) does not take the other folder for the excluded one.
        var saved = await s.Sources.GetExclusionSettingsAsync(s.SourceA.Id, Ct);
        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, saved, Ct);
        await s.ScanAsync(s.SourceA);
        Assert.False(await CataloguedAsync(s, other));
        Assert.Single(await s.Library.Catalog.ListTrashAsync(0, 10, Ct));
        Assert.Equal(AvailabilityStatus.Available, (await s.Library.Catalog.FindByPathAsync(old, Ct))!.Availability);

        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, ExclusionSettings.None, Ct);
        await s.ScanAsync(s.SourceA);
        Assert.True(await CataloguedAsync(s, other));
    }

    [Fact]
    public async Task The_watcher_ignores_changes_in_excluded_folders_and_in_the_data_folder()
    {
        var directory = new TestDirectory();
        using var library = await TestLibrary.CreateAsync(directory);
        var root = directory.Path;
        Directory.CreateDirectory(Path.Combine(root, "private"));
        Directory.CreateDirectory(library.Paths.LogsDirectory);
        var plan = await library.Get<ExclusionPlanFactory>().CreateAsync(root, Folders("private"), Ct);
        var signals = 0;
        using var watcher = library.Get<IDirectoryWatcherFactory>().Watch(root, _ => Interlocked.Increment(ref signals), plan.Ignores);

        File.WriteAllText(Path.Combine(root, "private", "a.txt"), "x");
        File.WriteAllText(Path.Combine(library.Paths.LogsDirectory, "b.txt"), "x");
        await Task.Delay(500, Ct);
        Assert.Equal(0, Volatile.Read(ref signals));

        File.WriteAllText(Path.Combine(root, "c.txt"), "x");
        for (var i = 0; i < 100 && Volatile.Read(ref signals) == 0; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.NotEqual(0, Volatile.Read(ref signals));
    }
}
