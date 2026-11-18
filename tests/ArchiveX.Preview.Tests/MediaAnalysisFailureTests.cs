using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Media;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 13 storage failures: a full drive while media results are saved fails that save like any catalog write (ADR-077); the job
/// fails (disk full is not retried automatically), the user retries it after freeing space, and nothing is lost or recorded twice.
/// </summary>
public class MediaAnalysisFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The real catalog, except that the first <see cref="FailSaves"/> saves throw a disk-full error.</summary>
    private sealed class FullDiskCatalog(SqliteMediaCatalog inner) : IMediaCatalog
    {
        private int _failures;

        public int FailSaves { get; set; } = 1;

        public int Failed => _failures;

        public Task SaveAsync(IReadOnlyList<MediaResult> results, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _failures) <= FailSaves)
            {
                throw new DatabaseFullException("database or disk is full");
            }

            return inner.SaveAsync(results, cancellationToken);
        }

        public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) => inner.IsEnabledAsync(cancellationToken);

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) => inner.SetEnabledAsync(enabled, cancellationToken);

        public Task<bool> StoresLocationsAsync(CancellationToken cancellationToken = default) => inner.StoresLocationsAsync(cancellationToken);

        public Task SetStoresLocationsAsync(bool store, CancellationToken cancellationToken = default) => inner.SetStoresLocationsAsync(store, cancellationToken);

        public Task<IReadOnlyList<MediaCandidate>> GetCandidatesAsync(Guid? after, int limit, CancellationToken cancellationToken = default) => inner.GetCandidatesAsync(after, limit, cancellationToken);

        public Task<Guid?> ClearBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default) => inner.ClearBatchAsync(after, limit, cancellationToken);

        public Task<MediaCounts> CountAsync(CancellationToken cancellationToken = default) => inner.CountAsync(cancellationToken);

        public Task<MediaRecord?> GetAsync(Guid itemId, CancellationToken cancellationToken = default) => inner.GetAsync(itemId, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, MediaBadge>> GetBadgesAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default) => inner.GetBadgesAsync(itemIds, cancellationToken);

        public Task<IReadOnlyList<MediaGroupInput>> ReadGroupInputsAsync(long afterRow, int limit, CancellationToken cancellationToken = default) => inner.ReadGroupInputsAsync(afterRow, limit, cancellationToken);

        public Task<IReadOnlyDictionary<long, (long? Visual, long? Burst)>> ReadGroupsAsync(CancellationToken cancellationToken = default) => inner.ReadGroupsAsync(cancellationToken);

        public Task WriteGroupsAsync(IReadOnlyList<MediaGroupChange> changes, CancellationToken cancellationToken = default) => inner.WriteGroupsAsync(changes, cancellationToken);
    }

    [Fact]
    public async Task A_full_drive_fails_the_job_and_a_retry_completes_without_duplicates()
    {
        var library = await TestLibrary.CreateAsync(s =>
        {
            s.AddArchiveXStorage().AddArchiveXPreview();
            s.AddSingleton(sp => new FullDiskCatalog(new SqliteMediaCatalog(sp.GetRequiredService<SqliteExecutor>(), sp.GetRequiredService<IClock>())));
            s.Replace(ServiceDescriptor.Singleton<IMediaCatalog>(sp => sp.GetRequiredService<FullDiskCatalog>()));
            s.Replace(ServiceDescriptor.Singleton(JobTestKit.FastOptions()));
        });
        using var host = new PreviewHost(library);
        for (var i = 0; i < 5; i++)
        {
            await host.AddReferencedFileAsync($"f{i}.png", await Synthetic.PngAsync(10 + i, 10));
        }

        var scheduler = library.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(MediaAnalysisMode.Analyze, JobPriority.User), Ct)).Job;
        var done = await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));

        // A full drive is not retried on its own (ADR-077 classification "io.disk-full"): the job fails, nothing of the failed page
        // was saved, and the process keeps running.
        Assert.Equal(JobState.Failed, done.State);
        Assert.Equal(0, (await library.Get<IMediaCatalog>().CountAsync(Ct)).Recorded);

        // After space is freed the user retries the job: it continues and records every file exactly once.
        Assert.True(await scheduler.RetryAsync(job.Id, Ct));
        var retried = await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));
        Assert.Equal(JobState.Completed, retried.State);
        var counts = await library.Get<IMediaCatalog>().CountAsync(Ct);
        Assert.Equal(5, counts.Recorded);
        Assert.Equal(5, counts.Analyzed);
        Assert.Equal(2, library.Get<FullDiskCatalog>().Failed); // one failed save, one successful save
    }
}
