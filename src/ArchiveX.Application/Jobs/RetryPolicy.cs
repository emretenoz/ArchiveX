using System.Data.Common;

namespace ArchiveX.Application.Jobs;

/// <summary>How a failure is treated.</summary>
public sealed record FailureClassification(bool Transient, string Code, string Message);

/// <summary>
/// Decides whether an exception is worth retrying and how long to wait.
/// Transient: sharing/lock violations, device not ready (removable drive), busy database, timeouts.
/// Permanent: disk full, access denied, invalid data, programming errors — retrying cannot help and would only
/// repeat side effects.
/// </summary>
public static class RetryPolicy
{
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorNotReady = 21;
    private const int ErrorHandleDiskFull = 39;
    private const int ErrorDiskFull = 112;
    private const int ErrorSemTimeout = 121;
    private const int ErrorNetNameDeleted = 64;

    public static FailureClassification Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        switch (exception)
        {
            case JobFailedException job:
                return new(job.Transient, job.Code, job.Message);
            case UnauthorizedAccessException:
                return new(false, "io.access-denied", exception.Message);
            case FileNotFoundException or DirectoryNotFoundException:
                return new(false, "io.not-found", exception.Message);
            case IOException io:
                var code = io.HResult & 0xFFFF;
                return code switch
                {
                    ErrorDiskFull or ErrorHandleDiskFull => new(false, "io.disk-full", exception.Message),
                    ErrorSharingViolation or ErrorLockViolation => new(true, "io.locked", exception.Message),
                    ErrorNotReady or ErrorNetNameDeleted or ErrorSemTimeout => new(true, "io.device-unavailable", exception.Message),
                    _ => new(false, "io.error", exception.Message),
                };
            case DbException db:
                return new(db.IsTransient, db.IsTransient ? "db.busy" : "db.error", exception.Message);
            case TimeoutException:
                return new(true, "timeout", exception.Message);
            default:
                return new(false, "error." + exception.GetType().Name, exception.Message);
        }
    }

    /// <summary>Exponential backoff: <paramref name="baseDelay"/> · 2^(attempt−1), capped at <paramref name="maxDelay"/>.</summary>
    public static TimeSpan Backoff(int attempt, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        if (baseDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var exponent = Math.Min(attempt - 1, 30);
        var ticks = baseDelay.Ticks * Math.Pow(2, exponent);
        return ticks >= maxDelay.Ticks ? maxDelay : TimeSpan.FromTicks((long)ticks);
    }
}
