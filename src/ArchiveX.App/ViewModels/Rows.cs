using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>Display model for one library item in a list. Favorite state updates in place so selection is kept.</summary>
public sealed partial class ItemRow : ObservableObject
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string StorageGlyph { get; init; }

    public required string StorageText { get; init; }

    public required string AvailabilityText { get; init; }

    public required string SizeText { get; init; }

    public required string AddedText { get; init; }

    public StoragePresence Storage { get; init; }

    public AvailabilityStatus Availability { get; init; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    public static ItemRow From(LibraryItem item, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(item);
        var culture = CultureInfo.CurrentCulture;
        return new ItemRow
        {
            Id = item.Id,
            Name = item.DisplayName,
            StorageGlyph = Labels.StorageGlyph(item.Storage),
            StorageText = Labels.Storage(item.Storage, l),
            AvailabilityText = Labels.Availability(item.Availability, l),
            SizeText = ByteSizeFormatter.Format(item.SizeBytes, culture),
            AddedText = item.AddedUtc.ToLocalTime().ToString("g", culture),
            Storage = item.Storage,
            Availability = item.Availability,
            IsFavorite = item.IsFavorite,
        };
    }
}

/// <summary>A choice in a filter list. <see cref="Id"/> is null for "any".</summary>
public sealed record FilterOption(Guid? Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A size range preset (min inclusive, max exclusive).</summary>
public sealed record SizeOption(string Label, long? Min, long? Max)
{
    public override string ToString() => Label;
}

/// <summary>An "added" date preset: a rolling window of days, a custom range, or any time.</summary>
public sealed record DateOption(string Label, int? Days, bool IsCustom = false)
{
    public override string ToString() => Label;
}

/// <summary>A tag shown on an item. <see cref="Color"/> is <c>#RRGGBB</c> or null for the default color.</summary>
public sealed record TagChip(Guid Id, string Name, string? Color);

/// <summary>A manual collection that contains the selected item.</summary>
public sealed record CollectionChip(Guid Id, string Name);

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
