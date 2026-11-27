using ArchiveX.Domain.FileOperations;

namespace ArchiveX.Domain.Tests;

/// <summary>Phase 19: persisted values of the file-operation journal are pinned, and the step machine allows only its paths.</summary>
public class FileOperationContractTests
{
    [Fact]
    public void Persisted_values_are_stable()
    {
        Assert.Equal([1, 2, 3], Enum.GetValues<FileOperationKind>().Select(v => (int)v));
        Assert.Equal([0, 1], Enum.GetValues<ConflictPolicy>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3], Enum.GetValues<FileOperationState>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4], Enum.GetValues<OperationItemAction>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4], Enum.GetValues<OperationItemStep>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Enum.GetValues<OperationItemOutcome>().Select(v => (int)v));
        Assert.Equal(Enumerable.Range(0, 28), Enum.GetValues<OperationIssue>().Select(v => (int)v));
        Assert.Equal(16, (int)OperationIssue.NoRecycleBin);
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
        Assert.True(OperationSteps.SourceGone(OperationItemStep.SourceRemoved));
        Assert.False(OperationSteps.SourceGone(OperationItemStep.Committed));
    }
}
