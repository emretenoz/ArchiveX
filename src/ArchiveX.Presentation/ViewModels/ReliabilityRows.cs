using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>Localized texts for jobs and health states. Backend reasons are English; the UI derives its own explanation.</summary>
internal static class ReliabilityText
{
    public static string Kind(JobKind kind, ILocalizer l) => l.GetString("JobKind_" + kind);

    public static string Title(JobRecord job, ILocalizer l) =>
        string.IsNullOrWhiteSpace(job.Subject) || job.Kind is JobKind.BlobVerification or JobKind.DuplicateAnalysis or JobKind.CacheMaintenance or JobKind.SearchIndexRebuild
            ? Kind(job.Kind, l)
            : Kind(job.Kind, l) + " — " + (job.Kind == JobKind.DatabaseCheck ? l.GetString("DbLevel_" + job.Subject) : job.Subject);

    public static string State(JobState state, ILocalizer l) => l.GetString("JobState_" + state);

    public static string Explanation(JobRecord job, JobTraits? traits, ILocalizer l)
    {
        var culture = CultureInfo.CurrentCulture;
        return job.State switch
        {
            JobState.Pending when job.NextAttemptUtc is { } next => l.Format("Jobs_WaitingRetry", job.Attempt, job.MaxAttempts, Time(next, culture)),
            JobState.Pending => l.GetString(job.Priority == JobPriority.Maintenance ? "Jobs_QueuedMaintenance" : "Jobs_Queued"),
            JobState.Running when job.PauseRequested => l.GetString("Jobs_Pausing"),
            JobState.Running when job.CancelRequested => l.GetString("Jobs_Cancelling"),
            JobState.Running => l.Format("Jobs_RunningSince", Time(job.StartedUtc ?? job.CreatedUtc, culture)),
            JobState.Paused => l.GetString("Jobs_PausedText"),
            JobState.Interrupted => l.GetString(traits?.Resume == ResumePolicy.Automatic ? "Jobs_InterruptedAuto" : "Jobs_InterruptedUser"),
            JobState.Failed => l.Format("Jobs_FailedText", job.Attempt, job.Error ?? string.Empty),
            JobState.Cancelled => l.Format("Jobs_CancelledText", Time(job.FinishedUtc ?? job.CreatedUtc, culture)),
            _ => l.Format("Jobs_CompletedText", Time(job.FinishedUtc ?? job.CreatedUtc, culture)),
        };
    }

    public static string Time(DateTimeOffset utc, CultureInfo culture) => utc.ToLocalTime().ToString("g", culture);

    public static string Health(HealthStatus status, ILocalizer l) => l.GetString("Health_" + status);

    public static string Glyph(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "",
        HealthStatus.Warning => "",
        HealthStatus.Error => "",
        HealthStatus.Unknown => "",
        _ => "",
    };

    public static string Bytes(long bytes) => ByteSizeFormatter.Format(bytes, CultureInfo.CurrentCulture);

