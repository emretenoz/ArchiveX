using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Catalog;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Jobs;

/// <summary>Runs <see cref="IDatabaseHealth.CheckAsync"/> as a job. Finding problems is a successful check, not a failed job.</summary>
public sealed class DatabaseCheckJobHandler : IJobHandler
{
    private readonly IDatabaseHealth _health;

    public DatabaseCheckJobHandler(IDatabaseHealth health) => _health = health ?? throw new ArgumentNullException(nameof(health));

    public JobKind Kind => JobKind.DatabaseCheck;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = false, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 2 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [JobLocks.Database];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = string.IsNullOrWhiteSpace(context.Job.PayloadJson) ? new DatabaseCheckPayload(DatabaseCheckLevel.Quick) : context.ReadPayload<DatabaseCheckPayload>();
        context.ReportProgress(new JobProgress(0, 1, 0, null, payload.Level.ToString()));
        var report = await _health.CheckAsync(payload.Level, context.Job.Id, context.CancellationToken).ConfigureAwait(false);
        context.ReportProgress(new JobProgress(1, 1, 0, null, payload.Level.ToString()));
        return new JobOutcome(JobJson.Serialize(new { report.Status, Findings = report.Findings.Count, report.DurationMs }),
            $"Database {payload.Level} check: {report.Status}, {report.Findings.Count} finding(s).");
    }
}

/// <summary>Resume point of a search-index job.</summary>
public sealed record SearchIndexCheckpoint
{
    /// <summary>Full rebuild: the tables were emptied (the backup and the emptying are not repeated on resume).</summary>
    public bool Started { get; init; }

    public Guid? AfterItem { get; init; }

    public long AfterDoc { get; init; }

    public long Done { get; init; }

    public long Total { get; init; }

    public string? Backup { get; init; }
}

/// <summary>
/// Search-index work on derived data only (catalog tables are read, never changed), in short write transactions with a
/// checkpoint after each (Phase 12, audit AUD-021: the rebuild was one uncancellable transaction that blocked every other
/// writer). <see cref="SearchIndexScope.Full"/>: a verified backup first, then both full-text tables are emptied and refilled
/// batch by batch and verified with a full check. <see cref="SearchIndexScope.NameTrigrams"/>: the trigram rows missing after
/// the schema 6 upgrade are added; until that completes, name search scans the name index (complete results either way).
/// Pausing or a shutdown stops between batches; the job continues from its checkpoint.
/// </summary>
public sealed class SearchIndexRebuildJobHandler : IJobHandler
{
    private readonly ISearchIndexMaintenance _index;
    private readonly IDatabaseHealth _health;
    private readonly IActivityLog _activity;
    private readonly ILogger<SearchIndexRebuildJobHandler> _logger;

    public SearchIndexRebuildJobHandler(ISearchIndexMaintenance index, IDatabaseHealth health, IActivityLog activity, ILogger<SearchIndexRebuildJobHandler> logger)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JobKind Kind => JobKind.SearchIndexRebuild;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [JobLocks.Database];

