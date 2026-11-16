using System.Security.Cryptography;
using ArchiveX.Domain.Integrity;

namespace ArchiveX.Domain.Tests;

public class ContentHashTests
{
    private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    [Fact]
    public void FromBytes_produces_lowercase_hex()
    {
        var hash = ContentHash.FromBytes(SHA256.HashData("abc"u8));

        Assert.Equal(AbcSha256, hash.Value);
        Assert.False(hash.IsEmpty);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public void FromBytes_rejects_wrong_length(int length)
    {
        Assert.Throws<ArgumentException>(() => ContentHash.FromBytes(new byte[length]));
    }

    [Fact]
    public void TryParse_normalizes_uppercase_to_lowercase()
    {
        Assert.True(ContentHash.TryParse(AbcSha256.ToUpperInvariant(), out var hash));
        Assert.Equal(AbcSha256, hash.Value);
        Assert.Equal(ContentHash.Parse(AbcSha256), hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zz7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad0")]
    [InlineData(" a7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    public void TryParse_rejects_invalid_input(string? input)
    {
        Assert.False(ContentHash.TryParse(input, out var hash));
        Assert.True(hash.IsEmpty);
    }

    [Fact]
    public void Parse_throws_FormatException_for_invalid_input()
    {
        Assert.Throws<FormatException>(() => ContentHash.Parse("not-a-hash"));
    }

    [Fact]
    public void Default_value_is_empty()
    {
        ContentHash hash = default;

        Assert.True(hash.IsEmpty);
        Assert.Equal(string.Empty, hash.Value);
        Assert.Equal(string.Empty, hash.ToString());
    }
}
