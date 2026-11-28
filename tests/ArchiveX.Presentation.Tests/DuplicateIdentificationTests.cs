using ArchiveX.App.ViewModels;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Check #2 (CHECK2-037): two copies of a duplicate that share a name and a long folder prefix stay distinguishable — on the page (the
/// full path is the row text, never shortened) and in the clean-up preview, the last step before anything goes to the Recycle Bin.
/// The plan is only previewed: the real Recycle Bin is never used by tests.
/// </summary>
public class DuplicateIdentificationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Same_named_copies_in_similar_long_folders_are_distinguishable_on_the_page_and_in_the_preview(string language)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        var root = host.Library.Directory.Combine("Belgelerim");
        var prefix = Path.Combine(root, "Arşiv 2024 Çalışma Belgeleri ve Uzun Klasör Adları", "İş Müşteri Dosyaları Şubat");
        var first = Path.Combine(prefix + " Ö", "Teklif", "rapor.txt");
        var second = Path.Combine(prefix + " Ü", "Teklif", "rapor.txt");
        foreach (var file in new[] { first, second })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "aynı içerik");
        }

        var source = await host.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await host.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        var scheduler = host.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var duplicates = host.Get<DuplicatesViewModel>();
        await duplicates.AnalyzeAsync();
        var job = Assert.Single(await host.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.DuplicateAnalysis }, Ct));
        await scheduler.WaitForSettledAsync(job.Id, Ct);
        await duplicates.LoadAsync();

        var group = Assert.Single(duplicates.Groups);
        Assert.Equal(2, group.Copies.Count);
        Assert.Equal(new[] { first, second }.Order(), group.Copies.Select(c => c.Location).Order()); // the whole path, not shortened
        Assert.NotEqual(group.Copies[0].MarkName, group.Copies[1].MarkName);

        var marked = group.Copies.Single(c => c.Path == second);
        marked.IsMarked = true;
        var attempt = await duplicates.PlanCleanUpAsync(group);
        var preview = Assert.IsType<FileOperationPreview>(attempt.Preview);
        var row = Assert.Single(preview.Rows, r => !r.IsProblem);
        Assert.Contains(second, row.Detail, StringComparison.Ordinal); // what goes to the Recycle Bin
        Assert.Contains(first, row.Detail, StringComparison.Ordinal);  // and the copy that stays
        Assert.True(File.Exists(first) && File.Exists(second)); // previewing changed nothing
    }
}
