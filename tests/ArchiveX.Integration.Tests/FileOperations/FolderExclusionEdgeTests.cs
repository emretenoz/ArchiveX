using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;
using ArchiveX.Indexing.Scanning;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>ADR-171: moves into excluded folders, roots that are another spelling, and exclusions that change during a scan.</summary>
[Collection(FileOperationTestGroup.Name)]
public sealed class FolderExclusionEdgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ExclusionSettings Folders(params string[] relative) => new(SystemExclusions.None, [.. relative.Select(r => new ExcludedFolder(r))]);

    private static async Task<bool> CataloguedAsync(FileOperationSetup s, string path) => await s.Library.Catalog.FindByPathAsync(path, Ct) is not null;

    [Fact]
    public async Task Nothing_is_moved_into_an_excluded_folder_and_a_copy_there_is_not_catalogued()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var file = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 64, 1);
        var excluded = Path.Combine(s.A, "private", "deep");
        Directory.CreateDirectory(excluded);
        await s.ScanAsync(s.SourceA);
        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        var targets = await s.TargetsAsync(file);

        var error = await Assert.ThrowsAsync<FileOperationPlanException>(
            () => s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, targets) { Destination = excluded }, Ct));
        var copy = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, targets) { Destination = excluded });

        Assert.Equal(PlanProblem.DestinationProtected, error.Problem);
        OperationAssert.Outcome(Assert.Single(copy.Rows), OperationItemOutcome.Succeeded);
        Assert.True(File.Exists(Path.Combine(excluded, "a.bin")));
        Assert.False(await CataloguedAsync(s, Path.Combine(excluded, "a.bin")));
    }

    [Fact]
    public async Task Exclusions_hold_when_the_registered_folder_is_a_junction_to_the_disk()
    {
        var directory = new TestDirectory();
        var disk = directory.Combine("disk");
        using var library = await TestLibrary.CreateAsync(directory, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            s.Replace(ServiceDescriptor.Singleton(new SystemFolders(Path.Combine(disk, "Windows"), Path.Combine(disk, "Program Files"),
                Path.Combine(disk, "Program Files (x86)"), Path.Combine(disk, "ProgramData"), Path.Combine(disk, "Users"), Path.Combine(disk, "Local"))));
        });
        FileOperationSetup.Write(Path.Combine(disk, "Windows", "a.bin"), 64, 1);
        FileOperationSetup.Write(Path.Combine(disk, "Users", "kim", "AppData", "b.bin"), 64, 2);
        FileOperationSetup.Write(Path.Combine(disk, "c.bin"), 64, 3);
        var link = directory.Combine("link");
        FileLinks.CreateJunction(link, disk);
        var source = await library.Get<ISourceService>().RegisterAsync(link, null, Ct);

        await library.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        Assert.NotNull(await library.Catalog.FindByPathAsync(Path.Combine(link, "c.bin"), Ct));
        Assert.Null(await library.Catalog.FindByPathAsync(Path.Combine(link, "Windows", "a.bin"), Ct));
        Assert.Null(await library.Catalog.FindByPathAsync(Path.Combine(link, "Users", "kim", "AppData", "b.bin"), Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exclusions_that_change_during_a_scan_are_applied_and_nothing_is_marked_missing(bool exclude)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var hidden = FileOperationSetup.Write(Path.Combine(s.A, "private", "a.bin"), 64, 1);
        FileOperationSetup.Write(Path.Combine(s.A, "other", "b.bin"), 64, 2);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(hidden);
        if (!exclude)
        {
            await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        }

        var scanner = (FolderScanner)s.Library.Get<IFolderScanner>();
        var changed = false;
        scanner.AfterDirectory = _ =>
        {
            if (!changed)
            {
                changed = true;
                s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, exclude ? Folders("private") : ExclusionSettings.None, Ct).GetAwaiter().GetResult();
            }
        };
        var result = await scanner.ScanAsync(s.SourceA.Id, null, Ct);

        Assert.Equal(0, result.MarkedMissing);
        Assert.Equal(AvailabilityStatus.Available, (await s.Library.Catalog.FindByPathAsync(hidden, Ct))!.Availability);
        var trash = await s.Library.Catalog.ListTrashAsync(0, 10, Ct);
        Assert.Equal(exclude ? [item.Id] : [], trash.Select(t => t.ItemId));
    }
}
