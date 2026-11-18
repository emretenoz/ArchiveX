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

        var parent = new int[items.Length];
        for (var i = 0; i < parent.Length; i++)
        {
            parent[i] = i;
        }

        var buckets = new Dictionary<int, List<int>>[4];
        for (var b = 0; b < 4; b++)
        {
            buckets[b] = [];
        }

        for (var i = 0; i < items.Length; i++)
        {
            if ((i & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var hash = items[i].PerceptualHash!.Value;
            for (var b = 0; b < 4; b++)
            {
                foreach (var probe in PerceptualHash.BandNeighbors(PerceptualHash.Band(hash, b)))
                {
                    if (!buckets[b].TryGetValue(probe, out var members))
                    {
                        continue;
                    }

                    foreach (var j in members)
                    {
                        if (Find(parent, i) != Find(parent, j)
                            && PerceptualHash.AreSimilar(hash, items[j].PerceptualHash!.Value, items[i].DifferenceHash, items[j].DifferenceHash))
                        {
                            Union(parent, i, j);
                        }
                    }
                }
            }

            for (var b = 0; b < 4; b++)
            {
                var band = PerceptualHash.Band(hash, b);
                if (!buckets[b].TryGetValue(band, out var list))
                {
                    buckets[b][band] = list = [];
                }

                list.Add(i);
            }
        }

        // Group value = smallest row of the component (items are sorted by row, so the smallest index).
        var smallest = new Dictionary<int, int>();
        var sizes = new Dictionary<int, int>();
        for (var i = 0; i < items.Length; i++)
        {
            var root = Find(parent, i);
            sizes[root] = sizes.GetValueOrDefault(root) + 1;
            if (!smallest.TryGetValue(root, out var s) || i < s)
            {
                smallest[root] = i;
            }
        }

        for (var i = 0; i < items.Length; i++)
        {
            var root = Find(parent, i);
            if (sizes[root] >= 2)
            {
                result[items[i].Row] = items[smallest[root]].Row;
            }
        }

        return result;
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
