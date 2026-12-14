using System.Reflection;
using System.Runtime.CompilerServices;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>
/// Phase 20 completion (ADR-168): a workflow runs one step at a time. Step N+1 is planned only after step N was approved and finished
/// completely, every step has its own preview and approval, a cancelled preview is discarded and ends the workflow, and a step that does
/// not finish completely stops the workflow before anything else is planned.
/// </summary>
public sealed class WorkflowRunnerTests
{
    private static readonly string Folder = OperatingSystem.IsWindows() ? @"D:\Arşiv" : "/media/Arşiv";
    private static readonly string Backup = OperatingSystem.IsWindows() ? @"E:\Yedek" : "/media/Yedek";
    private static readonly Guid[] Items = [Guid.NewGuid(), Guid.NewGuid()];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeOperations _ops = new();
    private readonly ResourceFileLocalizer _l = new();

    private WorkflowRunner Create()
    {
        var comparison = (FileComparisonService)RuntimeHelpers.GetUninitializedObject(typeof(FileComparisonService)); // not used by the runner
        var launcher = new FileOperationLauncher(_ops, comparison, _l, new SilentAnnouncer(), NullLogger<FileOperationLauncher>.Instance, new FixedSettings());
        return new WorkflowRunner(launcher, _ops, SettledScheduler.Create(_ops), _l, NullLogger<WorkflowRunner>.Instance);
    }

    private static OperationPreset Workflow(params WorkflowStep[] steps) =>
        new() { Id = Guid.NewGuid(), Name = "Gezi", Kind = PresetKind.Workflow, Steps = steps };

    private static WorkflowStep Rename => new() { Kind = PresetKind.Rename, Rename = new RenameSpec { Template = "Gezi {n}" } };

    private static WorkflowStep Move => new() { Kind = PresetKind.Move, Destination = Folder, Policy = ConflictPolicy.KeepBoth };

    private static WorkflowStep Copy => new() { Kind = PresetKind.Copy, Destination = Backup };

    [Fact]
    public async Task Each_step_is_planned_only_after_the_previous_one_finished_and_has_its_own_approval()
    {
        var headings = new List<string>();
        var result = await Create().RunAsync(Workflow(Rename, Move, Copy), Items, (step, preview) =>
        {
            headings.Add(step.Heading);
            // Every earlier step has finished before this one is planned.
            Assert.All(_ops.Approved, id => Assert.Equal(FileOperationState.Finished, _ops.Records[id].State));
            Assert.Equal(step.Number - 1, _ops.Approved.Count);
            return Task.FromResult(WorkflowReviewChoice.Approve);
        }, Ct);

        Assert.Equal(WorkflowOutcome.Finished, result.Outcome);
        Assert.Equal(3, result.FinishedSteps);
        Assert.Equal("Workflow finished: all 3 steps were approved and completed.", result.Message);
        Assert.Equal(["Step 1 of 3: rename", "Step 2 of 3: move", "Step 3 of 3: copy"], headings);
        Assert.Equal([FileOperationKind.Rename, FileOperationKind.Move, FileOperationKind.Copy], _ops.Requests.Select(r => r.Kind));
        Assert.All(_ops.Requests, r => Assert.Equal(Items, r.Targets.Select(t => t.ItemId)));
        Assert.Equal((Folder, ConflictPolicy.KeepBoth), (_ops.Requests[1].Destination, _ops.Requests[1].Policy));
        Assert.Equal(Backup, _ops.Requests[2].Destination);
    }

    [Fact]
    public async Task Cancelling_a_step_discards_its_plan_and_plans_nothing_after_it()
    {
        var result = await Create().RunAsync(Workflow(Rename, Move), Items, (step, _) =>
            Task.FromResult(step.Number == 1 ? WorkflowReviewChoice.Approve : WorkflowReviewChoice.Cancel), Ct);

        Assert.Equal(WorkflowOutcome.Cancelled, result.Outcome);
        Assert.Equal(1, result.FinishedSteps);
        Assert.Single(_ops.Approved);
        Assert.Single(_ops.Discarded);
        Assert.Equal(2, _ops.Requests.Count);
        Assert.Equal("Workflow stopped at step 2. 1 earlier step(s) stay done; nothing else was changed.", result.Message);
    }

