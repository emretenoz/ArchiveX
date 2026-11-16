using ArchiveX.Application.Preview;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

public class ThumbnailServiceTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Generates_once_then_serves_from_the_cache()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("photo.jpg", await Synthetic.JpegAsync(800, 600));

        var first = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);
        var started = host.ThumbnailEngine.GenerationsStarted;
        var second = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.Equal(ThumbnailStatus.Ready, first.Status);
        Assert.Equal(ThumbnailFreshness.Current, first.Freshness);
        Assert.Equal(96, Math.Max(first.Width, first.Height));
        Assert.Equal(started, host.ThumbnailEngine.GenerationsStarted);
        Assert.Equal(first.EncodedImage.ToArray(), second.EncodedImage.ToArray());

        var large = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Large, Ct);
        Assert.Equal(512, Math.Max(large.Width, large.Height));
    }

    [Fact]
    public async Task A_changed_file_gets_a_new_thumbnail()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("photo.png", await Synthetic.PngAsync(400, 100));
        var before = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        var path = Path.Combine(host.FilesRoot, "photo.png");
        File.WriteAllBytes(path, await Synthetic.PngAsync(100, 400));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        var after = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.Equal((96, 24), (before.Width, before.Height));
        Assert.Equal((24, 96), (after.Width, after.Height));
        Assert.Equal(ThumbnailFreshness.Current, after.Freshness);
    }

    [Fact]
    public async Task An_unreachable_file_shows_its_cached_thumbnail_marked_unverified()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("photo.png", await Synthetic.PngAsync(64, 64));
        Assert.Equal(ThumbnailStatus.Ready, (await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct)).Status);

        File.Delete(Path.Combine(host.FilesRoot, "photo.png"));
        var result = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.Equal(ThumbnailStatus.Ready, result.Status);
        Assert.Equal(ThumbnailFreshness.CachedUnverified, result.Freshness);
        Assert.Equal(SourceStatus.Missing, result.SourceStatus);
    }

    [Fact]
    public async Task An_unreachable_file_never_seen_before_is_unavailable()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("gone.png", await Synthetic.PngAsync(8, 8));
        File.Delete(Path.Combine(host.FilesRoot, "gone.png"));

        var result = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.Equal(ThumbnailStatus.Unavailable, result.Status);
        Assert.True(result.EncodedImage.IsEmpty);
    }

    [Fact]
    public async Task Failures_are_remembered_per_content_and_unsupported_types_get_no_thumbnail()
    {
        using var host = await PreviewHost.CreateAsync();
        var broken = await host.AddReferencedFileAsync("broken.jpg", Synthetic.Garbage(5000, [0xFF, 0xD8, 0xFF, 0xE0]));
        var archive = await host.AddReferencedFileAsync("data.zip", Synthetic.Garbage(500, [0x50, 0x4B, 0x03, 0x04]));

        var failed = await host.Thumbnails.GetAsync(broken.Id, ThumbnailSize.Small, Ct);
        var started = host.ThumbnailEngine.GenerationsStarted;
        var again = await host.Thumbnails.GetAsync(broken.Id, ThumbnailSize.Small, Ct);

        Assert.Equal(ThumbnailStatus.Failed, failed.Status);
        Assert.Equal(PreviewFailure.Corrupt, failed.Failure);
        Assert.Equal(ThumbnailStatus.Failed, again.Status);
        Assert.Equal(started, host.ThumbnailEngine.GenerationsStarted); // the failure was cached

        var zip = await host.Thumbnails.GetAsync(archive.Id, ThumbnailSize.Small, Ct);
        Assert.Equal(ThumbnailStatus.NotSupported, zip.Status);
        started = host.ThumbnailEngine.GenerationsStarted;
        await host.Thumbnails.GetAsync(archive.Id, ThumbnailSize.Small, Ct);
        Assert.Equal(started, host.ThumbnailEngine.GenerationsStarted); // "no thumbnail" is remembered too
    }

    [Fact]
    public async Task Concurrent_requests_share_one_generation()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("big.png", await Synthetic.PngAsync(3000, 2000));

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct)));

        Assert.All(results, r => Assert.Equal(ThumbnailStatus.Ready, r.Status));
        Assert.Equal(1, host.ThumbnailEngine.GenerationsStarted);
    }

    [Fact]
    public async Task Rapid_scrolling_cancels_off_screen_work_without_side_effects()
    {
        using var host = await PreviewHost.CreateAsync(PreviewLimits.Default with { ThumbnailWorkers = 1 });
        var items = new List<Guid>();
        for (var i = 0; i < 30; i++)
        {
            items.Add((await host.AddReferencedFileAsync($"p{i}.png", await Synthetic.PngAsync(1500, 1000 + i))).Id);
        }

        // Every row requests a thumbnail and is "scrolled away" almost immediately.
        var requests = items.Select(id =>
        {
            var cts = new CancellationTokenSource();
            var task = host.Thumbnails.GetAsync(id, ThumbnailSize.Small, cts.Token);
            cts.CancelAfter(TimeSpan.FromMilliseconds(5));
            return (task, cts);
        }).ToList();

        foreach (var (task, cts) in requests)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }

            cts.Dispose();
        }

        Assert.True(host.ThumbnailEngine.GenerationsStarted < items.Count, "cancelled rows should not all be generated");

        // Rows that come back into view still work, and nothing half-written was cached.
        var result = await host.Thumbnails.GetAsync(items[^1], ThumbnailSize.Small, Ct);
        Assert.Equal(ThumbnailStatus.Ready, result.Status);
        foreach (var id in items)
        {
            Assert.Equal(ThumbnailStatus.Ready, (await host.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct)).Status);
        }
    }

    [Fact]
    public async Task One_cancelled_requester_does_not_cancel_the_others()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("big.png", await Synthetic.PngAsync(3000, 2000));
        using var cts = new CancellationTokenSource();

        var cancelled = host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, cts.Token);
        var kept = host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(ThumbnailStatus.Ready, (await kept).Status);
    }

    [Fact]
    public async Task Managed_items_use_the_same_engine()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.ImportManagedAsync("scan.png", await Synthetic.PngAsync(200, 300));

        var result = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.Equal(ThumbnailStatus.Ready, result.Status);
        Assert.Equal((64, 96), (result.Width, result.Height));
    }

    [Fact]
    public async Task Online_only_files_are_never_read_for_thumbnails()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("cloud.png", await Synthetic.PngAsync(64, 64));
        var path = Path.Combine(host.FilesRoot, "cloud.png");
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline); // what cloud placeholders report
        try
        {
            var result = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

            Assert.Equal(ThumbnailStatus.OnlineOnly, result.Status);
            Assert.Equal(0, host.ThumbnailEngine.GenerationsStarted);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Thumbnails_survive_an_app_restart()
    {
        var directory = new TestDirectory();
        var host = await PreviewHost.CreateAsync(directory: directory);
        var id = (await host.AddReferencedFileAsync("photo.png", await Synthetic.PngAsync(64, 64))).Id;
        await host.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct);
        host.Library.CloseKeepingFiles(); // "quit" the app; the directory (database, cache) stays

        using var restarted = await PreviewHost.CreateAsync(directory: directory);
        var result = await restarted.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct);

        Assert.Equal(ThumbnailStatus.Ready, result.Status);
        Assert.Equal(0, restarted.ThumbnailEngine.GenerationsStarted);
    }

    [Fact]
    public async Task Thumbnailing_never_modifies_sources_or_the_vault()
    {
        using var host = await PreviewHost.CreateAsync();
        var referenced = await host.AddReferencedFileAsync("photo.jpg", await Synthetic.JpegAsync(300, 200, orientation: 3));
        var managed = await host.ImportManagedAsync("doc.pdf", Synthetic.Pdf(2));
        var vault = host.Library.Paths.DefaultVaultDirectory;
        var sources = PreviewHost.Snapshot(host.FilesRoot);
        var blobs = PreviewHost.Snapshot(vault);

        foreach (var size in new[] { ThumbnailSize.Small, ThumbnailSize.Large })
        {
            Assert.Equal(ThumbnailStatus.Ready, (await host.Thumbnails.GetAsync(referenced.Id, size, Ct)).Status);
            Assert.Equal(ThumbnailStatus.Ready, (await host.Thumbnails.GetAsync(managed.Id, size, Ct)).Status);
        }

        Assert.Equal(sources, PreviewHost.Snapshot(host.FilesRoot));
        Assert.Equal(blobs, PreviewHost.Snapshot(vault));
    }
}
