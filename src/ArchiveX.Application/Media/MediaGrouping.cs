namespace ArchiveX.Application.Media;

/// <summary>
/// Media grouping (Phase 13, ADR-095), deterministic and computed from recorded facts only:
/// <list type="bullet">
/// <item><b>Visually similar</b> — connected components of pictures whose fingerprints satisfy
/// <see cref="PerceptualHash.AreSimilar"/>. Candidate pairs come from the four 16-bit pHash bands (radius 2), which finds every
/// pair within <see cref="PerceptualHash.MaxIndexedDistance"/>.</item>
/// <item><b>Bursts</b> — pictures from the same camera (make and model) whose camera-clock capture times follow each other with a
/// gap of at most <see cref="BurstGap"/>.</item>
/// </list>
/// A group needs at least two members; its value is the smallest row number among them (stable while the members stay).
/// </summary>
public static class MediaGrouping
{
    public static TimeSpan BurstGap { get; } = TimeSpan.FromSeconds(2);

    /// <summary>Visual groups are not computed above this many fingerprints (memory and time bound).</summary>
    public const int MaxFingerprints = 2_000_000;

    /// <summary>At most this many members of one band bucket are compared with a new picture (bounded work on skewed data).</summary>
    public const int MaxBucketComparisons = 256;

    public static IReadOnlyList<MediaGroupChange> Compute(
        IReadOnlyList<MediaGroupInput> inputs, IReadOnlyDictionary<long, (long? Visual, long? Burst)> current, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(current);
        var visual = VisualGroups(inputs, cancellationToken);
        var bursts = BurstGroups(inputs);

        var changes = new List<MediaGroupChange>();
        var rows = new HashSet<long>(current.Keys);
        rows.UnionWith(visual.Keys);
        rows.UnionWith(bursts.Keys);
        foreach (var row in rows.Order())
        {
            long? v = visual.TryGetValue(row, out var vg) ? vg : null;
            long? b = bursts.TryGetValue(row, out var bg) ? bg : null;
            current.TryGetValue(row, out var now);
            if (now.Visual != v || now.Burst != b)
            {
                changes.Add(new MediaGroupChange(row, v, b));
            }
        }

        return changes;
    }

    /// <summary>Row → group value for every picture in a visual group of two or more.</summary>
    public static Dictionary<long, long> VisualGroups(IReadOnlyList<MediaGroupInput> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var items = inputs.Where(i => i.PerceptualHash is not null).OrderBy(i => i.Row).ToArray();
        var result = new Dictionary<long, long>();
        if (items.Length < 2 || items.Length > MaxFingerprints)
        {
            return result;
        }

        var n = items.Length;
        var p = new ulong[n];
        var d = new ulong[n];
        var hasD = new bool[n];
        for (var i = 0; i < n; i++)
        {
            p[i] = items[i].PerceptualHash!.Value;
            hasD[i] = items[i].DifferenceHash is not null;
            d[i] = items[i].DifferenceHash ?? 0;
        }

        // Four 16-bit band indexes in compressed form: for each band value, the members in ascending index order.
        var starts = new int[4][];
        var members = new int[4][];
        for (var b = 0; b < 4; b++)
        {
            var count = new int[65537];
            for (var i = 0; i < n; i++)
            {
                count[PerceptualHash.Band(p[i], b) + 1]++;
            }

            for (var v = 0; v < 65536; v++)
            {
                count[v + 1] += count[v];
            }

            var fill = (int[])count.Clone();
            var list = new int[n];
            for (var i = 0; i < n; i++)
            {
                list[fill[PerceptualHash.Band(p[i], b)]++] = i;
            }

            starts[b] = count;
            members[b] = list;
        }

        var parent = new int[n];
        for (var i = 0; i < n; i++)
        {
            parent[i] = i;
        }

        var probes = new int[137];
        for (var i = 0; i < n; i++)
        {
            if ((i & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var hash = p[i];
            for (var b = 0; b < 4; b++)
            {
                FillNeighbors(PerceptualHash.Band(hash, b), probes);
                var bandStarts = starts[b];
                var bandMembers = members[b];
                foreach (var value in probes)
                {
                    // Only earlier pictures (j < i): each pair is examined once. A crowded band value (many pictures sharing it, e.g.
                    // near-black frames) is compared with its newest earlier members only — bounded work; pairs beyond the cap may be
                    // missed (documented).
                    var lo = bandStarts[value];
                    var hi = LowerBound(bandMembers, lo, bandStarts[value + 1], i);
                    for (var k = hi - 1; k >= lo && k >= hi - MaxBucketComparisons; k--)
                    {
                        var j = bandMembers[k];
                        if (System.Numerics.BitOperations.PopCount(hash ^ p[j]) <= PerceptualHash.SimilarPerceptualDistance
                            && (!hasD[i] || !hasD[j] || System.Numerics.BitOperations.PopCount(d[i] ^ d[j]) <= PerceptualHash.SimilarDifferenceDistance))
                        {
                            Union(parent, i, j);
                        }
                    }
                }
            }
        }

        // Group value = smallest row of the component (items are sorted by row, so the smallest index).
        var smallest = new int[n];
        var sizes = new int[n];
        Array.Fill(smallest, int.MaxValue);
        for (var i = 0; i < n; i++)
        {
            var root = Find(parent, i);
            sizes[root]++;
            smallest[root] = Math.Min(smallest[root], i);
        }

        for (var i = 0; i < n; i++)
        {
            var root = Find(parent, i);
            if (sizes[root] >= 2)
            {
                result[items[i].Row] = items[smallest[root]].Row;
            }
        }

        return result;
    }

    private static void FillNeighbors(int value, int[] target)
    {
        var k = 0;
        target[k++] = value;
        for (var a = 0; a < 16; a++)
        {
            target[k++] = value ^ (1 << a);
        }

        for (var a = 0; a < 16; a++)
        {
            for (var c = a + 1; c < 16; c++)
            {
                target[k++] = value ^ (1 << a) ^ (1 << c);
            }
        }
    }

    /// <summary>First position in <paramref name="list"/>[lo, hi) whose value is ≥ <paramref name="value"/> (the list is ascending).</summary>
    private static int LowerBound(int[] list, int lo, int hi, int value)
    {
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (list[mid] < value)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>Row → burst value for every picture in a burst of two or more.</summary>
    public static Dictionary<long, long> BurstGroups(IReadOnlyList<MediaGroupInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var result = new Dictionary<long, long>();
        var gap = (long)BurstGap.TotalMilliseconds;
        var ordered = inputs
            .Where(i => !string.IsNullOrEmpty(i.Camera) && i.TakenLocalMs is not null)
            .OrderBy(i => i.Camera, StringComparer.Ordinal).ThenBy(i => i.TakenLocalMs).ThenBy(i => i.Row)
            .ToArray();
        var start = 0;
        for (var i = 1; i <= ordered.Length; i++)
        {
            var continues = i < ordered.Length
                && string.Equals(ordered[i].Camera, ordered[i - 1].Camera, StringComparison.Ordinal)
                && ordered[i].TakenLocalMs!.Value - ordered[i - 1].TakenLocalMs!.Value <= gap;
            if (continues)
            {
                continue;
            }

            if (i - start >= 2)
            {
                var value = ordered[start..i].Min(m => m.Row);
                for (var k = start; k < i; k++)
                {
                    result[ordered[k].Row] = value;
                }
            }

            start = i;
        }

        return result;
    }

    private static int Find(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }

    private static void Union(int[] parent, int a, int b)
    {
        var ra = Find(parent, a);
        var rb = Find(parent, b);
        if (ra != rb)
        {
            parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }
    }
}
