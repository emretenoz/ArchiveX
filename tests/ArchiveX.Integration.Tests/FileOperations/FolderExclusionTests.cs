using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>ADR-165: excluding a folder moves its items to Trash (marked), and removing the exclusion brings them back unchanged.</summary>
[Collection(FileOperationTestGroup.Name)]
public sealed class FolderExclusionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ExclusionSettings Folders(params string[] relative) => new(SystemExclusions.None, [.. relative.Select(r => new ExcludedFolder(r))]);

    private static async Task<IReadOnlyList<TrashEntry>> TrashAsync(FileOperationSetup s) => await s.Library.Catalog.ListTrashAsync(0, 100, Ct);

    [Fact]
    public async Task Excluded_items_go_to_trash_marked_and_come_back_with_their_metadata()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var secret = FileOperationSetup.Write(Path.Combine(s.A, "private", "deep", "a.bin"), 512, 1);
        var kept = FileOperationSetup.Write(Path.Combine(s.A, "b.bin"), 512, 2);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(secret);
        var tag = await s.Library.Tags.CreateAsync("keep", cancellationToken: Ct);
        await s.Library.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        await s.Library.Catalog.SetFavoriteAsync([item.Id], true, Ct);
        var before = FileLinks.Fingerprint(s.A);

        var preview = await s.Sources.PreviewExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        Assert.Empty(await TrashAsync(s));
        var change = await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        await s.ScanAsync(s.SourceA);

        Assert.Equal(new ExclusionChange(1, 0), preview);
        Assert.Equal(new ExclusionChange(1, 0), change);
        var entry = Assert.Single(await TrashAsync(s));
        Assert.Equal((item.Id, TrashReason.Excluded), (entry.ItemId, entry.Reason));
        Assert.Equal(AvailabilityStatus.Available, entry.Availability);
        var restore = await s.Library.Catalog.RestoreFromTrashAsync([item.Id], Ct);
        Assert.Equal((0, 1), (restore.Restored, restore.ExcludedItems));

        await s.RestartAsync();
        Assert.Equal("private", Assert.Single((await s.Sources.GetExclusionSettingsAsync(s.SourceA.Id, Ct)).Folders).RelativePath);

        Assert.Equal(new ExclusionChange(0, 1), await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, ExclusionSettings.None, Ct));
        await s.ScanAsync(s.SourceA);
        var back = await s.ItemAtAsync(secret);
        Assert.Equal((item.Id, true), (back.Id, back.IsFavorite));
        Assert.Equal(1, (await s.Library.Tags.CountItemsAsync(Ct))[tag.Id]);
        Assert.Empty(await TrashAsync(s));
        Assert.Equal(before, FileLinks.Fingerprint(s.A));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public async Task An_item_the_user_removed_stays_removed()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var file = FileOperationSetup.Write(Path.Combine(s.A, "private", "a.bin"), 512, 1);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(file);
        await s.Library.Catalog.MoveToTrashAsync([item.Id], Ct);

        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders("private"), Ct);
        await s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, ExclusionSettings.None, Ct);

        Assert.NotEqual(TrashReason.Excluded, Assert.Single(await TrashAsync(s)).Reason);
    }

    [Theory]
    [InlineData(@"..\B")]
    [InlineData(@"C:\Windows")]
    [InlineData("")]
    public async Task Only_folders_below_the_registered_folder_can_be_excluded(string path)
    {
        using var s = await FileOperationSetup.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => s.Sources.SetExclusionSettingsAsync(s.SourceA.Id, Folders(path), Ct));
    }
}
