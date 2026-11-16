using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Settings;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Preview.Thumbnails;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 8: thumbnail disk-cache behaviour at scale with synthetic entries (no images are decoded): cold index build on
/// the first request after a restart, warm hits (p50/p95), misses, concurrent hits (fast scrolling), and LRU eviction
/// when the limit is lowered. Opt-in: ARCHIVEX_BENCH=1 (20,000 entries) or ARCHIVEX_STRESS=1 (100,000 entries).
/// Results go to ARCHIVEX_PERF_OUT.
/// </summary>
[Trait("Category", "Benchmark")]
public class ThumbnailCacheBenchmarks
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class MutableSettings(int megabytes) : ISettingsService
    {
        public AppSettings Current { get; set; } = new() { ThumbnailCacheMegabytes = megabytes };

        public event EventHandler<AppSettings>? Changed
        {
            add { }
            remove { }
        }

        public Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default)
        {
            Current = update(Current);
            return Task.CompletedTask;
        }
    }

    private static void Line(string text)
    {
        TestContext.Current.SendDiagnosticMessage(text);
        if (Environment.GetEnvironmentVariable("ARCHIVEX_PERF_OUT") is { Length: > 0 } path)
        {
            File.AppendAllText(path, text + Environment.NewLine);
        }
    }

    private static double P(List<double> values, double p)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    private static string Key(int i) => ThumbnailService.KeyFor("bench:" + i, ThumbnailSize.Small);

    [Fact]
    public async Task Thumbnail_cache_at_scale()
    {
        var stress = Environment.GetEnvironmentVariable("ARCHIVEX_STRESS") == "1";
        if (Environment.GetEnvironmentVariable("ARCHIVEX_BENCH") != "1" && !stress)
        {
            Assert.Skip("Benchmark: set ARCHIVEX_BENCH=1 (ARCHIVEX_STRESS=1 for 100,000 entries). See docs/PERFORMANCE.md.");
        }

        var count = stress ? 100_000 : 20_000;
        var label = $"{count / 1000}k entries";
        using var dir = new TestDirectory();
        var settings = new MutableSettings(1024);
        var clock = new FakeClock(TestLibrary.Start);
        var paths = new AppPaths(dir.Combine("appdata"));
        var payload = new byte[1200]; // ≈ a 96 px JPEG thumbnail (Phase 5 measured 1.2 KiB per entry)
        new Random(5).NextBytes(payload);

        Line(string.Empty);
        Line($"### Thumbnail disk cache — synthetic entries ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        Line(string.Empty);
        Line("| Cache | Scenario | p50 ms | p95 ms | max ms | Result |");
        Line("|---:|---|---:|---:|---:|---|");

        var watch = Stopwatch.StartNew();
        using (var cache = new ThumbnailCache(paths, settings, clock, NullLogger<ThumbnailCache>.Instance))
        {
            for (var i = 0; i < count; i++)
            {
                await cache.StoreAsync(Key(i), new ThumbnailCacheEntry(ThumbnailEntryKind.Image, 96, 64, payload), Ct);
            }
        }

        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | store {count:N0} entries (temp file + atomic rename each) | {watch.Elapsed.TotalMilliseconds / count:0.000} | | | {count / watch.Elapsed.TotalSeconds:N0} entries/s |"));

        using var restarted = new ThumbnailCache(paths, settings, clock, NullLogger<ThumbnailCache>.Instance);
        watch.Restart();
        var first = await restarted.TryGetAsync(Key(0), Ct);
        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | first request after restart | {watch.Elapsed.TotalMilliseconds:0.0} | | | {(first is null ? "miss" : "hit")} |"));
        Assert.NotNull(first);
        await restarted.GetUsageAsync(Ct); // waits for the usage index (background since Phase 8)
        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | usage index ready after restart (lists every entry) | {watch.Elapsed.TotalMilliseconds:0.0} | | | |"));

        var hits = new List<double>();
        var rnd = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var w = Stopwatch.StartNew();
            var e = await restarted.TryGetAsync(Key(rnd.Next(count)), Ct);
            hits.Add(w.Elapsed.TotalMilliseconds);
            Assert.NotNull(e);
        }

        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | warm hit, random key (2,000 reads) | {P(hits, 0.5):0.000} | {P(hits, 0.95):0.000} | {hits.Max():0.000} | |"));

        var misses = new List<double>();
        for (var i = 0; i < 2000; i++)
        {
            var w = Stopwatch.StartNew();
            Assert.Null(await restarted.TryGetAsync(Key(count + i), Ct));
            misses.Add(w.Elapsed.TotalMilliseconds);
        }

        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | miss (2,000 reads) | {P(misses, 0.5):0.000} | {P(misses, 0.95):0.000} | {misses.Max():0.000} | |"));

        // Fast scrolling: 40 visible rows requested at once, 50 screens.
        var screens = new List<double>();
        for (var s = 0; s < 50; s++)
        {
            var w = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(s * 40, 40).Select(i => restarted.TryGetAsync(Key(i % count), Ct)));
            screens.Add(w.Elapsed.TotalMilliseconds);
        }

        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | one screen of 40 rows, concurrent hits (50 screens) | {P(screens, 0.5):0.00} | {P(screens, 0.95):0.00} | {screens.Max():0.00} | |"));

        // Eviction: lower the limit to half the current usage and trim.
        var usage = await restarted.GetUsageAsync(Ct);
        settings.Current = new AppSettings { ThumbnailCacheMegabytes = Math.Max(1, (int)(usage.TotalBytes / 2 / 1048576)) };
        watch.Restart();
        var removed = await restarted.TrimAsync(Ct);
        var after = await restarted.GetUsageAsync(Ct);
        Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | trim to 90 % of a halved limit (LRU) | {watch.Elapsed.TotalMilliseconds:0.0} | | | {removed:N0} removed, {after.TotalBytes / 1048576.0:0.0} MiB left of {after.LimitBytes / 1048576.0:0} MiB |"));
        Assert.True(after.TotalBytes <= after.LimitBytes);
        Assert.True(removed > 0);

        using var p = Process.GetCurrentProcess();
        Line($"| {label} | process peak working set | | | | {p.PeakWorkingSet64 / 1048576} MiB |");
    }
}
