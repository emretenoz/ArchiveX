using ArchiveX.Domain.FileOperations;

namespace ArchiveX.Domain.Tests;

/// <summary>Phase 19: persisted values of the file-operation journal are pinned, and the step machine allows only its paths.</summary>
public class FileOperationContractTests
{
    [Fact]
    public void Persisted_values_are_stable()
    {
        Assert.Equal([1, 2, 3, 4, 5], Enum.GetValues<FileOperationKind>().Select(v => (int)v));
        Assert.Equal([0, 1], Enum.GetValues<ConflictPolicy>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3], Enum.GetValues<FileOperationState>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4], Enum.GetValues<OperationItemAction>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4], Enum.GetValues<OperationItemStep>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Enum.GetValues<OperationItemOutcome>().Select(v => (int)v));
        // Check #2 (CHECK2-023) appended ExecutableExtension = 33, the safety re-audit (RA-06) NotInRecycleBin = 34; every earlier value is unchanged.
        Assert.Equal(Enumerable.Range(0, 36), Enum.GetValues<OperationIssue>().Select(v => (int)v));
        Assert.Equal(16, (int)OperationIssue.NoRecycleBin);
        Assert.Equal(32, (int)OperationIssue.ChangedSinceOperation);
        Assert.Equal(33, (int)OperationIssue.ExecutableExtension);
        Assert.Equal(34, (int)OperationIssue.NotInRecycleBin);
        Assert.Equal(35, (int)OperationIssue.ProtectedLocation);
        Assert.Equal([0, 1, 2], Enum.GetValues<Reversibility>().Select(v => (int)v));
        Assert.Equal(15, (int)Jobs.JobKind.FileOperation);
        Assert.Equal(ConflictPolicy.Skip, default(ConflictPolicy)); // the default never overwrites, renames or replaces
    }

    [Theory]
    [InlineData(OperationItemAction.Copy, "Pending,Prepared,Done")]
    [InlineData(OperationItemAction.Rename, "Pending,Prepared,SourceRemoved,Done")]
    [InlineData(OperationItemAction.CopyThenRecycle, "Pending,Prepared,Committed,SourceRemoved,Done")]
    [InlineData(OperationItemAction.Recycle, "Pending,Prepared,SourceRemoved,Done")]
    [InlineData(OperationItemAction.Skip, "Pending,Done")]
    public void Each_action_has_one_path_of_steps(OperationItemAction action, string expected)
    {
        Assert.Equal(expected, string.Join(",", OperationSteps.PathOf(action)));
        var path = OperationSteps.PathOf(action);
        for (var i = 0; i + 1 < path.Count; i++)
        {
            Assert.True(OperationSteps.IsAllowed(action, path[i], path[i + 1]));
        }
    }

    [Fact]
    public void Steps_cannot_be_skipped_or_reversed_except_a_staging_copy_back_to_pending()
    {
        Assert.False(OperationSteps.IsAllowed(OperationItemAction.CopyThenRecycle, OperationItemStep.Pending, OperationItemStep.Committed));
        Assert.False(OperationSteps.IsAllowed(OperationItemAction.CopyThenRecycle, OperationItemStep.Prepared, OperationItemStep.SourceRemoved)); // never remove before commit
        Assert.False(OperationSteps.IsAllowed(OperationItemAction.CopyThenRecycle, OperationItemStep.SourceRemoved, OperationItemStep.Committed));
        Assert.False(OperationSteps.IsAllowed(OperationItemAction.Recycle, OperationItemStep.Pending, OperationItemStep.SourceRemoved)); // never recycle unverified
        Assert.False(OperationSteps.IsAllowed(OperationItemAction.Copy, OperationItemStep.Done, OperationItemStep.Done));
        Assert.True(OperationSteps.IsAllowed(OperationItemAction.Copy, OperationItemStep.Prepared, OperationItemStep.Pending));
        Assert.True(OperationSteps.IsAllowed(OperationItemAction.CopyThenRecycle, OperationItemStep.Prepared, OperationItemStep.Pending));
        Assert.False(OperationSteps.IsAllowed(OperationItemAction.Rename, OperationItemStep.Prepared, OperationItemStep.Pending));
        Assert.All(Enum.GetValues<OperationItemStep>().Where(s => s != OperationItemStep.Done),
            s => Assert.True(OperationSteps.IsAllowed(OperationItemAction.CopyThenRecycle, s, OperationItemStep.Done)));
    }

    [Fact]
    public void Only_a_complete_success_counts_as_success()
    {
        Assert.True(new OperationCounts(3, 3, 0, 0, 0, 0, 0, 0, 0).IsCompleteSuccess);
        Assert.False(new OperationCounts(90, 82, 3, 1, 4, 0, 0, 0, 0).IsCompleteSuccess);
        Assert.False(new OperationCounts(2, 1, 0, 0, 0, 0, 1, 0, 0).IsCompleteSuccess); // a kept original is not a completed move
        Assert.False(OperationCounts.Empty.IsCompleteSuccess);
        // RA-06: a row done with a warning (not found in the Recycle Bin) is not a complete success and needs attention.
        Assert.False(new OperationCounts(2, 2, 0, 0, 0, 0, 0, 0, 0) { Warnings = 1 }.IsCompleteSuccess);
        Assert.True(new OperationCounts(2, 2, 0, 0, 0, 0, 0, 0, 0) { Warnings = 1 }.HasProblems);
        Assert.True(OperationSteps.SourceGone(OperationItemStep.SourceRemoved));
        Assert.False(OperationSteps.SourceGone(OperationItemStep.Committed));
    }

    // ------------------------------------------------------------------ Phase 20 command model (ADR-152)

    [Theory]
    [InlineData(FileOperationKind.Copy, Reversibility.NotReversible)]
    [InlineData(FileOperationKind.Recycle, Reversibility.NotReversible)]
    [InlineData(FileOperationKind.Move, Reversibility.PartlyReversible)]
    [InlineData(FileOperationKind.Rename, Reversibility.Reversible)]
    [InlineData(FileOperationKind.Undo, Reversibility.Reversible)]
    public void Every_kind_declares_whether_it_is_reversible(FileOperationKind kind, Reversibility expected) =>
        Assert.Equal(expected, OperationCommands.ReversibilityOf(kind));

    [Fact]
    public void Only_a_succeeded_same_volume_rename_row_is_reversible()
    {
        foreach (var kind in Enum.GetValues<FileOperationKind>())
        {
            foreach (var action in Enum.GetValues<OperationItemAction>())
            {
                foreach (var outcome in Enum.GetValues<OperationItemOutcome>())
                {
                    var expected = kind is FileOperationKind.Move or FileOperationKind.Rename or FileOperationKind.Undo
                        && action == OperationItemAction.Rename && outcome == OperationItemOutcome.Succeeded;
                    Assert.Equal(expected, OperationCommands.IsReversible(kind, action, outcome));
                    // A row that changed the disk is either reversible or reported as "cannot be undone" — never silently neither.
                    if (OperationSteps.ChangedDisk(outcome))
                    {
                        Assert.NotEqual(OperationCommands.IsReversible(kind, action, outcome), OperationCommands.IsIrreversibleChange(kind, action, outcome));
                    }
                }
            }
        }

        Assert.True(OperationCommands.IsIrreversibleChange(FileOperationKind.Move, OperationItemAction.CopyThenRecycle, OperationItemOutcome.Succeeded));
        Assert.True(OperationCommands.IsIrreversibleChange(FileOperationKind.Copy, OperationItemAction.Copy, OperationItemOutcome.Succeeded));
        Assert.False(OperationCommands.IsIrreversibleChange(FileOperationKind.Rename, OperationItemAction.Skip, OperationItemOutcome.Skipped));
    }
}
