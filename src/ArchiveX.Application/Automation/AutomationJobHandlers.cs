using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Automation;

/// <summary>
/// Runs a rule run (dry run or real run) in bounded batches (ADR-114, ADR-115):
/// read batch (one snapshot) → <see cref="AutomationPlanner.Plan"/> → commit (one transaction: changes or planned rows, journal,
/// counts and the run's cursor). The cursor moves in the same transaction as the changes, so a run killed at any point resumes
/// after the last committed batch and never applies an action twice; re-planning a batch whose values are already set finds
/// them "already satisfied". The run uses the rule definitions frozen in the run record, never the live (possibly edited) rules.
/// </summary>
public sealed class AutomationRunJobHandler : IJobHandler
{
    public const int BatchSize = 500;

    private readonly IAutomationStore _store;
    private readonly IActivityLog _activity;
    private readonly IClock _clock;
    private readonly ILogger<AutomationRunJobHandler> _logger;

    public AutomationRunJobHandler(IAutomationStore store, IActivityLog activity, IClock clock, ILogger<AutomationRunJobHandler> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Test seam: called after each committed batch (failure injection between commit points).</summary>
    public Func<Guid, int, Task>? AfterBatchCommitted { get; set; }

    /// <summary>Test seam: called after a batch was planned and before it is committed.</summary>
    public Func<Guid, int, Task>? BeforeBatchCommit { get; set; }

    public JobKind Kind => JobKind.AutomationRun;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [AutomationJobs.Lock];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<AutomationRunPayload>();
        var ct = context.CancellationToken;
        var run = await _store.GetRunAsync(payload.RunId, ct).ConfigureAwait(false)
            ?? throw new JobFailedException("automation.run.missing", "The automation run no longer exists.", transient: false);
        if (run.IsFinished)
        {
            return new JobOutcome(null, "already finished"); // a retried or duplicated job never runs a finished run again
        }

        var rules = await _store.GetRunRulesAsync(run.Id, ct).ConfigureAwait(false);
        await _store.StartRunAsync(run.Id, context.Job.Id, _clock.UtcNow, ct).ConfigureAwait(false);
        run = await _store.GetRunAsync(run.Id, ct).ConfigureAwait(false) ?? run;
        var now = run.StartedUtc ?? _clock.UtcNow; // one "now" for the whole run: "added within N days" is evaluated once
        var conditions = rules.Select(r => r.Condition).ToList();
        var tags = rules.SelectMany(r => r.Actions).Where(a => a.Slot == AutomationSlotKind.Tag).Select(a => a.TargetId!.Value).Distinct().ToList();
        var collections = rules.SelectMany(r => r.Actions).Where(a => a.Slot == AutomationSlotKind.Collection).Select(a => a.TargetId!.Value).Distinct().ToList();
        var cursor = run.Cursor;
        var batches = 0;
        var matched = run.ItemsMatched;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var batch = await _store.ReadBatchAsync(new AutomationBatchRequest(conditions, run.Scope, cursor, BatchSize, tags, collections, now), ct).ConfigureAwait(false);
                var plan = AutomationPlanner.Plan(rules, batch.Items, batch.IsValidTarget);
                if (BeforeBatchCommit is { } before)
                {
                    await before(run.Id, batches).ConfigureAwait(false);
                }

                await _store.CommitBatchAsync(run.Id, cursor, batch.Horizon, plan, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
                batches++;
                matched += plan.Counts.Matched;
                cursor = batch.Horizon;
                if (AfterBatchCommitted is { } after)
                {
                    await after(run.Id, batches).ConfigureAwait(false);
                }

                if (batch.IsLast)
                {
                    break;
                }

                var progress = new JobProgress(matched, null, 0, null, "batch " + batches);
                if (context.CheckpointDue)
                {
                    await context.CheckpointAsync(new AutomationRunPayload(run.Id), progress).ConfigureAwait(false);
                }
                else
                {
                    context.ReportProgress(progress);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await MarkStoppedAsync(run.Id, null).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not JobFailedException)
        {
            await MarkStoppedAsync(run.Id, ex.Message).ConfigureAwait(false);
            throw;
        }

        await _store.SetRunStateAsync(run.Id, AutomationRunState.Completed, null, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
        var final = await _store.GetRunAsync(run.Id, CancellationToken.None).ConfigureAwait(false) ?? run;
        if (final.Mode == AutomationRunMode.Apply && final.PreviewRunId is { } preview)
        {
            var same = await _store.SameChangesAsync(preview, final.Id, CancellationToken.None).ConfigureAwait(false);
            await _store.SetPreviewComparisonAsync(final.Id, same, CancellationToken.None).ConfigureAwait(false);
            final = final with { MatchesPreview = same };
        }

        if (final.Mode == AutomationRunMode.Apply)
        {
            await RecordAsync(final).ConfigureAwait(false);
        }

        _logger.LogInformation("Automation run {Run} ({Mode}) finished: {Matched} matched, {Changes} changes, {Conflicts} conflicts, {Stale} stale",
            final.Id, final.Mode, final.ItemsMatched, final.Changes, final.Conflicts, final.Stale);
        return new JobOutcome(JobJson.Serialize(new { final.ItemsMatched, final.Changes, final.Conflicts, final.Stale, final.Satisfied }),
            final.Changes + " changes");
    }

    private async Task MarkStoppedAsync(Guid runId, string? error)
    {
        try
        {
            // Interrupted until the job engine settles the job: resumed (Running again), cancelled or failed (see AutomationRunReconciler).
            await _store.SetRunStateAsync(runId, AutomationRunState.Interrupted, error, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException)
        {
            _logger.LogWarning(ex, "Automation run {Run} could not be marked as interrupted; start-up reconciliation will", runId);
        }
    }

    private Task<long> RecordAsync(AutomationRun run) =>
        _activity.RecordAsync(new NewActivity(ActivityCategory.Metadata, run.Stale > 0 || run.Conflicts > 0 ? ActivityResult.Warning : ActivityResult.Succeeded,
            "automation.run.completed",
            $"Automation run finished: {run.Changes} changes, {run.Conflicts} conflicts, {run.Stale} skipped because the item changed.")
        {
            JobId = run.JobId,
            Arguments = [string.Join(", ", run.Rules.Select(r => r.Name)), run.Changes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                run.Conflicts.ToString(System.Globalization.CultureInfo.InvariantCulture), run.Stale.ToString(System.Globalization.CultureInfo.InvariantCulture)],
        });
}

/// <summary>
/// Undoes a real run (ADR-115): journal entries are taken newest first in batches; each is undone only while the value is still
/// the one the run set (otherwise it is kept and reported), together with its journal state in one transaction. A killed undo
/// resumes with the entries still marked applied; undoing twice changes nothing the second time.
/// </summary>
public sealed class AutomationRevertJobHandler : IJobHandler
{
    public const int BatchSize = 500;

    private readonly IAutomationStore _store;
    private readonly IActivityLog _activity;
    private readonly IClock _clock;

    public AutomationRevertJobHandler(IAutomationStore store, IActivityLog activity, IClock clock)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Test seam: called after each committed undo batch.</summary>
    public Func<Guid, int, Task>? AfterBatchCommitted { get; set; }

    public JobKind Kind => JobKind.AutomationRevert;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [AutomationJobs.Lock];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<AutomationRevertPayload>();
        var ct = context.CancellationToken;
        var run = await _store.GetRunAsync(payload.RunId, ct).ConfigureAwait(false)
            ?? throw new JobFailedException("automation.run.missing", "The automation run no longer exists.", transient: false);
        if (run.Mode != AutomationRunMode.Apply || !run.IsFinished)
        {
            throw new JobFailedException("automation.revert.invalid", "Only a finished real run can be undone.", transient: false);
        }

        await _store.BeginRevertAsync(run.Id, ct).ConfigureAwait(false);
        long processed = 0;
        var batches = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _store.RevertBatchAsync(run.Id, BatchSize, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            if (result.Processed == 0)
            {
                break;
            }

            processed += result.Processed;
            batches++;
            if (AfterBatchCommitted is { } after)
            {
                await after(run.Id, batches).ConfigureAwait(false);
            }

            var progress = new JobProgress(processed, run.Changes, 0, null);
            if (context.CheckpointDue)
            {
                await context.CheckpointAsync(payload, progress).ConfigureAwait(false);
            }
            else
            {
                context.ReportProgress(progress);
            }
        }

        var final = await _store.CompleteRevertAsync(run.Id, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false) ?? run;
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Metadata,
            final.RevertState == AutomationRevertState.Reverted ? ActivityResult.Succeeded : ActivityResult.Warning,
            final.RevertState == AutomationRevertState.Reverted ? "automation.revert.completed" : "automation.revert.partial",
            $"Automation run undone: {final.Reverted} restored, {final.KeptChanged + final.KeptGone} kept.")
        {
            JobId = context.Job.Id,
            Arguments = [final.Reverted.ToString(System.Globalization.CultureInfo.InvariantCulture),
                (final.KeptChanged + final.KeptGone).ToString(System.Globalization.CultureInfo.InvariantCulture)],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { final.Reverted, final.KeptChanged, final.KeptGone }), final.Reverted + " restored");
    }
}