    public Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = string.IsNullOrWhiteSpace(context.Job.PayloadJson)
            ? new SearchIndexPayload(SearchIndexScope.Full)
            : context.ReadPayload<SearchIndexPayload>();
        return payload.Scope == SearchIndexScope.NameTrigrams ? BackfillNamesAsync(context) : RebuildAsync(context);
    }

    private async Task<JobOutcome> RebuildAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var cp = context.ReadCheckpoint<SearchIndexCheckpoint>();
        if (cp is not { Started: true })
        {
            context.ReportProgress(new JobProgress(0, null, 0, null, "backup"));
            string? backup = null;
            try
            {
                var validation = await _health.CreateVerifiedBackupAsync("before-index-rebuild", ct).ConfigureAwait(false);
                backup = Path.GetFileName(validation.Path);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Backup before the search index rebuild failed; continuing (only derived data is rebuilt)");
                await context.RecordItemErrorAsync("backup.failed", ex.Message, null).ConfigureAwait(false);
            }

            var state = await _index.GetStateAsync(ct).ConfigureAwait(false);
            await _index.BeginRebuildAsync(ct).ConfigureAwait(false);
            cp = new SearchIndexCheckpoint { Started = true, Total = state.Items, Backup = backup };
            await context.CheckpointAsync(cp, Progress(cp, "rebuild")).ConfigureAwait(false);
        }

        while (await _index.IndexBatchAsync(cp.AfterItem, SqliteCatalogSearch.RebuildBatchSize, ct).ConfigureAwait(false) is { } last)
        {
            cp = cp with { AfterItem = last, Done = cp.Done + SqliteCatalogSearch.RebuildBatchSize };
            await Task.Delay(SqliteCatalogSearch.BatchPause, ct).ConfigureAwait(false); // lets waiting writers in (ADR-090)
            await context.CheckpointAsync(cp, Progress(cp, "rebuild")).ConfigureAwait(false);
        }

        await _index.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        var indexed = (await _index.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Documents;
        context.ReportProgress(new JobProgress(indexed, indexed, 0, null, "verify"));
        var report = await _health.CheckAsync(DatabaseCheckLevel.Full, context.Job.Id, CancellationToken.None).ConfigureAwait(false);
        var indexProblems = report.Findings.Count(f => f.Check == "search_index");
        if (indexProblems > 0)
        {
            throw new JobFailedException("search.rebuild.unverified", $"The search index was rebuilt but the check still reports {indexProblems} problem(s).", transient: false);
        }

        var backupName = cp.Backup;
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Database, ActivityResult.Succeeded, "database.search.rebuilt",
            $"Search index rebuilt for {indexed} item(s) and verified." + (backupName is null ? string.Empty : $" Backup kept: {backupName}."))
        {
            JobId = context.Job.Id,
            Arguments = [indexed.ToString(CultureInfo.InvariantCulture), backupName ?? string.Empty],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { Indexed = indexed, Backup = backupName, Status = report.Status == HealthStatus.Error ? "error" : "ok" }),
            $"Search index rebuilt for {indexed} item(s) and verified.");
    }

    private async Task<JobOutcome> BackfillNamesAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var state = await _index.GetStateAsync(ct).ConfigureAwait(false);
        if (state.TrigramReady)
        {
            return new JobOutcome(JobJson.Serialize(new { Filled = 0 }), "The name index is already complete.");
        }

        var cp = context.ReadCheckpoint<SearchIndexCheckpoint>() ?? new SearchIndexCheckpoint { Total = state.Documents };
        while (await _index.BackfillTrigramBatchAsync(cp.AfterDoc, SqliteCatalogSearch.BackfillBatchSize, ct).ConfigureAwait(false) is { } last)
        {
            cp = cp with { AfterDoc = last, Done = Math.Min(cp.Total, cp.Done + SqliteCatalogSearch.BackfillBatchSize) };
            await Task.Delay(SqliteCatalogSearch.BatchPause, ct).ConfigureAwait(false);
            await context.CheckpointAsync(cp, Progress(cp, "names")).ConfigureAwait(false);
        }

        // A full rebuild that started meanwhile owns completion (it refills both tables).
        if ((await _index.GetStateAsync(CancellationToken.None).ConfigureAwait(false)).RebuildInProgress)
        {
            return new JobOutcome(JobJson.Serialize(new { Filled = cp.Done }), "Name index filled; a full rebuild is still in progress.");
        }

        await _index.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Database, ActivityResult.Succeeded, "database.search.names",
            $"Name search index built for {cp.Total} item(s).")
        {
            JobId = context.Job.Id,
            Arguments = [cp.Total.ToString(CultureInfo.InvariantCulture)],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { Filled = cp.Total }), $"Name search index built for {cp.Total} item(s).");
    }

    private static JobProgress Progress(SearchIndexCheckpoint cp, string detail) =>
        new(cp.Done, Math.Max(cp.Total, cp.Done), 0, null, detail);
}
