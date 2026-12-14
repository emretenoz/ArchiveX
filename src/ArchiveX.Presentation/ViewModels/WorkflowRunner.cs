using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>What the user answered in one step's preview.</summary>
public enum WorkflowReviewChoice
{
    Cancel = 0,
    Approve = 1,
    KeepBoth = 2,
}

/// <summary>How a workflow ended.</summary>
public enum WorkflowOutcome
{
    /// <summary>Every step was approved and finished completely.</summary>
    Finished = 0,

    /// <summary>The user cancelled a step's preview; the steps before it stay done.</summary>
    Cancelled = 1,

    /// <summary>A step could not be planned (for example its folder is not available).</summary>
    PlanFailed = 2,

    /// <summary>A step was approved but did not start.</summary>
    StartFailed = 3,

    /// <summary>A step did not finish completely (a file was skipped, failed, kept or the job was paused); later steps were not planned.</summary>
    StepIncomplete = 4,
}

public sealed record WorkflowRunResult(WorkflowOutcome Outcome, int FinishedSteps, int TotalSteps, string Message)
{
    public bool Succeeded => Outcome == WorkflowOutcome.Finished;
}

/// <summary>Which step is being reviewed: "Step 2 of 3" and the step's kind, for the preview heading.</summary>
public sealed record WorkflowStepContext(int Number, int Total, PresetKind Kind, string Heading);

/// <summary>
/// Phase 20 completion (ADR-168): runs a workflow preset one step at a time. Step N+1 is planned only after step N finished completely,
/// so its preview shows the files as step N left them (ADR-153: "each step needs its own preview of the state the previous step
/// leaves"). Every step is planned, previewed and approved like a single operation, through <see cref="FileOperationLauncher"/>; a
/// cancelled preview is discarded and ends the workflow. Nothing is approved without the user's answer in that step's preview. A step
/// that does not finish completely stops the workflow: the user sees what happened on the Operations page and decides what next.
/// </summary>
public sealed class WorkflowRunner
{
    private readonly FileOperationLauncher _launcher;
    private readonly IFileOperationService _operations;
    private readonly IJobScheduler _scheduler;
    private readonly ILocalizer _l;
    private readonly ILogger<WorkflowRunner> _logger;

    public WorkflowRunner(FileOperationLauncher launcher, IFileOperationService operations, IJobScheduler scheduler, ILocalizer localizer, ILogger<WorkflowRunner> logger)
    {
        _launcher = launcher;
        _operations = operations;
        _scheduler = scheduler;
        _l = localizer;
        _logger = logger;
    }

    /// <param name="review">Shows one step's preview and returns the user's answer (the App shows the preview dialog).</param>
    public async Task<WorkflowRunResult> RunAsync(OperationPreset workflow, IReadOnlyList<Guid> itemIds,
        Func<WorkflowStepContext, FileOperationPreview, Task<WorkflowReviewChoice>> review, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(itemIds);
        ArgumentNullException.ThrowIfNull(review);
        if (workflow.Kind != PresetKind.Workflow || workflow.Steps is not { Count: > 0 } steps)
        {
            throw new ArgumentException("Not a workflow preset.", nameof(workflow));
        }

        var total = steps.Count;
        for (var i = 0; i < total; i++)
        {
            var step = steps[i];
            var context = new WorkflowStepContext(i + 1, total, step.Kind,
                _l.Format("Workflow_StepHeading", N(i + 1), N(total), _l.GetString("Workflow_StepKind_" + step.Kind)));
            var attempt = await PlanAsync(step, itemIds).ConfigureAwait(true);
            Guid? operationId = null;
            while (operationId is null)
            {
                if (attempt.Preview is not { } preview)
                {
                    return Stop(WorkflowOutcome.PlanFailed, i, total, attempt.Error ?? _l.GetString("FileOp_Problem_None"));
                }

                switch (await review(context, preview).ConfigureAwait(true))
                {
                    case WorkflowReviewChoice.Approve:
                        var (started, message) = await _launcher.ApproveAsync(preview).ConfigureAwait(true);
                        if (!started)
                        {
                            return Stop(WorkflowOutcome.StartFailed, i, total, message);
                        }

                        operationId = preview.Plan.Id;
                        break;
                    case WorkflowReviewChoice.KeepBoth:
                        attempt = await _launcher.ReplanKeepingBothAsync(preview).ConfigureAwait(true);
                        break;
                    default:
                        await _launcher.DiscardAsync(preview).ConfigureAwait(true);
                        return Stop(WorkflowOutcome.Cancelled, i, total, null);
                }
            }

            if (!await FinishedCompletelyAsync(operationId.Value, cancellationToken).ConfigureAwait(true))
            {
                return Stop(WorkflowOutcome.StepIncomplete, i, total, null);
            }
        }

        return new WorkflowRunResult(WorkflowOutcome.Finished, total, total, _l.Format("Workflow_Finished", N(total)));
    }

    private Task<PlanAttempt> PlanAsync(WorkflowStep step, IReadOnlyList<Guid> itemIds) => step.Kind switch
    {
        PresetKind.Rename when step.Rename is { } spec =>
            _launcher.PlanRenameAsync(itemIds, spec with { CultureName = spec.CultureName ?? CurrentCulture() }, step.Policy),
        PresetKind.Copy when step.Destination is { } d => _launcher.PlanTransferAsync(FileOperationKind.Copy, itemIds, d, step.Policy),
        PresetKind.Move when step.Destination is { } d => _launcher.PlanTransferAsync(FileOperationKind.Move, itemIds, d, step.Policy),
        _ => Task.FromResult(new PlanAttempt(null, _l.GetString("Workflow_StepInvalid"))),
    };

    /// <summary>Waits until the approved operation settles; true only when it finished and every row succeeded without a warning.</summary>
    private async Task<bool> FinishedCompletelyAsync(Guid operationId, CancellationToken cancellationToken)
    {
        try
        {
            var record = await _operations.GetAsync(operationId, cancellationToken).ConfigureAwait(true);
            if (record?.JobId is { } job)
            {
                await _scheduler.WaitForSettledAsync(job, cancellationToken).ConfigureAwait(true);
                record = await _operations.GetAsync(operationId, cancellationToken).ConfigureAwait(true);
            }

            return record is { State: FileOperationState.Finished } && record.Counts.IsCompleteSuccess;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException or IOException)
        {
            _logger.LogWarning(ex, "Waiting for workflow step {Operation} failed", operationId);
            return false;
        }
    }

    private WorkflowRunResult Stop(WorkflowOutcome outcome, int finished, int total, string? detail)
    {
        var step = N(finished + 1);
        var message = outcome switch
        {
            WorkflowOutcome.Cancelled => _l.Format("Workflow_Cancelled", step, N(finished)),
            WorkflowOutcome.StepIncomplete => _l.Format("Workflow_StepIncomplete", step),
            _ => _l.Format("Workflow_StepFailed", step, detail ?? string.Empty),
        };
        return new WorkflowRunResult(outcome, finished, total, message);
    }

    private static string N(int n) => n.ToString("N0", CultureInfo.CurrentCulture);

    private static string? CurrentCulture() => CultureInfo.CurrentUICulture.Name.Length > 0 ? CultureInfo.CurrentUICulture.Name : null;
}
