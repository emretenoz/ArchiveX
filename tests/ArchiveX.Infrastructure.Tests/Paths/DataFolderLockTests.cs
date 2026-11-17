using ArchiveX.Application.Security;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Paths;

/// <summary>
/// Audit AUD-003: one ArchiveX per data folder. A second process used to start normally on the same folder and "recover" the
/// running session (jobs marked interrupted and re-queued, unfinished imports closed). The lock is what the app checks first.
/// </summary>
public class DataFolderLockTests
{
    [Fact]
    public void The_data_folder_can_be_held_by_one_owner_at_a_time()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("appdata"));

        using var first = DataFolderLock.TryAcquire(paths);
        var second = DataFolderLock.TryAcquire(paths);

        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public void The_lock_is_free_again_when_its_owner_ends()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("appdata"));
        DataFolderLock.TryAcquire(paths)!.Dispose();

        using var next = DataFolderLock.TryAcquire(paths);

        Assert.NotNull(next);
    }

    [Fact]
    public void Another_spelling_of_the_same_folder_meets_the_same_lock()
    {
        using var dir = new TestDirectory();
        var real = dir.Combine("appdata");
        Directory.CreateDirectory(real);
        var alias = dir.Combine("alias");
        FileLinks.CreateJunction(alias, real);
        try
        {
            using var first = DataFolderLock.TryAcquire(new AppPaths(real));

            Assert.NotNull(first);
            Assert.Null(DataFolderLock.TryAcquire(new AppPaths(alias)));
        }
        finally
        {
            Directory.Delete(alias); // removes the junction only
        }
    }

    [Fact]
    public void Different_data_folders_do_not_block_each_other()
    {
        using var dir = new TestDirectory();

        using var a = DataFolderLock.TryAcquire(new AppPaths(dir.Combine("a")));
        using var b = DataFolderLock.TryAcquire(new AppPaths(dir.Combine("b")));

        Assert.NotNull(a);
        Assert.NotNull(b);
    }

    [Fact]
    public void A_folder_or_link_in_place_of_the_lock_file_is_refused_and_left_alone()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("appdata"));
        var outside = dir.Combine("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "untouched");
        Directory.CreateDirectory(paths.Root);
        var lockPath = Path.Combine(paths.Root, DataFolderLock.FileName);
        FileLinks.CreateJunction(lockPath, outside);
        try
        {
            Assert.Throws<UnsafePathException>(() => DataFolderLock.TryAcquire(paths));
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "keep.txt")));
        }
        finally
        {
            Directory.Delete(lockPath); // removes the junction only
        }
    }

    [Fact]
    public void Taking_and_releasing_the_lock_writes_nothing_into_the_lock_file()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("appdata"));

        DataFolderLock.TryAcquire(paths)!.Dispose();

        Assert.Equal(0, new FileInfo(Path.Combine(paths.Root, DataFolderLock.FileName)).Length);
    }
}
