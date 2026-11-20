using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Diagnostics;

/// <summary>Identity of the running application (registered by the composition root).</summary>
public sealed record ApplicationInfo(string Version)
{
    public static ApplicationInfo FromEntryAssembly() =>
        new(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0");
}

public sealed record DiagnosticSnapshot(
    string AppVersion,
    string OsDescription,
    string Runtime,
    DatabaseState DatabaseState,
    string? DatabaseFailure,
    int SchemaVersion,
    string DataDirectory,
    string VaultDirectory,
    string LogDirectory,
    string DatabasePath,
    long DatabaseBytes,
    long WalBytes,
    ThumbnailCacheUsage? ThumbnailCache,
    long? VaultFreeBytes,
    JobCounts? Jobs,
    IReadOnlyList<JobRecord> ActiveJobs,
    IReadOnlyList<JobRecord> RecentFailures,
    BlobHealthCounts? Blobs,
    int Sources,
    int OfflineSources,
    DateTimeOffset GeneratedUtc)
{
    /// <summary>Phase 10: backups, damage, restore and session state (works while the database is closed).</summary>
    public RecoveryDiagnostics? Recovery { get; init; }
}

/// <summary>Phase 10: what the Recovery page and the diagnostic export say about recoverability.</summary>
public sealed record RecoveryDiagnostics(
    DatabaseFailureKind FailureKind,
    bool PreviousSessionEndedUnexpectedly,
    int Backups,
    int VerifiedBackups,
    DateTimeOffset? LatestVerifiedBackupUtc,
    long BackupBytes,
    int RetentionKeepNewest,
    DatabaseDamageRecord? Damage,
    bool RestoreScheduled,
    RestoreOutcome? LastRestore);

public sealed record DiagnosticExportOptions
{
    /// <summary>Off by default: every absolute path is replaced by a placeholder.</summary>
    public bool IncludeAbsolutePaths { get; init; }

    public int ActivityLimit { get; init; } = 200;
}

/// <summary>
/// Diagnostics Center: a snapshot of the application's state and a redacted export. Nothing is ever uploaded; the
/// export is written only where the user chooses. File contents, file names, hashes and job payloads are never included;
/// absolute paths only with <see cref="DiagnosticExportOptions.IncludeAbsolutePaths"/>.
/// </summary>
public sealed class DiagnosticsService
{
    public const string ReportFormat = "archivex-diagnostics";
    public const int ReportFormatVersion = 1;

    private static readonly JsonSerializerOptions IndentedJson = new(JobJson.Options) { WriteIndented = true };

    private readonly ApplicationInfo _app;
    private readonly IAppPaths _paths;
    private readonly ILibraryDatabase _database;
    private readonly IJobStore _jobs;
    private readonly IIntegrityStore _integrity;
    private readonly IDatabaseHealth _health;
    private readonly IActivityLog _activity;
    private readonly ISourceService _sources;
    private readonly IManagedStorageLocation _vault;
    private readonly IThumbnailCache _thumbnails;
    private readonly IClock _clock;

    public DiagnosticsService(ApplicationInfo app, IAppPaths paths, ILibraryDatabase database, IJobStore jobs, IIntegrityStore integrity,
        IDatabaseHealth health, IActivityLog activity, ISourceService sources, IManagedStorageLocation vault, IThumbnailCache thumbnails, IClock clock)
    {
        _app = app ?? throw new ArgumentNullException(nameof(app));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _integrity = integrity ?? throw new ArgumentNullException(nameof(integrity));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _thumbnails = thumbnails ?? throw new ArgumentNullException(nameof(thumbnails));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<DiagnosticSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var ready = _database.State == DatabaseState.Ready;
        var vault = ready ? await _vault.GetRootAsync(cancellationToken).ConfigureAwait(false) : _paths.DefaultVaultDirectory;
        JobCounts? counts = null;
        IReadOnlyList<JobRecord> active = [], failures = [];
        BlobHealthCounts? blobs = null;
        int sources = 0, offline = 0;
        if (ready)
        {
            counts = await _jobs.CountAsync(cancellationToken).ConfigureAwait(false);
            active = await _jobs.ListAsync(new JobListQuery { States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted], Limit = 50 }, cancellationToken).ConfigureAwait(false);
            failures = await _jobs.ListAsync(new JobListQuery { States = [JobState.Failed], ExcludeAcknowledged = true, Limit = 20 }, cancellationToken).ConfigureAwait(false);
            blobs = await _integrity.GetBlobCountsAsync(cancellationToken).ConfigureAwait(false);
            var list = await _sources.ListAsync(cancellationToken).ConfigureAwait(false);
            sources = list.Count;
            offline = list.Count(s => s.Source.Availability is AvailabilityStatus.Offline or AvailabilityStatus.Missing
                || Domain.Library.StorageIdentities.IsUnavailable(s.Source.State));
        }

