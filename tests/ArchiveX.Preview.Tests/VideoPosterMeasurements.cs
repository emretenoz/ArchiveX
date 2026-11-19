using System.Diagnostics;
using System.Text;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 13.2 poster-frame latency on a synthetic 1080p H.264 clip (vault copy: decoded from the stream; referenced copy: shell first).
/// Loose bounds only; numbers go to ARCHIVEX_PERF_OUT when set (source of docs/PERFORMANCE.md §18).
/// </summary>
[Trait("Category", "Performance")]
public sealed class VideoPosterMeasurements
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Poster_frame_latency_1080p()
    {
        using var dir = new TestDirectory();
        var path = dir.Combine("hd.mp4");
        await WriteHdAsync(path, TimeSpan.FromSeconds(20));
        var blob = dir.Combine("vault", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.Copy(path, blob);
        var vault = TestSources.For(blob, StorageKind.Managed) with { Extension = "mp4" };
        var referenced = TestSources.For(path);
        var type = await TestSources.TypeOfAsync(referenced);

        using var pool = new MediaWorkerPool(new MediaWorkerOptions { StartTimeout = TimeSpan.FromSeconds(15) });
        var isolated = new IsolatedMediaProvider(pool, PreviewLimits.Default);
        var direct = new MediaPreviewProvider(PreviewLimits.Default);
        await isolated.CreateThumbnailAsync(vault, type, 96, Ct); // worker start and Media Foundation warm-up

        var report = new StringBuilder();
        report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Poster frames, synthetic 1920x1080 H.264 MP4, 20 s, {new FileInfo(path).Length / 1024} KiB, 10 runs each:");
        foreach (var (label, provider, source, edge) in new (string, IThumbnailProvider, PreviewSource, int)[]
        {
            ("vault copy, worker, 96 px", isolated, vault, 96),
            ("vault copy, worker, 256 px", isolated, vault, 256),
            ("vault copy, in-process, 256 px", direct, vault, 256),
            ("referenced copy (shell), worker, 256 px", isolated, referenced, 256),
        })
        {
            var times = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                var watch = Stopwatch.StartNew();
                var image = await provider.CreateThumbnailAsync(source, type, edge, Ct);
                times.Add(watch.Elapsed.TotalMilliseconds);
                Assert.Equal(edge, Math.Max(image.Width, image.Height));
            }

            times.Sort();
            report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  {label}: p50 {times[5]:0.0} ms, max {times[^1]:0.0} ms");
            Assert.True(times[5] < 5000, $"{label}: {times[5]:0} ms");
        }

        TestContext.Current.SendDiagnosticMessage(report.ToString());
        if (Environment.GetEnvironmentVariable("ARCHIVEX_PERF_OUT") is { Length: > 0 } output)
        {
            await File.AppendAllTextAsync(output, report.ToString(), Ct);
        }
    }

    private static async Task WriteHdAsync(string path, TimeSpan length)
    {
        var composition = new MediaComposition();
        composition.Clips.Add(MediaClip.CreateFromColor(SyntheticVideo.Teal, length / 2));
        composition.Clips.Add(MediaClip.CreateFromColor(Windows.UI.Color.FromArgb(255, 200, 80, 40), length / 2));
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Audio = null;
        File.WriteAllBytes(path, []);
        try
        {
            var result = await composition.RenderToFileAsync(await StorageFile.GetFileFromPathAsync(path), MediaTrimmingPreference.Precise, profile);
            if (result != Windows.Media.Transcoding.TranscodeFailureReason.None)
            {
                Assert.Skip($"This machine cannot encode a test video ({result}).");
            }
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            Assert.Skip($"This machine cannot encode a test video: 0x{ex.HResult:X8}.");
        }
    }
}
