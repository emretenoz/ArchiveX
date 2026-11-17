using System.Text.Json;
using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Recovery;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Preview;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

public class CleanupAndDiagnosticsTests
{
    [Fact]
    public async Task Only_abandoned_staging_copies_are_offered_and_only_confirmed_ones_are_deleted()
    {
        using var lib = await CreateAsync();
        await lib.ImportAsync(("kept.bin", 2000, 1));
        var vault = await lib.VaultAsync();
        var before = HybridFixture.Snapshot(vault.Blobs);
        var abandonedA = Path.Combine(vault.Staging, Guid.NewGuid().ToString("N") + ".partial");
        var abandonedB = Path.Combine(vault.Staging, Guid.NewGuid().ToString("N") + ".partial");
        var inUse = Path.Combine(vault.Staging, Guid.NewGuid().ToString("N") + ".partial");
        var notOurs = Path.Combine(vault.Staging, "user-notes.txt");
        foreach (var f in new[] { abandonedA, abandonedB, inUse, notOurs })
        {
            await File.WriteAllTextAsync(f, "x", Ct);
        }

        // A journal row still Running owns 'inUse' (as during an import).
        await lib.Get<IImportJournal>().StartAsync(lib.Directory.Combine("src.bin"), inUse, 1, Ct);
        var service = lib.Get<TemporaryArtifactService>();

        var found = await service.FindAsync(Ct);
        var staging = found.Where(a => a.Source == "staging").Select(a => a.Path).Order().ToArray();
        Assert.Equal(new[] { abandonedA, abandonedB }.Order(), staging);

        var report = await service.DeleteAsync(found.Where(a => a.Path == abandonedA).ToArray(), Ct);

        Assert.Equal(1, report.Deleted);
        Assert.False(File.Exists(abandonedA));
        Assert.True(File.Exists(abandonedB)); // not confirmed: kept
        Assert.True(File.Exists(inUse));
        Assert.True(File.Exists(notOurs));
        Assert.Equal(before, HybridFixture.Snapshot(vault.Blobs));
    }

    [Fact]
    public async Task Forged_cleanup_requests_outside_ArchiveX_temporary_folders_are_refused()
    {
        using var lib = await CreateAsync();
        var precious = HybridFixture.WriteFile(lib.Directory.Combine("user", "precious.partial"), 100);
        var userFolder = lib.Directory.Combine("user");
        var service = lib.Get<TemporaryArtifactService>();

        var report = await service.DeleteAsync(
        [
            new TemporaryArtifact("staging", precious, 100, DateTimeOffset.UtcNow, "forged"),
            new TemporaryArtifact("open-copies", userFolder, 100, DateTimeOffset.UtcNow, "forged"),
            new TemporaryArtifact("unknown", precious, 100, DateTimeOffset.UtcNow, "forged"),
        ], Ct);

        Assert.Equal(0, report.Deleted);
        Assert.Equal(3, report.Failed.Count);
        Assert.True(File.Exists(precious));
        Assert.True(Directory.Exists(userFolder));
    }

    [Fact]
    public async Task Old_open_with_copies_are_listed_and_removed_only_inside_the_cache()
    {
        using var lib = await CreateAsync();
        var copies = lib.Get<TemporaryCopies>();
        var old = Path.Combine(copies.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(old);
        await File.WriteAllTextAsync(Path.Combine(old, "fatura.pdf"), "copy", Ct);
        Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        var fresh = Path.Combine(copies.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fresh);

        var found = (await lib.Get<TemporaryArtifactService>().FindAsync(Ct)).Where(a => a.Source == "open-copies").ToArray();
        var artifact = Assert.Single(found);
        Assert.Equal(old, artifact.Path);
        Assert.Equal(4, artifact.SizeBytes);
        Assert.Equal(1, (await lib.Get<TemporaryArtifactService>().DeleteAsync(found, Ct)).Deleted);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
    }

    [Fact]
    public async Task Diagnostic_exports_are_redacted_by_default_and_detailed_only_on_request()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("Gizli Belgeler");
        HybridFixture.WriteFile(Path.Combine(root, "maaş-bordrosu-2026.pdf"), 1000, 1);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await lib.RunAsync(JobRequests.Scan(source.Id, "Gizli Belgeler"));
        await lib.ImportAsync(("tapu senedi.pdf", 2000, 2));
        // A failure whose message contains a path and a secret.
        await lib.Get<Application.Activity.IActivityLog>().RecordAsync(new Application.Activity.NewActivity(ActivityCategory.Job, ActivityResult.Failed, "job.failed",
            $"failed reading {Path.Combine(root, "maaş-bordrosu-2026.pdf")}") { ErrorDetails = $"token=abc123 at {Path.Combine(root, "x.pdf")}" }, Ct);
        var diagnostics = lib.Get<DiagnosticsService>();

        var redacted = await diagnostics.BuildReportAsync(new DiagnosticExportOptions(), Ct);
        var detailed = await diagnostics.BuildReportAsync(new DiagnosticExportOptions { IncludeAbsolutePaths = true }, Ct);

        using (var doc = JsonDocument.Parse(redacted))
        {
            Assert.Equal(DiagnosticsService.ReportFormat, doc.RootElement.GetProperty("format").GetString());
            Assert.True(doc.RootElement.GetProperty("redacted").GetBoolean());
            Assert.Equal("<data>", doc.RootElement.GetProperty("storage").GetProperty("dataDirectory").GetString());
        }

        var decoded = DecodedJson(redacted); // the raw JSON escapes non-ASCII, so check the decoded strings (Phase 9)
        foreach (var secret in new[] { lib.Directory.Path, "Gizli Belgeler", "maaş-bordrosu", "tapu senedi", "abc123", Environment.UserName })
        {
            Assert.DoesNotContain(secret, redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, decoded, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains(lib.Directory.Path.Replace("\\", "\\\\", StringComparison.Ordinal), detailed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", detailed, StringComparison.Ordinal); // secrets are masked even in detailed exports
        Assert.DoesNotContain("tapu senedi", await diagnostics.BuildSummaryAsync(Ct), StringComparison.Ordinal);

        var target = lib.Directory.Combine("export", "report.json");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await diagnostics.ExportAsync(target, new DiagnosticExportOptions(), Ct);
        Assert.DoesNotContain("maaş", await File.ReadAllTextAsync(target, Ct), StringComparison.Ordinal);
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(target)!)); // no temporary file left behind
    }
}
