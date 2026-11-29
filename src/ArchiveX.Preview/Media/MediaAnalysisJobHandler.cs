using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Jobs;
using ArchiveX.Preview.Isolation;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview.Media;

public sealed record MediaAnalysisCheckpoint
{
    public Guid? After { get; init; }

    public long Examined { get; init; }

    public long Analyzed { get; init; }

    public long Unchanged { get; init; }

    public long Failed { get; init; }

    public long Skipped { get; init; }

    public long Total { get; init; }

    /// <summary>The file pass is complete; only the grouping step is left.</summary>
    public bool Grouping { get; init; }
}

/// <summary>
/// Local media analysis (Phase 13, ADR-094). For each active image, video and audio item the copy previews would read is
/// resolved (managed blob first; referenced copies checked on disk now; cloud placeholders, links, offline and missing copies are
/// never opened and are tried again next time), skipped when its bytes are the ones analysed last time, otherwise analysed by
/// <see cref="IMediaAnalyzer"/> within its limits. Pages of files are analysed with a small, bounded parallelism and saved with
/// a checkpoint, so the job pauses, stops at shutdown and resumes where it was; turning analysis off stops it within one page.
/// Afterwards the visual-similarity and burst groups are recomputed from the stored fingerprints. Nothing is written to a file;
/// job errors and logs carry item ids only (never paths, tags or coordinates).
/// </summary>
public sealed class MediaAnalysisJobHandler : IJobHandler
{
    private const int PageSize = 48;
    private const int GroupReadBatch = 20_000;

    /// <summary>Wait before the next attempt when the decoder did not say how long it stays paused (the pool's default cool-down).</summary>
    private static readonly TimeSpan DecoderRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Never retry sooner than this against an unavailable decoder (no tight loop).</summary>
    private static readonly TimeSpan MinimumDecoderRetryDelay = TimeSpan.FromSeconds(5);

    private readonly IMediaCatalog _catalog;
    private readonly IPreviewSourceResolver _sources;
    private readonly IFileTypeDetector _detector;
    private readonly IMediaAnalyzer _analyzer;
    private readonly IActivityLog _activity;
    private readonly ILogger<MediaAnalysisJobHandler> _logger;

