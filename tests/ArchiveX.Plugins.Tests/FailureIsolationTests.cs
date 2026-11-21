using System.Diagnostics;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;
using ArchiveX.Tests.Support;

namespace ArchiveX.Plugins.Tests;

/// <summary>
/// Failure containment with real host processes (milestone criterion 1): the fault plugin crashes, hangs, throws, answers garbage or
/// exhausts memory inside the restricted host. ArchiveX stays usable, the catalog keeps exactly the labels of the last complete run,
/// failures are recorded (redacted) and repeated failures quarantine the plugin.
/// </summary>
[Collection(PluginProcessGroup.Name)]
public sealed class FailureIsolationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Short deadlines (3 s) only where a hang is the point; everything else keeps the production deadlines. A crashing host can take
    /// longer than 3 s to exit under load (FailFast goes through Windows Error Reporting), which would turn "Crashed" into "TimedOut".
    /// </summary>
    private static async Task<(PluginLab Lab, List<Guid> Ids)> PreparedAsync(int items = 3, bool shortDeadlines = false)
    {
        var lab = await PluginLab.CreateAsync(shortDeadlines ? PluginLab.ShortDeadlines : PluginDeadlines.Default);
        var ids = await lab.AddItemsAsync(items);
        return (lab, ids);
    }

    /// <summary>A first complete run ("ok" mode labels every item "seen"), then the given fault in a second run.</summary>
    private static async Task<PluginFailureKind> FaultAfterGoodRunAsync(PluginLab lab, string mode, string argument = "")
    {
        await lab.InstallFaultAsync("ok");
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
        await lab.SetModeAsync(mode, argument);
        var job = await lab.ClassifyAsync(PluginLab.FaultId);
        Assert.Equal(JobState.Failed, job.State);
        var info = (await lab.Plugins.GetAsync(PluginLab.FaultId, Ct))!;
        return info.Record.Failures[^1].Kind;
    }

    private static async Task AssertPreviousLabelsIntactAsync(PluginLab lab, IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            Assert.Equal(["seen"], (await lab.LabelsOfAsync(id)).Select(l => l.Label));
        }

        // No pending rows left and the database is consistent.
        Assert.Equal(0, await lab.PluginCatalog.DiscardPendingRunsAsync(Ct));
        var check = await lab.Library.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.True(check.Status == ArchiveX.Domain.Integrity.HealthStatus.Healthy, string.Join(", ", check.Findings));
    }

    [Fact]
    public async Task A_crashing_plugin_fails_its_run_and_keeps_the_previous_labels()
    {
        var (lab, ids) = await PreparedAsync();
        using var _ = lab;
        Assert.Equal(PluginFailureKind.Crashed, await FaultAfterGoodRunAsync(lab, "crash"));
        await AssertPreviousLabelsIntactAsync(lab, ids);
        Assert.False(lab.Plugins.IsActive(PluginLab.FaultId));
    }

    [Fact]
    public async Task A_crash_in_the_middle_of_a_run_discards_the_whole_run()
    {
        var (lab, ids) = await PreparedAsync(PluginClassificationJobHandler.PageSize + 20);
        using var _ = lab;
        Assert.Equal(PluginFailureKind.Crashed, await FaultAfterGoodRunAsync(lab, "crash-second"));
        await AssertPreviousLabelsIntactAsync(lab, [ids[0], ids[^1]]);
    }

    [Fact]
    public async Task A_hanging_plugin_is_ended_at_the_deadline()
    {
        var (lab, ids) = await PreparedAsync(shortDeadlines: true);
        using var _ = lab;
        var watch = Stopwatch.StartNew();
        Assert.Equal(PluginFailureKind.TimedOut, await FaultAfterGoodRunAsync(lab, "hang"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60));
        await AssertPreviousLabelsIntactAsync(lab, ids);
        Assert.DoesNotContain(Process.GetProcessesByName("ArchiveX.PluginHost"), p => IsChildOfThisLab(p, lab));
    }

    private static bool IsChildOfThisLab(Process process, PluginLab lab)
    {
        try
        {
            return process.MainModule?.FileName?.StartsWith(lab.Layout.Runtime, StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // AppContainer processes may refuse module queries; the ended host is gone anyway
        }
    }

    [Fact]
    public async Task Cancelling_a_run_stops_a_cooperative_plugin_and_ends_an_uncooperative_one()
    {
        foreach (var mode in new[] { "hang-cooperative", "hang" })
        {
            var (lab, ids) = await PreparedAsync();
            using var _ = lab;
            await lab.InstallFaultAsync("ok");
            Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
            await lab.SetModeAsync(mode);
            lab.Plugins.Deadlines = PluginDeadlines.Default; // the deadline must not win the race against the cancel
            var job = await lab.Jobs.EnqueueAsync(PluginClassificationJobHandler.Request(PluginLab.FaultId, PluginItemScope.All, null), Ct);
            await ArchiveX.Tests.Support.JobTestKit.WaitUntilAsync(() => Task.FromResult(lab.Plugins.IsActive(PluginLab.FaultId)));
            await Task.Delay(300, Ct);
            Assert.True(await lab.Jobs.CancelAsync(job.Job.Id, Ct));
            var end = await lab.Jobs.WaitAsync(job.Job.Id, TimeSpan.FromSeconds(30));
            Assert.Equal(JobState.Cancelled, end.State);
            await AssertPreviousLabelsIntactAsync(lab, ids);
            await ArchiveX.Tests.Support.JobTestKit.WaitUntilAsync(() => Task.FromResult(!lab.Plugins.IsActive(PluginLab.FaultId)));
        }
    }

    [Theory]
    [InlineData("throw", PluginFailureKind.PluginError)]
    [InlineData("unknown-item", PluginFailureKind.InvalidOutput)]
    [InlineData("too-many-labels", PluginFailureKind.InvalidOutput)]
    [InlineData("control-label", PluginFailureKind.InvalidOutput)]
    [InlineData("huge", PluginFailureKind.ProtocolViolation)]
    [InlineData("garbage-stdout", PluginFailureKind.ProtocolViolation)]
    // The GC heap limit (3/4 of the job limit) turns a runaway allocation into OutOfMemoryException; the job limit is the backstop.
    [InlineData("memory", PluginFailureKind.PluginError)]
    public async Task Misbehaving_plugins_are_contained(string mode, PluginFailureKind expected)
    {
        var (lab, ids) = await PreparedAsync();
        using var _ = lab;
        Assert.Equal(expected, await FaultAfterGoodRunAsync(lab, mode));
        await AssertPreviousLabelsIntactAsync(lab, ids);
    }

    [Fact]
    public async Task Plugin_exception_text_never_reaches_the_failure_history()
    {
        var (lab, _) = await PreparedAsync();
        using var __ = lab;
        await lab.InstallFaultAsync("init-throw", enable: false);
        var (result, detail) = await lab.Plugins.EnableAsync(PluginLab.FaultId, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels, PluginPermissions.WriteExport], Ct);
        Assert.Equal(PluginEnableResult.Failed, result);
        Assert.StartsWith(nameof(PluginFailureKind.InitializationFailed), detail, StringComparison.Ordinal);
        var failure = (await lab.Plugins.GetAsync(PluginLab.FaultId, Ct))!.Record.Failures[^1];
        Assert.Equal(PluginFailureKind.InitializationFailed, failure.Kind);
        Assert.DoesNotContain("secret", failure.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Users", failure.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False((await lab.Plugins.GetAsync(PluginLab.FaultId, Ct))!.Record.Enabled);
    }

    [Theory]
    [InlineData("init-hang", PluginFailureKind.TimedOut)]
    [InlineData("init-crash", PluginFailureKind.Crashed)]
    public async Task A_plugin_that_cannot_initialize_is_not_enabled(string mode, PluginFailureKind expected)
    {
        var (lab, _) = await PreparedAsync(shortDeadlines: mode == "init-hang");
        using var __ = lab;
        await lab.InstallFaultAsync(mode, enable: false);
        var (result, detail) = await lab.Plugins.EnableAsync(PluginLab.FaultId, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels, PluginPermissions.WriteExport], Ct);
        Assert.Equal(PluginEnableResult.Failed, result);
        Assert.StartsWith(expected.ToString(), detail, StringComparison.Ordinal);
        Assert.Equal(PluginStatus.Disabled, (await lab.Plugins.GetAsync(PluginLab.FaultId, Ct))!.Status);
    }

    [Fact]
    public async Task Repeated_failures_quarantine_the_plugin()
    {
        var (lab, _) = await PreparedAsync();
        using var __ = lab;
        await lab.InstallFaultAsync("crash");
        for (var i = 0; i < PluginService.QuarantineFailures; i++)
        {
            Assert.Equal(JobState.Failed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
        }

        var info = (await lab.Plugins.GetAsync(PluginLab.FaultId, Ct))!;
        Assert.True(info.Record.Quarantined);
        Assert.False(info.Record.Enabled);
        Assert.Equal(PluginStatus.Failed, info.Status);
        // No restart storm: further runs are refused at the boundary without starting a host.
        var refused = await Assert.ThrowsAsync<PluginPermissionException>(() =>
            lab.Plugins.OpenSessionAsync(PluginLab.FaultId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct));
        Assert.Equal(PluginRefusal.Quarantined, refused.Reason);
        // The user can enable it again explicitly.
        await lab.SetModeAsync("ok");
        await lab.EnableAsync(PluginLab.FaultId, PluginPermissions.ReadItems, PluginPermissions.WriteLabels, PluginPermissions.WriteExport);
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.FaultId)).State);
    }

    [Fact]
    public async Task A_plugin_exceeding_its_data_limit_is_disabled()
    {
        var (lab, _) = await PreparedAsync(1);
        using var __ = lab;
        await lab.InstallFaultAsync("fill-data", (PluginService.MaxDataBytes + 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
        _ = await lab.ClassifyAsync(PluginLab.FaultId);
        var info = (await lab.Plugins.GetAsync(PluginLab.FaultId, Ct))!;
        Assert.Contains(info.Record.Failures, f => f.Kind == PluginFailureKind.DataLimitExceeded);
        Assert.True(info.Record.Quarantined);
    }

    [Fact]
    public async Task A_failed_export_never_replaces_the_destination_and_leaves_no_partial_file()
    {
        var (lab, _) = await PreparedAsync(PluginExportService.PageSize + 5);
        using var __ = lab;
        await lab.InstallFaultAsync("export-throw-second");
        var destination = lab.Directory.Combine("existing.txt");
        await File.WriteAllTextAsync(destination, "previous export", Ct);
        var export = lab.Library.Get<PluginExportService>();
        await Assert.ThrowsAsync<PluginHostException>(() => export.ExportAsync(PluginLab.FaultId, PluginItemScope.All, destination, null, Ct));
        Assert.Equal("previous export", await File.ReadAllTextAsync(destination, Ct));
        Assert.Empty(Directory.GetFiles(lab.Directory.Path, "*.partial"));

        await lab.SetModeAsync("export-crash-second");
        await Assert.ThrowsAsync<PluginHostException>(() => export.ExportAsync(PluginLab.FaultId, PluginItemScope.All, destination, null, Ct));
        Assert.Equal("previous export", await File.ReadAllTextAsync(destination, Ct));

        await lab.SetModeAsync("export-nul");
        var invalid = await Assert.ThrowsAsync<PluginHostException>(() => export.ExportAsync(PluginLab.FaultId, PluginItemScope.All, destination, null, Ct));
        Assert.Equal(PluginFailureKind.InvalidOutput, invalid.Kind);
        Assert.Empty(Directory.GetFiles(lab.Directory.Path, "*.partial"));
    }

    [Fact]
    public async Task Ending_the_launcher_ends_every_host_process()
    {
        var (lab, _) = await PreparedAsync(1);
        using var __ = lab;
        await lab.InstallFaultAsync("hang-cooperative");
        await using var session = await lab.Plugins.OpenSessionAsync(PluginLab.FaultId, PluginExtensionTypes.MetadataClassifier, [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], Ct);
        using var host = Process.GetProcessById(session.ProcessId!.Value);
        // Closing the job handle (what happens when ArchiveX exits or crashes) ends the host.
        lab.Library.Get<ArchiveX.Infrastructure.Plugins.PluginHostLauncher>().Dispose();
        Assert.True(host.WaitForExit(10_000));
    }
}
