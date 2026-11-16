namespace ArchiveX.Domain.Library;

public static class Availability
{
    /// <summary>
    /// Combines the availability of all locations of one item into the item's overall status.
    /// The most useful state wins: if any copy is available the item is available.
    /// <see cref="AvailabilityStatus.Deleted"/> is reported only when every location is deleted,
    /// so an offline drive can never make an item look deleted.
    /// </summary>
    public static AvailabilityStatus Combine(IEnumerable<AvailabilityStatus> locations)
    {
        ArgumentNullException.ThrowIfNull(locations);

        var best = AvailabilityStatus.Unknown;
        var any = false;
        var allDeleted = true;
        foreach (var status in locations)
        {
            any = true;
            if (status != AvailabilityStatus.Deleted)
            {
                allDeleted = false;
            }

            if (Rank(status) > Rank(best))
            {
                best = status;
            }
        }

        if (!any)
        {
            return AvailabilityStatus.Unknown;
        }

        return allDeleted ? AvailabilityStatus.Deleted : best;
    }

    private static int Rank(AvailabilityStatus status) => status switch
    {
        AvailabilityStatus.Available => 5,
        AvailabilityStatus.Inaccessible => 4,
        AvailabilityStatus.Offline => 3,
        AvailabilityStatus.Missing => 2,
        AvailabilityStatus.Unknown => 1,
        _ => 0, // Deleted never wins over a non-deleted location.
    };
}
