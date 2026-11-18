using System.Globalization;
using System.Text;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 13 acceptance criterion: "Perceptual-hash similarity is deterministic; detection rate and false positives on a synthetic
/// transformed-image set (resize, recompress, crop) are measured and documented". Every picture goes through the production
/// analyzer (WIC decode → 32×32 luma → pHash/dHash). The ordinary run uses 24 base pictures; ARCHIVEX_BENCH=1 uses 120 and writes
/// the table to ARCHIVEX_PERF_OUT (docs/MEDIA_INTELLIGENCE.md).
/// </summary>
public class MediaSimilarityMeasurements
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly MediaAnalyzer Analyzer = new(PreviewLimits.Default);

    private static readonly (string Name, double Scale, double Crop, float Quality)[] Transforms =
    [
        ("resize 50 %", 0.5, 0, 0.9f),
        ("resize 25 %", 0.25, 0, 0.9f),
        ("recompress q=0.5", 1, 0, 0.5f),
        ("recompress q=0.2", 1, 0, 0.2f),
        ("resize 50 % + q=0.5", 0.5, 0, 0.5f),
        ("crop 5 % (centre)", 1, 0.05, 0.9f),
        ("crop 10 % (centre)", 1, 0.10, 0.9f),
        ("crop 20 % (centre)", 1, 0.20, 0.9f),
    ];

    private static async Task<(ulong P, ulong? D)> FingerprintAsync(TestDirectory dir, string name, byte[] bytes)
    {
        var source = TestSources.For(Synthetic.Write(dir.Combine(name), bytes), StorageKind.Referenced);
        var a = await Analyzer.AnalyzeAsync(source, await TestSources.TypeOfAsync(source), Ct);
        Assert.NotNull(a.PerceptualHash);
        return (a.PerceptualHash!.Value, a.DifferenceHash);
    }

    [Fact]
    public async Task Fingerprints_are_deterministic()
    {
        using var dir = new TestDirectory();
        var bytes = await PhotoFixtures.JpegAsync(seed: 5);
        var first = await FingerprintAsync(dir, "a.jpg", bytes);
        var second = await FingerprintAsync(dir, "b.jpg", bytes);
        var third = await FingerprintAsync(dir, "c.jpg", bytes);

        Assert.Equal(first, second);
        Assert.Equal(first, third);
    }

    [Fact]
    public async Task Transformed_copies_are_detected_and_unrelated_pictures_are_not()
    {
        var bench = Environment.GetEnvironmentVariable("ARCHIVEX_BENCH") == "1";
        var count = bench ? 120 : 24;
        using var dir = new TestDirectory();
        var bases = new List<(ulong P, ulong? D)>();
        var detected = new int[Transforms.Length];
        var maxDistance = new int[Transforms.Length];
        var sumDistance = new long[Transforms.Length];
        for (var seed = 0; seed < count; seed++)
        {
            var original = await PhotoFixtures.JpegAsync(seed + 1000);
            var f = await FingerprintAsync(dir, $"base{seed}.jpg", original);
            bases.Add(f);
            for (var t = 0; t < Transforms.Length; t++)
            {
                var (_, scale, crop, quality) = Transforms[t];
                var g = await FingerprintAsync(dir, $"t{seed}-{t}.jpg", await PhotoFixtures.TransformAsync(original, scale, crop, quality));
                var distance = PerceptualHash.Distance(f.P, g.P);
                sumDistance[t] += distance;
                maxDistance[t] = Math.Max(maxDistance[t], distance);
                if (PerceptualHash.AreSimilar(f.P, g.P, f.D, g.D))
                {
                    detected[t]++;
                }
            }
        }

        var pairs = 0;
        var falsePositives = 0;
        var minUnrelated = 64;
        for (var i = 0; i < bases.Count; i++)
        {
            for (var j = i + 1; j < bases.Count; j++)
            {
                pairs++;
                minUnrelated = Math.Min(minUnrelated, PerceptualHash.Distance(bases[i].P, bases[j].P));
                if (PerceptualHash.AreSimilar(bases[i].P, bases[j].P, bases[i].D, bases[j].D))
                {
                    falsePositives++;
                }
            }
        }

        var c = CultureInfo.InvariantCulture;
        var report = new StringBuilder();
        report.AppendLine(c, $"Visual similarity on {count} synthetic 640×480 JPEG pictures (rule: pHash ≤ {PerceptualHash.SimilarPerceptualDistance} and dHash ≤ {PerceptualHash.SimilarDifferenceDistance})");
        report.AppendLine("| Transformation | Detected | Mean pHash distance | Max pHash distance |");
        report.AppendLine("|---|---|---|---|");
        for (var t = 0; t < Transforms.Length; t++)
        {
            report.AppendLine(c, $"| {Transforms[t].Name} | {detected[t]}/{count} ({100.0 * detected[t] / count:0.#} %) | {sumDistance[t] / (double)count:0.0} | {maxDistance[t]} |");
        }

        report.AppendLine(c, $"| unrelated pairs | {falsePositives}/{pairs} false positives ({100.0 * falsePositives / pairs:0.##} %) | | min distance {minUnrelated} |");
        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("ARCHIVEX_PERF_OUT") is { Length: > 0 } output)
        {
            File.AppendAllText(output, report + Environment.NewLine);
        }

        // Acceptance (docs/MEDIA_INTELLIGENCE.md): resizing and recompression are found; unrelated pictures are not matched.
        for (var t = 0; t < 5; t++)
        {
            Assert.True(detected[t] >= count * 0.95, $"{Transforms[t].Name}: {detected[t]}/{count}\n{report}");
        }

        Assert.True(falsePositives <= pairs * 0.005, $"false positives {falsePositives}/{pairs}\n{report}");
    }
}
