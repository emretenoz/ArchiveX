using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Tests;

public class FileKindTests
{
    [Theory]
    [InlineData("jpg", FileKind.Image)]
    [InlineData("JPEG", FileKind.Image)]
    [InlineData("heic", FileKind.Image)]
    [InlineData("mkv", FileKind.Video)]
    [InlineData("flac", FileKind.Audio)]
    [InlineData("pdf", FileKind.Document)]
    [InlineData("xlsx", FileKind.Document)]
    [InlineData("7z", FileKind.Archive)]
    [InlineData("stl", FileKind.Other)]
    [InlineData("", FileKind.Other)]
    [InlineData(null, FileKind.Other)]
    public void Kind_is_derived_from_the_extension(string? extension, FileKind expected) =>
        Assert.Equal(expected, FileKinds.Of(extension));

    [Fact]
    public void Every_extension_belongs_to_exactly_one_kind_and_is_safe_to_embed_in_sql()
    {
        var all = Enum.GetValues<FileKind>().SelectMany(FileKinds.ExtensionsOf).ToList();

        Assert.Equal(all.Count, all.Distinct(StringComparer.Ordinal).Count());
        Assert.All(all, e => Assert.Matches("^[a-z0-9]+$", e));
        Assert.Empty(FileKinds.ExtensionsOf(FileKind.Other));
        Assert.Equal(all.Order(StringComparer.Ordinal), FileKinds.AllKnownExtensions.Order(StringComparer.Ordinal));
    }
}
