using System.Text.Json;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 15: a scan job is killed for real (Process.Kill of <c>ArchiveX.CrashHelper</c>) in the middle of its walk, after it saved a
/// checkpoint. The next start reconciles the job (Interrupted), resumes it automatically from the checkpoint with the same scan
/// number, and the catalog ends exactly as one uninterrupted scan would leave it: every file once, nothing missing.
/// </summary>
public class ScanProcessKillTests
{
    [Fact]
    public async Task A_scan_killed_mid_walk_resumes_from_its_checkpoint_after_restart()
    {
        using var dir = new TestDirectory();
        var folder = dir.Combine("Arşiv");
        const int Folders = 400;
        for (var d = 0; d < Folders; d++)
        {
            for (var f = 0; f < 2; f++)
            {
                HybridFixture.WriteFile(Path.Combine(folder, $"k-{d:000}", $"d-{f}.bin"), 50 + f, d * 2 + f);
            }
        }

        var lines = await ProcessKillTests.RunAndKillAsync(dir.Combine("appdata"), "DIR", l => l.StartsWith("DIR ", StringComparison.Ordinal) && l != "DIR 1",
            "scan", folder);
        Assert.Contains("CHECKPOINTED", lines);
        Assert.DoesNotContain("SCAN-DONE", lines);
        var jobId = Guid.Parse(lines.Single(l => l.StartsWith("JOB ", StringComparison.Ordinal))[4..]);

        using var lib = await CreateAsync(dir);
        var job = await lib.Get<JobScheduler>().WaitAsync(jobId, TimeSpan.FromMinutes(2));

        Assert.Equal(JobState.Completed, job.State);
        Assert.True(job.Attempt >= 2);
        using var result = JsonDocument.Parse(job.ResultJson!);
        Assert.True(result.RootElement.GetProperty("resumed").GetBoolean());
        Assert.Equal(0, result.RootElement.GetProperty("markedMissing").GetInt64());
        Assert.Equal(Folders * 2, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        var page = await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 500 }, Ct);
        Assert.All(page.Items, i => Assert.Equal(Domain.Library.AvailabilityStatus.Available, i.Availability));
    }
}
