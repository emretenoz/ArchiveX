namespace ArchiveX.Application.Integrity;

/// <summary>
/// Phase 19 (carried over from Phase 6): an opt-in library setting. When on, the maintenance planner queues duplicate analysis at
/// maintenance priority at most once a day, so referenced files that may be duplicates are hashed in the background instead of only
/// when the user presses Analyze. Off by default: hashing reads every candidate file once (it never writes, moves or deletes).
/// </summary>
public interface IBackgroundHashingSettings
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
}
