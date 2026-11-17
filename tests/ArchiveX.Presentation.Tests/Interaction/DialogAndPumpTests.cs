using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Presentation.Tests.Support;
using ArchiveX.Tests.Support;

namespace ArchiveX.Presentation.Tests.Interaction;

/// <summary>Audit AUD-008 (one dialog at a time) and the job-event pump that refreshes pages.</summary>
public class DialogAndPumpTests
{
    [Fact]
    public async Task A_second_dialog_request_while_one_is_open_is_answered_like_cancel_without_showing()
    {
        var gate = new DialogGate();
        var open = new TaskCompletionSource<string>();
        var shown = 0;

        var first = gate.RunAsync(() => { shown++; return open.Task; }, "cancel");
        var second = await gate.RunAsync(() => { shown++; return Task.FromResult("primary"); }, "cancel");

        Assert.Equal("cancel", second);
        Assert.Equal(1, shown);
        Assert.True(gate.IsOpen);
        Assert.Equal(1, gate.Refused);

        open.SetResult("primary");
        Assert.Equal("primary", await first);
        Assert.False(gate.IsOpen);
        Assert.Equal("primary", await gate.RunAsync(() => Task.FromResult("primary"), "cancel"));
    }

    [Fact]
    public async Task A_dialog_that_fails_to_show_releases_the_gate()
    {
        var gate = new DialogGate();

        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.RunAsync<int>(() => throw new InvalidOperationException("boom"), 0));

        Assert.False(gate.IsOpen);
        Assert.Equal(7, await gate.RunAsync(() => Task.FromResult(7), 0));
    }

    [Fact]
    public async Task Job_events_are_coalesced_into_one_refresh_and_a_failing_refresh_does_not_escape()
    {
        using var dir = new TestDirectory();
        var handler = new ScriptedJobHandler(ArchiveX.Domain.Jobs.JobKind.BlobVerification, new JobTraits(ArchiveX.Domain.Jobs.JobResourceClass.Disk), _ => Task.FromResult(JobOutcome.Empty));
        using var library = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null, handler);
        var dispatcher = new InlineDispatcher();
        var scheduler = library.Get<IJobScheduler>();
        var refreshes = 0;
        var live = 0;
        var pump = new JobEventPump(scheduler, dispatcher, _ => live++, () =>
        {
            refreshes++;
            return Task.FromException(Faults.DiskFull()); // AUD-006: must be reported by the page, never end the process
        });
        pump.Attach();
        var timer = Assert.Single(dispatcher.Timers);

        await ((JobScheduler)scheduler).StartAsync(TestContext.Current.CancellationToken);
        await RunJobAsync(scheduler);
        await RunJobAsync(scheduler);
        Assert.True(timer.Restarts >= 2);
        Assert.True(timer.IsRunning);

        timer.Elapse();
        Assert.Equal(1, refreshes);
        Assert.False(timer.IsRunning);

        pump.Dispose();
        Assert.False(pump.IsAttached);
        var restarts = timer.Restarts;
        await RunJobAsync(scheduler);
        Assert.Equal(restarts, timer.Restarts);
        await ((JobScheduler)scheduler).StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task RunJobAsync(IJobScheduler scheduler)
    {
        var job = (await scheduler.EnqueueAsync(new JobRequest(ArchiveX.Domain.Jobs.JobKind.BlobVerification, ArchiveX.Domain.Jobs.JobPriority.User) { Subject = "s" }, TestContext.Current.CancellationToken)).Job;
        await scheduler.WaitForSettledAsync(job.Id, TestContext.Current.CancellationToken);
    }
}
