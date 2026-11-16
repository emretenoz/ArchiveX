using System.Diagnostics;
using System.Globalization;
using System.Text;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Tests.Fixtures;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Measures preview performance on synthetic data. Assertions are deliberately loose (they catch regressions by an
/// order of magnitude); the numbers are written to the file named by ARCHIVEX_PERF_OUT when it is set, and are the
/// source of the figures in docs/PROGRESS.md.
/// </summary>
[Trait("Category", "Performance")]
public class PerformanceMeasurements
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Thumbnails_previews_and_cancellation()
    {
        var report = new StringBuilder();
        void Line(string text) => report.AppendLine(text);
        using var host = await PreviewHost.CreateAsync();

        // 200 referenced JPEGs (1600×1067), all requested at once — like a list scrolled into view.
        var jpeg = await Synthetic.JpegAsync(1600, 1067);
        var ids = new List<Guid>();
        for (var i = 0; i < 200; i++)
        {
            var bytes = (byte[])jpeg.Clone();
            bytes[^3] = (byte)i; // distinct content
            ids.Add((await host.AddReferencedFileAsync($"photo{i:D3}.jpg", bytes)).Id);
        }

        var watch = Stopwatch.StartNew();
        var cold = await Task.WhenAll(ids.Select(id => host.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct)));
        var coldTime = watch.Elapsed;
        Assert.All(cold, r => Assert.Equal(ThumbnailStatus.Ready, r.Status));

        watch.Restart();
        var warm = await Task.WhenAll(ids.Select(id => host.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct)));
        var warmTime = watch.Elapsed;
        Assert.All(warm, r => Assert.Equal(ThumbnailStatus.Ready, r.Status));

        var single = new List<double>();
        foreach (var id in ids.Take(50))
        {
            var w = Stopwatch.StartNew();
            await host.Thumbnails.GetAsync(id, ThumbnailSize.Small, Ct);
            single.Add(w.Elapsed.TotalMilliseconds);
        }

        var usage = await host.Cache.GetUsageAsync(Ct);
        Line($"Thumbnails (96 px) for 200 referenced JPEG 1600x1067, {PreviewLimits.Default.ThumbnailWorkers} workers:");
        Line($"  cold, all requested at once: {coldTime.TotalMilliseconds:0} ms total, {coldTime.TotalMilliseconds / 200:0.0} ms/item");
        Line($"  warm (cache hit), all at once: {warmTime.TotalMilliseconds:0} ms total, {warmTime.TotalMilliseconds / 200:0.00} ms/item");
        Line($"  warm, one at a time (resolve + stat + cache read): median {Median(single):0.00} ms, max {single.Max():0.00} ms");
        Line($"  cache size: {usage.EntryCount} entries, {usage.TotalBytes / 1024.0:0} KiB ({usage.TotalBytes / (double)usage.EntryCount / 1024:0.0} KiB/entry)");

        // Large image: header check + downsampled decode.
        var big = await host.AddReferencedFileAsync("big.png", await Synthetic.PngAsync(6000, 4000));
        watch.Restart();
        var bigThumb = await host.Thumbnails.GetAsync(big.Id, ThumbnailSize.Large, Ct);
        Line($"Large thumbnail (512 px) of PNG 6000x4000: {watch.Elapsed.TotalMilliseconds:0} ms ({bigThumb.Status})");
        watch.Restart();
        var bigOpen = await host.Preview.OpenAsync(big.Id, PreviewOptions.Default, Ct);
        var bigOpenTime = watch.Elapsed;
        var decoded = ((IImagePreviewSession)bigOpen.Session!).Image;
        await bigOpen.Session!.DisposeAsync();
        Line($"Preview open of PNG 6000x4000: {bigOpenTime.TotalMilliseconds:0} ms, decoded to {decoded.Width}x{decoded.Height} ({decoded.Pixels.Length / 1048576.0:0.0} MiB instead of {6000L * 4000 * 4 / 1048576.0:0} MiB)");

        watch.Restart();
        var photoOpen = await host.Preview.OpenAsync(ids[0], PreviewOptions.Default, Ct);
        Line($"Preview open of JPEG 1600x1067: {watch.Elapsed.TotalMilliseconds:0} ms");
        await photoOpen.Session!.DisposeAsync();

        // PDF.
        var pdf = await host.AddReferencedFileAsync("long.pdf", Synthetic.Pdf(1500));
        watch.Restart();
        var pdfOpen = await host.Preview.OpenAsync(pdf.Id, PreviewOptions.Default, Ct);
        var pdfOpenTime = watch.Elapsed;
        var pdfSession = (IPdfPreviewSession)pdfOpen.Session!;
        watch.Restart();
        await pdfSession.RenderPageAsync(0, 1.5, Ct);
        var firstPage = watch.Elapsed;
        watch.Restart();
        await pdfSession.RenderPageAsync(1499, 1.5, Ct);
        Line($"PDF 1500 pages: open {pdfOpenTime.TotalMilliseconds:0} ms, render page 1 at 150 % {firstPage.TotalMilliseconds:0} ms, page 1500 {watch.Elapsed.TotalMilliseconds:0} ms");
        await pdfSession.DisposeAsync();

        // Text: 40 MiB log, first chunk.
        var log = Path.Combine(host.FilesRoot, "big.log");
        var lineBytes = Encoding.UTF8.GetBytes("2026-11-16 09:00:00 INFO ArchiveX synthetic log line ışık\n");
        await using (var file = File.Create(log))
        {
            for (var i = 0; i < 40 * 1024 * 1024 / lineBytes.Length; i++)
            {
                file.Write(lineBytes);
            }
        }

        var logItem = await host.CatalogReferencedAsync("big.log", log);
        watch.Restart();
        var textOpen = await host.Preview.OpenAsync(logItem.Id, PreviewOptions.Default, Ct);
        var text = (ITextPreviewSession)textOpen.Session!;
        Line($"Text 40 MiB log: first chunk ({text.BytesLoaded / 1048576.0:0.0} MiB, {text.Lines.Count:N0} lines) in {watch.Elapsed.TotalMilliseconds:0} ms");
        await text.DisposeAsync();

        // Cancellation: how quickly an abandoned decode stops.
        var cancelTimes = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            using var cts = new CancellationTokenSource();
            var task = host.Preview.OpenAsync(big.Id, PreviewOptions.Default, cts.Token);
            await Task.Delay(20, Ct);
            var w = Stopwatch.StartNew();
            await cts.CancelAsync();
            try
            {
                var result = await task;
                if (result.Session is not null)
                {
                    await result.Session.DisposeAsync();
                }
            }
            catch (OperationCanceledException)
            {
            }

            cancelTimes.Add(w.Elapsed.TotalMilliseconds);
        }

        Line($"Cancellation of a 6000x4000 decode 20 ms after start: median {Median(cancelTimes):0} ms, max {cancelTimes.Max():0} ms until the call returned");

        Assert.True(coldTime < TimeSpan.FromSeconds(60), report.ToString());
        Assert.True(warmTime < TimeSpan.FromSeconds(10), report.ToString());

        var output = Environment.GetEnvironmentVariable("ARCHIVEX_PERF_OUT");
        if (!string.IsNullOrWhiteSpace(output))
        {
            await File.WriteAllTextAsync(output, report.ToString(), Ct);
        }

        TestContext.Current.SendDiagnosticMessage(report.ToString());
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }
}
