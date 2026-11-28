using ArchiveX.Application.FileOperations;
using ArchiveX.Storage.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Check #2 (CHECK2-024, CHECK2-025): settings under which Windows deletes instead of recycling are honoured before the shell is asked,
/// and FAT-family volumes report no file ids. Read-only: no Windows setting is changed and nothing is sent to the real Recycle Bin.
/// </summary>
public class RecycleBinPolicyTests
{
    private const string Volume = "{11111111-2222-3333-4444-555555555555}";

    private static RecycleBinPolicy With(params (string Name, int Value)[] values) =>
        new((key, name) => values.Where(v => v.Name == name && (name == "NoRecycleFiles" || key.EndsWith(Volume, StringComparison.Ordinal)))
            .Select(v => (int?)v.Value).FirstOrDefault());

    [Fact]
    public void Default_settings_allow_recycling() => Assert.Null(With().Refusal(Volume, 10L * 1024 * 1024 * 1024));

    [Fact]
    public void Delete_immediately_on_the_drive_refuses() => Assert.NotNull(With(("NukeOnDelete", 1)).Refusal(Volume, 1));

    [Fact]
    public void A_policy_that_turns_the_recycle_bin_off_refuses() => Assert.NotNull(With(("NoRecycleFiles", 1)).Refusal(Volume, 1));

    [Theory]
    [InlineData(10L * 1024 * 1024, true)]
    [InlineData(1L * 1024 * 1024, false)]
    public void A_file_larger_than_the_drives_recycle_bin_refuses(long size, bool refused) =>
        Assert.Equal(refused, With(("MaxCapacity", 5)).Refusal(Volume, size) is not null);

    [Fact]
    public void CanRecycle_honours_the_policy_on_a_real_fixed_drive_without_recycling_anything()
    {
        using var dir = new TestDirectory();
        var file = dir.Combine("geri dönüşüm.txt");
        File.WriteAllText(file, "synthetic");
        var normal = new WindowsFileOperationFileSystem();
        var refusing = new WindowsFileOperationFileSystem { RecyclePolicy = new RecycleBinPolicy((_, name) => name == "NoRecycleFiles" ? 1 : null) };

        Assert.True(normal.CanRecycle(file), "the test folder should be on a local fixed drive with a Recycle Bin");
        Assert.False(refusing.CanRecycle(file));
        Assert.Equal(RecycleResult.Unavailable, refusing.Recycle(file)); // refused before the shell is called
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData("FAT", true)]
    [InlineData("FAT32", true)]
    [InlineData("exFAT", true)]
    [InlineData("NTFS", false)]
    [InlineData("ReFS", false)]
    public void Fat_family_volumes_report_no_file_ids(string fileSystem, bool fat) =>
        Assert.Equal(fat, WindowsFileOperationFileSystem.IsFatFamily(fileSystem));

    [Fact]
    public void Ntfs_files_still_have_ids()
    {
        using var dir = new TestDirectory();
        var file = dir.Combine("kimlik.txt");
        File.WriteAllText(file, "x");
        Assert.NotNull(new WindowsFileOperationFileSystem().Probe(file).FileId);
    }
}
