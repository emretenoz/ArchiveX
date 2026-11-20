using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Automation;

/// <summary>What the user edits. A new rule is always stored disabled unless <see cref="IsEnabled"/> is set on purpose.</summary>
public sealed record AutomationRuleDraft(string Name, SearchExpression Condition, IReadOnlyList<AutomationAction> Actions)
{
    public string? Description { get; init; }

    public AutomationTriggers Triggers { get; init; }

    public bool IsEnabled { get; init; }
}

public enum AutomationStartStatus
{
    Started = 0,

    /// <summary>A manual run or dry run is already queued or running; nothing new was started.</summary>
    AlreadyRunning = 1,

    /// <summary>No rule to run (none selected, or every selected rule is invalid).</summary>
    NothingToRun = 2,
}

public sealed record AutomationStartResult(AutomationStartStatus Status, AutomationRun? Run, JobRecord? Job);

/// <summary>The dry run no longer describes the rules: one of them was edited, deleted or added since.</summary>
public sealed class AutomationPreviewOutdatedException(string message) : Exception(message);

/// <summary>
/// Rules, runs, undo and triggers (Phase 14). Every run is a durable job (<see cref="JobKind.AutomationRun"/>); every action is
/// a catalog metadata change recorded in the run's journal. Nothing here reads, writes, moves, renames or deletes a file.
/// </summary>
public sealed class AutomationService
{
    /// <summary>A triggered run is only started for scans and imports that finished within this window (start-up catch-up).</summary>
    public static readonly TimeSpan TriggerCatchUpWindow = TimeSpan.FromHours(24);

    private readonly IAutomationStore _store;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly ITagService _tags;
    private readonly ICollectionService _collections;
    private readonly IClock _clock;
    private readonly ILogger<AutomationService> _logger;

