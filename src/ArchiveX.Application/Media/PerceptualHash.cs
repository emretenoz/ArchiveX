using System.Numerics;

namespace ArchiveX.Application.Media;

/// <summary>
/// Deterministic picture fingerprints (Phase 13, ADR-093) computed from a 32×32 grayscale rendering of the oriented picture
/// (made by the decoder with a bounded, downsampled decode). Two classic, documented algorithms:
/// <list type="bullet">
/// <item><b>pHash</b> — 2-D DCT-II of the 32×32 luma; the 8×8 lowest frequencies are compared with their median (the DC term is
/// excluded from the median). Robust to resizing and recompression.</item>
/// <item><b>dHash</b> — the luma area-averaged to 9×8; each bit says whether a pixel is brighter than its right neighbour.</item>
/// </list>
/// Similarity is the Hamming distance (number of differing bits). A small distance is an estimate that two pictures look alike,
/// never proof of identical content. Pictures with almost no detail (flat colors) get no fingerprint: every flat picture would
/// otherwise look "similar" to every other.
/// </summary>
public static class PerceptualHash
{
    public const int Size = 32;

    /// <summary>
    /// Pictures whose luma standard deviation is below this (0–255 scale) have too little detail to fingerprint.
    /// </summary>
    public const double MinDetail = 2.0;

    /// <summary>Largest pHash distance treated as "visually similar" (measured, docs/MEDIA_INTELLIGENCE.md).</summary>
    public const int SimilarPerceptualDistance = 10;

    /// <summary>Largest dHash distance that must also hold (a second, independent check against chance pHash matches).</summary>
    public const int SimilarDifferenceDistance = 16;

    /// <summary>Band lookups find every pair within this pHash distance (4 bands of 16 bits, radius 2 each: pigeonhole).</summary>
    public const int MaxIndexedDistance = 11;

    private static readonly double[,] Cosines = BuildCosines();

    /// <summary>
    /// Fingerprints of a 32×32 luma image (row-major, 1024 bytes); null when the picture has too little detail.
    /// </summary>
    public static (ulong Difference, ulong Perceptual)? Compute(ReadOnlySpan<byte> luma)
    {
        if (luma.Length != Size * Size)
        {
            throw new ArgumentException("Expected 32×32 luma values.", nameof(luma));
        }

        if (Detail(luma) < MinDetail)
        {
            return null;
        }

        return (Difference(luma), Perceptual(luma));
    }

    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>The visual-similarity rule: both distances within their thresholds.</summary>
    public static bool AreSimilar(ulong perceptualA, ulong perceptualB, ulong? differenceA, ulong? differenceB) =>
        Distance(perceptualA, perceptualB) <= SimilarPerceptualDistance
        && (differenceA is not { } da || differenceB is not { } db || Distance(da, db) <= SimilarDifferenceDistance);

    /// <summary>0–1 likeness for display (1 = identical fingerprints), from the pHash distance.</summary>
    public static double Score(ulong perceptualA, ulong perceptualB) => 1.0 - Distance(perceptualA, perceptualB) / 64.0;

    /// <summary>Band <paramref name="index"/> (0–3) of a hash: 16 bits.</summary>
    public static int Band(ulong hash, int index) => (int)((hash >> (index * 16)) & 0xFFFF);

    /// <summary>Every 16-bit value within Hamming distance 2 of <paramref name="value"/> (137 values, the value itself first).</summary>
    public static int[] BandNeighbors(int value)
    {
        var result = new int[137];
        var n = 0;
        result[n++] = value;
        for (var i = 0; i < 16; i++)
        {
            result[n++] = value ^ (1 << i);
        }

        for (var i = 0; i < 16; i++)
        {
            for (var j = i + 1; j < 16; j++)
            {
                result[n++] = value ^ (1 << i) ^ (1 << j);
            }
        }

        return result;
    }

    /// <summary>Signed storage form (SQLite integers are signed 64-bit).</summary>
    public static long ToStored(ulong hash) => unchecked((long)hash);

    public static ulong FromStored(long stored) => unchecked((ulong)stored);

    private static double Detail(ReadOnlySpan<byte> luma)
    {
        double sum = 0, squares = 0;
        foreach (var v in luma)
        {
            sum += v;
            squares += v * (double)v;
        }

        var mean = sum / luma.Length;
        return Math.Sqrt(Math.Max(0, squares / luma.Length - mean * mean));
    }

    private static ulong Perceptual(ReadOnlySpan<byte> luma)
    {
        // Separable DCT-II, only the 8 lowest frequencies in each direction: rows first, then columns.
        Span<double> rows = stackalloc double[8 * Size];
        for (var y = 0; y < Size; y++)
        {
            for (var u = 0; u < 8; u++)
            {
                double s = 0;
                for (var x = 0; x < Size; x++)
                {
                    s += luma[y * Size + x] * Cosines[u, x];
                }

                rows[u * Size + y] = s;
            }
        }

        Span<double> coefficients = stackalloc double[64];
        for (var u = 0; u < 8; u++)
        {
            for (var v = 0; v < 8; v++)
            {
                double s = 0;
                for (var y = 0; y < Size; y++)
                {
                    s += rows[u * Size + y] * Cosines[v, y];
                }

                coefficients[v * 8 + u] = s;
            }
        }

        Span<double> sorted = stackalloc double[63];
        coefficients[1..].CopyTo(sorted);
        sorted.Sort();
        var median = sorted[31]; // 63 values: the middle one

        ulong hash = 0;
        for (var i = 0; i < 64; i++)
        {
            if (coefficients[i] > median)
            {
                hash |= 1UL << i;
            }
        }

        return hash;
    }

    private static ulong Difference(ReadOnlySpan<byte> luma)
    {
        Span<double> small = stackalloc double[9 * 8];
        AreaResample(luma, Size, Size, small, 9, 8);
        ulong hash = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                if (small[y * 9 + x] > small[y * 9 + x + 1])
                {
                    hash |= 1UL << bit;
                }

                bit++;
            }
        }

        return hash;
    }

    /// <summary>Box-filter resampling where each output pixel averages the exact (fractional) input area it covers.</summary>
    private static void AreaResample(ReadOnlySpan<byte> source, int sw, int sh, Span<double> target, int tw, int th)
    {
        var sx = (double)sw / tw;
        var sy = (double)sh / th;
        for (var ty = 0; ty < th; ty++)
        {
            var y0 = ty * sy;
            var y1 = y0 + sy;
            for (var tx = 0; tx < tw; tx++)
            {
                var x0 = tx * sx;
                var x1 = x0 + sx;
                double sum = 0, area = 0;
                for (var y = (int)Math.Floor(y0); y < Math.Ceiling(y1) && y < sh; y++)
                {
                    var wy = Math.Min(y + 1, y1) - Math.Max(y, y0);
                    for (var x = (int)Math.Floor(x0); x < Math.Ceiling(x1) && x < sw; x++)
                    {
                        var w = wy * (Math.Min(x + 1, x1) - Math.Max(x, x0));
                        sum += source[y * sw + x] * w;
                        area += w;
                    }
                }

                target[ty * tw + tx] = area > 0 ? sum / area : 0;
            }
        }
    }

    private static double[,] BuildCosines()
    {
        var table = new double[8, Size];
        for (var u = 0; u < 8; u++)
        {
            for (var x = 0; x < Size; x++)
            {
                table[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / (2 * Size));
            }
        }

        return table;
    }
}
