using System.Globalization;

namespace ArchiveX.App.Services;

/// <summary>
/// The data a drag of library items carries inside ArchiveX (Phase 11: drag and drop onto collections). It is a token of this
/// process plus item ids — never paths. A drop accepts only payloads with this process's token, so text dragged in from
/// another program (or another ArchiveX window on a different data folder) cannot name items; the ids are still checked
/// against the catalog before anything is changed (see <c>LibraryViewModel.PlanCollectionDropAsync</c>).
/// </summary>
public static class ItemDragPayload
{
    /// <summary>Custom clipboard/drag format id.</summary>
    public const string Format = "ArchiveX.LibraryItems.v1";

    /// <summary>Items one drag may carry (a larger selection is refused with a message, not truncated silently).</summary>
    public const int MaxItems = 5000;

    private static readonly string SessionToken = Guid.NewGuid().ToString("N");

    /// <summary>Null when there is nothing to drag or more than <see cref="MaxItems"/> items.</summary>
    public static string? Create(IReadOnlyCollection<Guid> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0 || itemIds.Count > MaxItems)
        {
            return null;
        }

        return SessionToken + ";" + string.Join(",", itemIds.Distinct().Select(id => id.ToString("N", CultureInfo.InvariantCulture)));
    }

    /// <summary>The item ids, or null when the payload is not one this process created (or is malformed / too large).</summary>
    public static IReadOnlyList<Guid>? TryParse(string? payload)
    {
        if (string.IsNullOrEmpty(payload) || payload.Length > SessionToken.Length + 1 + (MaxItems * 33))
        {
            return null;
        }

        var separator = payload.IndexOf(';', StringComparison.Ordinal);
        if (separator < 0 || !string.Equals(payload[..separator], SessionToken, StringComparison.Ordinal))
        {
            return null;
        }

        var ids = new List<Guid>();
        foreach (var part in payload[(separator + 1)..].Split(','))
        {
            if (!Guid.TryParseExact(part, "N", out var id))
            {
                return null;
            }

            ids.Add(id);
        }

        return ids.Count is 0 or > MaxItems ? null : ids.Distinct().ToList();
    }
}
