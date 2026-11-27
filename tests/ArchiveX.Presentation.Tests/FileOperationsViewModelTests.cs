using ArchiveX.App.ViewModels;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Jobs;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 19 UI flows on a real library: plan → preview (localized consequences) → approve → job → Operations page with per-file
/// results; conflicts offer "Keep both" (never replace); refused requests explain why in the UI language; comparison by SHA-256;
/// duplicate clean-up refuses an empty selection; the background hashing switch persists and drives the maintenance planner.
/// Recycle Bin operations are only planned here (the real Recycle Bin is never used by tests).
/// </summary>
public class FileOperationsViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PresentationHost Host, string Source, string Outside, Guid Item)> SetupAsync(string language = "en-US")
    {
        var host = await PresentationHost.CreateAsync(language: language);
        var source = host.Library.Directory.Combine("Belgelerim");
        var outside = host.Library.Directory.Combine("Dışarı");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(source, "rapor.txt"), "içerik");
        var registered = await host.Get<ISourceService>().RegisterAsync(source, null, Ct);
        await host.Get<IFolderScanner>().ScanAsync(registered.Id, null, Ct);
        var item = await host.Library.Catalog.FindByPathAsync(Path.Combine(source, "rapor.txt"), Ct);
        return (host, source, outside, item!.Id);
    }

    [Fact]
    public async Task A_copy_is_previewed_approved_run_as_a_job_and_reported_on_the_Operations_page()
    {
        var (host, source, outside, item) = await SetupAsync();
        using var _ = host;
        var scheduler = host.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var launcher = host.Get<FileOperationLauncher>();

        var attempt = await launcher.PlanTransferAsync(FileOperationKind.Copy, [item], outside, ConflictPolicy.Skip);

        var preview = Assert.IsType<FileOperationPreview>(attempt.Preview);
        Assert.Equal("Copy 1 file(s)?", preview.Title);
        Assert.Equal("Copy 1 file(s)", preview.PrimaryText);
        Assert.Contains(preview.Lines, l => l.Contains("only read", StringComparison.Ordinal));
        Assert.Contains(preview.Lines, l => l.Contains("ever overwritten", StringComparison.Ordinal));
        Assert.True(preview.CanApprove);
        Assert.False(preview.HasConflicts);
        Assert.Single(preview.Rows);
        Assert.False(File.Exists(Path.Combine(outside, "rapor.txt"))); // the preview changed nothing

        var (started, message) = await launcher.ApproveAsync(preview);
        Assert.True(started, message);
        var operations = host.Get<FileOperationsViewModel>();
        await operations.LoadAsync();
        var row = Assert.Single(operations.Operations);
        await scheduler.WaitForSettledAsync(row.JobId!.Value, Ct);
        await operations.LoadAsync();
        row = Assert.Single(operations.Operations);
        Assert.Equal("Completed", row.StatusText);
        Assert.Equal("1 done", row.CountsText);
        Assert.False(row.CanResume || row.CanRollBack);
        await operations.LoadDetailsAsync(row);
        Assert.Equal("Done", Assert.Single(operations.Details).Action);
        Assert.True(File.Exists(Path.Combine(outside, "rapor.txt")));
        Assert.True(File.Exists(Path.Combine(source, "rapor.txt")));
        Assert.Contains(host.Announcer.Said, a => a.Text.Contains("Operations page", StringComparison.Ordinal));
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task A_conflict_offers_keep_both_which_replans_with_a_new_name_and_never_replaces()
    {
        var (host, _, outside, item) = await SetupAsync();
        using var _h = host;
        File.WriteAllText(Path.Combine(outside, "rapor.txt"), "başka");
        var launcher = host.Get<FileOperationLauncher>();

        var first = (await launcher.PlanTransferAsync(FileOperationKind.Copy, [item], outside, ConflictPolicy.Skip)).Preview!;
        Assert.True(first.HasConflicts);
        Assert.False(first.CanApprove);
        Assert.Contains(first.Lines, l => l.Contains("already at the destination", StringComparison.Ordinal));

        var second = (await launcher.ReplanKeepingBothAsync(first)).Preview!;
        Assert.False(second.HasConflicts);
        Assert.True(second.CanApprove);
        Assert.EndsWith("rapor (2).txt", second.Plan.Items[0].DestinationPath, StringComparison.Ordinal);
        Assert.Equal(FileOperationState.Discarded, (await host.Get<ArchiveX.Application.FileOperations.IFileOperationStore>().GetAsync(first.Plan.Id, Ct))?.State
            ?? FileOperationState.Discarded);
    }

    [Theory]
    [InlineData("en-US", "Files can only be moved into a folder ArchiveX watches")]
    [InlineData("tr-TR", "Dosyalar yalnızca ArchiveX'in izlediği bir klasöre taşınabilir")]
    public async Task A_request_that_cannot_be_planned_is_explained_in_the_UI_language(string language, string expected)
    {
        var (host, _, outside, item) = await SetupAsync(language);
        using var _h = host;

        var attempt = await host.Get<FileOperationLauncher>().PlanTransferAsync(FileOperationKind.Move, [item], outside, ConflictPolicy.Skip);

        Assert.Null(attempt.Preview);
        Assert.StartsWith(expected, attempt.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Turkish_preview_is_fully_translated()
    {
        var (host, _, outside, item) = await SetupAsync("tr-TR");
        using var _h = host;
        var preview = (await host.Get<FileOperationLauncher>().PlanTransferAsync(FileOperationKind.Copy, [item], outside, ConflictPolicy.Skip)).Preview!;
        Assert.Equal("1 dosya kopyalansın mı?", preview.Title);
        Assert.Contains(preview.Lines, l => l.Contains("Hiçbir şeyin üzerine yazılmaz", StringComparison.Ordinal));
        Assert.Equal("Kopyala ve doğrula", preview.Rows[0].Action);
    }

    [Fact]
    public async Task Two_items_are_compared_by_their_content()
    {
        var (host, source, _, first) = await SetupAsync();
        using var _h = host;
        File.WriteAllText(Path.Combine(source, "kopya.txt"), "içerik");
        File.WriteAllText(Path.Combine(source, "farklı.txt"), "İÇERİK");
        var registered = (await host.Get<ISourceService>().ListSourcesAsync(Ct)).Single();
        await host.Get<IFolderScanner>().ScanAsync(registered.Id, null, Ct);
        var same = (await host.Library.Catalog.FindByPathAsync(Path.Combine(source, "kopya.txt"), Ct))!.Id;
        var different = (await host.Library.Catalog.FindByPathAsync(Path.Combine(source, "farklı.txt"), Ct))!.Id;
        var launcher = host.Get<FileOperationLauncher>();

        var identical = (await launcher.CompareAsync(first, same))!.Value;
        Assert.True(identical.Identical);
        Assert.Contains("identical", identical.Verdict, StringComparison.Ordinal);
        Assert.Contains(identical.Rows, r => r.Field == "Name" && r.Differs);
        Assert.Contains(identical.Rows, r => r.Field == "SHA-256" && !r.Differs);

        var differs = (await launcher.CompareAsync(first, different))!.Value;
        Assert.False(differs.Identical);
    }

    [Fact]
    public async Task Duplicate_clean_up_needs_marked_copies_and_the_background_switch_persists_and_plans_hashing()
    {
        var (host, _, _, _) = await SetupAsync();
        using var _h = host;
        var duplicates = host.Get<DuplicatesViewModel>();
        await duplicates.LoadAsync();
        Assert.False(duplicates.BackgroundHashing);
        var attempt = await duplicates.PlanCleanUpAsync(new DuplicateGroupRow("h", new string('a', 64), [], [], string.Empty));
        Assert.Null(attempt.Preview);
        Assert.StartsWith("Mark the copies to remove first", attempt.Error, StringComparison.Ordinal);

        duplicates.BackgroundHashing = true;
        await TestWait.UntilAsync(async () => await host.Get<IBackgroundHashingSettings>().IsEnabledAsync(Ct));
        var reloaded = host.Get<DuplicatesViewModel>();
        await reloaded.LoadAsync();
        Assert.True(reloaded.BackgroundHashing);

        // With a candidate needing a hash, the maintenance planner queues duplicate analysis at maintenance priority.
        File.Copy(host.Library.Directory.Combine("Belgelerim", "rapor.txt"), host.Library.Directory.Combine("Belgelerim", "rapor kopya.txt"));
        var registered = (await host.Get<ISourceService>().ListSourcesAsync(Ct)).Single();
        await host.Get<IFolderScanner>().ScanAsync(registered.Id, null, Ct);
        await host.Get<MaintenancePlanner>().PlanAsync(Ct);
        var queued = await host.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.DuplicateAnalysis, States = [JobState.Pending] }, Ct);
        Assert.Equal(JobPriority.Maintenance, Assert.Single(queued).Priority);

        await host.Get<IBackgroundHashingSettings>().SetEnabledAsync(false, Ct);
        await host.Get<IJobScheduler>().CancelAsync(queued[0].Id, Ct);
        await host.Get<MaintenancePlanner>().PlanAsync(Ct);
        Assert.Empty(await host.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.DuplicateAnalysis, States = [JobState.Pending] }, Ct));
    }
}

internal static class TestWait
{
    public static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
