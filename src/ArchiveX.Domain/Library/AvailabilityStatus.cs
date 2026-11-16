namespace ArchiveX.Domain.Library;

/// <summary>
/// Availability of a physical file location. These states are intentionally distinct:
/// an unavailable drive must never be treated as deleted content.
/// </summary>
public enum AvailabilityStatus
{
    /// <summary>Status has not been determined yet.</summary>
    Unknown = 0,

    /// <summary>The file exists and can be read.</summary>
    Available = 1,

    /// <summary>The containing volume is present but the file is not at the recorded path.</summary>
    Missing = 2,

    /// <summary>The containing volume (for example an external drive) is not connected.</summary>
    Offline = 3,

    /// <summary>The file exists but cannot be read (permissions, locks, I/O errors).</summary>
    Inaccessible = 4,

    /// <summary>Deletion was confirmed by the user or verified by reconciliation.</summary>
    Deleted = 5,
}
