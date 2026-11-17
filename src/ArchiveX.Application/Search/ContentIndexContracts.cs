using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Application.Search;

/// <summary>
/// File types whose text ArchiveX can extract locally (Phase 12, ADR-088): plain-text formats only, read as text and never
/// interpreted (no scripts, macros, markup rendering or embedded objects). PDF, Office documents and images are not supported
/// (no OCR, no document parser in the dependency set).
/// </summary>
public static class ContentFormats
{
    public static IReadOnlyList<string> Extensions { get; } =
        ["txt", "text", "md", "markdown", "json", "csv", "tsv", "log", "xml", "yaml", "yml", "ini", "toml", "rst", "srt", "vtt"];

    private static readonly HashSet<string> Set = new(Extensions, StringComparer.Ordinal);

    public static bool IsSupported(string? extension) => extension is not null && Set.Contains(extension);
}

/// <summary>Result of extracting one item's text. Values are persisted (<c>Metadata</c> key <c>content.state</c>, by name).</summary>
public enum ContentOutcome
{
    Indexed = 0,

    /// <summary>The file holds no text (empty, or whitespace only).</summary>
    Empty = 1,

    /// <summary>Larger than <see cref="ContentLimits.MaxFileBytes"/>; not read.</summary>
    TooLarge = 2,

    /// <summary>Not text (NUL bytes or many control characters).</summary>
    Binary = 3,

    /// <summary>Took longer than <see cref="ContentLimits.Timeout"/>.</summary>
    TimedOut = 4,

    // Transient: the stored text and stamp are kept and the item is tried again on the next run.
    Missing = 10,
    Offline = 11,
    OnlineOnly = 12,
    Link = 13,
    Unreadable = 14,
    Changed = 15,
}

public static class ContentLimits
{
    /// <summary>Files larger than this are not read (bounded memory: one file at a time, at most this many bytes).</summary>
    public const long MaxFileBytes = 8L * 1024 * 1024;

    /// <summary>Characters kept per item (the rest is not indexed).</summary>
    public const int MaxCharacters = 200_000;

    /// <summary>Time allowed for reading and decoding one file.</summary>
    public static TimeSpan Timeout { get; } = TimeSpan.FromSeconds(10);

    public static bool IsTransient(ContentOutcome outcome) => (int)outcome >= 10;
}

/// <summary>An item whose text may be extracted, with the stamp of the bytes last extracted (null: never).</summary>
public sealed record ContentCandidate(Guid ItemId, string Extension, string? Stamp);

/// <summary>What to store for one item. <paramref name="Stamp"/> identifies the bytes read (size, time, path or blob).</summary>
public sealed record ContentResult(Guid ItemId, ContentOutcome Outcome, string? Text, string? Stamp);

public sealed record ContentIndexCounts(long Candidates, long Indexed, long WithText, long Skipped, long Failed);

/// <summary>Catalog side of content indexing (Infrastructure). Writes only <c>Metadata</c> rows and the search index.</summary>
public interface IContentIndexStore
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Active items of a supported type with an id after <paramref name="after"/>, in id order.</summary>
    Task<IReadOnlyList<ContentCandidate>> GetCandidatesAsync(Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Stores the results and updates the search index of the changed items, in one short transaction.</summary>
    Task SaveAsync(IReadOnlyList<ContentResult> results, CancellationToken cancellationToken = default);

    /// <summary>Removes the extracted text of up to <paramref name="limit"/> items after <paramref name="after"/>; null when none was left.</summary>
    Task<Guid?> ClearBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default);

    Task<ContentIndexCounts> CountAsync(CancellationToken cancellationToken = default);
}

/// <summary>What a content-index job does. Values are persisted in payloads.</summary>
public enum ContentIndexMode
{
    Extract = 0,
    Clear = 1,
}

public sealed record ContentIndexPayload(ContentIndexMode Mode);

public sealed record ContentIndexStatus(bool Enabled, ContentIndexCounts Counts, JobRecord? ActiveJob);

/// <summary>
/// The user's choice about content indexing (off by default) and its effects: enabling queues extraction, disabling stops it
/// (already extracted text stays searchable until it is cleared, and the UI says so), clearing removes the extracted text from
/// the catalog. Catalog records and files are never deleted or changed.
/// </summary>
public sealed class ContentIndexService
{
    public const string DedupKey = "content:index";

    private readonly IContentIndexStore _store;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;

