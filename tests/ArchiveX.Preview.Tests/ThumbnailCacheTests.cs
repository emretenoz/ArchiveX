using ArchiveX.Application.Preview;
using ArchiveX.Application.Settings;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Preview.Thumbnails;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Preview.Tests;

public class ThumbnailCacheTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class FixedSettings(int megabytes) : ISettingsService
    {
        public AppSettings Current { get; } = new() { ThumbnailCacheMegabytes = megabytes };

        public event EventHandler<AppSettings>? Changed
        {
            add { }
            remove { }
        }

        public Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static ThumbnailCache Create(TestDirectory dir, int megabytes = 512, FakeClock? clock = null) =>
        new(new AppPaths(dir.Combine("appdata")), new FixedSettings(megabytes), clock ?? new FakeClock(TestLibrary.Start), NullLogger<ThumbnailCache>.Instance);

    private static string Key(int i) => ThumbnailService.KeyFor("test:" + i, ThumbnailSize.Small);

    private static ThumbnailCacheEntry Image(int bytes, byte fill = 1) =>
        new(ThumbnailEntryKind.Image, 96, 64, Enumerable.Repeat(fill, bytes).ToArray());

    [Fact]
    public async Task Entries_round_trip_and_survive_a_restart()
    {
        using var dir = new TestDirectory();
        using (var cache = Create(dir))
        {
            await cache.StoreAsync(Key(1), Image(1000, 7), Ct);
            await cache.StoreAsync(Key(2), new ThumbnailCacheEntry(ThumbnailEntryKind.Failure, 0, 0, ReadOnlyMemory<byte>.Empty) { Failure = PreviewFailure.Corrupt }, Ct);
        }

        using var restarted = Create(dir);
        var image = await restarted.TryGetAsync(Key(1), Ct);
        Assert.NotNull(image);
        Assert.Equal((96, 64), (image.Width, image.Height));
        Assert.All(image.Payload.ToArray(), b => Assert.Equal(7, b));

        var failure = await restarted.TryGetAsync(Key(2), Ct);
        Assert.Equal(ThumbnailEntryKind.Failure, failure!.Kind);
        Assert.Equal(PreviewFailure.Corrupt, failure.Failure);

        Assert.Equal(2, (await restarted.GetUsageAsync(Ct)).EntryCount);
        Assert.Null(await restarted.TryGetAsync(Key(3), Ct));
    }

    public static TheoryData<string> Damage() => ["flip-payload-byte", "truncate", "wrong-magic", "zero-length", "random"];

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task Damaged_entries_are_misses_and_are_removed(string damage)
    {
        using var dir = new TestDirectory();
        using var cache = Create(dir);
        await cache.StoreAsync(Key(1), Image(2000), Ct);
        var file = Directory.GetFiles(cache.Directory, "*" + ThumbnailCache.EntryExtension, SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(file);
        switch (damage)
        {
            case "flip-payload-byte":
                bytes[^10] ^= 0xFF;
                break;
            case "truncate":
                bytes = bytes[..(bytes.Length / 2)];
                break;
            case "wrong-magic":
                bytes[0] = (byte)'Z';
                break;
            case "zero-length":
                bytes = [];
                break;
            default:
                new Random(3).NextBytes(bytes);
                break;
        }

        File.WriteAllBytes(file, bytes);

        Assert.Null(await cache.TryGetAsync(Key(1), Ct));
        Assert.False(File.Exists(file));

        // The cache keeps working: the entry can be stored again.
        await cache.StoreAsync(Key(1), Image(2000), Ct);
        Assert.NotNull(await cache.TryGetAsync(Key(1), Ct));
    }

    [Theory]
    [InlineData("../../../../Windows/System32/notepad")]
    [InlineData("..\\..\\vault\\blobs\\x")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")] // upper case is not a valid key
    [InlineData("")]
    public async Task Keys_cannot_escape_the_cache_folder(string key)
    {
        using var dir = new TestDirectory();
        using var cache = Create(dir);

        await Assert.ThrowsAsync<ArgumentException>(() => cache.TryGetAsync(key, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => cache.StoreAsync(key, Image(10), Ct));
    }

    [Fact]
    public async Task Least_recently_used_entries_are_evicted_down_to_the_limit()
    {
        using var dir = new TestDirectory();
        var clock = new FakeClock(TestLibrary.Start);
        using var cache = Create(dir, megabytes: AppSettings.MinThumbnailCacheMegabytes, clock);
        const int entry = 1024 * 1024;
        for (var i = 0; i < 80; i++)
        {
            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            await cache.StoreAsync(Key(i), Image(entry), Ct);
        }

        // Use entry 0 again: it becomes the most recently used.
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        Assert.NotNull(await cache.TryGetAsync(Key(0), Ct));

        var removed = await cache.TrimAsync(Ct);
        var usage = await cache.GetUsageAsync(Ct);

        Assert.True(removed > 0);
        Assert.True(usage.TotalBytes <= usage.LimitBytes, $"{usage.TotalBytes} > {usage.LimitBytes}");
        Assert.NotNull(await cache.TryGetAsync(Key(0), Ct));  // recently used: kept
        Assert.NotNull(await cache.TryGetAsync(Key(79), Ct)); // newest: kept
        Assert.Null(await cache.TryGetAsync(Key(1), Ct));     // oldest unused: evicted
        Assert.Equal(usage.EntryCount, Directory.GetFiles(cache.Directory, "*" + ThumbnailCache.EntryExtension, SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task Clearing_deletes_only_cache_entries()
    {
        using var dir = new TestDirectory();
        using var cache = Create(dir);
        await cache.StoreAsync(Key(1), Image(100), Ct);
        await cache.StoreAsync(Key(2), Image(100), Ct);

        // Foreign files inside and next to the cache folder, and a user file elsewhere, must all survive.
        var subfolder = Path.GetDirectoryName(Directory.GetFiles(cache.Directory, "*.axt", SearchOption.AllDirectories)[0])!;
        var foreignInside = Path.Combine(subfolder, "notes.txt");
        var foreignRoot = Path.Combine(cache.Directory, "readme.axt");
        var lookalike = Path.Combine(subfolder, "0000.axt");
        var sibling = Path.Combine(Path.GetDirectoryName(cache.Directory)!, Key(9) + ThumbnailCache.EntryExtension);
        var userFile = dir.Combine("files", "photo.jpg");
        foreach (var f in new[] { foreignInside, foreignRoot, lookalike, sibling, userFile })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, "keep me");
        }

        var removed = await cache.ClearAsync(Ct);

        Assert.Equal(2, removed);
        Assert.All(new[] { foreignInside, foreignRoot, lookalike, sibling, userFile }, f => Assert.True(File.Exists(f), f));
        Assert.Equal(0, (await cache.GetUsageAsync(Ct)).EntryCount);
    }

    [Fact]
    public void Deletion_gate_rejects_paths_outside_the_cache()
    {
        using var dir = new TestDirectory();
        using var cache = Create(dir);
        var key = Key(1);

        Assert.True(cache.IsOwnFile(Path.Combine(cache.Directory, key[..2], key + ".axt")));
        Assert.False(cache.IsOwnFile(Path.Combine(cache.Directory, "..", key[..2], key + ".axt")));
        Assert.False(cache.IsOwnFile(Path.Combine(cache.Directory + "-evil", key[..2], key + ".axt")));
        Assert.False(cache.IsOwnFile(Path.Combine(cache.Directory, key[..2], "photo.jpg")));
        Assert.False(cache.IsOwnFile(cache.Directory));
    }

    [Fact]
    public async Task Interrupted_writes_leave_no_partial_entries()
    {
        using var dir = new TestDirectory();
        using (var cache = Create(dir))
        {
            await cache.StoreAsync(Key(1), Image(100), Ct);
        }

        // Simulate a crash mid-write: a temporary file next to the entries.
        var sub = Directory.GetDirectories(Path.Combine(dir.Path, "appdata", "cache", "thumbnails")).Single();
        var temp = Path.Combine(sub, Key(2) + ".deadbeef" + ThumbnailCache.TempExtension);
        File.WriteAllText(temp, "partial");

        using var restarted = Create(dir);
        Assert.Null(await restarted.TryGetAsync(Key(2), Ct));
        // The startup listing (which removes stray temp files) runs in the background since Phase 8; usage waits for it.
        await restarted.GetUsageAsync(Ct);
        Assert.False(File.Exists(temp));
        Assert.NotNull(await restarted.TryGetAsync(Key(1), Ct));
    }

    [Fact]
    public async Task Cache_folder_can_be_deleted_by_hand_and_is_rebuilt()
    {
        using var dir = new TestDirectory();
        using var cache = Create(dir);
        await cache.StoreAsync(Key(1), Image(100), Ct);

        Directory.Delete(cache.Directory, recursive: true);

        Assert.Null(await cache.TryGetAsync(Key(1), Ct));
        await cache.StoreAsync(Key(1), Image(100), Ct);
        Assert.NotNull(await cache.TryGetAsync(Key(1), Ct));
    }

    [Fact]
    public void Keys_depend_on_identity_size_and_generator_version()
    {
        var a = ThumbnailService.KeyFor("ref:C:\\X\\A.JPG|10|1", ThumbnailSize.Small);
        Assert.True(ThumbnailCache.IsValidKey(a));
        Assert.NotEqual(a, ThumbnailService.KeyFor("ref:C:\\X\\A.JPG|10|2", ThumbnailSize.Small));
        Assert.NotEqual(a, ThumbnailService.KeyFor("ref:C:\\X\\A.JPG|10|1", ThumbnailSize.Large));
        Assert.Equal(a, ThumbnailService.KeyFor("ref:C:\\X\\A.JPG|10|1", ThumbnailSize.Small));
    }
}
