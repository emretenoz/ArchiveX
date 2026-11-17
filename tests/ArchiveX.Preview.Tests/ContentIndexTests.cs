using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Preview.Content;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 12 opt-in content indexing (ADR-088) on real libraries, real files and the real job engine: off by default, bounded,
/// incremental, never changes a file, keeps text when a file is temporarily unavailable, stops when turned off, clears on request.
/// </summary>
public class ContentIndexTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static SearchExpression Content(string text) => SearchExpression.Of(new SearchTerm(SearchField.Content, SearchComparison.Contains) { Text = text });

    private static async Task<string[]> ContentMatches(PreviewHost host, string text) =>
        (await host.Library.Catalog.QueryItemsAsync(new ItemQuery { Where = Content(text), PageSize = 500 }, Ct)).Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal).ToArray();

    private static async Task<JobRecord> RunExtractionAsync(PreviewHost host, JobPriority priority = JobPriority.User)
    {
        var scheduler = host.Library.Get<JobScheduler>();
        if (!scheduler.IsRunning)
        {
            await scheduler.StartAsync(Ct);
        }

        var job = (await scheduler.EnqueueAsync(ContentIndexService.ExtractRequest(priority), Ct)).Job;
        return await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));
    }

    private static string? Metadata(PreviewHost host, Guid item, string key)
    {
        using var c = host.Library.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM Metadata WHERE item_id = $i AND key = $k";
        cmd.Parameters.AddWithValue("$i", item.ToString("D"));
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    [Fact]
    public async Task Content_indexing_is_off_by_default_and_reads_nothing()
    {
        using var host = await PreviewHost.CreateAsync();
        await host.AddReferencedFileAsync("notlar.txt", Utf8("gizli kelime zeytinyağı"));
        var service = host.Library.Get<ContentIndexService>();

        Assert.False((await service.GetStatusAsync(Ct)).Enabled);
        Assert.False(await service.QueueIfEnabledAsync(Ct));
        var done = await RunExtractionAsync(host); // even a job queued by hand stops at once
        Assert.Equal(JobState.Completed, done.State);
        Assert.Contains("\"stopped\":true", done.ResultJson, StringComparison.Ordinal);
        Assert.Empty(await ContentMatches(host, "zeytinyağı"));
        Assert.Equal(0, (await service.GetStatusAsync(Ct)).Counts.WithText);
    }

    [Fact]
    public async Task Enabled_indexing_extracts_supported_text_files_without_touching_them()
    {
        using var host = await PreviewHost.CreateAsync();
        var txt = await host.AddReferencedFileAsync("fatura-notu.txt", Utf8("Ödeme bilgisi: elektrik faturası 2025, abone numarası 77881."));
        var md = await host.AddReferencedFileAsync("toplantı.md", Utf8("# Proje\n\n* karar: **bütçe** onaylandı\n<script>alert('x')</script>"));
        var json = await host.AddReferencedFileAsync("ayarlar.json", Utf8("{\"şehir\": \"İzmir\", \"posta\": \"35000\"}"));
        var utf16 = await host.AddReferencedFileAsync("unicode.txt", [.. new UnicodeEncoding(false, true).GetPreamble(), .. Encoding.Unicode.GetBytes("çağrı merkezi kaydı")]);
        var managed = await host.ImportManagedAsync("arsiv-notu.md", Utf8("kasadaki belge: tapu senedi"));
        var pdf = await host.AddReferencedFileAsync("rapor.pdf", Synthetic.Pdf(1));
        var before = PreviewHost.Snapshot(host.FilesRoot);

        await host.Library.Get<ContentIndexService>().SetEnabledAsync(true, Ct);
        var done = await RunExtractionAsync(host);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(["fatura-notu.txt"], await ContentMatches(host, "elektrik"));
        Assert.Equal(["fatura-notu.txt"], await ContentMatches(host, "77881"));
        Assert.Equal(["toplantı.md"], await ContentMatches(host, "butce onaylandi")); // diacritics folded like all search text
        Assert.Equal(["ayarlar.json"], await ContentMatches(host, "izmir"));
        Assert.Equal(["unicode.txt"], await ContentMatches(host, "çağrı"));
        Assert.Equal(["arsiv-notu.md"], await ContentMatches(host, "tapu"));
        Assert.Contains("fatura-notu.txt", (await host.Library.Catalog.QueryItemsAsync(new ItemQuery { Text = "abone" }, Ct)).Items.Select(i => i.DisplayName));
        Assert.Null(Metadata(host, pdf.Id, "content.state")); // unsupported types are not candidates
        Assert.Equal(nameof(ContentOutcome.Indexed), Metadata(host, md.Id, "content.state"));
        Assert.Equal(before, PreviewHost.Snapshot(host.FilesRoot)); // read-only: bytes, times and attributes unchanged
        foreach (var file in Directory.GetFiles(host.FilesRoot))
        {
            Assert.True(PreviewHost.IsUnlocked(file), file);
        }

        var status = await host.Library.Get<ContentIndexService>().GetStatusAsync(Ct);
        Assert.True(status.Enabled);
        Assert.Equal(5, status.Counts.Indexed);
        Assert.Equal(5, status.Counts.WithText);
        _ = (txt, json, utf16, managed);
    }

    [Fact]
    public async Task Limits_and_hostile_files_are_handled_per_item()
    {
        using var host = await PreviewHost.CreateAsync();
        var big = await host.AddReferencedFileAsync("büyük.log", new byte[ContentLimits.MaxFileBytes + 1]);
        var binary = await host.AddReferencedFileAsync("ikili.txt", [0x4D, 0x5A, 0x00, 0x00, 0x90, 0x00, 0x03, 0x00, 0xFF, 0xFF, 0x00, 0x00]);
        var empty = await host.AddReferencedFileAsync("bos.txt", Utf8("   \r\n\t  "));
        var longText = await host.AddReferencedFileAsync("uzun.txt", Utf8(string.Concat(Enumerable.Repeat("kelime ", 60_000)) + "SONKELIME"));
        var bidi = await host.AddReferencedFileAsync("bidi.txt", Utf8("fatura" + (char)0x202E + "fdp.exe" + (char)0x200B + " gizli" + (char)0xE000 + "metin"));
        var ok = await host.AddReferencedFileAsync("normal.txt", Utf8("normal içerik"));

        await host.Library.Get<ContentIndexService>().SetEnabledAsync(true, Ct);
        var done = await RunExtractionAsync(host);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(nameof(ContentOutcome.TooLarge), Metadata(host, big.Id, "content.state"));
        Assert.Equal(nameof(ContentOutcome.Binary), Metadata(host, binary.Id, "content.state"));
        Assert.Equal(nameof(ContentOutcome.Empty), Metadata(host, empty.Id, "content.state"));
        Assert.Null(Metadata(host, big.Id, "content.text"));
        var stored = Metadata(host, longText.Id, "content.text")!;
        Assert.Equal(ContentLimits.MaxCharacters, stored.Length);
        Assert.Empty(await ContentMatches(host, "SONKELIME")); // beyond the limit: not indexed
        var cleaned = Metadata(host, bidi.Id, "content.text")!;
        Assert.False(UntrustedText.HasUnsafeCharacters(cleaned));
        Assert.DoesNotContain((char)0xE000, cleaned);
        Assert.Equal(["normal.txt"], await ContentMatches(host, "içerik"));
        _ = ok;
    }

    [Fact]
    public async Task A_second_run_reads_only_changed_files_and_replaces_their_text()
    {
        using var host = await PreviewHost.CreateAsync();
        var a = await host.AddReferencedFileAsync("a.txt", Utf8("eski metin portakal"));
        await host.AddReferencedFileAsync("b.txt", Utf8("değişmeyen metin"));
        await host.Library.Get<ContentIndexService>().SetEnabledAsync(true, Ct);
        await RunExtractionAsync(host);
        Assert.Equal(["a.txt"], await ContentMatches(host, "portakal"));

        var second = await RunExtractionAsync(host);
        Assert.Contains("\"indexed\":0,\"unchanged\":2", second.ResultJson, StringComparison.Ordinal);

        var path = Path.Combine(host.FilesRoot, "a.txt");
        File.WriteAllText(path, "yeni metin mandalina", Encoding.UTF8);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        var third = await RunExtractionAsync(host);

        Assert.Contains("\"indexed\":1,\"unchanged\":1", third.ResultJson, StringComparison.Ordinal);
        Assert.Empty(await ContentMatches(host, "portakal"));
        Assert.Equal(["a.txt"], await ContentMatches(host, "mandalina"));
        _ = a;
    }

    [Fact]
    public async Task A_missing_file_keeps_its_last_text_and_the_job_error_names_no_path_or_content()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("kayip.txt", Utf8("benzersizkelime kayıtlı"));
        await host.Library.Get<ContentIndexService>().SetEnabledAsync(true, Ct);
        await RunExtractionAsync(host);
        File.Delete(Path.Combine(host.FilesRoot, "kayip.txt"));
        // Force a re-read: forget the stamp, as if the file had changed.
        using (var c = host.Library.Connections.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM Metadata WHERE key = 'content.stamp'";
            cmd.ExecuteNonQuery();
        }

        var done = await RunExtractionAsync(host);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(nameof(ContentOutcome.Missing), Metadata(host, item.Id, "content.state"));
        Assert.Equal(["kayip.txt"], await ContentMatches(host, "benzersizkelime")); // still searchable
        var errors = await host.Library.Get<IJobStore>().GetErrorsAsync(done.Id, 10, Ct);
        var error = Assert.Single(errors);
        Assert.Equal("content.missing", error.Code);
        Assert.Equal(item.Id.ToString("D"), error.Target);
        Assert.DoesNotContain("kayip", error.Message + error.Target, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("benzersizkelime", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Turning_indexing_off_cancels_extraction_and_keeps_text_until_cleared()
    {
        using var host = await PreviewHost.CreateAsync();
        for (var i = 0; i < 30; i++)
        {
            await host.AddReferencedFileAsync($"not-{i:D2}.txt", Utf8($"kayıt {i} anahtarsözcük"));
        }

        var service = host.Library.Get<ContentIndexService>();
        await service.SetEnabledAsync(true, Ct);
        await RunExtractionAsync(host);
        Assert.Equal(30, (await ContentMatches(host, "anahtarsözcük")).Length);

        await service.SetEnabledAsync(false, Ct);
        var status = await service.GetStatusAsync(Ct);
        Assert.False(status.Enabled);
        Assert.Null(status.ActiveJob);
        Assert.Equal(30, status.Counts.WithText); // kept and reported until the user clears it
        Assert.False(await service.QueueIfEnabledAsync(Ct));

        var clear = await service.ClearAsync(Ct);
        var done = await host.Library.Get<JobScheduler>().WaitAsync(clear.Job.Id, TimeSpan.FromMinutes(1));

        Assert.Equal(JobState.Completed, done.State);
        Assert.Empty(await ContentMatches(host, "anahtarsözcük"));
        Assert.Equal(0, (await service.GetStatusAsync(Ct)).Counts.WithText);
        Assert.Equal(30, await host.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct)); // records are never deleted
        Assert.Equal(30, Directory.GetFiles(host.FilesRoot).Length);
        using var c = host.Library.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM Metadata WHERE key LIKE 'content.%'";
        Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public async Task Disabling_stops_a_running_extraction()
    {
        using var host = await PreviewHost.CreateAsync();
        for (var i = 0; i < 40; i++)
        {
            await host.AddReferencedFileAsync($"x{i:D2}.txt", Utf8("metin " + i));
        }

        var gate = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var resolver = new GatedResolver(host.Resolver, gate, release.Task);
        var handler = new ContentIndexJobHandler(host.Library.Get<IContentIndexStore>(), resolver, host.Library.Get<ArchiveX.Application.Activity.IActivityLog>(), NullLogger<ContentIndexJobHandler>.Instance);
        await host.Library.Get<IContentIndexStore>().SetEnabledAsync(true, Ct);
        var store = host.Library.Get<IJobStore>();
        var job = (await store.EnqueueAsync(new NewJobRecord(ContentIndexService.ExtractRequest(), JobResourceClass.Disk, 3), Ct)).Job;
        job = (await store.TryClaimAsync(job.Id, host.Library.Clock.UtcNow, Ct))!;
        var context = new JobContext(job, store, _ => { }, TimeSpan.Zero, Ct);

        var run = handler.ExecuteAsync(context);
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct); // the first file is being resolved
        await host.Library.Get<IContentIndexStore>().SetEnabledAsync(false, Ct);
        release.SetResult();
        var outcome = await run;

        Assert.Contains("turned off", outcome.Summary, StringComparison.Ordinal);
        Assert.True((await host.Library.Get<IContentIndexStore>().CountAsync(Ct)).WithText < 40);
    }

    [Fact]
    public async Task Unavailable_copies_are_never_read_and_keep_their_state_transient()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("bulut.txt", Utf8("bulut dosyası"));
        foreach (var status in new[] { SourceStatus.OnlineOnly, SourceStatus.Offline, SourceStatus.Link, SourceStatus.Inaccessible })
        {
            var handler = new ContentIndexJobHandler(host.Library.Get<IContentIndexStore>(), new FixedResolver(status), host.Library.Get<ArchiveX.Application.Activity.IActivityLog>(), NullLogger<ContentIndexJobHandler>.Instance);
            await host.Library.Get<IContentIndexStore>().SetEnabledAsync(true, Ct);
            var store = host.Library.Get<IJobStore>();
            var job = (await store.EnqueueAsync(new NewJobRecord(ContentIndexService.ExtractRequest(), JobResourceClass.Disk, 3), Ct)).Job;
            job = (await store.TryClaimAsync(job.Id, host.Library.Clock.UtcNow, Ct))!;
            await handler.ExecuteAsync(new JobContext(job, store, _ => { }, TimeSpan.Zero, Ct));
            await store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Completed), Ct);

            Assert.True(ContentLimits.IsTransient(Enum.Parse<ContentOutcome>(Metadata(host, item.Id, "content.state")!)));
            Assert.Null(Metadata(host, item.Id, "content.stamp"));
            Assert.Null(Metadata(host, item.Id, "content.text"));
        }
    }

    [Fact]
    public async Task Extraction_has_a_time_limit_per_file()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("yavas.txt", Utf8(new string('a', 100_000)));
        var source = (await host.Resolver.ResolveAsync(item.Id, Ct)).Source!;
        var (outcome, text) = await TextContentExtractor.ExtractAsync(source, TimeSpan.Zero, Ct);
        Assert.Equal(ContentOutcome.TimedOut, outcome);
        Assert.Null(text);
    }

    [Fact]
    public async Task Extraction_stops_when_cancelled()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("iptal.txt", Utf8("metin"));
        var source = (await host.Resolver.ResolveAsync(item.Id, Ct)).Source!;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TextContentExtractor.ExtractAsync(source, TimeSpan.FromSeconds(5), cts.Token));
    }

    [Theory]
    [InlineData("line one\r\nline two\ttabbed", "line one line two tabbed")]
    [InlineData("  leading and trailing  ", "leading and trailing")]
    [InlineData("a\0b", "a b")]
    public void Normalization_collapses_whitespace_and_controls(string input, string expected) =>
        Assert.Equal(expected, TextContentExtractor.Normalize(input));

    [Fact]
    public void Content_text_is_never_part_of_a_diagnostic_snapshot_query()
    {
        // The diagnostics service reads counts and settings, never Metadata values (checked by reading its SQL text).
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "ArchiveX.Application", "Diagnostics", "DiagnosticsService.cs"));
        Assert.DoesNotContain("content.text", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Metadata", source, StringComparison.Ordinal);
    }

    private static string ResultSummary(JobRecord job) => (job.ResultJson ?? string.Empty) + " " + (job.StateReason ?? string.Empty) + " " + LatestSummary(job);

    private static string LatestSummary(JobRecord job) => job.Error ?? string.Empty;

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ArchiveX.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class GatedResolver(IPreviewSourceResolver inner, TaskCompletionSource entered, Task release) : IPreviewSourceResolver
    {
        public async Task<SourceResolution> ResolveAsync(Guid itemId, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return await inner.ResolveAsync(itemId, cancellationToken);
        }
    }

    private sealed class FixedResolver(SourceStatus status) : IPreviewSourceResolver
    {
        public Task<SourceResolution> ResolveAsync(Guid itemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SourceResolution(status, null));
    }
}