    public ContentIndexService(IContentIndexStore store, IJobScheduler scheduler, IJobStore jobs)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public static JobRequest ExtractRequest(JobPriority priority = JobPriority.Maintenance) =>
        new(JobKind.ContentIndex, priority) { PayloadJson = JobJson.Serialize(new ContentIndexPayload(ContentIndexMode.Extract)), DedupKey = DedupKey, Subject = "extract" };

    public static JobRequest ClearRequest() =>
        new(JobKind.ContentIndex, JobPriority.User) { PayloadJson = JobJson.Serialize(new ContentIndexPayload(ContentIndexMode.Clear)), DedupKey = DedupKey, Subject = "clear" };

    public async Task<ContentIndexStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var enabled = await _store.IsEnabledAsync(cancellationToken).ConfigureAwait(false);
        var counts = await _store.CountAsync(cancellationToken).ConfigureAwait(false);
        return new ContentIndexStatus(enabled, counts, await ActiveJobAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Turns indexing on (and queues extraction) or off (and cancels a running or queued extraction).</summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _store.SetEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
        if (enabled)
        {
            await _scheduler.EnqueueAsync(ExtractRequest(JobPriority.User), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await ActiveJobAsync(cancellationToken).ConfigureAwait(false) is { } job && ModeOf(job) == ContentIndexMode.Extract)
        {
            await _scheduler.CancelAsync(job.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Queues an incremental extraction when indexing is on (after scans and imports, and at start-up).</summary>
    public async Task<bool> QueueIfEnabledAsync(CancellationToken cancellationToken = default)
    {
        if (!await _store.IsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return (await _scheduler.EnqueueAsync(ExtractRequest(), cancellationToken).ConfigureAwait(false)).Created;
    }

    /// <summary>
    /// Removes all extracted text from the catalog (a job: progress, cancellable). Indexing is turned off first so nothing is
    /// extracted again. A running extraction is cancelled. Older database backups still contain the text they had.
    /// </summary>
    public async Task<JobEnqueueResult> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _store.SetEnabledAsync(false, cancellationToken).ConfigureAwait(false);
        if (await ActiveJobAsync(cancellationToken).ConfigureAwait(false) is { } job && ModeOf(job) == ContentIndexMode.Extract)
        {
            await _scheduler.CancelAsync(job.Id, cancellationToken).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            await _scheduler.WaitForSettledAsync(job.Id, wait.Token).ConfigureAwait(false);
        }

        return await _scheduler.EnqueueAsync(ClearRequest(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobRecord?> ActiveJobAsync(CancellationToken cancellationToken)
    {
        var jobs = await _jobs.ListAsync(new JobListQuery
        {
            Kind = JobKind.ContentIndex,
            States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted],
            Limit = 5,
        }, cancellationToken).ConfigureAwait(false);
        return jobs.Count == 0 ? null : jobs[0];
    }

    public static ContentIndexMode ModeOf(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return string.IsNullOrWhiteSpace(job.PayloadJson) ? ContentIndexMode.Extract : JobJson.Deserialize<ContentIndexPayload>(job.PayloadJson, "payload").Mode;
    }
}

/// <summary>
/// Keeps the content index current while indexing is on: after a folder scan or an import completes, an incremental extraction
/// is queued (deduplicated, maintenance priority). Subscribes to scheduler events; never blocks them.
/// </summary>
public sealed class ContentIndexCoordinator : IDisposable
{
    private readonly IJobScheduler _scheduler;
    private readonly ContentIndexService _service;
    private bool _started;

    public ContentIndexCoordinator(IJobScheduler scheduler, ContentIndexService service)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    /// <summary>Raised when queuing failed (logged by the host; the next scan or start-up tries again).</summary>
    public event EventHandler<Exception>? QueueFailed;

    public void Start()
    {
        if (!_started)
        {
            _started = true;
            _scheduler.JobChanged += OnJobChanged;
        }
    }

    public void Dispose()
    {
        if (_started)
        {
            _scheduler.JobChanged -= OnJobChanged;
            _started = false;
        }
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (e.LiveProgress is null && e.Job.State == JobState.Completed && e.Job.Kind is JobKind.FolderScan or JobKind.ManagedImport)
        {
            _ = QueueAsync();
        }
    }

    private async Task QueueAsync()
    {
        try
        {
            await _service.QueueIfEnabledAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or OperationCanceledException)
        {
            QueueFailed?.Invoke(this, ex);
        }
    }
}
