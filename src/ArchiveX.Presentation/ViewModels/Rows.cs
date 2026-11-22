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
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>
    /// Phase 18: what a screen reader announces for the row — name, storage, availability, media badge and favorite state, which
    /// the row otherwise shows only as icons, color or secondary text. Size and date stay out to keep it short.
    /// </summary>
    public string AccessibleName
    {
        get
        {
            var name = string.Format(CultureInfo.CurrentCulture, _accessibleFormat, Name, StorageText, AvailabilityText);
            if (HasBadge)
            {
                name += ", " + BadgeText;
            }

            return IsFavorite ? name + ", " + _favoriteWord : name;
        }
    }

    private string _accessibleFormat = "{0}, {1}, {2}";

    private string _favoriteWord = "favorite";

    public required string StorageGlyph { get; init; }

    public required string StorageText { get; init; }

    public required string AvailabilityText { get; init; }

    public required string SizeText { get; init; }

    public required string AddedText { get; init; }

    public StoragePresence Storage { get; init; }

    public AvailabilityStatus Availability { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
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
            _accessibleFormat = l.GetString("A11y_ItemRow"),
            _favoriteWord = l.GetString("A11y_Favorite"),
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
public sealed record TagChip(Guid Id, string Name, string? Color, string RemoveLabel = "")
{
    public string Name { get; init; } = UntrustedText.ForDisplay(Name);

    /// <summary>Phase 18: the remove button's accessible name and tooltip ("Remove tag Belge"), not just the tag name.</summary>
    public string RemoveLabel { get; init; } = UntrustedText.ForDisplay(RemoveLabel);
}

/// <summary>A manual collection that contains the selected item.</summary>
public sealed record CollectionChip(Guid Id, string Name, string RemoveLabel = "")
{
    public string Name { get; init; } = UntrustedText.ForDisplay(Name);

    /// <summary>Phase 18: the remove button's accessible name and tooltip ("Remove from collection Proje").</summary>
    public string RemoveLabel { get; init; } = UntrustedText.ForDisplay(RemoveLabel);
}

/// <summary>One physical copy of the selected item: where its bytes actually are.</summary>
public sealed record LocationRow(string KindText, string Path, string AvailabilityText)
{
    public string Path { get; init; } = UntrustedText.ForDisplay(Path, 4096);
}

/// <summary>
/// One registered folder on the Referenced Folders page. Phase 15: storage type, a descriptive state (never colour alone), capacity
/// as Windows reports it ("not reported" when it does not), when it was checked, and what needs the user's attention.
/// </summary>
public sealed record SourceRow(Guid Id, string Name, string RootPath, string AvailabilityText, string ItemsText, string SizeText, string LastScanText)
{
    public SourceState State { get; init; }

    public string StateText { get; init; } = string.Empty;

    public string StateGlyph { get; init; } = string.Empty;

    public string ClassText { get; init; } = string.Empty;

    public string ClassGlyph { get; init; } = Labels.StorageClassGlyph(StorageClass.Unknown);

    public string CapacityText { get; init; } = string.Empty;

    public string CheckedText { get; init; } = string.Empty;

    /// <summary>Explains an unavailable or unverified source and what ArchiveX does about it (empty when available).</summary>
    public string AttentionText { get; init; } = string.Empty;

    public bool NeedsAttention => AttentionText.Length > 0;

    /// <summary>Another path where this folder's storage was found (needs the user's confirmation), or null.</summary>
    public string? CandidatePath { get; init; }

    public bool HasCandidate => CandidatePath is not null;

    /// <summary>The storage at the registered path can be adopted by the user ("Use this storage").</summary>
    public bool CanConfirmIdentity => State == SourceState.IdentityMismatch;

    public bool HasItems { get; init; }

    /// <summary>The registered root as stored (for actions; <see cref="RootPath"/> is the display form).</summary>
    public string RawRoot { get; init; } = string.Empty;

    /// <summary>The candidate path as stored, or null.</summary>
    public string? RawCandidate { get; init; }

    public static SourceRow From(SourceSummary summary, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(l);
        var culture = CultureInfo.CurrentCulture;
        var s = summary.Source;
        var root = UntrustedText.ForDisplay(s.RootPath, 4096);
        var candidate = s.CandidatePath is { } c && !string.Equals(PathKey.From(c), PathKey.From(s.RootPath), StringComparison.Ordinal)
            ? UntrustedText.ForDisplay(c, 4096)
            : null;
        var state = s.RelocatingFrom is not null ? l.GetString("Sources_Relocating") : Labels.SourceState(s.State, l);
        var attention = s.State switch
        {
            SourceState.IdentityMismatch => l.Format("Sources_Attention_IdentityMismatch", root),
            SourceState.Offline when candidate is not null => l.Format("Sources_Attention_Candidate", candidate),
            SourceState.Offline => l.GetString("Sources_Attention_Offline"),
            SourceState.Unreachable => l.GetString("Sources_Attention_Unreachable"),
            SourceState.AccessDenied => l.GetString("Sources_Attention_AccessDenied"),
            SourceState.FolderMissing => l.GetString("Sources_Attention_FolderMissing"),
            _ => string.Empty,
        };
        return new SourceRow(
            s.Id,
            UntrustedText.ForDisplay(s.DisplayName),
            root,
            Labels.Availability(s.Availability, l),
            l.Format("Sources_ItemCount", summary.ItemCount.ToString("N0", culture)),
            ByteSizeFormatter.Format(summary.TotalBytes, culture),
            s.LastScanUtc is { } t ? l.Format("Sources_LastScan", t.ToLocalTime().ToString("g", culture)) : l.GetString("Sources_NeverScanned"))
        {
            State = s.State,
            StateText = s.IsReadOnly == true && s.State == SourceState.Available ? state + " · " + l.GetString("Sources_ReadOnly") : state,
            StateGlyph = Labels.SourceStateGlyph(s.State),
            ClassText = l.GetString("Sources_Class_" + s.StorageClass),
            ClassGlyph = Labels.StorageClassGlyph(s.StorageClass),
            CapacityText = Capacity(s, l, culture),
            CheckedText = s.CheckedUtc is { } ch ? l.Format("Sources_Checked", ch.ToLocalTime().ToString("g", culture)) : l.GetString("Sources_State_Unknown"),
            AttentionText = attention,
            CandidatePath = candidate,
            HasItems = summary.ItemCount > 0,
            RawRoot = s.RootPath,
            RawCandidate = candidate is null ? null : s.CandidatePath,
        };
    }

    private static string Capacity(Source s, ILocalizer l, CultureInfo culture) => (s.FreeBytes, s.TotalBytes) switch
    {
        ({ } free, { } total) => l.Format("Sources_Capacity", ByteSizeFormatter.Format(free, culture), ByteSizeFormatter.Format(total, culture)),
        ({ } free, null) => l.Format("Sources_CapacityFreeOnly", ByteSizeFormatter.Format(free, culture)),
        _ => l.GetString("Sources_CapacityUnknown"),
    };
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

    public static string SourceState(SourceState state, ILocalizer l) => l.GetString("Sources_State_" + state);

    /// <summary>
    /// Phase 15: why one copy cannot be reached, from its own availability and its folder's state — an offline drive, a silent
    /// network share, a different device at the path and denied access read differently (and never only by colour).
    /// </summary>
    public static string LocationAvailability(AvailabilityStatus status, SourceState? sourceState, ILocalizer l) => (status, sourceState) switch
    {
        (AvailabilityStatus.Offline, Domain.Library.SourceState.Unreachable) => l.GetString("Location_Reason_Unreachable"),
        (AvailabilityStatus.Offline, Domain.Library.SourceState.IdentityMismatch) => l.GetString("Location_Reason_IdentityMismatch"),
        (AvailabilityStatus.Offline, _) => l.GetString("Location_Reason_Offline"),
        (AvailabilityStatus.Inaccessible, Domain.Library.SourceState.AccessDenied) => l.GetString("Location_Reason_AccessDenied"),
        (AvailabilityStatus.Missing, Domain.Library.SourceState.FolderMissing) => l.GetString("Location_Reason_FolderMissing"),
        _ => Availability(status, l),
    };

    /// <summary>Segoe Fluent Icons glyph for a source state (always shown next to its text, never alone).</summary>
    public static string SourceStateGlyph(SourceState state) => Glyph(state switch
    {
        Domain.Library.SourceState.Available => 0xE73E,        // CheckMark
        Domain.Library.SourceState.Offline => 0xE8CD,          // DisconnectDrive
        Domain.Library.SourceState.Unreachable => 0xE968,      // Network
        Domain.Library.SourceState.AccessDenied => 0xE72E,     // Lock
        Domain.Library.SourceState.IdentityMismatch => 0xE7BA, // Warning
        Domain.Library.SourceState.FolderMissing => 0xE897,    // Help
        _ => 0xE946,                                           // Info
    });

    public static string StorageClassGlyph(StorageClass storageClass) => Glyph(storageClass switch
    {
        StorageClass.Removable => 0xE88E, // USB
        StorageClass.Network => 0xE8CE,   // MapDrive
        StorageClass.Optical => 0xE958,   // CD
        _ => 0xEDA2,                      // HardDrive
    });

    private static string Glyph(int codePoint) => ((char)codePoint).ToString();

    public static string JobState(JobState state, ILocalizer l) =>
        l.GetString("JobState_" + state.ToString());

    public static string ImportFailure(ImportException ex, ILocalizer l) =>
        ex.Reason == 0 ? ex.Message : l.GetString("ImportFailure_" + ex.Reason.ToString());
}
