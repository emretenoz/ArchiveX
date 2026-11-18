using System.Collections.ObjectModel;
using ArchiveX.App.Services;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// The content part of the details pane: large thumbnail, content facts and the preview capability. Facts read from
/// the file just now and facts recorded earlier are labelled differently; nothing missing is filled in.
/// Each selection change cancels the previous load, so fast keyboard navigation never shows a stale item.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The CancellationTokenSource is disposed on every new load and on Clear.")]
public sealed partial class ItemDetailsPreview : ObservableObject
{
    private const int LargeDecodeWidth = 656; // 328 DIP pane width at 200 % scaling

    private readonly IPreviewService _preview;
    private readonly IThumbnailService _thumbnails;
    private readonly IImageFactory _images;
    private readonly ILocalizer _l;
    private readonly ILogger _logger;
    private readonly ArchiveX.Application.Media.IMediaCatalog? _media;
    private CancellationTokenSource? _cts;

    public ItemDetailsPreview(IPreviewService preview, IThumbnailService thumbnails, IImageFactory images, ILocalizer localizer, ILogger logger,
        ArchiveX.Application.Media.IMediaCatalog? media = null)
    {
        _preview = preview;
        _thumbnails = thumbnails;
        _images = images;
        _l = localizer;
        _logger = logger;
        _media = media;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGlyph))]
    public partial object? Image { get; set; }

    [ObservableProperty]
    public partial string KindGlyph { get; set; } = "";

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>Under the thumbnail: why there is none, or that it is cached and unverified.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImageNote))]
    public partial string ImageNote { get; set; } = string.Empty;

    /// <summary>Where the facts below come from (checked now / recorded earlier / not readable).</summary>
    [ObservableProperty]
    public partial string FactsNote { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CapabilityText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanOpenExternally { get; set; }

    public ObservableCollection<FactRow> Facts { get; } = [];

    public bool ShowGlyph => Image is null;

    public bool HasImageNote => ImageNote.Length > 0;

    public void Clear()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        Image = null;
        ImageNote = string.Empty;
        FactsNote = string.Empty;
        CapabilityText = string.Empty;
        CanOpenExternally = false;
        IsLoading = false;
        Facts.Clear();
    }

    public async Task LoadAsync(LibraryItem item, IReadOnlyList<FileLocation> locations)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(locations);
        Clear();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        KindGlyph = Labels.KindGlyph(item.Extension);
        IsLoading = true;

        var thumbnailTask = Task.Run(() => _thumbnails.GetAsync(item.Id, ThumbnailSize.Large, ct), ct);
        var infoTask = Task.Run(() => _preview.DescribeAsync(item.Id, ct), ct);
        var mediaTask = _media is null ? Task.FromResult<ArchiveX.Application.Media.MediaRecord?>(null) : Task.Run(() => _media.GetAsync(item.Id, ct), ct);
        try
        {
            var info = await infoTask;
            if (ct.IsCancellationRequested)
            {
                return;
            }

            ShowInfo(item, locations, info);
            if (await mediaTask is { } media && !ct.IsCancellationRequested)
            {
                // Phase 13: the stored media analysis, labelled as current only when it describes the bytes resolved just now.
                var current = info.Resolution.Source is { } source && media.Stamp == "m1|" + source.ContentIdentity;
                Add(MediaText.Rows(media, current, _l));
            }
            await ShowThumbnailAsync(await thumbnailTask, ct);
        }
        catch (OperationCanceledException)
        {
            // selection moved on
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PreviewException or System.Runtime.InteropServices.COMException or System.Data.Common.DbException)
        {
            _logger.LogWarning(ex, "Details preview failed for item {ItemId}", item.Id);
            if (!ct.IsCancellationRequested)
            {
                FactsNote = _l.Format("Details_LoadFailed", ErrorText.Describe(ex, _l));
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    private async Task ShowThumbnailAsync(ThumbnailResult result, CancellationToken ct)
    {
        switch (result.Status)
        {
            case ThumbnailStatus.Ready:
                var image = await _images.FromEncodedAsync(result.EncodedImage, LargeDecodeWidth);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                Image = image;
                ImageNote = result.Freshness == ThumbnailFreshness.CachedUnverified ? _l.GetString("Details_ThumbnailCached") : string.Empty;
                break;
            case ThumbnailStatus.Failed when result.Failure is { } failure:
                ImageNote = _l.Format("Details_ThumbnailFailed", PreviewText.Failure(failure, _l));
                break;
            case ThumbnailStatus.OnlineOnly:
                ImageNote = _l.GetString("Details_ThumbnailOnlineOnly");
                break;
            default:
                ImageNote = string.Empty; // NotSupported / Unavailable: the generic icon speaks for itself
                break;
        }
    }

    private void ShowInfo(LibraryItem item, IReadOnlyList<FileLocation> locations, ItemPreviewInfo info)
    {
        var resolution = info.Resolution;
        var source = resolution.Source;
        var available = resolution.Status == SourceStatus.Available && source is not null;
        Facts.Clear();

        if (info.CurrentFacts is { } current)
        {
            Add(PreviewText.Facts(info.Type, current, item.Extension, _l));
            FactsNote = source!.ChangedSinceScan ? _l.GetString("Details_CheckedNowChanged") : _l.GetString("Details_CheckedNow");
        }
        else if (info.RecordedFacts is { } recorded)
        {
            Add(PreviewText.Facts(available ? info.Type : null, recorded.Facts, item.Extension, _l));
            FactsNote = available
                ? _l.Format("Details_RecordedEarlierVersion", PreviewText.Time(recorded.RecordedUtc))
                : _l.Format("Details_RecordedOffline", PreviewText.Source(resolution.Status, _l), PreviewText.Time(recorded.RecordedUtc));
        }
        else
        {
            if (available)
            {
                Add(PreviewText.Facts(info.Type, MediaFacts.Empty, item.Extension, _l));
            }

            FactsNote = resolution.Status switch
            {
                SourceStatus.Available when info.FactsFailure is { } f => _l.Format("Details_FactsFailed", PreviewText.Failure(f, _l)),
                SourceStatus.Available => _l.GetString("Details_CheckedNow"),
                SourceStatus.OnlineOnly => _l.GetString("Details_OnlineOnly"),
                _ => _l.Format("Details_NotReachable", PreviewText.Source(resolution.Status, _l)),
            };
        }

        // File-system facts: from the file now when it is reachable, otherwise from the last scan (labelled).
        if (available && source!.CreationUtc is { } created)
        {
            Facts.Add(new FactRow(_l.GetString("Fact_Created"), PreviewText.Time(created)));
        }

        if (available)
        {
            Facts.Add(new FactRow(_l.GetString(source!.Kind == StorageKind.Managed ? "Fact_StoredInVault" : "Fact_Modified"), PreviewText.Time(source.LastWriteUtc)));
        }
        else if (locations.FirstOrDefault(l => l.LastWriteUtc is not null) is { LastWriteUtc: { } recordedWrite })
        {
            Facts.Add(new FactRow(_l.GetString("Fact_ModifiedRecorded"), PreviewText.Time(recordedWrite)));
        }

        Facts.Add(new FactRow(_l.GetString("Fact_Added"), PreviewText.Time(item.AddedUtc)));
        var hash = !item.ContentHash.IsEmpty ? item.ContentHash.Value
            : locations.FirstOrDefault(l => l.Kind == StorageKind.Managed)?.BlobHash is { IsEmpty: false } blob ? blob.Value : null;
        Facts.Add(new FactRow("SHA-256", hash ?? _l.GetString("Fact_HashNotComputed")));

        CapabilityText = resolution.Status switch
        {
            SourceStatus.Available => PreviewText.Capability(info.Capability, _l),
            SourceStatus.OnlineOnly => _l.GetString("PreviewKind_AfterDownload"),
            _ => _l.GetString("PreviewKind_Unavailable"),
        };
        CanOpenExternally = available && !ExternalOpen.IsBlocked(item.Extension, info.Type);
    }

    private void Add(IEnumerable<FactRow> rows)
    {
        foreach (var row in rows)
        {
            Facts.Add(row);
        }
    }
}
