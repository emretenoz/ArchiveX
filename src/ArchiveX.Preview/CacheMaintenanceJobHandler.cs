using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Preview;

/// <summary>
/// Disposable-cache housekeeping: trims the thumbnail cache to its size limit and removes "open with" copies older than a
/// day. Both only ever delete inside ArchiveX's cache folder (their own deletion gates); the vault and user files are never touched.
/// </summary>
public sealed class CacheMaintenanceJobHandler : IJobHandler
{
    private readonly IThumbnailCache _cache;
    private readonly TemporaryCopies _copies;
    private readonly IActivityLog _activity;

    public CacheMaintenanceJobHandler(IThumbnailCache cache, TemporaryCopies copies, IActivityLog activity)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _copies = copies ?? throw new ArgumentNullException(nameof(copies));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
    }

    public JobKind Kind => JobKind.CacheMaintenance;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = false, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 2 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => ["cache"];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var copies = _copies.Cleanup(TimeSpan.FromDays(1));
        var trimmed = await _cache.TrimAsync(context.CancellationToken).ConfigureAwait(false);
        var text = $"{trimmed} thumbnail(s) trimmed, {copies} temporary copy folder(s) removed.";
        if (copies + trimmed > 0)
        {
            await _activity.RecordAsync(new NewActivity(ActivityCategory.Maintenance, ActivityResult.Succeeded, "maintenance.cache", "Cache maintenance: " + text)
            {
                JobId = context.Job.Id,
                Arguments = [trimmed.ToString(System.Globalization.CultureInfo.InvariantCulture), copies.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return new JobOutcome(JobJson.Serialize(new { Trimmed = trimmed, Copies = copies }), text);
    }
}