    public MediaAnalysisJobHandler(IMediaCatalog catalog, IPreviewSourceResolver sources, IFileTypeDetector detector, IMediaAnalyzer analyzer,
        IActivityLog activity, ILogger<MediaAnalysisJobHandler> logger)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Files analysed at the same time (bounded; decoders are CPU and memory heavy).</summary>
    public int Parallelism { get; init; } = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);

    public JobKind Kind => JobKind.MediaAnalysis;

    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => ["media-analysis"];

    public Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var mode = MediaAnalysisService.ModeOf(context.Job);
        return mode == MediaAnalysisMode.Clear ? ClearAsync(context) : AnalyzeAsync(context, force: mode == MediaAnalysisMode.Reanalyze);
    }

    private async Task<JobOutcome> AnalyzeAsync(JobContext context, bool force)
    {
        var ct = context.CancellationToken;
        var cp = context.ReadCheckpoint<MediaAnalysisCheckpoint>()
            ?? new MediaAnalysisCheckpoint { Total = (await _catalog.CountAsync(ct).ConfigureAwait(false)).Candidates };
        while (!cp.Grouping)
        {
            if (!await _catalog.IsEnabledAsync(ct).ConfigureAwait(false))
            {
                return Summarize(cp, stopped: true, groups: null);
            }

            var page = await _catalog.GetCandidatesAsync(cp.After, PageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                cp = cp with { Grouping = true };
                await context.CheckpointAsync(cp, Progress(cp, "group")).ConfigureAwait(false);
                break;
            }

            var outcomes = new Outcome[page.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, page.Count), new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct },
                async (i, token) => outcomes[i] = await AnalyzeOneAsync(page[i], force, token).ConfigureAwait(false)).ConfigureAwait(false);

            var results = new List<MediaResult>(page.Count);
            var unavailableAt = Array.FindIndex(outcomes, o => o.Kind == OutcomeKind.Unavailable);
            for (var i = 0; i < (unavailableAt < 0 ? page.Count : unavailableAt); i++)
            {
                var o = outcomes[i];
                cp = cp with { After = page[i].ItemId, Examined = cp.Examined + 1 };
                switch (o.Kind)
                {
                    case OutcomeKind.Unchanged:
                        cp = cp with { Unchanged = cp.Unchanged + 1 };
                        break;
                    case OutcomeKind.Stored:
                        results.Add(o.Result!);
                        cp = o.Result!.Analysis.State == Domain.Media.MediaAnalysisState.Analyzed
                            ? cp with { Analyzed = cp.Analyzed + 1 }
                            : cp with { Failed = cp.Failed + 1 };
                        if (o.Result.Analysis.State == Domain.Media.MediaAnalysisState.TimedOut)
                        {
                            await ItemErrorAsync(context, page[i].ItemId, "timedout").ConfigureAwait(false);
                        }

                        break;
                    default:
                        cp = cp with { Skipped = cp.Skipped + 1 };
                        if (o.Skip is "unreadable" or "changed")
                        {
                            await ItemErrorAsync(context, page[i].ItemId, o.Skip).ConfigureAwait(false);
                        }

                        break;
                }
            }

            // Results first, then the checkpoint: after a crash a few files are read again, none is skipped silently.
            await _catalog.SaveAsync(results, CancellationToken.None).ConfigureAwait(false);
            await context.CheckpointAsync(cp, Progress(cp, "analyze")).ConfigureAwait(false);

            if (unavailableAt >= 0)
            {
                // Check #2 final re-audit (RA-05): the decoder is paused (breaker open) or cannot be started. Going on would record the
                // rest of the library as "not reachable" and move the checkpoint past it. The job stops here instead — the checkpoint
                // stays before the first file that could not be analysed — and is retried later from exactly there.
                // Round 4 (RA-05): the next attempt waits until the decoder can be tried again (the rest of the breaker's cool-down,
                // or one cool-down when that is not known), so the attempts are not spent against the same paused decoder within
                // seconds; and the text says what really happens next — on the last attempt the job is Failed and is continued by Retry.
                var retryAfter = outcomes.Where(o => o.Kind == OutcomeKind.Unavailable).Max(o => o.RetryAfter) ?? DecoderRetryDelay;
                retryAfter = retryAfter < MinimumDecoderRetryDelay ? MinimumDecoderRetryDelay : retryAfter;
                var last = context.Job.Attempt >= context.Job.MaxAttempts;
                _logger.LogWarning("Media analysis deferred: the decoder is not available now ({Examined} item(s) examined so far; last attempt {Last})",
                    cp.Examined, last);
                throw new JobFailedException("media.decoderunavailable", last
                    ? string.Create(CultureInfo.InvariantCulture,
                        $"The media decoder is not available (it stayed paused after failures, or it could not be started) in {context.Job.Attempt} attempt(s). Nothing was recorded for the remaining files; use Retry to continue from where it stopped.")
                    : string.Create(CultureInfo.InvariantCulture,
                        $"The media decoder is not available right now (paused after failures, or it could not be started). Analysis continues automatically in about {Math.Ceiling(retryAfter.TotalSeconds)} s from where it stopped; nothing was recorded for the remaining files."),
                    transient: true)
                {
                    RetryAfter = retryAfter,
                };
            }
        }

        var groups = await RegroupAsync(ct).ConfigureAwait(false);
        await context.CheckpointAsync(cp, Progress(cp, "done")).ConfigureAwait(false);
        var outcome = Summarize(cp, stopped: false, groups);
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Maintenance, cp.Failed + cp.Skipped > 0 ? ActivityResult.Warning : ActivityResult.Succeeded,
            "media.analyzed", outcome.Summary!)
        {
            JobId = context.Job.Id,
            Arguments = [N(cp.Analyzed), N(cp.Unchanged), N(cp.Failed), N(cp.Skipped)],
        }, CancellationToken.None).ConfigureAwait(false);
        return outcome;
    }

    private async Task<Outcome> AnalyzeOneAsync(MediaCandidate candidate, bool force, CancellationToken ct)
    {
        SourceResolution resolution;
        try
        {
            resolution = await _sources.ResolveAsync(candidate.ItemId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Outcome.Skipped("unreadable");
        }

        if (resolution.Status != SourceStatus.Available || resolution.Source is not { } source)
        {
            return Outcome.Skipped(resolution.Status.ToString().ToLowerInvariant());
        }

        var stamp = "m1|" + source.ContentIdentity;
        if (!force && stamp == candidate.Stamp)
        {
            return Outcome.Unchanged;
        }

        try
        {
            var type = await _detector.DetectAsync(source.Path, source.Extension, ct).ConfigureAwait(false);
            var analysis = await _analyzer.AnalyzeAsync(source, type, ct).ConfigureAwait(false);
            _logger.LogDebug("Media analysis of item {ItemId}: {State}", candidate.ItemId, analysis.State);
            return new Outcome(OutcomeKind.Stored, new MediaResult(candidate.ItemId, stamp, analysis), null);
        }
        catch (MediaDecoderUnavailableException ex)
        {
            return Outcome.Unavailable(ex.RetryAfter); // RA-05: about the decoder, not the file
        }
        catch (PreviewException ex) when (ex.InnerException is MediaDecoderUnavailableException inner)
        {
            return Outcome.Unavailable(inner.RetryAfter);
        }
        catch (PreviewException ex) when (ex.Reason == PreviewFailure.ChangedDuringRead)
        {
            return Outcome.Skipped("changed");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || ex is PreviewException { Reason: PreviewFailure.Unreadable })
        {
            return Outcome.Skipped("unreadable");
        }
    }

    /// <summary>Recomputes the visual and burst groups from the stored fingerprints and capture times; writes only changes.</summary>
    private async Task<(long Visual, long Burst)> RegroupAsync(CancellationToken ct)
    {
        var inputs = new List<MediaGroupInput>();
        long after = 0;
        while (true)
        {
            var batch = await _catalog.ReadGroupInputsAsync(after, GroupReadBatch, ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }

            inputs.AddRange(batch);
            after = batch[^1].Row;
        }

        var current = await _catalog.ReadGroupsAsync(ct).ConfigureAwait(false);
        var changes = await Task.Run(() => MediaGrouping.Compute(inputs, current, ct), ct).ConfigureAwait(false);
        await _catalog.WriteGroupsAsync(changes, ct).ConfigureAwait(false);
        var counts = await _catalog.CountAsync(ct).ConfigureAwait(false);
        return (counts.InVisualGroups, counts.InBursts);
    }

    private async Task<JobOutcome> ClearAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var cp = context.ReadCheckpoint<MediaAnalysisCheckpoint>() ?? new MediaAnalysisCheckpoint { Total = (await _catalog.CountAsync(ct).ConfigureAwait(false)).Recorded };
        while (await _catalog.ClearBatchAsync(cp.After, 500, ct).ConfigureAwait(false) is { } last)
        {
            cp = cp with { After = last, Examined = cp.Examined + 500 };
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false); // lets waiting writers in between batches
            await context.CheckpointAsync(cp, new JobProgress(Math.Min(cp.Examined, cp.Total), Math.Max(cp.Total, 1), 0, null, "clear")).ConfigureAwait(false);
        }

        const string summary = "Media analysis records were removed from the catalog. Files, descriptions and tags were not changed.";
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Maintenance, ActivityResult.Succeeded, "media.cleared", summary) { JobId = context.Job.Id },
            CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { Cleared = true }), summary);
    }

    private static Task ItemErrorAsync(JobContext context, Guid itemId, string reason) =>
        // Item id only: neither the path nor any tag or coordinate goes into job errors (they are part of diagnostics).
        context.RecordItemErrorAsync("media." + reason, "The media facts of this item could not be read now: " + reason + ".", itemId.ToString("D"));

    private static JobProgress Progress(MediaAnalysisCheckpoint cp, string detail) =>
        new(cp.Examined, Math.Max(cp.Total, cp.Examined), 0, null, detail);

    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static JobOutcome Summarize(MediaAnalysisCheckpoint cp, bool stopped, (long Visual, long Burst)? groups)
    {
        var groupText = groups is { } g ? string.Create(CultureInfo.InvariantCulture, $"; {g.Visual} picture(s) in similar groups, {g.Burst} in bursts") : string.Empty;
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"Media analysis: {cp.Analyzed} item(s) analysed, {cp.Unchanged} unchanged, {cp.Failed} not decodable or unsupported, {cp.Skipped} not reachable{groupText}{(stopped ? "; stopped because media analysis was turned off" : string.Empty)}.");
        return new JobOutcome(JobJson.Serialize(new { cp.Analyzed, cp.Unchanged, cp.Failed, cp.Skipped, Stopped = stopped, Visual = groups?.Visual, Burst = groups?.Burst }), summary);
    }

    private enum OutcomeKind
    {
        Unchanged,
        Stored,
        Skipped,

        /// <summary>The decoder could not be used now (RA-05): nothing is recorded and the job defers.</summary>
        Unavailable,
    }

    private sealed record Outcome(OutcomeKind Kind, MediaResult? Result, string? Skip, TimeSpan? RetryAfter = null)
    {
        public static Outcome Unchanged { get; } = new(OutcomeKind.Unchanged, null, null);

        public static Outcome Unavailable(TimeSpan? retryAfter) => new(OutcomeKind.Unavailable, null, null, retryAfter);

        public static Outcome Skipped(string reason) => new(OutcomeKind.Skipped, null, reason);
    }
}
