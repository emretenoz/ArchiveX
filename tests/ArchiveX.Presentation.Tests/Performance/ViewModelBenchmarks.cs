using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using ArchiveX.App.Navigation;
using ArchiveX.App.ViewModels;
using ArchiveX.Integration.Tests.Performance;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Performance;

/// <summary>
/// Phase 11 timings measured through the view models (what a page waits for), on the Phase 8 synthetic catalogs. Opt-in:
/// <c>ARCHIVEX_BENCH=1</c> with <c>ARCHIVEX_BENCH_SIZES=1000000</c> (or <c>ARCHIVEX_STRESS=1</c>); results go to
/// <c>ARCHIVEX_PERF_OUT</c>. Compared with the Phase 8 numbers in docs/PERFORMANCE.md (which measured the services).
/// </summary>
[Trait("Category", "Benchmark")]
public class ViewModelBenchmarks
{
    private const int Reps = 7;

    public static TheoryData<int> Sizes() => new(Bench.Sizes());

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Page_timings_through_the_view_models(int items)
    {
        Bench.SkipUnlessEnabled();
        var (dir, seed) = await SyntheticCatalog.PrepareAsync(items);
        using var host = await PresentationHost.CreateAsync(dir);
        var label = Bench.Size(items);
        Bench.Line(string.Empty);
        Bench.Line($"### Phase 11 view-model timings, {label} records{(seed is { } s ? $" (template generated in {s.TotalSeconds:N0} s)" : string.Empty)}");
        Bench.Line(string.Empty);
        Bench.Line(Bench.Placement());
        Bench.Line(string.Empty);
        Bench.Line("| Catalog | Scenario | p50 ms | p95 ms | max ms | Result |");
        Bench.Line("|---:|---|---:|---:|---:|---|");

        await MeasureAsync(label, "Dashboard: full load (statistics, sources, imports, tasks, integrity, backups)", async () =>
        {
            var vm = host.Get<DashboardViewModel>();
            await vm.LoadAsync();
            return vm.ItemCount;
        });

        await MeasureAsync(label, "All Files: first page shown", async () =>
        {
            var vm = host.Get<LibraryViewModel>();
            var shown = FirstPageShown(vm);
            var init = vm.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));
            await shown;
            var rows = vm.Items.Count.ToString(CultureInfo.InvariantCulture) + " rows";
            await init;
            return rows;
        });

        await MeasureAsync(label, "All Files: first page + total count", async () =>
        {
            var vm = host.Get<LibraryViewModel>();
            await vm.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));
            return vm.CountText;
        });

        var library = host.Get<LibraryViewModel>();
        await library.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));
        var words = new[] { "tatil", "invoice", "beach", "rapor", "concert", "backup", "design" };
        var next = 0;
        await MeasureAsync(label, "Search (common word): first page shown", async () =>
        {
            library.SearchText = words[next++ % words.Length];
            var shown = FirstPageShown(library);
            var search = library.SearchNowAsync();
            await shown;
            var rows = library.Items.Count.ToString(CultureInfo.InvariantCulture) + " rows";
            await search;
            return rows;
        });

        library.SearchText = string.Empty;
        await library.SearchNowAsync();
        await library.Items.EnsureLoadedAsync(999);
        await MeasureAsync(label, "Select 1,000 loaded rows (selection model + count text)", async () =>
        {
            await library.SetSelectionAsync(library.Items.Take(1000).ToList());
            return library.SelectionText;
        });

        await MeasureAsync(label, "Back navigation: restore state and scroll to row 900 (5 pages)", async () =>
        {
            await library.SetSelectionAsync([library.Items[900]]);
            library.SaveViewState(library.Items[900].Id);
            var back = host.Get<LibraryViewModel>();
            await back.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));
            var anchor = await back.FindScrollAnchorAsync();
            return anchor is null ? "anchor not found" : "anchor found";
        });

        await MeasureAsync(label, "Recovery page load", async () =>
        {
            var vm = host.Get<RecoveryViewModel>();
            await vm.LoadAsync();
            return vm.BackupsSummary;
        });

        Bench.Line($"Peak working set {Bench.PeakWorkingSetMiB()} MiB; managed heap {Bench.ManagedHeapMiB()} MiB.");
    }

    private static Task FirstPageShown(LibraryViewModel vm)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler? handler = null;
        handler = (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.IsLoadingList) && !vm.IsLoadingList)
            {
                vm.PropertyChanged -= handler;
                tcs.TrySetResult();
            }
        };
        vm.PropertyChanged += handler;
        return tcs.Task;
    }

    private static async Task MeasureAsync(string catalog, string scenario, Func<Task<string?>> op)
    {
        await op(); // warm-up (statement cache, page cache)
        var times = new List<double>();
        string? result = null;
        for (var i = 0; i < Reps; i++)
        {
            var watch = Stopwatch.StartNew();
            result = await op();
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {catalog} | {scenario} | {Bench.Percentile(times, 0.5):N1} | {Bench.Percentile(times, 0.95):N1} | {times.Max():N1} | {result} |"));
    }
}
