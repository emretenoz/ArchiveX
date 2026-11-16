using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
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

/// <summary>
/// Rebuilds the full-text index (derived data). A verified backup is written first so the database as it was is preserved
/// even though only derived tables change; the result is verified with a full check.
/// </summary>
public sealed class SearchIndexRebuildJobHandler : IJobHandler
{
    private readonly ICatalogSearch _search;
    private readonly IDatabaseHealth _health;
    private readonly IActivityLog _activity;
    private readonly ILogger<SearchIndexRebuildJobHandler> _logger;

    public SearchIndexRebuildJobHandler(ICatalogSearch search, IDatabaseHealth health, IActivityLog activity, ILogger<SearchIndexRebuildJobHandler> logger)
    {
        _search = search ?? throw new ArgumentNullException(nameof(search));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JobKind Kind => JobKind.SearchIndexRebuild;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = false, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 2 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [JobLocks.Database];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        context.ReportProgress(new JobProgress(0, 3, 0, null, "backup"));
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

        context.ReportProgress(new JobProgress(1, 3, 0, null, "rebuild"));
        var indexed = await _search.RebuildIndexAsync(ct).ConfigureAwait(false);
        context.ReportProgress(new JobProgress(2, 3, 0, null, "verify"));
        var report = await _health.CheckAsync(DatabaseCheckLevel.Full, context.Job.Id, CancellationToken.None).ConfigureAwait(false);
        var indexProblems = report.Findings.Count(f => f.Check == "search_index");
        if (indexProblems > 0)
        {
            throw new JobFailedException("search.rebuild.unverified", $"The search index was rebuilt but the check still reports {indexProblems} problem(s).", transient: false);
        }

        await _activity.RecordAsync(new NewActivity(ActivityCategory.Database, ActivityResult.Succeeded, "database.search.rebuilt",
            $"Search index rebuilt for {indexed} item(s) and verified." + (backup is null ? string.Empty : $" Backup kept: {backup}."))
        {
            JobId = context.Job.Id,
            Arguments = [indexed.ToString(System.Globalization.CultureInfo.InvariantCulture), backup ?? string.Empty],
        }, CancellationToken.None).ConfigureAwait(false);
        context.ReportProgress(new JobProgress(3, 3, 0, null, null));
        return new JobOutcome(JobJson.Serialize(new { Indexed = indexed, Backup = backup, Status = report.Status == HealthStatus.Error ? "error" : "ok" }),
            $"Search index rebuilt for {indexed} item(s) and verified.");
    }
}
