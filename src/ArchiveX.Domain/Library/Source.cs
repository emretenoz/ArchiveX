namespace ArchiveX.Domain.Library;

/// <summary>A registered folder whose files are indexed in place (referenced storage).</summary>
public sealed record Source
{
    public required Guid Id { get; init; }

    public required string RootPath { get; init; }

    public required string DisplayName { get; init; }

    public bool IsEnabled { get; init; } = true;

    public AvailabilityStatus Availability { get; init; } = AvailabilityStatus.Unknown;

    public required DateTimeOffset AddedUtc { get; init; }

    public DateTimeOffset? LastScanUtc { get; init; }
}
