using ArchiveX.Application.Activity;
using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Security;

/// <summary>
/// Phase 9 F-03: redacted reports and the clipboard summary contain no file or folder names, user name, hashes or secrets,
/// whatever error text the jobs and checks produced.
/// </summary>
public class DiagnosticsPrivacyTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Failure_texts_with_nested_personal_paths_and_hashes_are_redacted()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("Aile Arşivi");
        var nested = Path.Combine(root, "Sağlık Raporları", "tahlil-sonucu.pdf");
        HybridFixture.WriteFile(nested, 100, 1);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await lib.RunAsync(JobRequests.Scan(source.Id, "Aile Arşivi"));
        var hash = new string('c', 64);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await lib.Get<IActivityLog>().RecordAsync(new NewActivity(ActivityCategory.Job, ActivityResult.Failed, "job.failed", "failed")
        {
            ErrorDetails = $"cannot read '{nested}' (blob {hash}); also {Path.Combine(profile, "Masaüstü Notları", "şifreler.txt")} password=hunter2",
        }, Ct);
        var diagnostics = lib.Get<DiagnosticsService>();

        var report = DecodedJson(await diagnostics.BuildReportAsync(new DiagnosticExportOptions(), Ct));
        var summary = await diagnostics.BuildSummaryAsync(Ct);

        foreach (var text in new[] { report, summary })
        {
            foreach (var leak in new[] { "Sağlık", "tahlil", "Masaüstü", "şifreler", "hunter2", hash, lib.Directory.Path, Environment.UserName })
            {
                Assert.DoesNotContain(leak, text, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Contains("<source-1>", report, StringComparison.Ordinal);
        Assert.Contains("<hash>", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Embedded_media_metadata_never_reaches_diagnostic_reports()
    {
        // Phase 13: coordinates (stored after opting in), camera, tags and keywords live in MediaInfo; neither export reads it.
        using var lib = await CreateAsync();
        var item = await lib.AddReferencedAsync("tatil.jpg");
        var media = lib.Get<ArchiveX.Application.Media.IMediaCatalog>();
        await media.SetStoresLocationsAsync(true, Ct);
        await media.SaveAsync([new ArchiveX.Application.Media.MediaResult(item.Id, "m1|x", new ArchiveX.Application.Media.MediaAnalysis
        {
            State = ArchiveX.Domain.Media.MediaAnalysisState.Analyzed,
            CameraMake = "GizliKameraMarkası",
            CameraModel = "SeriNo-998877",
            Title = "Ev adresim",
            Artist = "Kişisel Ad Soyad",
            Keywords = ["özelanahtar"],
            Location = new ArchiveX.Application.Media.GeoPosition(41.0123456, 29.0654321, 77),
        })], Ct);
        var diagnostics = lib.Get<DiagnosticsService>();

        foreach (var options in new[] { new DiagnosticExportOptions(), new DiagnosticExportOptions { IncludeAbsolutePaths = true } })
        {
            var report = DecodedJson(await diagnostics.BuildReportAsync(options, Ct));
            foreach (var leak in new[] { "GizliKamera", "SeriNo", "Ev adresim", "Kişisel Ad", "özelanahtar", "41.0123", "29.0654" })
            {
                Assert.DoesNotContain(leak, report, StringComparison.OrdinalIgnoreCase);
            }
        }

        var source = File.ReadAllText(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.Application", "Diagnostics", "DiagnosticsService.cs"));
        Assert.DoesNotContain("MediaInfo", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\\.\C:\report.json")]
    [InlineData(@"C:\folder\report.json:stream")]
    [InlineData(@"C:\folder\NUL.json")]
    public async Task Exports_go_only_to_ordinary_file_paths(string destination)
    {
        using var lib = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Get<DiagnosticsService>().ExportAsync(destination, new DiagnosticExportOptions(), Ct));
    }
}
