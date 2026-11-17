using ArchiveX.Application.Security;
using ArchiveX.Tests.Support;

namespace ArchiveX.Application.Tests.Security;

/// <summary>
/// Phase 9 security regression suite: handle-based folder ownership. Junctions are used for link tests because creating them
/// needs no privilege; every link points at another folder inside the same disposable test directory.
/// </summary>
public class OwnedDirectoryTests
{
    [Fact]
    public void Creates_the_chain_and_reports_paths()
    {
        using var dir = new TestDirectory();

        using var owned = OwnedDirectory.Open(dir.Path, @"blobs\ab\cd");

        Assert.Equal(dir.Combine("blobs", "ab", "cd"), owned.FullPath);
        Assert.True(Directory.Exists(owned.FullPath));
        Assert.True(PathPolicy.IsWithin(dir.Path, owned.FinalPath));
    }

    [Fact]
    public void A_junction_below_the_anchor_is_refused_and_nothing_is_written_through_it()
    {
        using var dir = new TestDirectory();
        var outside = dir.Combine("outside");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(dir.Combine("vault"));
        FileLinks.CreateJunction(dir.Combine("vault", "blobs"), outside);

        var ex = Assert.Throws<UnsafePathException>(() => OwnedDirectory.Open(dir.Combine("vault"), @"blobs\ab"));

        Assert.Contains("junction", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public void The_anchor_itself_may_be_a_junction_chosen_by_the_user()
    {
        using var dir = new TestDirectory();
        var real = dir.Combine("real-vault");
        Directory.CreateDirectory(real);
        FileLinks.CreateJunction(dir.Combine("vault-link"), real);

        using var owned = OwnedDirectory.Open(dir.Combine("vault-link"), "staging");
        using (var stream = owned.CreateNew("a.partial"))
        {
            stream.WriteByte(1);
        }

        Assert.True(File.Exists(Path.Combine(real, "staging", "a.partial")));
    }

    [Fact]
    public void Unsafe_relative_components_are_refused()
    {
        using var dir = new TestDirectory();

        Assert.Throws<UnsafePathException>(() => OwnedDirectory.Open(dir.Path, @"..\escape"));
        Assert.Throws<UnsafePathException>(() => OwnedDirectory.Open(dir.Path, @"a\..\..\escape"));
        Assert.Throws<UnsafePathException>(() => OwnedDirectory.Open(dir.Path, "CON"));
        Assert.Throws<UnsafePathException>(() => OwnedDirectory.Open(dir.Path, "a:stream"));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(dir.Path)!, "escape")));
    }

    [Theory]
    [InlineData(@"..\x.txt")]
    [InlineData("sub/x.txt")]
    [InlineData("x.txt:ads")]
    [InlineData("NUL")]
    [InlineData("x.")]
    public void File_names_are_validated(string name)
    {
        using var dir = new TestDirectory();
        using var owned = OwnedDirectory.Open(dir.Path);

        Assert.Throws<UnsafePathException>(() => owned.PathOf(name));
        Assert.Throws<UnsafePathException>(() => owned.CreateNew(name));
        Assert.Throws<UnsafePathException>(() => owned.DeleteFile(name));
    }

    [Fact]
    public void Folders_of_an_open_chain_cannot_be_renamed_or_replaced_by_a_link()
    {
        using var dir = new TestDirectory();
        using var owned = OwnedDirectory.Open(dir.Path, @"cache\open");

        Assert.ThrowsAny<IOException>(() => Directory.Move(dir.Combine("cache", "open"), dir.Combine("cache", "moved")));
        Assert.ThrowsAny<IOException>(() => Directory.Move(dir.Combine("cache"), dir.Combine("cache2")));
        Assert.True(Directory.Exists(dir.Combine("cache", "open")));
    }

    [Fact]
    public void DeleteFile_removes_read_only_files_by_handle()
    {
        using var dir = new TestDirectory();
        using var owned = OwnedDirectory.Open(dir.Path, "staging");
        var path = owned.PathOf("x.partial");
        File.WriteAllText(path, "x");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        Assert.True(owned.DeleteFile("x.partial"));
        Assert.False(File.Exists(path));
        Assert.False(owned.DeleteFile("x.partial"));
    }

    [Fact]
    public void DeleteFile_refuses_folders_and_never_enters_a_junction()
    {
        using var dir = new TestDirectory();
        var outside = dir.Combine("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "keep");
        using var owned = OwnedDirectory.Open(dir.Path, "cache");
        FileLinks.CreateJunction(owned.PathOf("planted"), outside);
        Directory.CreateDirectory(owned.PathOf("real"));

        Assert.Throws<UnsafePathException>(() => owned.DeleteFile("planted"));
        Assert.Throws<UnsafePathException>(() => owned.DeleteFile("real"));
        Assert.False(owned.DeleteEmptyDirectory("planted"));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "precious.txt")));
        Assert.DoesNotContain("planted", owned.EnumerateDirectories());
        Assert.Contains("real", owned.EnumerateDirectories());
    }

    [Fact]
    public void A_file_symlink_is_deleted_as_a_link_and_its_target_is_kept()
    {
        using var dir = new TestDirectory();
        var target = dir.Combine("target.txt");
        File.WriteAllText(target, "keep");
        using var owned = OwnedDirectory.Open(dir.Path, "cache");
        if (!FileLinks.TryCreateFileSymlink(owned.PathOf("link.axt"), target))
        {
            Assert.Skip(FileLinks.SymlinkSkipReason);
        }

        Assert.DoesNotContain("link.axt", owned.EnumerateFiles());
        Assert.True(owned.DeleteFile("link.axt"));
        Assert.Equal("keep", File.ReadAllText(target));
    }

    [Fact]
    public void MoveFile_renames_within_owned_folders_and_never_overwrites_unless_asked()
    {
        using var dir = new TestDirectory();
        using var staging = OwnedDirectory.Open(dir.Path, "staging");
        using var blobs = OwnedDirectory.Open(dir.Path, @"blobs\ab");
        File.WriteAllText(staging.PathOf("1.partial"), "one");
        File.WriteAllText(staging.PathOf("2.partial"), "two");

        staging.MoveFile("1.partial", blobs, "abc", replace: false);
        Assert.Equal("one", File.ReadAllText(blobs.PathOf("abc")));
        Assert.False(staging.FileExists("1.partial"));

        Assert.ThrowsAny<IOException>(() => staging.MoveFile("2.partial", blobs, "abc", replace: false));
        Assert.Equal("one", File.ReadAllText(blobs.PathOf("abc")));
        Assert.True(staging.FileExists("2.partial"));

        staging.MoveFile("2.partial", blobs, "abc", replace: true);
        Assert.Equal("two", File.ReadAllText(blobs.PathOf("abc")));
    }

    [Fact]
    public void MoveFile_refuses_a_link_as_its_source()
    {
        using var dir = new TestDirectory();
        var outside = dir.Combine("outside");
        Directory.CreateDirectory(outside);
        using var staging = OwnedDirectory.Open(dir.Path, "staging");
        using var blobs = OwnedDirectory.Open(dir.Path, "blobs");
        FileLinks.CreateJunction(staging.PathOf("j.partial"), outside);

        Assert.Throws<UnsafePathException>(() => staging.MoveFile("j.partial", blobs, "x", replace: false));
        Assert.False(File.Exists(blobs.PathOf("x")) || Directory.Exists(blobs.PathOf("x")));
    }

    [Fact]
    public void Resolved_overlap_sees_through_junctions()
    {
        using var dir = new TestDirectory();
        var vault = dir.Combine("vault");
        Directory.CreateDirectory(vault);
        var alias = dir.Combine("alias");
        FileLinks.CreateJunction(alias, vault);

        Assert.False(PathPolicy.Overlaps(alias, vault));
        Assert.True(SafeFileSystem.OverlapsResolved(alias, vault));
        Assert.True(SafeFileSystem.IsWithinResolved(vault, alias));
        Assert.False(SafeFileSystem.OverlapsResolved(dir.Combine("other"), vault));
    }

    [Fact]
    public void Inspect_reports_links_without_following_them()
    {
        using var dir = new TestDirectory();
        Directory.CreateDirectory(dir.Combine("t"));
        FileLinks.CreateJunction(dir.Combine("j"), dir.Combine("t"));
        File.WriteAllText(dir.Combine("f.txt"), "x");

        var junction = SafeFileSystem.Inspect(dir.Combine("j"));
        Assert.True(junction is { Exists: true, IsDirectory: true, IsLink: true, ReparseTag: FileSystemEntryInfo.TagMountPoint });
        Assert.True(SafeFileSystem.Inspect(dir.Combine("f.txt")) is { Exists: true, IsDirectory: false, IsReparsePoint: false });
        Assert.False(SafeFileSystem.Inspect(dir.Combine("missing")).Exists);
    }

    [Fact]
    public void Final_path_expands_short_names()
    {
        using var dir = new TestDirectory();
        var longName = dir.Combine("A folder with a long name");
        Directory.CreateDirectory(longName);
        var shortName = ShortPath(longName);
        if (shortName is null || string.Equals(shortName, longName, StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("8.3 short names are disabled on this volume.");
        }

        // .NET's GetFullPath (used by PathKey) expands short names of existing paths; the handle-based check agrees.
        Assert.True(PathPolicy.IsWithin(longName, shortName));
        Assert.True(SafeFileSystem.IsWithinResolved(longName, shortName + @"\child"));
        Assert.Equal(longName, SafeFileSystem.TryGetFinalPath(shortName), StringComparer.OrdinalIgnoreCase);
    }

    private static string? ShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathName(path, buffer, buffer.Length);
        return length == 0 || length >= buffer.Length ? null : new string(buffer, 0, length);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern int GetShortPathName(string longPath, char[] shortPath, int bufferLength);
}
