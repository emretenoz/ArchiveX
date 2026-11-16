using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Organization;
using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Tests;

public class AvailabilityTests
{
    [Fact]
    public void No_locations_is_unknown() =>
        Assert.Equal(AvailabilityStatus.Unknown, Availability.Combine([]));

    [Fact]
    public void Any_available_copy_makes_item_available() =>
        Assert.Equal(AvailabilityStatus.Available,
            Availability.Combine([AvailabilityStatus.Offline, AvailabilityStatus.Available, AvailabilityStatus.Missing]));

    [Fact]
    public void Offline_drive_is_never_reported_as_deleted()
    {
        Assert.Equal(AvailabilityStatus.Offline, Availability.Combine([AvailabilityStatus.Offline]));
        Assert.Equal(AvailabilityStatus.Offline, Availability.Combine([AvailabilityStatus.Deleted, AvailabilityStatus.Offline]));
    }

    [Fact]
    public void Deleted_only_when_every_location_is_deleted() =>
        Assert.Equal(AvailabilityStatus.Deleted, Availability.Combine([AvailabilityStatus.Deleted, AvailabilityStatus.Deleted]));

    [Fact]
    public void Inaccessible_outranks_offline_and_missing() =>
        Assert.Equal(AvailabilityStatus.Inaccessible,
            Availability.Combine([AvailabilityStatus.Missing, AvailabilityStatus.Inaccessible, AvailabilityStatus.Offline]));
}

public class PathKeyTests
{
    [Fact]
    public void Keys_are_case_insensitive_and_ignore_trailing_separator() =>
        Assert.Equal(PathKey.From(@"C:\Users\Arşiv\Belge.PDF"), PathKey.From(@"c:\users\ARŞİV\belge.pdf\".Replace('İ', 'I')));

    [Fact]
    public void Forward_slashes_and_dot_segments_are_normalized() =>
        Assert.Equal(PathKey.From(@"C:\a\b\file.txt"), PathKey.From("C:/a/x/../b/./file.txt"));

    [Fact]
    public void Long_path_prefix_is_removed()
    {
        Assert.Equal(PathKey.From(@"C:\data\f.bin"), PathKey.From(@"\\?\C:\data\f.bin"));
        Assert.Equal(PathKey.From(@"\\server\share\f.bin"), PathKey.From(@"\\?\UNC\server\share\f.bin"));
    }

    [Fact]
    public void Drive_root_keeps_its_separator() =>
        Assert.Equal(@"D:\", PathKey.From(@"d:\"));

    [Theory]
    [InlineData("relative\\file.txt")]
    [InlineData("")]
    [InlineData("   ")]
    public void Relative_or_empty_paths_are_rejected(string path) =>
        Assert.ThrowsAny<ArgumentException>(() => PathKey.From(path));

    [Fact]
    public void Unicode_names_survive() =>
        Assert.Contains("文档", PathKey.From(@"C:\文档\ğüşiöç.txt"), StringComparison.Ordinal);
}

public class LibraryItemTests
{
    [Theory]
    [InlineData("report.PDF", "pdf")]
    [InlineData("archive.tar.gz", "gz")]
    [InlineData("README", "")]
    [InlineData(".gitignore", "gitignore")]
    [InlineData("trailingdot.", "")]
    public void ExtensionOf_is_lowercase_without_dot(string name, string expected) =>
        Assert.Equal(expected, LibraryItem.ExtensionOf(name));
}

public class FileLocationTests
{
    private static readonly ContentHash Hash = ContentHash.Parse(new string('a', 64));

    private static FileLocation Make(StorageKind kind, string? path, ContentHash hash) => new()
    {
        Id = Guid.NewGuid(),
        ItemId = Guid.NewGuid(),
        Kind = kind,
        Path = path,
        BlobHash = hash,
        Availability = AvailabilityStatus.Available,
    };

    [Fact]
    public void Valid_locations_pass()
    {
        Make(StorageKind.Managed, null, Hash).Validate();
        Make(StorageKind.Referenced, @"C:\f.txt", default).Validate();
    }

    [Fact]
    public void Managed_location_without_blob_is_invalid() =>
        Assert.Throws<InvalidOperationException>(() => Make(StorageKind.Managed, null, default).Validate());

    [Fact]
    public void Managed_location_with_path_is_invalid() =>
        Assert.Throws<InvalidOperationException>(() => Make(StorageKind.Managed, @"C:\f.txt", Hash).Validate());

    [Fact]
    public void Referenced_location_with_blob_is_invalid() =>
        Assert.Throws<InvalidOperationException>(() => Make(StorageKind.Referenced, @"C:\f.txt", Hash).Validate());
}

public class ManagedBlobTests
{
    [Fact]
    public void Relative_path_fans_out_by_hash_prefix()
    {
        var hash = ContentHash.Parse("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        Assert.Equal("blobs/ba/78/" + hash.Value, ManagedBlob.RelativePathFor(hash));
    }

    [Fact]
    public void Empty_hash_is_rejected() =>
        Assert.Throws<ArgumentException>(() => ManagedBlob.RelativePathFor(default));
}

public class OrganizationModelTests
{
    [Theory]
    [InlineData("#0e8c96", "#0E8C96")]
    [InlineData(" #ABCDEF ", "#ABCDEF")]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void Tag_colors_are_normalized(string? input, string? expected) =>
        Assert.Equal(expected, Tag.NormalizeColor(input));

    [Theory]
    [InlineData("0E8C96")]
    [InlineData("#0E8C9")]
    [InlineData("#GGGGGG")]
    [InlineData("red")]
    public void Invalid_tag_colors_are_rejected(string input) =>
        Assert.Throws<ArgumentException>(() => Tag.NormalizeColor(input));

    [Fact]
    public void Names_are_trimmed_and_length_checked()
    {
        Assert.Equal("Projeler", LibraryCollection.NormalizeName("  Projeler "));
        Assert.Throws<ArgumentException>(() => LibraryCollection.NormalizeName("   "));
        Assert.Throws<ArgumentException>(() => Tag.NormalizeName(new string('x', Tag.MaxNameLength + 1)));
    }
}

public class SearchTextTests
{
    [Theory]
    [InlineData("ıslak", "islak")]
    [InlineData("İstanbul", "Istanbul")]
    [InlineData("Şubat\tRapor", "Şubat Rapor")]
    [InlineData(null, "")]
    public void Folds_turkish_dotless_i_and_strips_control_characters(string? input, string expected) =>
        Assert.Equal(expected, SearchText.Normalize(input));
}
