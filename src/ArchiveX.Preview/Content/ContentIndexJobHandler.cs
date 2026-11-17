using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Jobs;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview.Content;

public sealed record ContentIndexCheckpoint
{
    public Guid? After { get; init; }

    public long Examined { get; init; }

    public long Indexed { get; init; }

    public long Unchanged { get; init; }

    public long Skipped { get; init; }

    public long Total { get; init; }
}

/// <summary>
/// Opt-in local content indexing (Phase 12, ADR-088). <see cref="ContentIndexMode.Extract"/>: for each active item of a supported
/// plain-text type, the copy previews would read is resolved (managed blob first; referenced copies checked on disk now; cloud
/// placeholders and links are never opened), skipped when its bytes are the ones extracted last time, otherwise read within the
/// limits of <see cref="ContentLimits"/>. Results are saved in short transactions with a checkpoint, so the job pauses, stops at
/// shutdown and resumes where it was. It stops early when indexing is turned off. <see cref="ContentIndexMode.Clear"/> removes
/// the extracted text in batches. Neither mode changes a file or a catalog record; logs and job errors never contain content.
/// </summary>
public sealed class ContentIndexJobHandler : IJobHandler
{
    private const int PageSize = 100;
    private const int SaveEvery = 25;

    private readonly IContentIndexStore _store;
    private readonly IPreviewSourceResolver _sources;
    private readonly IActivityLog _activity;
    private readonly ILogger<ContentIndexJobHandler> _logger;

    public ContentIndexJobHandler(IContentIndexStore store, IPreviewSourceResolver sources, IActivityLog activity, ILogger<ContentIndexJobHandler> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Per-file time limit (tests shorten it).</summary>
    public TimeSpan FileTimeout { get; init; } = ContentLimits.Timeout;

    public JobKind Kind => JobKind.ContentIndex;

    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => ["content-index"];

    public Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ContentIndexService.ModeOf(context.Job) == ContentIndexMode.Clear ? ClearAsync(context) : ExtractAsync(context);
    }

    private async Task<JobOutcome> ExtractAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var cp = context.ReadCheckpoint<ContentIndexCheckpoint>()
            ?? new ContentIndexCheckpoint { Total = (await _store.CountAsync(ct).ConfigureAwait(false)).Candidates };
        var pending = new List<ContentResult>(SaveEvery);
        while (true)
        {
            if (!await _store.IsEnabledAsync(ct).ConfigureAwait(false))
            {
                await SaveAsync(context, pending, cp).ConfigureAwait(false);
                return Outcome(cp, stopped: true);
            }

            var page = await _store.GetCandidatesAsync(cp.After, PageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var candidate in page)
            {
                ct.ThrowIfCancellationRequested();
                var result = await ExtractOneAsync(candidate, ct).ConfigureAwait(false);
                cp = cp with { After = candidate.ItemId, Examined = cp.Examined + 1 };
                if (result is null)
                {
                    cp = cp with { Unchanged = cp.Unchanged + 1 };
                }
                else
                {
                    pending.Add(result);
                    cp = result.Outcome == ContentOutcome.Indexed ? cp with { Indexed = cp.Indexed + 1 } : cp with { Skipped = cp.Skipped + 1 };
                    if (ContentLimits.IsTransient(result.Outcome) || result.Outcome == ContentOutcome.TimedOut)
                    {
                        // Item id only: neither the path nor any content goes into job errors (they are part of diagnostics).
                        await context.RecordItemErrorAsync("content." + result.Outcome.ToString().ToLowerInvariant(),
                            "The text of this item could not be indexed now: " + result.Outcome + ".", candidate.ItemId.ToString("D")).ConfigureAwait(false);
                    }
                }

                if (pending.Count >= SaveEvery || context.CheckpointDue)
                {
                    await SaveAsync(context, pending, cp).ConfigureAwait(false);

                    // Turning indexing off takes effect within one save interval (at most SaveEvery files).
                    if (!await _store.IsEnabledAsync(ct).ConfigureAwait(false))
                    {
                        return Outcome(cp, stopped: true);
                    }
                }
            }

            await SaveAsync(context, pending, cp).ConfigureAwait(false);
        }