    public static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>Localized activity text from its kind and arguments, or the stored English message.</summary>
    public static string Activity(ActivityEntry entry, ILocalizer l)
    {
        // Kinds may contain '-' (Phase 10 "recovery.unclean-shutdown"); resource names use '_' (Phase 15 walk finding: the lookup
        // of the hyphenated name was missing and ended the app on the Activity page).
        var key = "Activity_" + entry.Kind.Replace('.', '_').Replace('-', '_');
        var template = l.GetString(key);
        if (template.StartsWith('[') && template.EndsWith(']'))
        {
            return entry.Message;
        }

        // Records written before arguments existed (schema 3) keep their stored message.
        if (entry.Arguments.Count == 0 && template.Contains("{0", StringComparison.Ordinal))
        {
            return entry.Message;
        }

        try
        {
            var args = entry.Arguments.Select(a => (object)LocalizeArgument(a, l)).ToList();

            // job.* records carry (kind, subject, …): show them as one title, e.g. "Folder scan — Photos".
            if (entry.Kind.StartsWith("job.", StringComparison.Ordinal) && args.Count >= 2)
            {
                var subject = entry.Arguments[1];
                args[0] = string.IsNullOrWhiteSpace(subject) ? args[0] : $"{args[0]} — {subject}";
                args.RemoveAt(1);
            }

            // Byte counts are shown with units.
            foreach (var index in ByteArguments(entry.Kind))
            {
                if (index < entry.Arguments.Count && long.TryParse(entry.Arguments[index], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                {
                    args[index] = Bytes(bytes);
                }
            }

            return string.Format(CultureInfo.CurrentCulture, template, [.. args]).Trim();
        }
        catch (FormatException)
        {
            return entry.Message;
        }
    }

    private static int[] ByteArguments(string kind) => kind switch
    {
        "duplicates.completed" => [1],
        "recovery.cleanup" => [1],
        "database.backup.retention" => [1],
        _ => [],
    };

    private static string LocalizeArgument(string value, ILocalizer l)
    {
        if (Enum.TryParse<JobKind>(value, out var kind) && Enum.IsDefined(kind) && !value.All(char.IsDigit))
        {
            return Kind(kind, l);
        }

        if (Enum.TryParse<HealthStatus>(value, out var health) && Enum.IsDefined(health) && !value.All(char.IsDigit))
        {
            return Health(health, l);
        }

        // Phase 19: file operation kinds (Copy, Move, Recycle) in fileop.* records.
        if (Enum.TryParse<ArchiveX.Domain.FileOperations.FileOperationKind>(value, out var operation) && Enum.IsDefined(operation) && !value.All(char.IsDigit))
        {
            return FileOperationText.Kind(operation, l);
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? N(number) : value;
    }
}

/// <summary>One background job in a list, with the actions valid for its state.</summary>
public sealed partial class JobRow : ObservableObject
{
    private readonly ILocalizer _l;

    public JobRow(JobRecord job, JobTraits? traits, JobProgress? live, ILocalizer l)
    {
        _l = l;
        Update(job, traits, live);
    }

    public Guid Id { get; private set; }

    public JobRecord Job { get; private set; } = null!;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Explanation { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double ProgressValue { get; set; }

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; }

    [ObservableProperty]
    public partial bool ShowProgress { get; set; }

    [ObservableProperty]
    public partial string Glyph { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanPause { get; set; }

    [ObservableProperty]
    public partial bool CanResume { get; set; }

    [ObservableProperty]
    public partial bool CanCancel { get; set; }

    [ObservableProperty]
    public partial bool CanRetry { get; set; }

    [ObservableProperty]
    public partial bool CanDismiss { get; set; }

    public string AutomationName => Title + ", " + StateText;

    public void Update(JobRecord job, JobTraits? traits, JobProgress? live)
    {
        Id = job.Id;
        Job = job;
        Title = ReliabilityText.Title(job, _l);
        StateText = ReliabilityText.State(job.State, _l);
        Explanation = ReliabilityText.Explanation(job, traits, _l);
        Glyph = job.State switch
        {
            JobState.Running => "",
            JobState.Pending => "",
            JobState.Paused => "",
            JobState.Completed => "",
            JobState.Failed => "",
            JobState.Interrupted => "",
            _ => "",
        };
        UpdateProgress(live ?? (job.State == JobState.Running ? new JobProgress(job.ItemsDone, job.ItemsTotal, job.BytesDone, job.BytesTotal) : null));
        var active = job.State is JobState.Running or JobState.Pending or JobState.Paused or JobState.Interrupted;
        CanPause = traits?.CanPause == true && JobTransitions.CanPause(job.State) && !job.PauseRequested;
        CanResume = JobTransitions.CanResume(job.State);
        CanCancel = JobTransitions.CanCancel(job.State) && !job.CancelRequested;
        CanRetry = traits is not null && JobTransitions.CanRetry(job.State);
        CanDismiss = !active && job.State != JobState.Completed && job.AcknowledgedUtc is null;
        OnPropertyChanged(nameof(AutomationName));
    }

    public void UpdateProgress(JobProgress? p)
    {
        ShowProgress = Job.State == JobState.Running;
        if (p is null || !ShowProgress)
        {
            IsIndeterminate = ShowProgress;
            ProgressText = string.Empty;
            return;
        }

        double? fraction;
        if (Job.Kind == JobKind.ManagedImport && p.ItemsTotal is > 0)
        {
            // Import bytes are per file: files done plus the share of the file being copied.
            var current = p.BytesTotal is > 0 ? Math.Clamp((double)p.BytesDone / p.BytesTotal.Value, 0, 1) : 0;
            fraction = (p.ItemsDone + current) / p.ItemsTotal.Value;
        }
        else
        {
            fraction = p.BytesTotal is > 0 ? (double)p.BytesDone / p.BytesTotal.Value
                : p.ItemsTotal is > 0 ? (double)p.ItemsDone / p.ItemsTotal.Value : null;
        }
        IsIndeterminate = fraction is null;
        ProgressValue = Math.Clamp((fraction ?? 0) * 100, 0, 100);
        var parts = new List<string>();
        if (p.ItemsTotal is > 0)
        {
            parts.Add(_l.Format("Jobs_ProgressOf", ReliabilityText.N(p.ItemsDone), ReliabilityText.N(p.ItemsTotal.Value)));
        }
        else if (p.ItemsDone > 0)
        {
            parts.Add(_l.Format("Jobs_ProgressItems", ReliabilityText.N(p.ItemsDone)));
        }

        if (p.BytesTotal is > 0)
        {
            parts.Add(ReliabilityText.Bytes(p.BytesDone) + " / " + ReliabilityText.Bytes(p.BytesTotal.Value));
        }

        if (!string.IsNullOrWhiteSpace(p.Detail) && Job.Kind != JobKind.DatabaseCheck)
        {
            parts.Add(p.Detail);
        }

        ProgressText = string.Join(" · ", parts);
    }
}

/// <summary>A label/value pair (diagnostics, integrity cards).</summary>
public sealed record FactLine(string Label, string Value);

public sealed record ActivityRow(string Time, string Category, string ResultText, string Glyph, string Message, string? Error)
{
    public bool HasError => !string.IsNullOrEmpty(Error);
}

public sealed record RecommendationRow(string Glyph, string Text);

public sealed record BlobProblemRow(string Status, string Items, string Copies, string Detail);

/// <summary>
/// One physical copy in a duplicate group. Phase 19: a referenced, available copy can be marked for the Recycle Bin clean-up; nothing
/// happens until the user reviews and approves the plan (which never removes the last copy).
/// </summary>
public sealed partial class DuplicateCopyRow : ObservableObject
{
    public DuplicateCopyRow(string kindText, string location, string availability, string glyph, string? path, Guid? itemId = null, Guid? locationId = null, bool canMark = false,
        string? markName = null)
    {
        MarkName = markName ?? location;
        KindText = kindText;
        Location = location;
        Availability = availability;
        Glyph = glyph;
        Path = path;
        ItemId = itemId;
        LocationId = locationId;
        CanMark = canMark;
    }

    public string KindText { get; }

    public string Location { get; }

    public string Availability { get; }

    public string Glyph { get; }

    public string? Path { get; }

    public Guid? ItemId { get; }

    public Guid? LocationId { get; }

    public bool CanMark { get; }

    /// <summary>Spoken name of the mark check box ("Mark for the Recycle Bin: C:\…ile").</summary>
    public string MarkName { get; }

    [ObservableProperty]
    public partial bool IsMarked { get; set; }
}

public sealed record DuplicateGroupRow(string Header, string Hash, IReadOnlyList<DuplicateCopyRow> Copies, IReadOnlyList<Guid> ItemIds, string AllPaths);

public sealed record ImportRecoveryRow(Guid Id, string Name, string SourcePath, string When, bool SourceExists, string Note);

public sealed partial class ArtifactRow : ObservableObject
{
    public ArtifactRow(ArchiveX.Application.Recovery.TemporaryArtifact artifact, string kindText)
    {
        Artifact = artifact;
        KindText = kindText;
        Size = ReliabilityText.Bytes(artifact.SizeBytes);
        When = ReliabilityText.Time(artifact.LastWriteUtc, CultureInfo.CurrentCulture);
    }

    public ArchiveX.Application.Recovery.TemporaryArtifact Artifact { get; }

    public string KindText { get; }

    public string Path => Artifact.Path;

    public string Size { get; }

    public string When { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;
}

/// <summary>A backup in the inventory: what it is (origin, status, schema) and whether retention protects it.</summary>
public sealed record BackupRow(BackupInfo Info, string Name, string Size, string When, string Details, bool IsProtected)
{
    public bool CanRestore => Info.Status is not (BackupRecordStatus.Newer or BackupRecordStatus.Damaged);
}

/// <summary>Marshals scheduler events (background threads) to the UI thread and coalesces bursts into one refresh.</summary>
internal sealed class JobEventPump : IDisposable
{
    private readonly IJobScheduler _scheduler;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<JobChangedEventArgs> _onLive;
    private readonly Func<Task> _refresh;
    private readonly IUiTimer _timer;
    private bool _attached;

    public JobEventPump(IJobScheduler scheduler, IUiDispatcher dispatcher, Action<JobChangedEventArgs> onLive, Func<Task> refresh)
    {
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _onLive = onLive;
        _refresh = refresh;
        _timer = _dispatcher.CreateTimer(TimeSpan.FromMilliseconds(400));
        _timer.Tick += OnTick;
    }

    /// <summary>True while subscribed to scheduler events (tests).</summary>
    internal bool IsAttached => _attached;

    private async void OnTick(object? sender, EventArgs e)
    {
        try
        {
            await _refresh();
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            // The page's own load reports its errors; a refresh triggered by a job event must never end the process (AUD-006).
            System.Diagnostics.Trace.TraceWarning("Job-event refresh failed: " + ex.GetType().Name);
        }
    }

    public void Attach()
    {
        if (!_attached)
        {
            _scheduler.JobChanged += OnChanged;
            _attached = true;
        }
    }

    public void Dispose()
    {
        if (_attached)
        {
            _scheduler.JobChanged -= OnChanged;
            _attached = false;
        }

        _timer.Cancel();
    }

    private void OnChanged(object? sender, JobChangedEventArgs e) =>
        _dispatcher.TryEnqueue(() =>
        {
            if (e.LiveProgress is not null)
            {
                _onLive(e);
            }
            else
            {
                _timer.Restart();
            }
        });
}