        ThumbnailCacheUsage? cache = null;
        try
        {
            cache = await _thumbnails.GetUsageAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Reported as unknown.
        }

        var backups = _health.ListBackups();
        var latest = backups.FirstOrDefault(b => b.IsLatestVerified);
        var recovery = new RecoveryDiagnostics(
            _database.FailureKind,
            _database.PreviousSessionEndedUnexpectedly,
            backups.Count,
            backups.Count(b => b.Status == BackupRecordStatus.Verified),
            latest?.CreatedUtc,
            backups.Sum(b => b.SizeBytes),
            _health.GetRetentionPolicy().KeepNewest,
            _health.GetDamageRecord(),
            _health.GetScheduledRestore() is not null,
            _health.GetLastRestoreOutcome());

        return new DiagnosticSnapshot(
            _app.Version,
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription + " " + RuntimeInformation.ProcessArchitecture,
            _database.State,
            _database.FailureReason,
            _database.SchemaVersion,
            _paths.Root,
            vault,
            _paths.LogsDirectory,
            _paths.DatabaseFile,
            Length(_paths.DatabaseFile),
            Length(_paths.DatabaseFile + "-wal"),
            cache,
            FreeSpace(vault),
            counts,
            active,
            failures,
            blobs,
            sources,
            offline,
            _clock.UtcNow)
        {
            Recovery = recovery,
        };
    }

