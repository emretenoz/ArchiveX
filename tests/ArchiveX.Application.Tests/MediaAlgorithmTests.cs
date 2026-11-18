using ArchiveX.Application.Media;

namespace ArchiveX.Application.Tests;

/// <summary>Phase 13 fingerprint and grouping algorithms (ADR-093, ADR-095), on generated luma values only.</summary>
public class MediaAlgorithmTests
{
    private static byte[] Pattern(int seed, int noise = 0)
    {
        // 4×4 blocks of random brightness: strong low-frequency structure, like the coarse layout of a photo.
        var rng = new Random(seed);
        var blocks = Enumerable.Range(0, 16).Select(_ => rng.Next(20, 236)).ToArray();
        var luma = new byte[32 * 32];
        var noiseRng = new Random(seed * 31 + noise);
        for (var y = 0; y < 32; y++)
        {
            for (var x = 0; x < 32; x++)
            {
                double v = blocks[(y / 8) * 4 + x / 8];
                luma[y * 32 + x] = (byte)Math.Clamp(v + (noise == 0 ? 0 : noiseRng.Next(-noise, noise + 1)), 0, 255);
            }
        }

        return luma;
    }

    [Fact]
    public void Fingerprints_are_deterministic_and_robust_to_small_noise()
    {
        var first = PerceptualHash.Compute(Pattern(1))!.Value;
        Assert.Equal(first, PerceptualHash.Compute(Pattern(1))!.Value);
        var noisy = PerceptualHash.Compute(Pattern(1, noise: 4))!.Value;
        Assert.True(PerceptualHash.AreSimilar(first.Perceptual, noisy.Perceptual, first.Difference, noisy.Difference));
        var other = PerceptualHash.Compute(Pattern(2))!.Value;
        Assert.False(PerceptualHash.AreSimilar(first.Perceptual, other.Perceptual, first.Difference, other.Difference));
    }

    [Fact]
    public void Flat_pictures_get_no_fingerprint_and_wrong_sizes_are_refused()
    {
        Assert.Null(PerceptualHash.Compute(Enumerable.Repeat((byte)90, 1024).ToArray()));
        Assert.Throws<ArgumentException>(() => PerceptualHash.Compute(new byte[100]));
    }

    [Fact]
    public void Band_neighbours_cover_every_value_within_distance_two()
    {
        var neighbours = PerceptualHash.BandNeighbors(0xA5A5);
        Assert.Equal(137, neighbours.Length);
        Assert.Equal(137, neighbours.Distinct().Count());
        Assert.All(neighbours, n => Assert.True(System.Numerics.BitOperations.PopCount((uint)(n ^ 0xA5A5)) <= 2));
    }

    [Fact]
    public void Stored_form_round_trips_every_bit()
    {
        foreach (var h in new[] { 0UL, ulong.MaxValue, 0x8000_0000_0000_0001UL })
        {
            Assert.Equal(h, PerceptualHash.FromStored(PerceptualHash.ToStored(h)));
        }
    }

    [Fact]
    public void Band_lookup_finds_every_pair_within_the_indexed_distance()
    {
        // Pigeonhole: hashes within 11 bits share at least one 16-bit band within 2 bits.
        var rng = new Random(7);
        for (var trial = 0; trial < 2000; trial++)
        {
            var a = (ulong)rng.NextInt64();
            var b = a;
            foreach (var bit in Enumerable.Range(0, 64).OrderBy(_ => rng.Next()).Take(rng.Next(0, PerceptualHash.MaxIndexedDistance + 1)))
            {
                b ^= 1UL << bit;
            }

            Assert.Contains(Enumerable.Range(0, 4), band => PerceptualHash.BandNeighbors(PerceptualHash.Band(a, band)).Contains(PerceptualHash.Band(b, band)));
        }
    }

    [Fact]
    public void Visual_groups_are_connected_components_with_the_smallest_row_as_value()
    {
        var p = PerceptualHash.Compute(Pattern(10))!.Value;
        var near = p.Perceptual ^ 0b111; // 3 bits apart
        var far = PerceptualHash.Compute(Pattern(11))!.Value;
        MediaGroupInput[] inputs =
        [
            new(5, p.Perceptual, null, null, null),
            new(9, near, null, null, null),
            new(12, far.Perceptual, null, null, null),
            new(20, null, null, null, null),
        ];

        var groups = MediaGrouping.VisualGroups(inputs, TestContext.Current.CancellationToken);

        Assert.Equal(new Dictionary<long, long> { [5] = 5, [9] = 5 }, groups);
    }

    [Fact]
    public void Bursts_need_the_same_camera_and_gaps_of_at_most_two_seconds()
    {
        const long t = 1_700_000_000_000;
        MediaGroupInput[] inputs =
        [
            new(1, null, null, "CAM A", t),
            new(2, null, null, "CAM A", t + 1500),
            new(3, null, null, "CAM A", t + 3400), // chained: 1.9 s after the previous
            new(4, null, null, "CAM A", t + 60_000),
            new(5, null, null, "CAM B", t + 500),
            new(6, null, null, null, t + 100),
        ];

        var bursts = MediaGrouping.BurstGroups(inputs);

        Assert.Equal(new Dictionary<long, long> { [1] = 1, [2] = 1, [3] = 1 }, bursts);
    }

    [Fact]
    public void Only_changed_group_values_are_written()
    {
        const long t = 1_700_000_000_000;
        MediaGroupInput[] inputs = [new(1, null, null, "C", t), new(2, null, null, "C", t + 1000)];
        var current = new Dictionary<long, (long? Visual, long? Burst)> { [1] = (null, 1), [7] = (7, null) };

        var changes = MediaGrouping.Compute(inputs, current, TestContext.Current.CancellationToken);

        Assert.Equal([new MediaGroupChange(2, null, 1), new MediaGroupChange(7, null, null)], changes);
    }

    [Fact]
    public void Clean_text_removes_controls_stops_at_nul_and_clips()
    {
        Assert.Null(MediaLimits.CleanText("   "));
        Assert.Equal("a b", MediaLimits.CleanText("a\u0001b"));
        Assert.Equal("ab", MediaLimits.CleanText("ab\0cd"));
        Assert.Equal(MediaLimits.MaxTextLength, MediaLimits.CleanText(new string('x', 1000))!.Length);
        var surrogate = new string('x', MediaLimits.MaxTextLength - 1) + "😀";
        Assert.False(char.IsHighSurrogate(MediaLimits.CleanText(surrogate)![^1]));
    }
}
