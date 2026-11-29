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

    // ------------------------------------------------------------------ Check #2 final re-audit (RA-06)

    private const long GB = 1024L * 1024 * 1024;

    private static RecycleBinPolicy Hives(Func<RecycleSettingsScope, string, string, int?> read) => new(read);

    [Fact]
    public void A_machine_wide_policy_that_turns_the_recycle_bin_off_refuses() =>
        Assert.NotNull(Hives((hive, _, name) => hive == RecycleSettingsScope.Machine && name == "NoRecycleFiles" ? 1 : null).Refusal(Volume, 1));

    [Fact]
    public void A_machine_wide_delete_immediately_setting_refuses() =>
        Assert.NotNull(Hives((hive, key, name) => hive == RecycleSettingsScope.Machine && key.EndsWith("BitBucket", StringComparison.Ordinal)
            && name == "NukeOnDelete" ? 1 : null).Refusal(Volume, 1));

    [Fact]
    public void Settings_that_cannot_be_read_refuse_instead_of_allowing() =>
        Assert.NotNull(Hives((_, _, _) => throw new UnauthorizedAccessException("denied")).Refusal(Volume, 1));

    [Theory]
    [InlineData(6, true)]  // more than 5 % of a 100 GB drive whose Recycle Bin size was never set
    [InlineData(1, false)]
    public void A_drive_without_a_recorded_size_is_measured_against_the_smallest_default(long gigabytes, bool refused) =>
        Assert.Equal(refused, With().Refusal(Volume, gigabytes * GB, 100 * GB) is not null);

    [Theory]
    [InlineData(11, true)]
    [InlineData(9, false)]
    public void The_policy_maximum_recycle_bin_size_is_honoured(long gigabytes, bool refused) =>
        Assert.Equal(refused, Hives((hive, _, name) => name == "RecycleBinSize" ? 10 : name == "MaxCapacity" ? 1_000_000 : null)
            .Refusal(Volume, gigabytes * GB, 100 * GB) is not null);

    /// <summary>Writes a version-2 <c>$I</c> record the way Windows does (header, size, deletion time, length-prefixed path).</summary>
    private static void WriteInfo(string file, string originalPath, DateTime deletedUtc, long size)
    {
        var chars = originalPath.Length + 1;
        var data = new byte[28 + chars * 2];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data, 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), size);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), deletedUtc.ToFileTimeUtc());
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), chars);
        System.Text.Encoding.Unicode.GetBytes(originalPath, data.AsSpan(28));
        File.WriteAllBytes(file, data);
    }

    [Fact]
    public void The_post_check_finds_a_recycled_file_only_with_its_record_and_content()
    {
        using var dir = new TestDirectory();
        var bin = dir.Combine("bin");
        Directory.CreateDirectory(bin);
        var original = dir.Combine("Belgeler", "rapor.pdf");
        var since = DateTime.UtcNow.AddMinutes(-1);
        WriteInfo(Path.Combine(bin, "$IABC123.pdf"), original, DateTime.UtcNow, 10);

        Assert.False(RecycleBinPolicy.InRecycleBin(original, since, bin)); // record without content: not proof
        File.WriteAllBytes(Path.Combine(bin, "$RABC123.pdf"), new byte[10]);
        Assert.True(RecycleBinPolicy.InRecycleBin(original, since, bin));
        Assert.False(RecycleBinPolicy.InRecycleBin(dir.Combine("Belgeler", "başka.pdf"), since, bin)); // another file
        Assert.False(RecycleBinPolicy.InRecycleBin(original, DateTime.UtcNow.AddMinutes(5), bin)); // recycled earlier, not by this call
        Assert.False(RecycleBinPolicy.InRecycleBin(original, since, dir.Combine("no-bin")));
    }

    // Safety re-audit (RA-06, reviewer): the post-check read every $I record of the bin for every recycled file. Each record is now
    // read once (and again only when the entry changes: same name, other size or write time).
    [Fact]
    public void The_post_check_reads_each_record_once_instead_of_the_whole_bin_per_file()
    {
        using var dir = new TestDirectory();
        var bin = dir.Combine("bin");
        Directory.CreateDirectory(bin);
        var since = DateTime.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 200; i++)
        {
            WriteInfo(Path.Combine(bin, $"$IOLD{i:000}.jpg"), dir.Combine("Eski", $"foto{i}.jpg"), DateTime.UtcNow.AddDays(-3), 10);
            File.WriteAllBytes(Path.Combine(bin, $"$ROLD{i:000}.jpg"), new byte[10]);
        }

        var first = dir.Combine("Belgeler", "bir.pdf");
        WriteInfo(Path.Combine(bin, "$IZNEW01.pdf"), first, DateTime.UtcNow, 10);
        File.WriteAllBytes(Path.Combine(bin, "$RZNEW01.pdf"), new byte[10]);
        Assert.True(RecycleBinPolicy.InRecycleBin(first, since, bin));

        var second = dir.Combine("Belgeler", "iki.pdf");
        WriteInfo(Path.Combine(bin, "$IZNEW02.pdf"), second, DateTime.UtcNow, 10);
        File.WriteAllBytes(Path.Combine(bin, "$RZNEW02.pdf"), new byte[10]);
        var before = RecycleBinPolicy.RecordReads;
        Assert.True(RecycleBinPolicy.InRecycleBin(second, since, bin));
        Assert.Equal(1, RecycleBinPolicy.RecordReads - before); // only the new record

        // A name reused for another file (the bin was emptied meanwhile) is read again, not answered from memory.
        WriteInfo(Path.Combine(bin, "$IZNEW02.pdf"), dir.Combine("Belgeler", "başka bir dosya.pdf"), DateTime.UtcNow, 10);
        Assert.False(RecycleBinPolicy.InRecycleBin(second, since, bin));
    }

    // Safety re-audit (RA-06, reviewer): a file under a volume mount point is recycled into that volume's bin, so the post-check looks
    // there (the volume path of the file), not on the drive root that holds the mount folder. Creating a mount point needs administrator
    // rights, so the folder choice is checked directly; on an ordinary folder it is the drive root's bin, as before.
    [Fact]
    public void The_post_check_uses_the_recycle_bin_of_the_files_volume()
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.Equal(@"C:\Mounts\Arşiv\$Recycle.Bin\" + sid, RecycleBinPolicy.UserBinFolderOn(@"C:\Mounts\Arşiv\"));

        using var dir = new TestDirectory();
        var volume = new WindowsFileOperationFileSystem().GetVolume(dir.Path)!.VolumePath;
        Assert.Equal(Path.GetPathRoot(dir.Path), volume, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(Path.GetPathRoot(dir.Path)!, "$Recycle.Bin", sid), RecycleBinPolicy.UserBinFolderOn(volume), StringComparer.OrdinalIgnoreCase);
    }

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