    public async Task<DiagnosticRedactor> CreateRedactorAsync(bool includeAbsolutePaths, CancellationToken cancellationToken = default)
    {
        var roots = new List<(string, string)>
        {
            (_paths.LogsDirectory, "<data>\\logs"),
            (_paths.Root, "<data>"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"),
        };
        if (_database.State == DatabaseState.Ready)
        {
            roots.Add((await _vault.GetRootAsync(cancellationToken).ConfigureAwait(false), "<vault>"));
            var sources = await _sources.ListAsync(cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < sources.Count; i++)
            {
                roots.Add((sources[i].Source.RootPath, $"<source-{i + 1}>"));
            }
        }

        return new DiagnosticRedactor(roots, includeAbsolutePaths, Environment.UserName);
    }

    /// <summary>Builds the JSON report (format <see cref="ReportFormat"/> v<see cref="ReportFormatVersion"/>).</summary>
    public async Task<string> BuildReportAsync(DiagnosticExportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var s = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var r = await CreateRedactorAsync(options.IncludeAbsolutePaths, cancellationToken).ConfigureAwait(false);
        DatabaseCheckReport? quick = null, full = null;
        IntegrityRun? vaultRun = null;
        IReadOnlyList<ActivityEntry> activity = [];
        if (s.DatabaseState == DatabaseState.Ready)
        {
            quick = await _health.GetLastReportAsync(DatabaseCheckLevel.Quick, cancellationToken).ConfigureAwait(false);
            full = await _health.GetLastReportAsync(DatabaseCheckLevel.Full, cancellationToken).ConfigureAwait(false);
            vaultRun = await _integrity.GetLatestRunAsync(IntegrityTargets.Vault, cancellationToken).ConfigureAwait(false);
            if (options.ActivityLimit > 0)
            {
                activity = (await _activity.QueryAsync(new ActivityQuery { Limit = Math.Min(options.ActivityLimit, 500) }, cancellationToken).ConfigureAwait(false)).Entries;
            }
        }

        object? Check(DatabaseCheckReport? c) => c is null ? null : new
        {
            c.Level,
            c.Status,
            c.CheckedUtc,
            c.DurationMs,
            c.SchemaVersion,
            Findings = c.Findings.Select(f => new { f.Check, f.Severity, Message = r.Redact(f.Message) }).ToArray(),
        };

        VaultRunDetails? details = null;
        if (vaultRun?.DetailsJson is { } json)
        {
            try
            {
                details = JsonSerializer.Deserialize<VaultRunDetails>(json, JobJson.Options);
            }
            catch (JsonException)
            {
                details = null;
            }
        }

        var report = new
        {
            Format = ReportFormat,
            FormatVersion = ReportFormatVersion,
            GeneratedUtc = s.GeneratedUtc,
            Redacted = !options.IncludeAbsolutePaths,
            Application = new { s.AppVersion, Os = s.OsDescription, s.Runtime, Culture = CultureInfo.CurrentUICulture.Name },
            Storage = new
            {
                DataDirectory = r.RedactPath(s.DataDirectory),
                VaultDirectory = r.RedactPath(s.VaultDirectory),
                LogDirectory = r.RedactPath(s.LogDirectory),
                DatabaseFile = r.RedactPath(s.DatabasePath),
                s.DatabaseBytes,
                s.WalBytes,
                s.VaultFreeBytes,
                ThumbnailCacheBytes = s.ThumbnailCache?.TotalBytes,
                ThumbnailCacheEntries = s.ThumbnailCache?.EntryCount,
                ThumbnailCacheLimitBytes = s.ThumbnailCache?.LimitBytes,
            },
            Database = new
            {
                State = s.DatabaseState,
                Failure = r.Redact(s.DatabaseFailure),
                s.SchemaVersion,
                LastQuickCheck = Check(quick),
                LastFullCheck = Check(full),
                Backups = _health.ListBackups().Count,
            },
            Recovery = s.Recovery is not { } rec ? null : new
            {
                rec.FailureKind,
                rec.PreviousSessionEndedUnexpectedly,
                rec.Backups,
                rec.VerifiedBackups,
                rec.LatestVerifiedBackupUtc,
                rec.BackupBytes,
                rec.RetentionKeepNewest,
                Damage = rec.Damage is not { } d ? null : new
                {
                    d.DetectedUtc,
                    d.Source,
                    d.Level,
                    d.AcceptedUtc,
                    Findings = d.Findings.Take(10).Select(f => r.Redact(f)).ToArray(),
                },
                rec.RestoreScheduled,
                LastRestore = rec.LastRestore is not { } o ? null : new
                {
                    o.Succeeded,
                    o.AppliedUtc,
                    o.ResumedAfterInterruption,
                    o.KeepDatabaseClosed,
                    Message = r.Redact(o.Message),
                    // Counts only: hashes of missing blobs and folder names are not exported.
                    Verification = o.Verification is not { } v ? null : new { v.DatabaseHealthy, v.Items, v.Blobs, v.BlobsMissing, v.VaultReachable, v.Sources, v.SourcesUnreachable, v.ReferencedInUnreachableSources, v.CheckedUtc },
                },
            },
            Integrity = new
            {
                s.Blobs,
                LastVaultRun = vaultRun is null ? null : new
                {
                    vaultRun.Result,
                    vaultRun.CheckedUtc,
                    vaultRun.StartedUtc,
                    Details = details is null ? null : details with { UnregisteredSamples = [] },
                },
            },
            Sources = new { Count = s.Sources, Offline = s.OfflineSources },
            Jobs = new
            {
                Counts = s.Jobs,
                Active = s.ActiveJobs.Select(j => JobView(j, r)).ToArray(),
                RecentFailures = s.RecentFailures.Select(j => JobView(j, r)).ToArray(),
            },
            Activity = activity.Select(a => new
            {
                a.OccurredUtc,
                a.Category,
                a.Result,
                a.Kind,
                // Messages name files and folders: only included with the detailed (absolute paths) option.
                Message = options.IncludeAbsolutePaths ? r.Redact(a.Message) : null,
                Error = a.Result == ActivityResult.Failed ? r.Redact(a.ErrorDetails) : null,
            }).ToArray(),
        };
        return JsonSerializer.Serialize(report, IndentedJson);
    }

    /// <summary>Writes the report to <paramref name="destinationPath"/> (temporary file, then rename). Never overwrites another file silently.</summary>
    public async Task ExportAsync(string destinationPath, DiagnosticExportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (!System.IO.Path.IsPathFullyQualified(destinationPath))
        {
            throw new ArgumentException("The destination must be an absolute path.", nameof(destinationPath));
        }

        // Phase 9: an ordinary file path only (no device path, stream or reserved name), and never an existing folder.
        var check = Security.PathPolicy.Check(destinationPath);
        if (!check.IsValid)
        {
            throw new ArgumentException(Security.PathPolicy.Describe(check, "destination"), nameof(destinationPath));
        }

        destinationPath = check.FullPath!;
        if (Directory.Exists(destinationPath))
        {
            throw new ArgumentException("The destination is a folder.", nameof(destinationPath));
        }

        var json = await BuildReportAsync(options, cancellationToken).ConfigureAwait(false);
        var temp = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(temp, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temp, destinationPath, overwrite: true);
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Maintenance, ActivityResult.Succeeded, "diagnostics.exported",
            options.IncludeAbsolutePaths ? "Diagnostic report exported (with absolute paths)." : "Diagnostic report exported (redacted).")
        {
            Arguments = [options.IncludeAbsolutePaths ? "detailed" : "redacted"],
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Short redacted plain-text summary for the clipboard.</summary>
    public async Task<string> BuildSummaryAsync(CancellationToken cancellationToken = default)
    {
        var s = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var r = await CreateRedactorAsync(includeAbsolutePaths: false, cancellationToken).ConfigureAwait(false);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"ArchiveX {s.AppVersion} — {s.OsDescription} — {s.Runtime}");
        sb.AppendLine(inv, $"Database: {s.DatabaseState}, schema v{s.SchemaVersion}, {s.DatabaseBytes:N0} bytes (+{s.WalBytes:N0} WAL)");
        if (s.DatabaseFailure is not null)
        {
            sb.AppendLine(inv, $"Database failure: {r.Redact(s.DatabaseFailure)}");
        }

        if (s.Blobs is { } b)
        {
            sb.AppendLine(inv, $"Managed blobs: {b.Total} ({b.Verified} verified, {b.NotVerified} not verified, {b.Missing} missing, {b.Inaccessible} inaccessible, {b.Corrupted} corrupted)");
        }

        if (s.Jobs is { } j)
        {
            sb.AppendLine(inv, $"Jobs: {j.Pending} pending, {j.Running} running, {j.Paused} paused, {j.Interrupted} interrupted, {j.Failed} failed");
        }

        sb.AppendLine(inv, $"Sources: {s.Sources} ({s.OfflineSources} offline)");
        sb.AppendLine(inv, $"Thumbnail cache: {s.ThumbnailCache?.EntryCount ?? 0} entries, {s.ThumbnailCache?.TotalBytes ?? 0:N0} bytes");
        foreach (var f in s.RecentFailures.Take(5))
        {
            sb.AppendLine(inv, $"Failed: {f.Kind} {f.FinishedUtc:u} — {r.Redact(f.Error)}");
        }

        return sb.ToString();
    }

    private static object JobView(JobRecord j, DiagnosticRedactor r) => new
    {
        j.Kind,
        j.State,
        j.Priority,
        j.Attempt,
        j.MaxAttempts,
        j.CreatedUtc,
        j.StartedUtc,
        j.FinishedUtc,
        j.ItemsDone,
        j.ItemsTotal,
        Reason = r.Redact(j.StateReason),
        Error = r.Redact(j.Error),
    };

    private static long Length(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(folder);
            return string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
