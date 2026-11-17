using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Minimal measurement helper for the Phase 8 benchmark suite: wall-clock latency (p50/p95/max over repetitions),
/// managed allocations per operation (process-wide, so thread-pool work done by SqliteExecutor is included) and the
/// process peak working set. Results are appended as Markdown table rows to the file named by ARCHIVEX_PERF_OUT.
/// </summary>
internal static class Bench
{
    private static readonly Lock Gate = new();

    /// <summary>Benchmarks run only when ARCHIVEX_BENCH=1 (or ARCHIVEX_STRESS=1). Ordinary test runs skip them.</summary>
    public static bool Enabled =>
        Environment.GetEnvironmentVariable("ARCHIVEX_BENCH") == "1" || Stress;

    /// <summary>Catalog size of the run in progress (for <see cref="Skipped"/>).</summary>
    public static int? CurrentItems { get; set; }

    public static bool Stress => Environment.GetEnvironmentVariable("ARCHIVEX_STRESS") == "1";

    /// <summary>Catalog sizes: ARCHIVEX_BENCH_SIZES (comma separated) or 10k/100k, plus 500k/1M with ARCHIVEX_STRESS=1.</summary>
    public static int[] Sizes()
    {
        if (Environment.GetEnvironmentVariable("ARCHIVEX_BENCH_SIZES") is { Length: > 0 } list)
        {
            return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture)).ToArray();
        }

        return Stress ? [10_000, 100_000, 500_000, 1_000_000] : [10_000, 100_000];
    }

    public static void SkipUnlessEnabled()
    {
        if (!Enabled)
        {
            Assert.Skip("Benchmark: set ARCHIVEX_BENCH=1 (and ARCHIVEX_STRESS=1 for 500k/1M) to run. See docs/PERFORMANCE.md.");
        }
    }

    public static void Line(string text)
    {
        lock (Gate)
        {
            TestContext.Current.SendDiagnosticMessage(text);
            if (Environment.GetEnvironmentVariable("ARCHIVEX_PERF_OUT") is { Length: > 0 } path)
            {
                File.AppendAllText(path, text + Environment.NewLine, Encoding.UTF8);
            }
        }
    }

    public static void Header(string title)
    {
        Line(string.Empty);
        Line($"### {title}");
        Line(string.Empty);
        Line(Placement());
        Line(string.Empty);
        Line("| Catalog | Scenario | p50 ms | p95 ms | max ms | alloc/op KiB | Result |");
        Line("|---:|---|---:|---:|---:|---:|---|");
    }

    /// <summary>
    /// Where the measuring process may run (Phase 11 finding, docs/PERFORMANCE.md §14.4): on hybrid CPUs Windows may schedule a
    /// background process's threads on efficiency cores, which made CPU-bound queries about twice as slow. Recorded with every
    /// table so results from different runs can be compared; pin with <c>start /affinity</c> for comparable numbers.
    /// </summary>
    public static string Placement()
    {
        using var p = Process.GetCurrentProcess();
        return string.Create(CultureInfo.InvariantCulture,
            $"Process affinity 0x{(long)p.ProcessorAffinity:X} ({Environment.ProcessorCount} logical CPUs), priority {p.PriorityClass}.");
    }


    public static long PeakWorkingSetMiB()
    {
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return p.PeakWorkingSet64 / (1024 * 1024);
    }

    public static long ManagedHeapMiB() => GC.GetTotalMemory(false) / (1024 * 1024);

    /// <summary>
    /// ARCHIVEX_BENCH_SKIP: "scenario-substring@minimumCatalogLabelSize" entries separated by ';' (for example
    /// "referenced folder@100000"), used to record a baseline when one scenario is too slow to finish at large sizes.
    /// </summary>
    public static bool Skipped(string scenario, int items)
    {
        if (Environment.GetEnvironmentVariable("ARCHIVEX_BENCH_SKIP") is not { Length: > 0 } list)
        {
            return false;
        }

        foreach (var entry in list.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('@');
            var min = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
            if (items >= min && scenario.Contains(parts[0], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Runs <paramref name="op"/> warm-up + <paramref name="reps"/> times and records one table row.</summary>
    public static async Task<Stats> MeasureAsync(string catalog, string scenario, int reps, Func<int, Task<string?>> op, int warmup = 1)
    {
        if (CurrentItems is { } items && Skipped(scenario, items))
        {
            Line($"| {catalog} | {scenario} | — | — | — | — | skipped (ARCHIVEX_BENCH_SKIP) |");
            return default;
        }

        string? result = null;
        for (var i = 0; i < warmup; i++)
        {
            result = await op(i);
        }

        var times = new List<double>(reps);
        var allocBefore = GC.GetTotalAllocatedBytes(false);
        for (var i = 0; i < reps; i++)
        {
            var watch = Stopwatch.StartNew();
            result = await op(i + warmup);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        var alloc = (GC.GetTotalAllocatedBytes(false) - allocBefore) / (double)Math.Max(1, reps) / 1024;
        var stats = new Stats(Percentile(times, 0.50), Percentile(times, 0.95), times.Max(), alloc);
        Line(string.Create(CultureInfo.InvariantCulture,
            $"| {catalog} | {scenario} | {stats.P50:0.0} | {stats.P95:0.0} | {stats.Max:0.0} | {stats.AllocKiB:0} | {result} |"));
        return stats;
    }

    public static Task<Stats> MeasureAsync(string catalog, string scenario, int reps, Func<Task<string?>> op, int warmup = 1) =>
        MeasureAsync(catalog, scenario, reps, _ => op(), warmup);

    public static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToArray();
        var rank = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }

    public static string Size(int items) => items >= 1_000_000 ? $"{items / 1_000_000}M" : $"{items / 1000}k";

    public readonly record struct Stats(double P50, double P95, double Max, double AllocKiB);
}
