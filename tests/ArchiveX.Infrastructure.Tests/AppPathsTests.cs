using ArchiveX.Infrastructure.Paths;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests;

public class AppPathsTests
{
    [Fact]
    public void Paths_are_absolute_and_inside_root()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Path);

        Assert.True(Path.IsPathFullyQualified(paths.Root));
        Assert.StartsWith(paths.Root, paths.LogsDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(paths.Root, paths.SettingsFile, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Relative_root_is_resolved_to_full_path()
    {
        var paths = new AppPaths("relative-root");

        Assert.Equal(Path.GetFullPath("relative-root"), paths.Root);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_root_is_rejected(string root)
    {
        Assert.ThrowsAny<ArgumentException>(() => new AppPaths(root));
    }

    [Fact]
    public void EnsureDirectories_creates_root_and_logs()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("data"));

        paths.EnsureDirectories();

        Assert.True(Directory.Exists(paths.Root));
        Assert.True(Directory.Exists(paths.LogsDirectory));
    }

    [Fact]
    public void Unicode_root_paths_are_supported()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("Arşiv ğüşiöç 文档"));

        paths.EnsureDirectories();

        Assert.True(Directory.Exists(paths.LogsDirectory));
    }
}
