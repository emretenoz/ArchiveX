using ArchiveX.Application.Security;

namespace ArchiveX.Application.Tests.Security;

/// <summary>Phase 9 security regression suite: lexical path rules (no file system access).</summary>
public class PathPolicyTests
{
    [Theory]
    [InlineData(@"C:\Users\me\Pictures\a.jpg", @"C:\Users\me\Pictures\a.jpg")]
    [InlineData(@"C:/Users/me/Pictures/a.jpg", @"C:\Users\me\Pictures\a.jpg")]
    [InlineData(@"\\?\C:\Users\me\a.jpg", @"C:\Users\me\a.jpg")]
    [InlineData(@"\\?\UNC\server\share\a.jpg", @"\\server\share\a.jpg")]
    [InlineData(@"\\server\share\folder\a.jpg", @"\\server\share\folder\a.jpg")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:\Fotoğraflar\İstanbul ışık\çiçek.png", @"C:\Fotoğraflar\İstanbul ışık\çiçek.png")]
    [InlineData(@"C:\a\.hidden\b", @"C:\a\.hidden\b")]
    [InlineData(@"C:\a\console\b", @"C:\a\console\b")]
    [InlineData(@"C:\a\CON-notes.txt", @"C:\a\CON-notes.txt")]
    public void Ordinary_paths_are_accepted_and_canonicalized(string input, string expected)
    {
        var check = PathPolicy.Check(input);

        Assert.True(check.IsValid, check.Problem.ToString());
        Assert.Equal(expected, check.FullPath);
    }

    [Theory]
    [InlineData(null, PathProblem.Empty)]
    [InlineData("   ", PathProblem.Empty)]
    [InlineData(@"relative\file.txt", PathProblem.NotAbsolute)]
    [InlineData(@"C:file.txt", PathProblem.NotAbsolute)]
    [InlineData(@"\rooted\no-drive.txt", PathProblem.NotAbsolute)]
    [InlineData(@"\\.\PhysicalDrive0", PathProblem.DevicePath)]
    [InlineData(@"\\.\C:\Windows\win.ini", PathProblem.DevicePath)]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1\x", PathProblem.DevicePath)]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789abc}\x", PathProblem.DevicePath)]
    [InlineData(@"\??\C:\x", PathProblem.DevicePath)]
    [InlineData(@"//./pipe/x", PathProblem.DevicePath)]
    [InlineData(@"C:\a\file.txt:hidden", PathProblem.AlternateDataStream)]
    [InlineData(@"C:\a\file.txt::$DATA", PathProblem.AlternateDataStream)]
    [InlineData(@"\\server\share\f.txt:s", PathProblem.AlternateDataStream)]
    [InlineData(@"C:\a\..\Windows\System32", PathProblem.TraversalComponent)]
    [InlineData(@"C:\a\.\b", PathProblem.TraversalComponent)]
    [InlineData(@"C:\vault\..\..\x", PathProblem.TraversalComponent)]
    [InlineData(@"C:\a\CON", PathProblem.ReservedName)]
    [InlineData(@"C:\a\nul.txt", PathProblem.ReservedName)]
    [InlineData(@"C:\a\COM1.tar.gz", PathProblem.ReservedName)]
    [InlineData(@"C:\a\LPT¹", PathProblem.ReservedName)]
    [InlineData(@"C:\a\CONIN$", PathProblem.ReservedName)]
    [InlineData(@"C:\a\AUX \b", PathProblem.TrailingDotOrSpace)]
    [InlineData(@"C:\a\name.\b", PathProblem.TrailingDotOrSpace)]
    [InlineData(@"C:\a\name \b", PathProblem.TrailingDotOrSpace)]
    [InlineData("C:\\a\\b\u0001c", PathProblem.InvalidCharacter)]
    [InlineData("C:\\a\\b\u0085c", PathProblem.InvalidCharacter)]
    [InlineData(@"C:\a\b*.txt", PathProblem.InvalidCharacter)]
    [InlineData(@"C:\a\b?.txt", PathProblem.InvalidCharacter)]
    [InlineData("C:\\a\\b|c", PathProblem.InvalidCharacter)]
    [InlineData("C:\\a\\\"b\"", PathProblem.InvalidCharacter)]
    public void Unsafe_paths_are_refused_with_a_reason(string? input, PathProblem expected)
    {
        var check = PathPolicy.Check(input);

        Assert.False(check.IsValid);
        Assert.Equal(expected, check.Problem);
        Assert.Null(check.FullPath);
        Assert.False(string.IsNullOrWhiteSpace(PathPolicy.Describe(check)));
    }

    [Fact]
    public void Over_long_paths_and_components_are_refused()
    {
        Assert.Equal(PathProblem.TooLong, PathPolicy.Check(@"C:\" + new string('a', 256)).Problem);
        Assert.Equal(PathProblem.TooLong, PathPolicy.Check(@"C:\" + string.Join('\\', Enumerable.Repeat(new string('a', 200), 170))).Problem);

        // Long paths below the limit are legitimate (longPathAware): 300 characters with normal components.
        var deep = @"C:\" + string.Join('\\', Enumerable.Repeat("folder-name-x", 22));
        Assert.True(deep.Length > 260);
        Assert.True(PathPolicy.Check(deep).IsValid);
    }

    [Fact]
    public void Require_throws_UnsafePathException()
    {
        var ex = Assert.Throws<UnsafePathException>(() => PathPolicy.Require(@"C:\a\..\b", "vault folder"));
        Assert.Equal(PathProblem.TraversalComponent, ex.Problem);
        Assert.Contains("vault folder", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Vault", @"C:\Vault", true)]
    [InlineData(@"C:\Vault", @"C:\Vault\blobs\ab", true)]
    [InlineData(@"C:\Vault", @"c:\vault\BLOBS", true)]
    [InlineData(@"C:\Vault\", @"C:\Vault\x", true)]
    [InlineData(@"C:\Vault", @"C:\Vault2", false)]
    [InlineData(@"C:\Vault", @"C:\Vault2\x", false)]
    [InlineData(@"C:\Vault", @"C:\Vaul", false)]
    [InlineData(@"C:\Vault", @"D:\Vault", false)]
    [InlineData(@"C:\", @"C:\anything", true)]
    [InlineData(@"\\srv\share\v", @"\\srv\share\v\x", true)]
    [InlineData(@"\\srv\share\v", @"\\srv\share\vv", false)]
    [InlineData(@"C:\İstanbul", @"C:\İSTANBUL\x", true)]
    public void Containment_is_component_wise_and_case_insensitive(string root, string candidate, bool expected) =>
        Assert.Equal(expected, PathPolicy.IsWithin(root, candidate));

    [Fact]
    public void Containment_can_exclude_the_root_itself()
    {
        Assert.False(PathPolicy.IsWithin(@"C:\v", @"C:\v", allowEqual: false));
        Assert.True(PathPolicy.IsWithin(@"C:\v", @"C:\v\x", allowEqual: false));
    }

    [Theory]
    [InlineData("photo.jpg", true)]
    [InlineData(".gitignore", true)]
    [InlineData("rapor 2026 (son).docx", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData(@"..\x", false)]
    [InlineData("a/b", false)]
    [InlineData("a:b", false)]
    [InlineData("NUL", false)]
    [InlineData("com3.log", false)]
    [InlineData("trailing.", false)]
    [InlineData("trailing ", false)]
    [InlineData("tab\tname", false)]
    public void Safe_names_exclude_separators_streams_traversal_and_devices(string name, bool expected) =>
        Assert.Equal(expected, PathPolicy.IsSafeName(name));
}
