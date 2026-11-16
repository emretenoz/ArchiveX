using ArchiveX.Application.Versioning;

namespace ArchiveX.Application.Tests;

public sealed class AppVersionTests
{
    [Theory]
    [InlineData("0.1.0-preview", 0, 1, 0, "preview", null)]
    [InlineData("0.1.0", 0, 1, 0, null, null)]
    [InlineData("1.2.3-rc.1+abc123", 1, 2, 3, "rc.1", "abc123")]
    [InlineData("0.1.0-preview+67deb2fd", 0, 1, 0, "preview", "67deb2fd")]
    [InlineData("65535.65535.65535", 65535, 65535, 65535, null, null)]
    public void Parses_valid_versions(string text, int major, int minor, int patch, string? pre, string? build)
    {
        var v = AppVersion.Parse(text);

        Assert.Equal((major, minor, patch, pre, build), (v.Major, v.Minor, v.Patch, v.PreRelease, v.Build));
        Assert.Equal(text, v.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-pre_view")]
    [InlineData("1.2.3-01")]
    [InlineData("65536.0.0")]
    [InlineData("v1.2.3")]
    [InlineData(" 1.2.3")]
    [InlineData("-1.2.3")]
    public void Rejects_invalid_versions(string text)
    {
        Assert.False(AppVersion.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
        Assert.Throws<FormatException>(() => AppVersion.Parse(text));
    }

    [Theory]
    [InlineData("0.1.0-preview", "0.1.0")]
    [InlineData("0.1.0", "0.1.1-preview")]
    [InlineData("0.1.0-alpha", "0.1.0-beta")]
    [InlineData("0.1.0-rc.2", "0.1.0-rc.10")]
    [InlineData("0.1.0-rc", "0.1.0-rc.1")]
    [InlineData("0.1.0-1", "0.1.0-alpha")]
    [InlineData("0.9.9", "0.10.0")]
    [InlineData("0.10.0", "1.0.0-preview")]
    public void Orders_by_semver_precedence(string lower, string higher)
    {
        var a = AppVersion.Parse(lower);
        var b = AppVersion.Parse(higher);

        Assert.True(a < b);
        Assert.True(b > a);
        Assert.True(a.CompareTo(b) < 0);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Build_metadata_does_not_affect_equality_or_order()
    {
        var a = AppVersion.Parse("0.1.0-preview+aaaa");
        var b = AppVersion.Parse("0.1.0-preview+bbbb");

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.Equal(0, a.CompareTo(b));
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal("0.1.0-preview", a.ToDisplayString());
    }

    [Fact]
    public void Maps_to_a_four_part_msix_version()
    {
        var v = AppVersion.Parse("0.1.0-preview");

        Assert.Equal(new Version(0, 1, 0, 0), v.ToPackageVersion());
        Assert.Equal(new Version(0, 1, 0, 7), v.ToPackageVersion(7));
        Assert.Throws<ArgumentOutOfRangeException>(() => v.ToPackageVersion(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => v.ToPackageVersion(65536));
    }

    [Fact]
    public void Create_validates_like_parse()
    {
        Assert.Equal("1.2.3-rc.1+x", AppVersion.Create(1, 2, 3, "rc.1", "x").ToString());
        Assert.Throws<FormatException>(() => AppVersion.Create(70000, 0, 0));
    }

    [Fact]
    public void Null_compares_lowest()
    {
        var v = AppVersion.Parse("0.0.0");

        Assert.True(v > null);
        Assert.True(null < v);
        Assert.Equal(1, v.CompareTo(null));
        Assert.False(v.Equals(null));
    }
}
