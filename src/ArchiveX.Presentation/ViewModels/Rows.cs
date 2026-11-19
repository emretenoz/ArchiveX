using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>Display model for one library item in a list. Favorite state updates in place so selection is kept.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The thumbnail CancellationTokenSource is disposed by CancelThumbnail whenever the row is recycled or reloads; rows are not owned by DI.")]
public sealed partial class ItemRow : ObservableObject
{
    public required Guid Id { get; init; }

    /// <summary>Display name (Phase 11: editable in place, so a rename keeps the row and its selection).</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    public required string StorageGlyph { get; init; }

    public required string StorageText { get; init; }

    public required string AvailabilityText { get; init; }

    public required string SizeText { get; init; }

    public required string AddedText { get; init; }

    public StoragePresence Storage { get; init; }

    public AvailabilityStatus Availability { get; init; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    /// <summary>Generic icon for the item's kind, shown until (or instead of) a thumbnail.</summary>
    public required string KindGlyph { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowKindGlyph))]
    public partial object? Thumbnail { get; set; }

    /// <summary>The thumbnail was cached earlier and the file cannot be checked now (it may be outdated).</summary>
    [ObservableProperty]
    public partial bool ThumbnailIsStale { get; set; }

    public bool ShowKindGlyph => Thumbnail is null;

    /// <summary>Phase 13.2: duration (audio, video) or dimensions (pictures) from the stored media analysis; empty when none.</summary>
    public string BadgeText { get; init; } = string.Empty;

    public bool HasBadge => BadgeText.Length > 0;

    /// <summary>The badge as a suffix for the list row's second line (" · 1:23"), or empty.</summary>
    public string BadgeSuffix => HasBadge ? " · " + BadgeText : string.Empty;

    private CancellationTokenSource? _thumbnailCts;

    /// <summary>Starts a thumbnail request for this row, cancelling any earlier one.</summary>
    public CancellationToken BeginThumbnail()
    {
        CancelThumbnail();
        _thumbnailCts = new CancellationTokenSource();
        return _thumbnailCts.Token;
    }

    /// <summary>The row left the screen: stop its request and release its bitmap (it is reloaded from the cache on return).</summary>
    public void CancelThumbnail()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
        Thumbnail = null;
        ThumbnailIsStale = false;
    }

    public static ItemRow From(LibraryItem item, ILocalizer l, ArchiveX.Application.Media.MediaBadge? badge = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var culture = CultureInfo.CurrentCulture;
        return new ItemRow
        {
            BadgeText = Badge(badge, culture),
            Id = item.Id,
            Name = UntrustedText.ForDisplay(item.DisplayName), // Phase 9: bidi/control characters shown, never applied
            KindGlyph = Labels.KindGlyph(item.Extension),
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

    /// <summary>"1:23", "1:02:03" for timed media; "4032×3024" for pictures; empty when nothing was recorded or analysis failed.</summary>
    public static string Badge(ArchiveX.Application.Media.MediaBadge? badge, CultureInfo culture)
    {
        if (badge is null || badge.State != ArchiveX.Domain.Media.MediaAnalysisState.Analyzed)
        {
            return string.Empty;
        }

        if (badge.Duration is { } d && d > TimeSpan.Zero && d < TimeSpan.FromDays(100))
        {
            var seconds = (long)Math.Floor(d.TotalSeconds);
            var (h, m, s) = (seconds / 3600, seconds / 60 % 60, seconds % 60);
            return h > 0
                ? string.Create(culture, $"{h}:{m:00}:{s:00}")
                : string.Create(culture, $"{m}:{s:00}");
        }

        return badge is { Width: > 0 and var w, Height: > 0 and var hh } ? string.Create(culture, $"{w}×{hh}") : string.Empty;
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
public sealed record TagChip(Guid Id, string Name, string? Color)
{
    public string Name { get; init; } = UntrustedText.ForDisplay(Name);
}

/// <summary>A manual collection that contains the selected item.</summary>
public sealed record CollectionChip(Guid Id, string Name)
{
    public string Name { get; init; } = UntrustedText.ForDisplay(Name);
}

/// <summary>One physical copy of the selected item: where its bytes actually are.</summary>
public sealed record LocationRow(string KindText, string Path, string AvailabilityText)
{
    public string Path { get; init; } = UntrustedText.ForDisplay(Path, 4096);
}

public sealed record SourceRow(Guid Id, string Name, string RootPath, string AvailabilityText, string ItemsText, string SizeText, string LastScanText)
{
    public static SourceRow From(SourceSummary summary, ILocalizer l)
    {
        var culture = CultureInfo.CurrentCulture;
        var s = summary.Source;
        return new SourceRow(
            s.Id,
            UntrustedText.ForDisplay(s.DisplayName),
            UntrustedText.ForDisplay(s.RootPath, 4096),
            Labels.Availability(s.Availability, l),
            l.Format("Sources_ItemCount", summary.ItemCount.ToString("N0", culture)),
            ByteSizeFormatter.Format(summary.TotalBytes, culture),
            s.LastScanUtc is { } t ? l.Format("Sources_LastScan", t.ToLocalTime().ToString("g", culture)) : l.GetString("Sources_NeverScanned"));
    }
}

/// <summary>A short text line on the Dashboard.</summary>
public sealed record InfoLine(string Primary, string Secondary);

/// <summary>One labelled fact in the details pane or the preview (for example "Dimensions: 4000 × 3000").</summary>
public sealed record FactRow(string Label, string Value)
{
    /// <summary>Facts such as titles come from tags inside the file: shown with bidi/control characters neutralized.</summary>
    public string Value { get; init; } = UntrustedText.ForDisplay(Value, 512);
}

internal static class Labels
{
    /// <summary>Segoe Fluent Icons glyph for the item's kind (by name only: a placeholder until content is inspected).</summary>
    public static string KindGlyph(string? extension) => ArchiveX.Domain.Search.FileKinds.Of(extension) switch
    {
        ArchiveX.Domain.Search.FileKind.Image => "",
        ArchiveX.Domain.Search.FileKind.Video => "",
        ArchiveX.Domain.Search.FileKind.Audio => "",
        ArchiveX.Domain.Search.FileKind.Document => "",
        ArchiveX.Domain.Search.FileKind.Archive => "",
        _ => "",
    };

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
