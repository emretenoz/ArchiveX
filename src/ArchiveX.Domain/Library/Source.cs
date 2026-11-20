namespace ArchiveX.Domain.Library;

/// <summary>A registered folder whose files are indexed in place (referenced storage).</summary>
public sealed record Source
{
    public required Guid Id { get; init; }

    public required string RootPath { get; init; }

    public required string DisplayName { get; init; }

    public bool IsEnabled { get; init; } = true;

    /// <summary>Result of the last scan (kept for compatibility; <see cref="State"/> explains why files are unreachable).</summary>
    public AvailabilityStatus Availability { get; init; } = AvailabilityStatus.Unknown;

    public required DateTimeOffset AddedUtc { get; init; }

    public DateTimeOffset? LastScanUtc { get; init; }

    // ---------------------------------------------------------------- Phase 15 (schema 8)

    /// <summary>Why the source's files can or cannot be reached right now (last check).</summary>
    public SourceState State { get; init; } = SourceState.Unknown;

    public StorageClass StorageClass { get; init; } = StorageClass.Unknown;

    /// <summary>Recorded identity of the registered storage (empty for sources registered before Phase 15 until their next check).</summary>
    public StorageIdentity Identity { get; init; } = StorageIdentity.None;

    /// <summary>The volume root the folder was reached through at the last successful check (<c>E:\</c>, a mount folder, a share).</summary>
    public string? MountPoint { get; init; }

    /// <summary>Short reason for the last state (Win32 code, "other-volume" ...). Never credentials.</summary>
    public string? StateDetail { get; init; }

    /// <summary>When <see cref="State"/> was last determined.</summary>
    public DateTimeOffset? CheckedUtc { get; init; }

    /// <summary>Total size of the volume, when Windows reports it (network shares may not, or may report a quota).</summary>
    public long? TotalBytes { get; init; }

    /// <summary>Free space available to this user, when reported.</summary>
    public long? FreeBytes { get; init; }

    /// <summary>The volume is read-only (write-protected media, read-only share), when reported.</summary>
    public bool? IsReadOnly { get; init; }

    /// <summary>Where the storage was found when <see cref="State"/> is <see cref="SourceState.IdentityMismatch"/> or a move is offered.</summary>
    public string? CandidatePath { get; init; }

    /// <summary>Set while catalogued paths are being rewritten from an old root to <see cref="RootPath"/> (drive-letter change).</summary>
    public string? RelocatingFrom { get; init; }

    public bool IsRemoved => State == SourceState.Removed;
}
