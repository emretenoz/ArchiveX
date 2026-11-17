using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Performance;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Performance;

/// <summary>Opt-in: the cost of each service call a page makes, to explain the view-model timings (docs/PERFORMANCE.md).</summary>
[Trait("Category", "Benchmark")]
public class ServiceCostBreakdown
{
    public static TheoryData<int> Sizes() => new(Bench.Sizes());

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Each_page_call(int items)
    {
        Bench.SkipUnlessEnabled();
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var host = await PresentationHost.CreateAsync(dir);
        var label = Bench.Size(items);
        Bench.Line(string.Empty);
        Bench.Line($"### Service calls behind the pages, {label}");
        Bench.Line(string.Empty);
        Bench.Line("| Catalog | Call | p50 ms | max ms |");
        Bench.Line("|---:|---|---:|---:|");
        async Task M(string name, Func<Task> op)
        {
            await op();
            var t = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var w = Stopwatch.StartNew();
                await op();
                t.Add(w.Elapsed.TotalMilliseconds);
            }

            Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | {name} | {Bench.Percentile(t, 0.5):N1} | {t.Max():N1} |"));
        }

        await M("ICatalogStatistics.GetAsync", () => host.Get<ICatalogStatistics>().GetAsync());
        await M("ISourceService.ListAsync (with counts)", () => host.Get<ISourceService>().ListAsync());
        await M("ITagService.ListAsync", () => host.Get<ITagService>().ListAsync());
        await M("ICollectionService.ListAllAsync", () => host.Get<ICollectionService>().ListAllAsync());
        await M("IImportJournal.GetRecentAsync(5)", () => host.Get<IImportJournal>().GetRecentAsync(5));
        await M("IJobStore.ListAsync(active)", () => host.Get<IJobStore>().ListAsync(new JobListQuery { States = [JobState.Running, JobState.Pending, JobState.Paused] }));
        await M("IIntegrityStore.GetBlobCountsAsync", () => host.Get<IIntegrityStore>().GetBlobCountsAsync());
        await M("IDatabaseHealth.GetLastReportAsync", () => host.Get<IDatabaseHealth>().GetLastReportAsync(DatabaseCheckLevel.Quick));
        await M("QueryItemsAsync (first page, name)", () => host.Get<ILibraryCatalog>().QueryItemsAsync(new ItemQuery { PageSize = 200 }));
        await M("CountItemsAsync (all)", () => host.Get<ILibraryCatalog>().CountItemsAsync(new ItemQuery()));
        await M("QueryItemsAsync (search 'tatil', relevance)", () => host.Get<ILibraryCatalog>().QueryItemsAsync(new ItemQuery { Text = "tatil", Sort = ItemSortField.Relevance, PageSize = 200 }));
        await M("QueryItemsAsync (search 'tatil', name)", () => host.Get<ILibraryCatalog>().QueryItemsAsync(new ItemQuery { Text = "tatil", PageSize = 200 }));
    }
}
