using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Jobs;

public class JobStoreAndActivityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJobRecord Job(string? dedup = null, JobPriority priority = JobPriority.User) =>
        new(new JobRequest(JobKind.BlobVerification, priority) { DedupKey = dedup, Subject = "s" }, JobResourceClass.Disk, 3);

    [Fact]
    public async Task The_database_itself_refuses_two_active_jobs_with_one_dedup_key()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Get<IJobStore>().EnqueueAsync(Job("k"), Ct);

        using var c = lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = """
            INSERT INTO BackgroundJobs (id, job_type, state, dedup_key, created_utc) VALUES ('00000000-0000-0000-0000-000000000001', 'BlobVerification', 0, 'k', 0)
            """;
        var ex = Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
        Assert.Equal(19, ex.SqliteErrorCode); // SQLITE_CONSTRAINT
    }

    [Fact]
    public async Task State_changes_are_conditional_and_invalid_ones_are_rejected()
    {
        using var lib = await TestLibrary.CreateAsync();
        var store = lib.Get<IJobStore>();
        var job = (await store.EnqueueAsync(Job(), Ct)).Job;

        Assert.False(await store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Completed), Ct)); // not running
        await Assert.ThrowsAsync<ArgumentException>(() => store.TransitionAsync(job.Id, new JobTransition(JobState.Pending, JobState.Completed), Ct));
        Assert.NotNull(await store.TryClaimAsync(job.Id, lib.Clock.UtcNow, Ct));
        Assert.Null(await store.TryClaimAsync(job.Id, lib.Clock.UtcNow, Ct)); // a second claim loses
        Assert.True(await store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Completed), Ct));
        Assert.False(await store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Cancelled), Ct)); // lost race

        Assert.Equal(JobState.Completed, (await store.GetAsync(job.Id, Ct))!.State);
    }

    [Fact]
    public async Task Runnable_jobs_are_ordered_by_priority_then_age_and_retries_wait_until_due()
    {
        using var lib = await TestLibrary.CreateAsync();
        var store = lib.Get<IJobStore>();
        var maintenance = (await store.EnqueueAsync(Job(priority: JobPriority.Maintenance), Ct)).Job;
        lib.Clock.UtcNow = lib.Clock.UtcNow.AddSeconds(1);
        var user = (await store.EnqueueAsync(Job(), Ct)).Job;
        lib.Clock.UtcNow = lib.Clock.UtcNow.AddSeconds(1);
        var retry = (await store.EnqueueAsync(Job(), Ct)).Job;
        await store.TryClaimAsync(retry.Id, lib.Clock.UtcNow, Ct);
        await store.TransitionAsync(retry.Id, new JobTransition(JobState.Running, JobState.Pending) { NextAttemptUtc = lib.Clock.UtcNow.AddMinutes(1) }, Ct);

        var runnable = await store.GetRunnableAsync(lib.Clock.UtcNow, 10, Ct);
        Assert.Equal([user.Id, maintenance.Id], runnable.Select(j => j.Id));
        Assert.Equal(lib.Clock.UtcNow.AddMinutes(1), await store.GetNextRetryAsync(lib.Clock.UtcNow, Ct));
        Assert.Null(await store.TryClaimAsync(retry.Id, lib.Clock.UtcNow, Ct));
        Assert.Contains(retry.Id, (await store.GetRunnableAsync(lib.Clock.UtcNow.AddMinutes(2), 10, Ct)).Select(j => j.Id));
    }

    [Fact]
    public async Task Completed_jobs_are_pruned_after_retention_but_failures_are_kept()
    {
        using var lib = await TestLibrary.CreateAsync();
        var store = lib.Get<IJobStore>();
        var done = (await store.EnqueueAsync(Job(), Ct)).Job;
        var failed = (await store.EnqueueAsync(Job(), Ct)).Job;
        foreach (var (id, to) in new[] { (done.Id, JobState.Completed), (failed.Id, JobState.Failed) })
        {
            await store.TryClaimAsync(id, lib.Clock.UtcNow, Ct);
            await store.RecordErrorAsync(id, 1, JobErrorSeverity.Permanent, "x", "y", null, Ct);
            await store.TransitionAsync(id, new JobTransition(JobState.Running, to), Ct);
        }

        Assert.Equal(1, await store.PruneCompletedAsync(lib.Clock.UtcNow.AddDays(1), Ct));
        Assert.Null(await store.GetAsync(done.Id, Ct));
        Assert.NotNull(await store.GetAsync(failed.Id, Ct));
        Assert.Single(await store.GetErrorsAsync(failed.Id, 10, Ct));
    }

    [Fact]
    public async Task Acknowledged_failures_leave_the_attention_count()
    {
        using var lib = await TestLibrary.CreateAsync();
        var store = lib.Get<IJobStore>();
        var job = (await store.EnqueueAsync(Job(), Ct)).Job;
        await store.TryClaimAsync(job.Id, lib.Clock.UtcNow, Ct);
        await store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Failed), Ct);
        Assert.Equal(1, (await store.CountAsync(Ct)).Failed);

        Assert.True(await store.AcknowledgeAsync(job.Id, Ct));
        Assert.Equal(0, (await store.CountAsync(Ct)).Failed);
        Assert.Empty(await store.ListAsync(new JobListQuery { States = [JobState.Failed], ExcludeAcknowledged = true }, Ct));
        Assert.Single(await store.ListAsync(new JobListQuery { States = [JobState.Failed] }, Ct));
    }

    [Fact]
    public async Task Jobs_of_unknown_kinds_are_never_read_or_executed()
    {
        using var lib = await TestLibrary.CreateAsync();
        using (var c = lib.Connections.Open())
        using (var command = c.CreateCommand())
        {
            command.CommandText = "INSERT INTO BackgroundJobs (id, job_type, state, created_utc) VALUES ('00000000-0000-0000-0000-000000000009', 'FutureKind', 0, 0)";
            command.ExecuteNonQuery();
        }

        Assert.Empty(await lib.Get<IJobStore>().GetRunnableAsync(lib.Clock.UtcNow, 10, Ct));
    }

    [Fact]
    public async Task Activity_persists_across_restart_with_filters_and_keyset_pages()
    {
        using var dir = new TestDirectory();
        var first = await TestLibrary.CreateAsync(dir);
        var log = first.Get<IActivityLog>();
        for (var i = 0; i < 25; i++)
        {
            first.Clock.UtcNow = first.Clock.UtcNow.AddMinutes(1);
            await log.RecordAsync(new NewActivity(i % 2 == 0 ? ActivityCategory.Import : ActivityCategory.Integrity,
                i % 5 == 0 ? ActivityResult.Failed : ActivityResult.Succeeded, "test." + i, "message " + i)
            {
                Arguments = ["a" + i],
                ErrorDetails = i % 5 == 0 ? "boom" : null,
            }, Ct);
        }

        first.CloseKeepingFiles();
        using var second = await TestLibrary.CreateAsync(dir);
        var reader = second.Get<IActivityLog>();

        var page1 = await reader.QueryAsync(new ActivityQuery { Limit = 10 }, Ct);
        var page2 = await reader.QueryAsync(new ActivityQuery { Limit = 10, BeforeId = page1.NextBeforeId }, Ct);
        var page3 = await reader.QueryAsync(new ActivityQuery { Limit = 10, BeforeId = page2.NextBeforeId }, Ct);
        Assert.Equal(10, page1.Entries.Count);
        Assert.Equal(5, page3.Entries.Count);
        Assert.Null(page3.NextBeforeId);
        Assert.Equal("test.24", page1.Entries[0].Kind); // newest first
        Assert.Equal(25, page1.Entries.Concat(page2.Entries).Concat(page3.Entries).Select(e => e.Id).Distinct().Count());

        var failures = await reader.QueryAsync(new ActivityQuery { Result = ActivityResult.Failed }, Ct);
        Assert.Equal(5, failures.Entries.Count);
        Assert.All(failures.Entries, e => Assert.Equal("boom", e.ErrorDetails));
        var imports = await reader.QueryAsync(new ActivityQuery { Category = ActivityCategory.Import }, Ct);
        Assert.Equal(13, imports.Entries.Count);
        Assert.Equal(["a24"], imports.Entries[0].Arguments);
        var range = await reader.QueryAsync(new ActivityQuery { FromUtc = TestLibrary.Start.AddMinutes(10), ToUtc = TestLibrary.Start.AddMinutes(12) }, Ct);
        Assert.Equal(3, range.Entries.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.QueryAsync(new ActivityQuery { FromUtc = TestLibrary.Start.AddDays(1), ToUtc = TestLibrary.Start }, Ct));
    }

    [Fact]
    public async Task Activity_fields_are_bounded()
    {
        using var lib = await TestLibrary.CreateAsync();
        var log = lib.Get<IActivityLog>();
        await log.RecordAsync(new NewActivity(ActivityCategory.Other, ActivityResult.Info, "big", new string('m', 50_000))
        {
            Arguments = Enumerable.Range(0, 50).Select(i => new string('a', 5000)).ToArray(),
            ErrorDetails = new string('e', 50_000),
        }, Ct);

        var entry = Assert.Single((await log.QueryAsync(new ActivityQuery(), Ct)).Entries);
        Assert.Equal(ActivityLimits.MaxMessageLength, entry.Message.Length);
        Assert.Equal(ActivityLimits.MaxArguments, entry.Arguments.Count);
        Assert.All(entry.Arguments, a => Assert.Equal(ActivityLimits.MaxArgumentLength, a.Length));
        Assert.Equal(ActivityLimits.MaxErrorLength, entry.ErrorDetails!.Length);
    }

    [Fact]
    public async Task Migration_4_backfills_categories_of_existing_activity()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.txt");
        await lib.Catalog.MoveToTrashAsync([item.Id], Ct);

        var entry = (await lib.Get<IActivityLog>().QueryAsync(new ActivityQuery(), Ct)).Entries[0];
        Assert.Equal("item.trashed", entry.Kind);
        Assert.Equal(ActivityCategory.Metadata, entry.Category);
        Assert.Equal(ActivityResult.Succeeded, entry.Result);
    }
}
