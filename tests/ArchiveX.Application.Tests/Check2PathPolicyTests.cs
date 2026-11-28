using ArchiveX.Application.Security;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Tests;

/// <summary>Check #2 regression tests (CHECK2-021, CHECK2-022) from docs/audits/check2-probes/Application.Check2AuditTests.cs.</summary>
public sealed class Check2PathPolicyTests
{
    [Theory]
    [InlineData(@"\\./GLOBALROOT/Device/HarddiskVolume1/x")]
    [InlineData(@"\/.\GLOBALROOT\Device\HarddiskVolume1\x")]
    [InlineData(@"/\.\pipe\x")]
    [InlineData(@"\\?\UNC\.\GLOBALROOT\Device\HarddiskVolume1\x")]
    [InlineData(@"\\.\GLOBALROOT\Device\HarddiskVolume1\x")]
    [InlineData(@"\\?\UNC\?\GLOBALROOT\x")]
    [InlineData(@"/\?\GLOBALROOT\x")]
    public void Device_namespace_paths_are_refused(string path)
    {
        var check = PathPolicy.Check(path);
        Assert.False(check.IsValid);
        Assert.Equal(PathProblem.DevicePath, check.Problem);
    }

    [Fact]
    public void A_name_ending_in_a_no_break_space_is_not_folded_onto_its_neighbour()
    {
        var a = @"C:\A\x.txt";
        var b = "C:\\A\\x.txt\u00A0";
        Assert.NotEqual(PathKey.From(a), PathKey.From(b));
        var check = PathPolicy.Check(b);
        Assert.True(check.IsValid, check.Problem.ToString());
        Assert.EndsWith("\u00A0", check.FullPath, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("C:\\A\\x.txt")]
    [InlineData("  C:\\A\\x.txt\t")]
    [InlineData("C:\\A\\x.txt\r\n")]
    public void Ascii_white_space_around_a_pasted_path_is_still_ignored(string path)
    {
        var check = PathPolicy.Check(path);
        Assert.True(check.IsValid, check.Problem.ToString());
        Assert.Equal(PathKey.From(@"C:\A\x.txt"), PathKey.From(path));
    }

    [Theory]
    [InlineData(@"\\?\C:\Arşiv\a.txt")]
    [InlineData(@"\\?\UNC\server\share\a.txt")]
    [InlineData(@"\\server\share\a.txt")]
    [InlineData(@"C:/Arşiv/a.txt")]
    public void Ordinary_long_and_unc_paths_stay_valid(string path) => Assert.True(PathPolicy.Check(path).IsValid, PathPolicy.Check(path).Problem.ToString());
}