        var outcome = Outcome(cp, stopped: false);
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Maintenance, cp.Skipped > 0 ? ActivityResult.Warning : ActivityResult.Succeeded,
            "content.indexed", outcome.Summary!)
        {
            JobId = context.Job.Id,
            Arguments = [cp.Indexed.ToString(CultureInfo.InvariantCulture), cp.Unchanged.ToString(CultureInfo.InvariantCulture), cp.Skipped.ToString(CultureInfo.InvariantCulture)],
        }, CancellationToken.None).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>The result to store, or null when the bytes are the ones extracted last time.</summary>
    private async Task<ContentResult?> ExtractOneAsync(ContentCandidate candidate, CancellationToken ct)
    {
        SourceResolution resolution;
        try
        {
            resolution = await _sources.ResolveAsync(candidate.ItemId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ContentResult(candidate.ItemId, ContentOutcome.Unreadable, null, null);
        }

        if (resolution.Status != SourceStatus.Available || resolution.Source is not { } source)
        {
            var outcome = resolution.Status switch
            {
                SourceStatus.Offline => ContentOutcome.Offline,
                SourceStatus.OnlineOnly => ContentOutcome.OnlineOnly,
                SourceStatus.Link => ContentOutcome.Link,
                SourceStatus.Inaccessible => ContentOutcome.Unreadable,
                _ => ContentOutcome.Missing,
            };
            return new ContentResult(candidate.ItemId, outcome, null, null);
        }

        var stamp = "v1|" + source.ContentIdentity;
        if (stamp == candidate.Stamp)
        {
            return null;
        }

        var (result, text) = await TextContentExtractor.ExtractAsync(source, FileTimeout, ct).ConfigureAwait(false);
        _logger.LogDebug("Content extraction for item {ItemId}: {Outcome}", candidate.ItemId, result);
        return new ContentResult(candidate.ItemId, result, text, stamp);
    }

    private async Task<JobOutcome> ClearAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var cp = context.ReadCheckpoint<ContentIndexCheckpoint>() ?? new ContentIndexCheckpoint { Total = (await _store.CountAsync(ct).ConfigureAwait(false)).WithText };
        while (await _store.ClearBatchAsync(cp.After, PageSize, ct).ConfigureAwait(false) is { } last)
        {
            cp = cp with { After = last, Examined = cp.Examined + PageSize };
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false); // lets waiting writers in between batches
            await context.CheckpointAsync(cp, new JobProgress(Math.Min(cp.Examined, cp.Total), Math.Max(cp.Total, 1), 0, null, "clear")).ConfigureAwait(false);
        }

        await _activity.RecordAsync(new NewActivity(ActivityCategory.Maintenance, ActivityResult.Succeeded, "content.cleared",
            "Extracted document text was removed from the catalog.") { JobId = context.Job.Id }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { Cleared = true }), "Extracted document text was removed from the catalog.");
    }

    private async Task SaveAsync(JobContext context, List<ContentResult> pending, ContentIndexCheckpoint cp)
    {
        // Results first, then the checkpoint: after a crash a few files are read again, none is skipped silently.
        await _store.SaveAsync(pending.ToArray(), CancellationToken.None).ConfigureAwait(false);
        pending.Clear();
        await context.CheckpointAsync(cp, new JobProgress(cp.Examined, Math.Max(cp.Total, cp.Examined), 0, null, "extract")).ConfigureAwait(false);
    }

    private static JobOutcome Outcome(ContentIndexCheckpoint cp, bool stopped)
    {
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"Document text: {cp.Indexed} item(s) indexed, {cp.Unchanged} unchanged, {cp.Skipped} skipped{(stopped ? "; stopped because content indexing was turned off" : string.Empty)}.");
        return new JobOutcome(JobJson.Serialize(new { cp.Indexed, cp.Unchanged, cp.Skipped, Stopped = stopped }), summary);
    }
}
