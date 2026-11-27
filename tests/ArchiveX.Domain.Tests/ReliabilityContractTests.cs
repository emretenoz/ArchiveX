using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Domain.Tests;

/// <summary>Persisted values of the Phase 6 enums are pinned (stored in BackgroundJobs, ManagedBlobs, ActivityLog, IntegrityChecks).</summary>
public class ReliabilityContractTests
{
    [Fact]
    public void JobKind_names_and_values_are_stable()
    {
        // BackgroundJobs.job_type stores the name.
        // Phase 10 appended BlobRestore (8), Phase 12 ContentIndex (9), Phase 13 MediaAnalysis (10), Phase 15 SourceRemoval (11), Phase 14 AutomationRun (12) and AutomationRevert (13), Phase 17 PluginClassification (14), Phase 19 FileOperation (15); existing names and values are unchanged.
        string[] names = ["FolderScan", "ManagedImport", "BlobVerification", "DatabaseCheck", "DuplicateAnalysis", "SearchIndexRebuild", "CacheMaintenance", "BlobRestore", "ContentIndex", "MediaAnalysis", "SourceRemoval", "AutomationRun", "AutomationRevert", "PluginClassification", "FileOperation"];
        Assert.Equal(names, Enum.GetNames<JobKind>());
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15], Enum.GetValues<JobKind>().Select(v => (int)v));
    }

    [Fact]
    public void Priority_and_resource_class_values_are_stable()
    {
        Assert.Equal([0, 1, 2], Enum.GetValues<JobPriority>().Select(v => (int)v));
        Assert.True(JobPriority.User > JobPriority.Normal && JobPriority.Normal > JobPriority.Maintenance);
        Assert.Equal(0, (int)JobResourceClass.Disk);
        Assert.Equal(1, (int)JobResourceClass.Cpu);
    }

    [Fact]
    public void Health_and_verification_values_are_stable()
    {
        Assert.Equal([0, 1, 2, 3, 4], Enum.GetValues<HealthStatus>().Select(v => (int)v));
        Assert.Equal(0, (int)HealthStatus.NotChecked);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6], Enum.GetValues<BlobVerificationStatus>().Select(v => (int)v));
        Assert.Equal(2, (int)BlobVerificationStatus.Missing);
        Assert.Equal(4, (int)BlobVerificationStatus.HashMismatch);
    }

    [Fact]
    public void Activity_values_are_stable()
    {
        Assert.Equal(Enumerable.Range(0, 11), Enum.GetValues<ActivityCategory>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4], Enum.GetValues<ActivityResult>().Select(v => (int)v));
    }

    [Theory]
    [InlineData(JobState.Pending, JobState.Running, true)]
    [InlineData(JobState.Pending, JobState.Paused, true)]
    [InlineData(JobState.Pending, JobState.Cancelled, true)]
    [InlineData(JobState.Pending, JobState.Completed, false)]
    [InlineData(JobState.Running, JobState.Completed, true)]
    [InlineData(JobState.Running, JobState.Interrupted, true)]
    [InlineData(JobState.Running, JobState.Pending, true)]
    [InlineData(JobState.Paused, JobState.Running, false)]
    [InlineData(JobState.Paused, JobState.Pending, true)]
    [InlineData(JobState.Interrupted, JobState.Pending, true)]
    [InlineData(JobState.Interrupted, JobState.Completed, false)]
    [InlineData(JobState.Completed, JobState.Pending, false)]
    [InlineData(JobState.Completed, JobState.Failed, false)]
    [InlineData(JobState.Failed, JobState.Pending, true)]
    [InlineData(JobState.Cancelled, JobState.Pending, true)]
    [InlineData(JobState.Cancelled, JobState.Running, false)]
    public void Job_state_transitions_follow_the_state_machine(JobState from, JobState to, bool allowed) =>
        Assert.Equal(allowed, JobTransitions.IsAllowed(from, to));

    [Fact]
    public void Completed_jobs_are_terminal_and_cannot_be_retried()
    {
        Assert.True(JobTransitions.IsTerminal(JobState.Completed));
        Assert.False(JobTransitions.CanRetry(JobState.Completed));
        Assert.False(JobTransitions.CanCancel(JobState.Completed));
        Assert.True(JobTransitions.CanCancel(JobState.Interrupted));
        Assert.True(JobTransitions.CanResume(JobState.Interrupted));
        Assert.False(JobTransitions.CanResume(JobState.Running));
    }

    [Fact]
    public void Corruption_classification()
    {
        Assert.True(BlobVerificationStatus.HashMismatch.IsCorrupted());
        Assert.True(BlobVerificationStatus.SizeMismatch.IsCorrupted());
        Assert.False(BlobVerificationStatus.Missing.IsCorrupted());
        Assert.True(BlobVerificationStatus.Missing.IsProblem());
        Assert.False(BlobVerificationStatus.NotVerified.IsProblem());
    }
}
