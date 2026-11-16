using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;

namespace ArchiveX.App.ViewModels;

/// <summary>Display model for one library item in a list.</summary>
public sealed record ItemRow(Guid Id, string Name, string StorageGlyph, string StorageText, string AvailabilityText, string SizeText, string AddedText, StoragePresence Storage, AvailabilityStatus Availability)
{
    public static ItemRow From(LibraryItem item, ILocalizer l)
    {
        var culture = CultureInfo.CurrentCulture;
        return new ItemRow(
            item.Id,
            item.DisplayName,
            Labels.StorageGlyph(item.Storage),
            Labels.Storage(item.Storage, l),
            Labels.Availability(item.Availability, l),
            ByteSizeFormatter.Format(item.SizeBytes, culture),
            item.AddedUtc.ToLocalTime().ToString("g", culture),
            item.Storage,
            item.Availability);
    }
}

/// <summary>One physical copy of the selected item: where its bytes actually are.</summary>
public sealed record LocationRow(string KindText, string Path, string AvailabilityText);

public sealed record SourceRow(Guid Id, string Name, string RootPath, string AvailabilityText, string ItemsText, string SizeText, string LastScanText)
{
    public static SourceRow From(SourceSummary summary, ILocalizer l)
    {
        var culture = CultureInfo.CurrentCulture;
        var s = summary.Source;
        return new SourceRow(
            s.Id,
            s.DisplayName,
            s.RootPath,
            Labels.Availability(s.Availability, l),
            l.Format("Sources_ItemCount", summary.ItemCount.ToString("N0", culture)),
            ByteSizeFormatter.Format(summary.TotalBytes, culture),
            s.LastScanUtc is { } t ? l.Format("Sources_LastScan", t.ToLocalTime().ToString("g", culture)) : l.GetString("Sources_NeverScanned"));
    }
}

/// <summary>A short text line on the Dashboard.</summary>
public sealed record InfoLine(string Primary, string Secondary);

internal static class Labels
{
    public static string StorageGlyph(StoragePresence storage) => storage switch
    {
        StoragePresence.Managed => "",
        StoragePresence.Referenced => "",
        StoragePresence.Both => "",
        _ => "",
    };

    public static string Storage(StoragePresence storage, ILocalizer l) => storage switch
    {
        StoragePresence.Managed => l.GetString("Storage_Managed"),
        StoragePresence.Referenced => l.GetString("Storage_Referenced"),
        StoragePresence.Both => l.GetString("Storage_Both"),
        _ => l.GetString("Storage_None"),
    };

    public static string Availability(AvailabilityStatus status, ILocalizer l) =>
        l.GetString("Availability_" + status.ToString());

    public static string JobState(JobState state, ILocalizer l) =>
        l.GetString("JobState_" + state.ToString());

    public static string ImportFailure(ImportException ex, ILocalizer l) =>
        ex.Reason == 0 ? ex.Message : l.GetString("ImportFailure_" + ex.Reason.ToString());
}
