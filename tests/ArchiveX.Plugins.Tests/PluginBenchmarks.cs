using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Performance;
using ArchiveX.Plugin;
using ArchiveX.Tests.Support;

namespace ArchiveX.Plugins.Tests;

/// <summary>
/// Phase 17 measurements (opt-in, ARCHIVEX_BENCH=1; 500k/1M with ARCHIVEX_STRESS=1): discovery and start-up recovery with no, many
/// disabled, invalid and enabled plugins; manifest parsing and package inspection; host start (cold and warm), IPC round trip, disable
/// latency, recovery after a crash, host memory; classifier and exporter throughput on the Phase 8 synthetic catalogs, the label
/// queries, and an ordinary catalog page before and after a run (plugin data must not slow the catalog).
/// </summary>
[Collection(PluginProcessGroup.Name)]
[Trait("Category", "Benchmark")]
public sealed partial class PluginBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> Sizes() => [.. Bench.Sizes()];

    [GeneratedRegex("\"id\": \"[^\"]+\"")]
    private static partial Regex IdField();

    private static void Title(string title)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // numbers in the tables are invariant
        Bench.Line(string.Empty);
        Bench.Line("### " + title);
        Bench.Line(string.Empty);
        Bench.Line(Bench.Placement());
        Bench.Line(string.Empty);
    }

    private static void Row(string catalog, string scenario, double ms, string result) =>
        Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {catalog} | {scenario} | {ms:F1} | {result} |"));

    private static (double P50, double P95, double Max) Percentiles(List<double> samples)
    {
        samples.Sort();
        return (samples[samples.Count / 2], samples[(int)Math.Min(samples.Count - 1, Math.Ceiling(samples.Count * 0.95) - 1)], samples[^1]);
    }

    [Fact]
    public async Task Plugin_platform_costs()
    {
        Bench.SkipUnlessEnabled();
        Title($"Plugins — platform ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        Bench.Line("| Catalog | Scenario | ms | Result |");
        Bench.Line("|---|---|---:|---|");
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(50);

        // Discovery/start-up with nothing installed.
        var watch = Stopwatch.StartNew();
        await lab.Plugins.RecoverAsync(Ct);
        var none = await lab.Plugins.ListAsync(Ct);
        Row("—", "start-up recovery + discovery, no plugins", watch.Elapsed.TotalMilliseconds, $"{none.Count} plugins");

        // Manifest parsing and package inspection (static, no code runs).
        var manifest = await File.ReadAllBytesAsync(Path.Combine(ManifestTests.RepositoryRoot(), "samples", "ArchiveX.Sample.MetadataClassifier", "archivex-plugin.json"), Ct);
        watch.Restart();
        for (var i = 0; i < 10_000; i++)
        {
            Assert.True(PluginManifestParser.Parse(manifest).IsValid);
        }

        Row("—", "manifest parse + validate (×10,000)", watch.Elapsed.TotalMilliseconds, $"{watch.Elapsed.TotalMilliseconds * 1000 / 10_000:F1} µs each");
        watch.Restart();
        for (var i = 0; i < 100; i++)
        {
            _ = PluginPackage.Inspect(PluginLab.ClassifierPackage, Ct);
        }

        Row("—", "package inspection with per-file SHA-256 (×100)", watch.Elapsed.TotalMilliseconds, $"{watch.Elapsed.TotalMilliseconds / 100:F2} ms each");

        // 20 disabled plugins (distinct ids from repacked packages), 5 broken registry entries.
        for (var i = 0; i < 20; i++)
        {
            var id = $"bench.disabled-{i:D2}";
            lab.Track(id);
            await lab.InstallAsync(lab.Repack(PluginLab.ClassifierPackage, m => IdField().Replace(m, $"\"id\": \"{id}\"", 1)));
        }

        var store = lab.Library.Get<IPluginRegistryStore>();
        var registry = await store.LoadAsync(Ct);
        for (var i = 0; i < 5; i++)
        {
            registry = registry.With(registry.Plugins[i] with { Id = $"bench.invalid-{i}", ManifestJson = "{ not a manifest" });
        }

        await store.SaveAsync(registry, Ct);
        await lab.RestartAsync();
        watch.Restart();
        await lab.Plugins.RecoverAsync(Ct);
        var many = await lab.Plugins.ListAsync(Ct);
        Row("—", "start-up recovery + discovery, 20 disabled + 5 invalid", watch.Elapsed.TotalMilliseconds,
            $"{many.Count} listed, {many.Count(p => p.Status == PluginStatus.Invalid)} invalid; no host started");

        // Host start: the first one copies the host binaries into plugins\runtime; later ones reuse them.
        await lab.InstallAsync(PluginLab.ClassifierPackage);
        watch.Restart();
        await lab.EnableAsync(PluginLab.ClassifierId, PluginPermissions.ReadItems, PluginPermissions.WriteLabels);
        Row("—", "enable (integrity check + first host start + initialize + shutdown)", watch.Elapsed.TotalMilliseconds, "cold: includes the runtime copy");
        var starts = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            watch.Restart();
            await using var s = await lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct);
            starts.Add(watch.Elapsed.TotalMilliseconds);
        }

        var (sp50, sp95, smax) = Percentiles(starts);
        Row("—", "session start (verify files, AppContainer start, Hello, Initialize), ×10", sp50, $"p50 {sp50:F0} ms, p95 {sp95:F0} ms, max {smax:F0} ms");

        // IPC round trip with 1 and 500 items.
        var page1 = await lab.PluginCatalog.ReadItemsAsync(PluginItemScope.All, null, 1, false, Ct);
        await using (var session = await lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct))
        {
            var rtt = new List<double>();
            for (var i = 0; i < 200; i++)
            {
                watch.Restart();
                _ = await session.ClassifyAsync(page1, Ct);
                rtt.Add(watch.Elapsed.TotalMilliseconds);
            }

            var (p50, p95, max) = Percentiles(rtt);
            Row("—", "classify round trip, 1 item (×200)", p50, $"p50 {p50:F2} ms, p95 {p95:F2} ms, max {max:F2} ms");
            var big = Enumerable.Range(0, ClassifierLimits.MaxItemsPerRequest).Select(i => page1[0] with { Id = Guid.NewGuid(), Name = "item-" + i }).ToArray();
            rtt.Clear();
            for (var i = 0; i < 50; i++)
            {
                watch.Restart();
                _ = await session.ClassifyAsync(big, Ct);
                rtt.Add(watch.Elapsed.TotalMilliseconds);
            }

            (p50, p95, max) = Percentiles(rtt);
            using var hostProcess = Process.GetProcessById(session.ProcessId!.Value);
            hostProcess.Refresh();
            Row("—", "classify round trip, 500 items (×50)", p50,
                $"p50 {p50:F1} ms, p95 {p95:F1} ms, max {max:F1} ms; host peak working set {hostProcess.PeakWorkingSet64 / (1024 * 1024)} MiB");

            // Disable latency: from the call to the host process having exited.
            watch.Restart();
            await lab.Plugins.DisableAsync(PluginLab.ClassifierId, Ct);
            Assert.True(hostProcess.WaitForExit(10_000));
            Row("—", "disable while a session is open → host exited", watch.Elapsed.TotalMilliseconds, string.Empty);
        }

        // Recovery after a crash: the fault plugin crashes; the next session starts a fresh host.
        await lab.InstallFaultAsync("crash");
        _ = await lab.ClassifyAsync(PluginLab.FaultId);
        await lab.SetModeAsync("ok");
        watch.Restart();
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
        Row("—", "first successful run after a host crash (50 items, job end to end)", watch.Elapsed.TotalMilliseconds, "fresh host, no restart storm");
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Plugin_extensions_at_scale(int items)
    {
        Bench.SkipUnlessEnabled();
        Bench.CurrentItems = items;
        var label = Bench.Size(items);
        Title($"Plugins — {label} items ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        Bench.Line("| Catalog | Scenario | ms | Result |");
        Bench.Line("|---|---|---:|---|");
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var lab = await PluginLab.CreateAsync(dir, ownsDirectory: true, PluginDeadlines.Default);
        var catalog = lab.Library.Catalog;
        var query = new ItemQuery { PageSize = 100 };

        var watch = Stopwatch.StartNew();
        _ = await catalog.QueryItemsAsync(query, Ct);
        var before = watch.Elapsed.TotalMilliseconds;
        Row(label, "catalog first page (100), before any plugin data", before, string.Empty);

        await lab.InstallAndEnableClassifierAsync(PluginPermissions.ReadTags);
        var heap = GC.GetTotalMemory(true) / (1024 * 1024);
        watch.Restart();
        var job = await lab.ClassifyAsync(PluginLab.ClassifierId, timeout: TimeSpan.FromHours(2));
        watch.Stop();
        Assert.Equal(JobState.Completed, job.State);
        Row(label, "classifier run (pages of 500, tags granted, labels stored)", watch.Elapsed.TotalMilliseconds,
            $"{items / watch.Elapsed.TotalSeconds:N0} items/s; test process peak WS {Bench.PeakWorkingSetMiB()} MiB, heap {heap}→{GC.GetTotalMemory(true) / (1024 * 1024)} MiB");

        watch.Restart();
        var (labeled, top) = await lab.PluginCatalog.ReadLabelSummaryAsync(PluginLab.ClassifierId, 12, Ct);
        Row(label, "label summary (items + top 12)", watch.Elapsed.TotalMilliseconds, $"{labeled:N0} items, {top.Count} labels");
        var some = (await lab.PluginCatalog.ReadItemsAsync(PluginItemScope.All, null, 1, false, Ct))[0];
        watch.Restart();
        var itemLabels = await lab.PluginCatalog.ReadItemLabelsAsync(some.Id, Ct);
        Row(label, "labels of one item", watch.Elapsed.TotalMilliseconds, $"{itemLabels.Count} labels");

        watch.Restart();
        _ = await catalog.QueryItemsAsync(query, Ct);
        Row(label, "catalog first page (100), after the run", watch.Elapsed.TotalMilliseconds, string.Empty);

        await lab.InstallAsync(PluginLab.ExporterPackage);
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport, PluginPermissions.ReadTags);
        var destination = dir.Combine("export.csv");
        watch.Restart();
        var export = await lab.Library.Get<PluginExportService>().ExportAsync(PluginLab.ExporterId, PluginItemScope.All, destination, null, Ct);
        watch.Stop();
        Row(label, "CSV export through the exporter plugin (tags granted)", watch.Elapsed.TotalMilliseconds,
            $"{export.Items:N0} items, {export.Bytes / (1024 * 1024):N0} MiB, {export.Items / watch.Elapsed.TotalSeconds:N0} items/s");
    }
}