    [Fact]
    public async Task A_step_that_does_not_finish_completely_stops_the_workflow()
    {
        _ops.FailKinds.Add(FileOperationKind.Rename);

        var result = await Create().RunAsync(Workflow(Rename, Move), Items, (_, _) => Task.FromResult(WorkflowReviewChoice.Approve), Ct);

        Assert.Equal(WorkflowOutcome.StepIncomplete, result.Outcome);
        Assert.Equal(0, result.FinishedSteps);
        Assert.Single(_ops.Requests); // the move was never planned
        Assert.StartsWith("Step 1 did not finish completely", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keep_both_replans_the_same_step_and_only_the_new_plan_is_approved()
    {
        var answers = new Queue<WorkflowReviewChoice>([WorkflowReviewChoice.KeepBoth, WorkflowReviewChoice.Approve, WorkflowReviewChoice.Approve]);
        var result = await Create().RunAsync(Workflow(Move, Copy), Items, (_, _) => Task.FromResult(answers.Dequeue()), Ct);

        Assert.Equal(WorkflowOutcome.Finished, result.Outcome);
        Assert.Equal(3, _ops.Requests.Count);
        Assert.Equal(ConflictPolicy.KeepBoth, _ops.Requests[1].Policy);
        Assert.Single(_ops.Discarded);
        Assert.Equal(2, _ops.Approved.Count);
        Assert.DoesNotContain(_ops.Discarded[0], _ops.Approved);
    }

    [Fact]
    public async Task A_step_that_cannot_be_planned_ends_the_workflow_with_the_reason()
    {
        _ops.RefuseKinds.Add(FileOperationKind.Move);

        var result = await Create().RunAsync(Workflow(Rename, Move), Items, (_, _) => Task.FromResult(WorkflowReviewChoice.Approve), Ct);

        Assert.Equal(WorkflowOutcome.PlanFailed, result.Outcome);
        Assert.Equal(1, result.FinishedSteps);
        Assert.StartsWith("Step 2 could not be done: ", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_workflow_preset_can_be_run()
    {
        var notWorkflow = new OperationPreset { Id = Guid.NewGuid(), Name = "x", Kind = PresetKind.Move, Destination = Folder };
        await Assert.ThrowsAsync<ArgumentException>(() => Create().RunAsync(notWorkflow, Items, (_, _) => Task.FromResult(WorkflowReviewChoice.Approve), Ct));
        Assert.Empty(_ops.Requests);
    }

    private sealed class FixedSettings : ISettingsService
    {
        public AppSettings Current { get; } = new() { AdvancedFeaturesEnabled = true };

        public event EventHandler<AppSettings>? Changed { add { } remove { } }

        public Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>Plans one row per target; an approved operation "runs" when its job is awaited.</summary>
    private sealed class FakeOperations : IFileOperationService
    {
        public List<FileOperationRequest> Requests { get; } = [];

        public List<Guid> Approved { get; } = [];

        public List<Guid> Discarded { get; } = [];

        public HashSet<FileOperationKind> FailKinds { get; } = [];

        public HashSet<FileOperationKind> RefuseKinds { get; } = [];

        public Dictionary<Guid, FileOperationRecord> Records { get; } = [];

        public Dictionary<Guid, Guid> Jobs { get; } = [];

        public Task<FileOperationPlan> PlanAsync(FileOperationRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (RefuseKinds.Contains(request.Kind))
            {
                throw new IOException("The folder is not available.");
            }

            var plan = new FileOperationPlan
            {
                Id = Guid.NewGuid(),
                Kind = request.Kind,
                Policy = request.Policy,
                Destination = request.Destination,
                CreatedUtc = DateTimeOffset.UnixEpoch,
                Items = [.. request.Targets.Select((t, i) => new PlannedItem
                {
                    Seq = i,
                    ItemId = t.ItemId,
                    DisplayName = "IMG_" + i + ".jpg",
                    Action = request.Kind == FileOperationKind.Copy ? OperationItemAction.Copy : OperationItemAction.Rename,
                })],
            };
            Records[plan.Id] = new FileOperationRecord { Id = plan.Id, Kind = plan.Kind, State = FileOperationState.Planned, ItemCount = plan.Items.Count };
            return Task.FromResult(plan);
        }

        public Task<Guid> ApproveAsync(Guid operationId, CancellationToken cancellationToken = default)
        {
            var job = Guid.NewGuid();
            Approved.Add(operationId);
            Jobs[job] = operationId;
            Records[operationId] = Records[operationId] with { State = FileOperationState.Approved, JobId = job };
            return Task.FromResult(job);
        }

        /// <summary>Called by the scheduler fake when the runner waits for the job.</summary>
        public void Finish(Guid job)
        {
            var id = Jobs[job];
            var r = Records[id];
            var n = r.ItemCount;
            var counts = FailKinds.Contains(r.Kind) ? new OperationCounts(n, n - 1, 0, 1, 0, 0, 0, 0, 0) : new OperationCounts(n, n, 0, 0, 0, 0, 0, 0, 0);
            Records[id] = r with { State = FileOperationState.Finished, Counts = counts };
        }

        public Task<bool> DiscardAsync(Guid operationId, CancellationToken cancellationToken = default)
        {
            Discarded.Add(operationId);
            Records[operationId] = Records[operationId] with { State = FileOperationState.Discarded };
            return Task.FromResult(true);
        }

        public Task<FileOperationRecord?> GetAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Records.TryGetValue(operationId, out var r) ? r : null);

        public Task<bool> RollBackAsync(Guid operationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ResumeAsync(Guid operationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<FileOperationRecord>> ListAsync(int limit = 100, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<OperationItemRecord>> GetItemsAsync(Guid operationId, int afterSeq = -1, int limit = 500, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Only <see cref="IJobScheduler.WaitForSettledAsync"/> is used: the job "runs" then.</summary>
    public class SettledScheduler : DispatchProxy
    {
        private FakeOperations? _ops;

        internal static IJobScheduler Create(object ops)
        {
            var proxy = Create<IJobScheduler, SettledScheduler>();
            ((SettledScheduler)(object)proxy)._ops = (FakeOperations)ops;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IJobScheduler.WaitForSettledAsync))
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            _ops!.Finish((Guid)args![0]!);
            return Task.FromResult<JobRecord>(null!);
        }
    }
}
