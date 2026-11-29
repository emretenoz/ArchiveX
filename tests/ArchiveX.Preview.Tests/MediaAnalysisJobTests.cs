using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;
using ArchiveX.Domain.Search;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ArchiveX.Preview.Tests.Fixtures.MediaFixtures;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 13 media analysis end to end: real library, real files (referenced and vault), the real job engine and search. Checks
/// that analysis is on by default and incremental, never changes a file, keeps locations private by default, stops when turned
/// off, clears on request, survives a hostile corpus, resumes after a pause, and feeds search filters, smart collections and
/// similar-item discovery with honestly labelled results.
/// </summary>
public class MediaAnalysisJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JobRecord> RunAsync(PreviewHost host, MediaAnalysisMode mode = MediaAnalysisMode.Analyze)
    {
        var scheduler = host.Library.Get<JobScheduler>();
        if (!scheduler.IsRunning)
        {
            await scheduler.StartAsync(Ct);
        }

        var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(mode, JobPriority.User), Ct)).Job;
        return await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(3));
    }

    private static async Task<string[]> Find(PreviewHost host, string search)
    {
        var parsed = SearchSyntax.Parse(search);
        Assert.True(parsed.Success, search + ": " + parsed.Error);
        var page = await host.Library.Catalog.QueryItemsAsync(new ItemQuery { Where = parsed.Expression, PageSize = 500 }, Ct);
        return page.Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal).ToArray();
    }

    private static IMediaCatalog Media(PreviewHost host) => host.Library.Get<IMediaCatalog>();

    [Fact]
    public async Task Analysis_is_on_by_default_records_facts_and_never_changes_files()
    {
        using var host = await PreviewHost.CreateAsync();
        await host.AddReferencedFileAsync("tatil.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(1), App1Exif(CameraExif(taken: "2024:05:01 10:20:30", make: "Canon", model: "EOS R6"))));
        await host.AddReferencedFileAsync("dikey.jpg", await Synthetic.JpegAsync(60, 120));
        await host.AddReferencedFileAsync("kare.png", await Synthetic.PngAsync(50, 50));
        await host.AddReferencedFileAsync("ton.wav", WithInfo(Synthetic.Wav(TimeSpan.FromSeconds(3)), ("IART", "Sanatçı Ä"), ("IPRD", "Albüm Bir")));
        await host.AddReferencedFileAsync("sarki.mp3", [.. Id3v2(4, TextFrame("TIT2", "Parça"), TextFrame("TPE1", "Grup Ç"), TextFrame("TCON", "Caz")), .. MpegFrames(20)]);
        await host.AddReferencedFileAsync("bozuk.jpg", Synthetic.Garbage(2048, [0xFF, 0xD8, 0xFF, 0xE0]));
        await host.AddReferencedFileAsync("rapor.pdf", Synthetic.Pdf(1)); // not a media type: never a candidate
        var managed = await host.ImportManagedAsync("kasadaki.jpg", await PhotoFixtures.JpegAsync(2));
        var before = PreviewHost.Snapshot(host.FilesRoot);

        var service = host.Library.Get<MediaAnalysisService>();
        Assert.True((await service.GetStatusAsync(Ct)).Enabled);
        Assert.False((await service.GetStatusAsync(Ct)).StoresLocations);
        Assert.Equal(["bozuk.jpg", "dikey.jpg", "kare.png", "kasadaki.jpg", "sarki.mp3", "tatil.jpg", "ton.wav"], await Find(host, "media:pending"));

        var done = await RunAsync(host);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(before, PreviewHost.Snapshot(host.FilesRoot)); // read-only: bytes, times, attributes
        Assert.Empty(await Find(host, "media:pending"));
        Assert.Equal(["bozuk.jpg"], await Find(host, "media:damaged"));
        Assert.Equal(["tatil.jpg"], await Find(host, "camera:canon"));
        Assert.Equal(["tatil.jpg"], await Find(host, "kamera:\"eos r6\""));
        Assert.Equal(["tatil.jpg"], await Find(host, "taken:2024-05-01"));
        Assert.Equal(["tatil.jpg"], await Find(host, "çekim>=2024-05 çekim<2024-06"));
        Assert.Empty(await Find(host, "taken:2024-05-02"));
        Assert.Equal(["dikey.jpg"], await Find(host, "orientation:portrait"));
        Assert.Equal(["kare.png"], await Find(host, "yön:kare"));
        Assert.Equal(["kasadaki.jpg", "tatil.jpg"], await Find(host, "width>=640 height:480"));
        Assert.Equal(["ton.wav"], await Find(host, "duration:2s..4s"));
        Assert.Equal(["ton.wav"], await Find(host, "artist:\"sanatçı ä\""));
        Assert.Equal(["ton.wav"], await Find(host, "album:bir"));
        Assert.Equal(["sarki.mp3"], await Find(host, "sanatçı:\"GRUP ç\"")); // Turkish field name, case-insensitive value
        Assert.Equal(["sarki.mp3"], await Find(host, "genre:caz"));
        Assert.Equal(["ton.wav"], await Find(host, "codec:pcm OR codec:wav OR (type:audio -artist:grup)"));
        Assert.Equal(["bozuk.jpg", "dikey.jpg", "kare.png", "kasadaki.jpg", "tatil.jpg"], await Find(host, "type:image -media:pending"));

        var record = await Media(host).GetAsync(managed.Id, Ct);
        Assert.NotNull(record);
        Assert.StartsWith("m1|blob:", record.Stamp, StringComparison.Ordinal);
        var status = await service.GetStatusAsync(Ct);
        Assert.Equal(7, status.Counts.Candidates);
        Assert.Equal(7, status.Counts.Recorded);
        Assert.Equal(1, status.Counts.Damaged);
    }

    /// <summary>The in-process analyzer, or "the decoder is unavailable" (breaker open, worker not startable) while switched off.</summary>
    private sealed class SwitchableAnalyzer(IMediaAnalyzer inner) : IMediaAnalyzer
    {
        public volatile bool Available;

        public int Calls;

        public Task<MediaAnalysis> AnalyzeAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Available ? inner.AnalyzeAsync(source, type, cancellationToken)
                : throw new PreviewException(PreviewFailure.NotSupported, "Decoding is paused.", new ArchiveX.Preview.Isolation.MediaDecoderUnavailableException("breaker open"));
        }
    }

    // Check #2 final re-audit (RA-05): while the decoder is unavailable the job must not burn through the library recording every file
    // as "not reachable" and moving its checkpoint past them. It defers (retried later) and records nothing; once the decoder is back,
    // every file is analysed.
    [Fact]
    public async Task Analysis_defers_while_the_decoder_is_unavailable_and_records_nothing()
    {
        SwitchableAnalyzer? analyzer = null;
        using var host = await PreviewHost.CreateAsync(configure: s => s.Replace(ServiceDescriptor.Singleton<IMediaAnalyzer>(sp =>
            analyzer = new SwitchableAnalyzer(new Media.MediaAnalyzer(sp.GetRequiredService<PreviewLimits>())))));
        await host.AddReferencedFileAsync("a.jpg", await PhotoFixtures.JpegAsync(3));
        await host.AddReferencedFileAsync("b.png", await Synthetic.PngAsync(30, 20));
        await host.AddReferencedFileAsync("c.png", await Synthetic.PngAsync(20, 30));
        var scheduler = host.Library.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(MediaAnalysisMode.Analyze, JobPriority.User) with { MaxAttempts = 1 }, Ct)).Job;
        var deferred = await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(3));

        Assert.NotEqual(JobState.Completed, deferred.State); // not "done, 3 not reachable"
        Assert.Contains("decoder is not available", deferred.Error ?? string.Empty, StringComparison.Ordinal);
        // Check #2 safety re-audit (round 4, RA-05): this was the last attempt, so the job is Failed — the text must not promise that it
        // continues by itself; it says how to continue.
        Assert.Equal(JobState.Failed, deferred.State);
        Assert.DoesNotContain("continues later", deferred.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("continues automatically", deferred.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Retry", deferred.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(["a.jpg", "b.png", "c.png"], await Find(host, "media:pending")); // nothing recorded for any file
        Assert.NotNull(analyzer);

        analyzer!.Available = true;
        var done = await RunAsync(host);
        Assert.Equal(JobState.Completed, done.State);
        Assert.Contains("\"analyzed\":3", done.ResultJson, StringComparison.Ordinal);
        Assert.Empty(await Find(host, "media:pending"));
    }

    // Check #2 safety re-audit (round 4, RA-05): three attempts in about 6 s (backoff 2 s, 4 s) all met the decoder's 30 s cool-down,
    // so the job ended Failed although its text said it continues later. A retry now waits at least the cool-down, and the text of a
    // retried attempt says it continues automatically.
    [Fact]
    public async Task A_deferred_analysis_waits_for_the_decoder_cool_down_before_its_next_attempt()
    {
        using var host = await PreviewHost.CreateAsync(configure: s => s.Replace(ServiceDescriptor.Singleton<IMediaAnalyzer>(sp =>
            new SwitchableAnalyzer(new Media.MediaAnalyzer(sp.GetRequiredService<PreviewLimits>())))));
        await host.AddReferencedFileAsync("a.jpg", await PhotoFixtures.JpegAsync(3));
        var scheduler = host.Library.Get<JobScheduler>();
        var store = host.Library.Get<IJobStore>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(MediaAnalysisMode.Analyze, JobPriority.User), Ct)).Job;
        Assert.Equal(3, job.MaxAttempts);
        JobRecord? waiting = null;
        await JobTestKit.WaitUntilAsync(async () => (waiting = await store.GetAsync(job.Id, Ct)) is { State: JobState.Pending, NextAttemptUtc: not null },
            TimeSpan.FromMinutes(1));

        // The test clock does not move by itself: the gap is exactly the delay the scheduler chose.
        var gap = waiting!.NextAttemptUtc!.Value - host.Library.Clock.UtcNow;
        Assert.True(gap >= TimeSpan.FromSeconds(29), $"next attempt after {gap.TotalSeconds:0.#} s; the decoder cool-down is 30 s");
        Assert.Equal(1, waiting.Attempt);
        Assert.Contains("continues automatically", waiting.Error ?? string.Empty, StringComparison.Ordinal);
        await scheduler.CancelAsync(job.Id, Ct);
    }

    [Fact]
    public async Task Analysis_is_incremental_and_reanalyses_changed_files()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("a.jpg", await PhotoFixtures.JpegAsync(3));
        await host.AddReferencedFileAsync("b.png", await Synthetic.PngAsync(30, 20));

        var first = await RunAsync(host);
        var second = await RunAsync(host);
        Assert.Contains("\"analyzed\":2", first.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"analyzed\":0", second.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"unchanged\":2", second.ResultJson, StringComparison.Ordinal);

        // The file changes on disk (new size and time): its stamp no longer matches and it is read again.
        var path = Path.Combine(host.FilesRoot, "a.jpg");
        File.WriteAllBytes(path, await Synthetic.JpegAsync(90, 30));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        var third = await RunAsync(host);
        Assert.Contains("\"analyzed\":1", third.ResultJson, StringComparison.Ordinal);
        Assert.Equal(90, (await Media(host).GetAsync(item.Id, Ct))!.Analysis.Width);

        var all = await RunAsync(host, MediaAnalysisMode.Reanalyze);
        Assert.Contains("\"analyzed\":2", all.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Locations_are_withheld_by_default_and_stored_only_after_opting_in()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("konum.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(4), App1Exif(CameraExif(gps: (48.8584, 2.2945)))));
        await host.AddReferencedFileAsync("konumsuz.jpg", await PhotoFixtures.JpegAsync(5));
        var service = host.Library.Get<MediaAnalysisService>();

        await RunAsync(host);
        var withheld = await Media(host).GetAsync(item.Id, Ct);
        Assert.True(withheld!.LocationWithheld);
        Assert.Null(withheld.Analysis.Location);
        Assert.Equal(["konum.jpg"], await Find(host, "location:yes"));
        Assert.Equal(["konumsuz.jpg"], await Find(host, "konum:hayır"));
        Assert.Equal(0, ScalarCount(host, "SELECT count(*) FROM MediaInfo WHERE latitude IS NOT NULL OR longitude IS NOT NULL"));

        await service.SetStoresLocationsAsync(true, Ct);
        await RunAsync(host, MediaAnalysisMode.Reanalyze);
        var stored = await Media(host).GetAsync(item.Id, Ct);
        Assert.Equal(48.8584, stored!.Analysis.Location!.Latitude, 4);
        Assert.Equal(1, (await service.GetStatusAsync(Ct)).Counts.WithStoredCoordinates);

        await service.SetStoresLocationsAsync(false, Ct); // turning it off removes them at once
        Assert.Null((await Media(host).GetAsync(item.Id, Ct))!.Analysis.Location);
        Assert.Equal(0, ScalarCount(host, "SELECT count(*) FROM MediaInfo WHERE latitude IS NOT NULL OR longitude IS NOT NULL OR altitude_m IS NOT NULL"));
        Assert.Equal(["konum.jpg"], await Find(host, "gps:yes"));
    }

    private static long ScalarCount(PreviewHost host, string sql)
    {
        using var c = host.Library.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task Turning_analysis_off_stops_it_and_clearing_removes_only_the_records()
    {
        using var host = await PreviewHost.CreateAsync();
        var item = await host.AddReferencedFileAsync("a.jpg", await PhotoFixtures.JpegAsync(6));
        await host.Library.Catalog.SetDescriptionAsync(item.Id, "kullanıcının açıklaması", Ct);
        var tag = await host.Library.Tags.CreateAsync("aile", cancellationToken: Ct);
        await host.Library.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        var service = host.Library.Get<MediaAnalysisService>();
        await RunAsync(host);
        var before = PreviewHost.Snapshot(host.FilesRoot);

        await service.SetEnabledAsync(false, Ct);
        var stopped = await RunAsync(host);
        Assert.Contains("\"stopped\":true", stopped.ResultJson, StringComparison.Ordinal);
        Assert.False(await service.QueueIfEnabledAsync(Ct));
        Assert.Equal(1, (await service.GetStatusAsync(Ct)).Counts.Recorded); // kept until cleared

        var clear = await service.ClearAsync(Ct);
        await host.Library.Get<JobScheduler>().WaitAsync(clear.Job.Id, TimeSpan.FromMinutes(1));
        Assert.Equal(0, (await service.GetStatusAsync(Ct)).Counts.Recorded);
        Assert.False((await service.GetStatusAsync(Ct)).Enabled);
        Assert.Equal("kullanıcının açıklaması", (await host.Library.Catalog.GetItemAsync(item.Id, Ct))!.Description);
        Assert.Single(await host.Library.Tags.GetTagsForItemAsync(item.Id, Ct));
        Assert.Equal(before, PreviewHost.Snapshot(host.FilesRoot));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AnalyzeNowAsync(false, Ct));
    }

    [Fact]
    public async Task Unreachable_copies_are_not_recorded_and_are_tried_again()
    {
        using var host = await PreviewHost.CreateAsync();
        var gone = await host.AddReferencedFileAsync("silindi.jpg", await PhotoFixtures.JpegAsync(7));
        File.Delete(Path.Combine(host.FilesRoot, "silindi.jpg"));
        await host.AddReferencedFileAsync("var.jpg", await PhotoFixtures.JpegAsync(8));

        var done = await RunAsync(host);

        Assert.Contains("\"skipped\":1", done.ResultJson, StringComparison.Ordinal);
        Assert.Null(await Media(host).GetAsync(gone.Id, Ct));
        Assert.Equal(["silindi.jpg"], await Find(host, "media:pending"));

        Synthetic.Write(Path.Combine(host.FilesRoot, "silindi.jpg"), await PhotoFixtures.JpegAsync(7)); // it comes back
        await RunAsync(host);
        Assert.Empty(await Find(host, "media:pending"));
    }

    [Fact]
    public async Task A_hostile_corpus_completes_with_an_explained_state_per_file()
    {
        using var host = await PreviewHost.CreateAsync();
        var corpus = new Dictionary<string, byte[]>
        {
            ["bomba.png"] = Synthetic.PngHeaderOnly(40_000, 40_000),
            ["yarim.jpg"] = Synthetic.Truncate(await Synthetic.JpegAsync(300, 300), 500),
            ["cop.gif"] = Synthetic.Garbage(3000, "GIF89a"u8.ToArray()),
            ["cop.webp"] = Synthetic.Garbage(3000, "RIFF\0\0\0\0WEBP"u8.ToArray()),
            ["exif-dongu.jpg"] = InsertAfterSoi(await Synthetic.JpegAsync(20, 20), App1Exif(Tiff([Long(0x8769, 8)]))),
            ["dev-kare.gif"] = GifWithLargeSecondFrame(16, 16, 65_000, 65_000),
            ["bos.mp3"] = new byte[10],
            ["cop.mp4"] = [.. Box("ftyp", [.. "mp42"u8.ToArray(), 0, 0, 0, 0]), .. Synthetic.Garbage(5000)],
            ["cop.flac"] = [.. "fLaC"u8.ToArray(), 0x84, 0xFF, 0xFF, 0xFF, 1, 2, 3],
            ["cop.ogg"] = [.. "OggS"u8.ToArray(), .. Synthetic.Garbage(2000)],
            ["bos.wav"] = "RIFF\x04\0\0\0WAVE"u8.ToArray(),
            ["metin.mov"] = "this is not a movie"u8.ToArray(),
            ["sonsuz-id3.mp3"] = [.. Id3v2(4, [.. "TIT2"u8.ToArray(), 0x00, 0x00, 0x00, 0x7F, 0, 0, 3]), .. MpegFrames(2)],
        };
        foreach (var (name, bytes) in corpus)
        {
            await host.AddReferencedFileAsync(name, bytes);
        }

        var before = PreviewHost.Snapshot(host.FilesRoot);
        var done = await RunAsync(host);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(before, PreviewHost.Snapshot(host.FilesRoot));
        Assert.Empty(await Find(host, "media:pending"));
        foreach (var item in (await host.Library.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 100 }, Ct)).Items)
        {
            var record = await Media(host).GetAsync(item.Id, Ct);
            Assert.NotNull(record);
            Assert.True(record.Analysis.State == MediaAnalysisState.Analyzed || !string.IsNullOrEmpty(record.Analysis.Detail), item.DisplayName);
        }

        Assert.Equal(["bomba.png"], await Find(host, "media:toolarge"));
    }

    [Fact]
    public async Task A_paused_analysis_resumes_where_it_stopped()
    {
        using var host = await PreviewHost.CreateAsync();
        for (var i = 0; i < 110; i++)
        {
            await host.AddReferencedFileAsync($"p{i:000}.png", await Synthetic.PngAsync(8 + i % 7, 8));
        }

        var scheduler = host.Library.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(MediaAnalysisMode.Analyze, JobPriority.User), Ct)).Job;
        await JobTestKit.WaitUntilAsync(async () => (await Media(host).CountAsync(Ct)).Recorded > 0, TimeSpan.FromMinutes(1));
        await scheduler.PauseAsync(job.Id, Ct);
        await JobTestKit.WaitUntilAsync(async () => (await host.Library.Get<IJobStore>().GetAsync(job.Id, Ct))!.State is JobState.Paused or JobState.Completed, TimeSpan.FromMinutes(1));
        var recordedWhilePaused = (await Media(host).CountAsync(Ct)).Recorded;

        await scheduler.ResumeAsync(job.Id, Ct);
        var done = await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(110, (await Media(host).CountAsync(Ct)).Recorded);
        Assert.InRange(recordedWhilePaused, 1, 110);
        if (recordedWhilePaused < 110)
        {
            // Resumed from the checkpoint: nothing analysed before the pause was visited again (it would count as unchanged).
            Assert.Contains("\"unchanged\":0", done.ResultJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Similar_pictures_are_grouped_and_labelled_apart_from_exact_duplicates()
    {
        using var host = await PreviewHost.CreateAsync();
        var original = await PhotoFixtures.JpegAsync(42);
        var a = await host.AddReferencedFileAsync("deniz.jpg", original);
        var copy = await host.ImportManagedAsync("deniz-kopya.jpg", original); // identical bytes
        var small = await host.AddReferencedFileAsync("deniz-kucuk.jpg", await PhotoFixtures.TransformAsync(original, scale: 0.5));
        var compressed = await host.AddReferencedFileAsync("deniz-sikistirilmis.jpg", await PhotoFixtures.TransformAsync(original, quality: 0.3f));
        var other = await host.AddReferencedFileAsync("orman.jpg", await PhotoFixtures.JpegAsync(43));
        var burst1 = await host.AddReferencedFileAsync("seri1.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(50), App1Exif(CameraExif(taken: "2023:08:01 12:00:00", subSec: "10"))));
        var burst2 = await host.AddReferencedFileAsync("seri2.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(51), App1Exif(CameraExif(taken: "2023:08:01 12:00:01", subSec: "40"))));
        await host.AddReferencedFileAsync("seri-degil.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(52), App1Exif(CameraExif(taken: "2023:08:01 12:05:00"))));

        await RunAsync(host);

        Assert.Equal(["deniz-kopya.jpg", "deniz-kucuk.jpg", "deniz-sikistirilmis.jpg", "deniz.jpg"], await Find(host, "similar:yes"));
        Assert.Equal(["seri1.jpg", "seri2.jpg"], await Find(host, "burst:yes"));
        Assert.Equal(["orman.jpg", "seri-degil.jpg", "seri1.jpg", "seri2.jpg"], await Find(host, "benzer:hayır"));

        // The referenced original has no content hash yet (no duplicate analysis ran), so its byte-identical vault copy is found by picture.
        var similar = await host.Library.Get<ISimilarItemsService>().FindAsync(a.Id, Ct);
        var byName = similar.ToDictionary(s => s.Item.DisplayName);
        Assert.Equal(SimilarityKind.VisuallySimilar, byName["deniz-kucuk.jpg"].Kind);
        Assert.False(byName["deniz-kucuk.jpg"].IsExact);
        Assert.Equal(SimilarityKind.VisuallySimilar, byName["deniz-sikistirilmis.jpg"].Kind);
        Assert.InRange(byName["deniz-kucuk.jpg"].Score, 0.8, 1.0);
        Assert.True(byName.ContainsKey("deniz-kopya.jpg"));
        Assert.True(!byName.TryGetValue("orman.jpg", out var forest) || forest.Kind != SimilarityKind.VisuallySimilar); // may be listed for its size (Phase 12), never as alike

        var burst = await host.Library.Get<ISimilarItemsService>().FindAsync(burst1.Id, Ct);
        Assert.Contains(burst, s => s.Item.Id == burst2.Id && s.Kind == SimilarityKind.SameBurst && !s.IsExact);
        _ = (copy, small, compressed, other);
    }

    [Fact]
    public async Task Media_conditions_work_in_smart_collections()
    {
        using var host = await PreviewHost.CreateAsync();
        await host.AddReferencedFileAsync("genis.jpg", await PhotoFixtures.JpegAsync(9, 800, 400));
        await host.AddReferencedFileAsync("dar.jpg", await PhotoFixtures.JpegAsync(10, 300, 600));
        await RunAsync(host);

        var smart = await host.Library.Collections.CreateSmartAsync("Geniş fotoğraflar", new ItemQuery { Where = SearchSyntax.Parse("orientation:landscape width>=800").Expression }, cancellationToken: Ct);
        var reloaded = await host.Library.Collections.GetSmartFilterAsync(smart.Id, Ct);
        var members = await host.Library.Catalog.QueryItemsAsync(reloaded! with { PageSize = 50 }, Ct);
        Assert.Equal(["genis.jpg"], members.Items.Select(i => i.DisplayName));

        var byId = await host.Library.Catalog.QueryItemsAsync(new ItemQuery
        {
            Where = SearchExpression.Of(new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = smart.Id }),
        }, Ct);
        Assert.Equal(["genis.jpg"], byId.Items.Select(i => i.DisplayName));
    }

    [Fact]
    public async Task Vault_audio_gets_its_embedded_cover_as_thumbnail()
    {
        using var host = await PreviewHost.CreateAsync();
        var cover = await Synthetic.PngAsync(64, 64);
        var item = await host.ImportManagedAsync("kapakli.mp3", [.. Id3v2(3, TextFrame("TIT2", "Kapak", 0, version: 3), PictureFrame(cover, version: 3)), .. MpegFrames(20)]);
        var none = await host.ImportManagedAsync("kapaksiz.mp3", [.. Id3v2(3, TextFrame("TIT2", "Yok", 0, version: 3)), .. MpegFrames(20)]);

        var thumb = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Large, Ct);
        var missing = await host.Thumbnails.GetAsync(none.Id, ThumbnailSize.Large, Ct);

        Assert.Equal(ThumbnailStatus.Ready, thumb.Status);
        Assert.NotEqual(ThumbnailStatus.Ready, missing.Status); // no fake picture
    }
}