    public AutomationService(IAutomationStore store, IJobScheduler scheduler, IJobStore jobs, ITagService tags, ICollectionService collections, IClock clock, ILogger<AutomationService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _tags = tags ?? throw new ArgumentNullException(nameof(tags));
        _collections = collections ?? throw new ArgumentNullException(nameof(collections));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IAutomationStore Store => _store;

    // ------------------------------------------------------------------ rules

    public Task<IReadOnlyList<StoredAutomationRule>> ListRulesAsync(CancellationToken cancellationToken = default) => _store.ListRulesAsync(cancellationToken);

    /// <exception cref="ArgumentException">The rule is invalid or refers to a missing tag, a missing collection or a smart collection.</exception>
    public async Task<AutomationRule> CreateRuleAsync(AutomationRuleDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var existing = await _store.ListRulesAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.UtcNow;
        var rule = await BuildAsync(Guid.CreateVersion7(), draft, existing.Count == 0 ? 1 : existing.Max(r => r.Order) + 1, 1, now, now, draft.IsEnabled ? now : null, cancellationToken).ConfigureAwait(false);
        return await _store.SaveRuleAsync(rule, null, cancellationToken).ConfigureAwait(false);
    }

    /// <exception cref="CatalogConflictException">The rule was changed meanwhile (version mismatch).</exception>
    public async Task<AutomationRule> UpdateRuleAsync(Guid id, int expectedVersion, AutomationRuleDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var stored = await _store.GetRuleAsync(id, cancellationToken).ConfigureAwait(false) ?? throw new CatalogNotFoundException("The rule no longer exists.");
        var now = _clock.UtcNow;
        DateTimeOffset? enabledUtc = draft.IsEnabled ? (stored.IsEnabled ? stored.Rule?.EnabledUtc ?? now : now) : null;
        if (draft.IsEnabled && stored.Rule is { } old && old.Triggers != draft.Triggers)
        {
            enabledUtc = now; // new triggers never apply to events from before the edit
        }

        var rule = await BuildAsync(id, draft, stored.Order, expectedVersion + 1, stored.Rule?.CreatedUtc ?? now, now, enabledUtc, cancellationToken).ConfigureAwait(false);
        return await _store.SaveRuleAsync(rule, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> DeleteRuleAsync(Guid id, CancellationToken cancellationToken = default) => _store.DeleteRuleAsync(id, cancellationToken);

    public Task SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default) => _store.SetRuleEnabledAsync(id, enabled, cancellationToken);

    /// <summary>Moves a rule up (negative) or down (positive) in precedence.</summary>
    public async Task MoveRuleAsync(Guid id, int delta, CancellationToken cancellationToken = default)
    {
        var list = (await _store.ListRulesAsync(cancellationToken).ConfigureAwait(false)).Select(r => r.Id).ToList();
        var index = list.IndexOf(id);
        if (index < 0 || delta == 0)
        {
            return;
        }

        var target = Math.Clamp(index + delta, 0, list.Count - 1);
        list.RemoveAt(index);
        list.Insert(target, id);
        await _store.ReorderRulesAsync(list, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutomationRule> BuildAsync(Guid id, AutomationRuleDraft draft, int order, int version, DateTimeOffset created, DateTimeOffset modified, DateTimeOffset? enabledUtc, CancellationToken cancellationToken)
    {
        var tags = (await _tags.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Id, t => t.Name);
        var collections = (await _collections.ListAllAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(c => c.Id);
        var actions = new List<AutomationAction>();
        foreach (var action in draft.Actions ?? [])
        {
            if (action is null || !Enum.IsDefined(action.Kind))
            {
                throw new ArgumentException("Unknown automation action.");
            }

            switch (action.Slot)
            {
                case AutomationSlotKind.Tag:
                    if (action.TargetId is not { } t || !tags.TryGetValue(t, out var tagName))
                    {
                        throw new ArgumentException("The tag of an action does not exist.");
                    }

                    actions.Add(action with { TargetName = tagName });
                    break;
                case AutomationSlotKind.Collection:
                    if (action.TargetId is not { } c || !collections.TryGetValue(c, out var collection))
                    {
                        throw new ArgumentException("The collection of an action does not exist.");
                    }

                    if (collection.IsSmart)
                    {
                        throw new ArgumentException("A smart collection's contents come from its filter; a rule cannot add or remove its items.");
                    }

                    actions.Add(action with { TargetName = collection.Name });
                    break;
                default:
                    actions.Add(action with { TargetName = null });
                    break;
            }
        }

        var rule = new AutomationRule
        {
            Id = id,
            Name = (draft.Name ?? string.Empty).Trim(),
            Description = string.IsNullOrWhiteSpace(draft.Description) ? null : draft.Description.Trim(),
            IsEnabled = draft.IsEnabled,
            Order = order,
            Triggers = draft.Triggers,
            Condition = draft.Condition,
            Actions = actions,
            Version = version,
            CreatedUtc = created,
            ModifiedUtc = modified,
            EnabledUtc = enabledUtc,
        };
        rule.Validate();
        return rule;
    }

    // ------------------------------------------------------------------ manual runs

    /// <summary>Starts a dry run of the given rules (null: every enabled valid rule). Nothing in the catalog changes.</summary>
    public Task<AutomationStartResult> PreviewAsync(IReadOnlyList<Guid>? ruleIds, CancellationToken cancellationToken = default) =>
        StartManualAsync(AutomationRunMode.Preview, ruleIds, null, cancellationToken);

    /// <summary>
    /// Starts a real run. With <paramref name="previewRunId"/>, the rules must still be exactly those of that dry run (same ids and
    /// versions), otherwise <see cref="AutomationPreviewOutdatedException"/>; after the run, its changes are compared with the dry run's.
    /// </summary>
    public async Task<AutomationStartResult> RunAsync(IReadOnlyList<Guid>? ruleIds, Guid? previewRunId = null, CancellationToken cancellationToken = default)
    {
        if (previewRunId is { } previewId)
        {
            var preview = await _store.GetRunAsync(previewId, cancellationToken).ConfigureAwait(false);
            if (preview is not { Mode: AutomationRunMode.Preview, State: AutomationRunState.Completed })
            {
                throw new AutomationPreviewOutdatedException("The dry run is not complete.");
            }

            var current = await SelectRulesAsync(preview.Rules.Select(r => r.Id).ToList(), cancellationToken).ConfigureAwait(false);
            var same = current.Count == preview.Rules.Count
                && current.All(r => preview.Rules.Any(p => p.Id == r.Id && p.Version == r.Version));
            if (!same)
            {
                throw new AutomationPreviewOutdatedException("A rule was changed after the dry run. Run the dry run again.");
            }

            ruleIds = preview.Rules.Select(r => r.Id).ToList();
        }

        return await StartManualAsync(AutomationRunMode.Apply, ruleIds, previewRunId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutomationStartResult> StartManualAsync(AutomationRunMode mode, IReadOnlyList<Guid>? ruleIds, Guid? previewRunId, CancellationToken cancellationToken)
    {
        var active = await FindActiveManualJobAsync(cancellationToken).ConfigureAwait(false);
        if (active is not null)
        {
            return new AutomationStartResult(AutomationStartStatus.AlreadyRunning, null, active);
        }

        var rules = await SelectRulesAsync(ruleIds, cancellationToken).ConfigureAwait(false);
        if (rules.Count == 0)
        {
            return new AutomationStartResult(AutomationStartStatus.NothingToRun, null, null);
        }

        var (run, _) = await _store.CreateRunAsync(new NewAutomationRun(mode, AutomationTriggerKind.Manual, rules) { PreviewRunId = previewRunId }, cancellationToken).ConfigureAwait(false);
        var job = await _scheduler.EnqueueAsync(new JobRequest(JobKind.AutomationRun, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new AutomationRunPayload(run.Id)),
            DedupKey = AutomationJobs.ManualDedupKey,
            Subject = string.Join(", ", rules.Select(r => r.Name)),
        }, cancellationToken).ConfigureAwait(false);
        if (!job.Created)
        {
            // Two requests raced: the other one runs; this run record never started.
            await _store.SetRunStateAsync(run.Id, AutomationRunState.Cancelled, "duplicate request", _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            return new AutomationStartResult(AutomationStartStatus.AlreadyRunning, null, job.Job);
        }

        return new AutomationStartResult(AutomationStartStatus.Started, run, job.Job);
    }

    private async Task<JobRecord?> FindActiveManualJobAsync(CancellationToken cancellationToken)
    {
        var active = await _jobs.ListAsync(new JobListQuery
        {
            Kind = JobKind.AutomationRun,
            States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted],
            Limit = 50,
        }, cancellationToken).ConfigureAwait(false);
        return active.FirstOrDefault(j => j.DedupKey == AutomationJobs.ManualDedupKey);
    }

    /// <summary>Selected rules (or every enabled one), valid only, in precedence order.</summary>
    private async Task<List<AutomationRule>> SelectRulesAsync(IReadOnlyList<Guid>? ruleIds, CancellationToken cancellationToken)
    {
        var stored = await _store.ListRulesAsync(cancellationToken).ConfigureAwait(false);
        var rules = stored.Where(s => s.IsValid)
            .Select(s => s.Rule!)
            .Where(r => ruleIds is null ? r.IsEnabled : ruleIds.Contains(r.Id))
            .ToList();
        rules.Sort(AutomationRule.ComparePrecedence);
        return rules;
    }

    /// <summary>Asks the job engine to cancel the run's job. Batches already committed stay (and can be undone).</summary>
    public async Task<bool> CancelAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _store.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run?.JobId is { } jobId)
        {
            return await _scheduler.CancelAsync(jobId, cancellationToken).ConfigureAwait(false);
        }

        if (run is { IsFinished: false })
        {
            await _store.SetRunStateAsync(runId, AutomationRunState.Cancelled, null, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>Queues the undo of a real run (one undo job per run at a time).</summary>
    /// <exception cref="InvalidOperationException">The run is a dry run, still running, or has nothing left to undo.</exception>
    public async Task<JobEnqueueResult> RevertAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _store.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) ?? throw new CatalogNotFoundException("The run no longer exists.");
        if (!run.CanRevert)
        {
            throw new InvalidOperationException("This run cannot be undone (dry run, still running, nothing changed, or already undone).");
        }

        return await _scheduler.EnqueueAsync(new JobRequest(JobKind.AutomationRevert, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new AutomationRevertPayload(runId)),
            DedupKey = AutomationJobs.RevertDedupKey(runId),
            Subject = string.Join(", ", run.Rules.Select(r => r.Name)),
        }, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ triggers

    /// <summary>
    /// A scan or import completed: runs the enabled rules with the matching trigger (enabled before the job finished) on the items of
    /// that folder or import. One run per job, ever: the run is keyed by the job id, so repeated signals, retries and the start-up
    /// catch-up never run the same event twice. Runs never trigger runs (no feedback loop, ADR-116).
    /// </summary>
    public async Task<AutomationRun?> QueueTriggeredAsync(JobRecord job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.State != JobState.Completed || job.Kind is not (JobKind.FolderScan or JobKind.ManagedImport))
        {
            return null;
        }

        var kind = job.Kind == JobKind.FolderScan ? AutomationTriggerKind.Scan : AutomationTriggerKind.Import;
        Guid? sourceId = null;
        if (kind == AutomationTriggerKind.Scan)
        {
            try
            {
                sourceId = JobJson.Deserialize<FolderScanPayload>(job.PayloadJson, "payload").SourceId;
            }
            catch (JobFailedException)
            {
                return null;
            }
        }

        return await QueueTriggeredAsync(new PendingTrigger(job.Id, kind, sourceId, job.FinishedUtc ?? job.UpdatedUtc ?? _clock.UtcNow), cancellationToken).ConfigureAwait(false);
    }

    private async Task<AutomationRun?> QueueTriggeredAsync(PendingTrigger trigger, CancellationToken cancellationToken)
    {
        var flag = trigger.Kind == AutomationTriggerKind.Scan ? AutomationTriggers.AfterScan : AutomationTriggers.AfterImport;
        var rules = (await _store.ListRulesAsync(cancellationToken).ConfigureAwait(false))
            .Where(s => s.IsValid && s.IsEnabled)
            .Select(s => s.Rule!)
            .Where(r => r.Triggers.HasFlag(flag) && r.EnabledUtc is { } enabled && enabled <= trigger.FinishedUtc)
            .ToList();
        if (rules.Count == 0)
        {
            return null;
        }

        rules.Sort(AutomationRule.ComparePrecedence);
        var scope = trigger.Kind == AutomationTriggerKind.Scan ? new AutomationScope(SourceId: trigger.SourceId) : new AutomationScope(ImportJobId: trigger.JobId);
        var (run, _) = await _store.CreateRunAsync(new NewAutomationRun(AutomationRunMode.Apply, trigger.Kind, rules)
        {
            Scope = scope,
            TriggerKey = AutomationJobs.TriggerKey(trigger.Kind, trigger.JobId),
            TriggerJobId = trigger.JobId,
        }, cancellationToken).ConfigureAwait(false);
        if (run.IsFinished)
        {
            return run;
        }

        await EnqueueRunAsync(run, JobPriority.Normal, cancellationToken).ConfigureAwait(false);
        return run;
    }

    private Task<JobEnqueueResult> EnqueueRunAsync(AutomationRun run, JobPriority priority, CancellationToken cancellationToken) =>
        _scheduler.EnqueueAsync(new JobRequest(JobKind.AutomationRun, priority)
        {
            PayloadJson = JobJson.Serialize(new AutomationRunPayload(run.Id)),
            DedupKey = AutomationJobs.RunDedupKey(run.Id),
            Subject = string.Join(", ", run.Rules.Select(r => r.Name)),
        }, cancellationToken);

    /// <summary>Start-up: triggered runs for scans and imports that completed while the event could not be handled (crash, closing).</summary>
    public async Task<int> CatchUpTriggersAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _store.ListRulesAsync(cancellationToken).ConfigureAwait(false);
        var enabledSince = stored.Where(s => s.IsValid && s.IsEnabled && s.Rule!.Triggers != AutomationTriggers.None && s.Rule.EnabledUtc is not null)
            .Select(s => s.Rule!.EnabledUtc!.Value).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        if (enabledSince == DateTimeOffset.MaxValue)
        {
            return 0;
        }

        var since = Max(enabledSince, _clock.UtcNow - TriggerCatchUpWindow);
        var queued = 0;
        foreach (var trigger in await _store.ListPendingTriggersAsync(since, 50, cancellationToken).ConfigureAwait(false))
        {
            if (await QueueTriggeredAsync(trigger, cancellationToken).ConfigureAwait(false) is not null)
            {
                queued++;
            }
        }

        return queued;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>
    /// Start-up reconciliation of run records (ADR-117): a run whose job is still active is left to the job engine (it resumes from
    /// its cursor); a run whose job was cancelled, failed or is gone is closed with that outcome; a triggered run that never got a
    /// job is queued; a manual run that never got a job is closed as cancelled. Committed changes always stay undoable.
    /// </summary>
    public async Task<int> ReconcileRunsAsync(CancellationToken cancellationToken = default)
    {
        var changed = 0;
        foreach (var run in await _store.ListOpenRunsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await ReconcileRunAsync(run, cancellationToken).ConfigureAwait(false))
            {
                changed++;
            }
        }

        return changed;
    }

    /// <summary>Closes the run of a settled job (cancelled or failed) and returns true when the run record changed.</summary>
    public async Task<bool> ReconcileRunAsync(AutomationRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.IsFinished)
        {
            return false;
        }

        if (run.JobId is not { } jobId)
        {
            var queued = await FindJobForRunAsync(run.Id, cancellationToken).ConfigureAwait(false);
            if (queued is not null)
            {
                return false;
            }

            if (run.Trigger != AutomationTriggerKind.Manual)
            {
                await EnqueueRunAsync(run, JobPriority.Normal, cancellationToken).ConfigureAwait(false);
                return true;
            }

            await _store.SetRunStateAsync(run.Id, AutomationRunState.Cancelled, "ArchiveX stopped before the run started.", _clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var job = await _jobs.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        var (state, reason) = job?.State switch
        {
            null => (AutomationRunState.Failed, "The run's background task no longer exists."),
            JobState.Cancelled => (AutomationRunState.Cancelled, (string?)null),
            JobState.Failed => (AutomationRunState.Failed, job.Error ?? "The run failed."),
            JobState.Completed => (AutomationRunState.Completed, (string?)null),
            _ => (AutomationRunState.Running, (string?)null),
        };
        if (state == AutomationRunState.Running)
        {
            return false; // still active: the job engine resumes it from the run's cursor
        }

        await _store.SetRunStateAsync(run.Id, state, reason, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Automation run {Run} closed as {State} after its job settled", run.Id, state);
        return true;
    }

    private async Task<JobRecord?> FindJobForRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var active = await _jobs.ListAsync(new JobListQuery
        {
            Kind = JobKind.AutomationRun,
            States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted],
            Limit = 200,
        }, cancellationToken).ConfigureAwait(false);
        foreach (var job in active)
        {
            try
            {
                if (JobJson.Deserialize<AutomationRunPayload>(job.PayloadJson, "payload").RunId == runId)
                {
                    return job;
                }
            }
            catch (JobFailedException)
            {
            }
        }

        return null;
    }
}

/// <summary>
/// Listens to the job engine: completed scans and imports start triggered runs; automation jobs that end cancelled or failed close
/// their run record. Queued work is durable (a missed event is caught up at the next start).
/// </summary>
public sealed class AutomationCoordinator : IDisposable
{
    private readonly IJobScheduler _scheduler;
    private readonly AutomationService _service;
    private readonly ILogger<AutomationCoordinator> _logger;
    private readonly Lock _gate = new();
    private Task _pending = Task.CompletedTask;
    private bool _started;

    public AutomationCoordinator(IJobScheduler scheduler, AutomationService service, ILogger<AutomationCoordinator> logger)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Completes when every event received so far has been handled (tests).</summary>
    public Task IdleAsync()
    {
        lock (_gate)
        {
            return _pending;
        }
    }

    public void Start()
    {
        if (!_started)
        {
            _started = true;
            _scheduler.JobChanged += OnJobChanged;
        }
    }

    public void Dispose()
    {
        if (_started)
        {
            _scheduler.JobChanged -= OnJobChanged;
            _started = false;
        }
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (e.LiveProgress is not null)
        {
            return;
        }

        var job = e.Job;
        Func<Task>? work = null;
        if (job.State == JobState.Completed && job.Kind is JobKind.FolderScan or JobKind.ManagedImport)
        {
            work = () => _service.QueueTriggeredAsync(job);
        }
        else if (job.Kind == JobKind.AutomationRun && job.State is JobState.Cancelled or JobState.Failed)
        {
            work = async () =>
            {
                var payload = JobJson.Deserialize<AutomationRunPayload>(job.PayloadJson, "payload");
                if (await _service.Store.GetRunAsync(payload.RunId).ConfigureAwait(false) is { } run)
                {
                    await _service.ReconcileRunAsync(run with { JobId = job.Id }).ConfigureAwait(false);
                }
            };
        }

        if (work is null)
        {
            return;
        }

        lock (_gate)
        {
            _pending = Chain(_pending, work);
        }
    }

    private async Task Chain(Task previous, Func<Task> work)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or OperationCanceledException or JobFailedException or ArgumentException)
        {
            _logger.LogWarning(ex, "An automation trigger could not be handled; it is caught up at the next start");
        }
    }
}
