using System.Collections.ObjectModel;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

public enum PreviewMode
{
    Loading = 0,
    Image,
    Pdf,
    Text,
    Media,
    Message,
}

/// <summary>
/// The full preview shown over the library. Holds at most one open session; opening another item, closing, or
/// navigating away disposes it (releasing its file handle) and cancels any work in flight.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Sessions and cancellation sources are released by CloseAsync, which the page calls when it closes the preview or navigates away.")]
public sealed partial class PreviewViewModel : ObservableObject
{
    public const double MinPdfZoom = 0.25;
    public const double MaxPdfZoom = 4.0;

    private readonly IPreviewService _preview;
    private readonly ExternalOpen _external;
    private readonly IImageFactory _images;
    private readonly ILocalizer _l;
    private readonly ILogger<PreviewViewModel> _logger;
    private IPreviewSession? _session;
    private CancellationTokenSource? _openCts;
    private CancellationTokenSource? _renderCts;
    private Guid _itemId;
    private string _extension = string.Empty;
    private string? _referencedPath;
    private List<int> _matches = [];
    private int _matchIndex = -1;

    public PreviewViewModel(IPreviewService preview, ExternalOpen external, IImageFactory images, ILocalizer localizer, ILogger<PreviewViewModel> logger)
    {
        _preview = preview;
        _external = external;
        _images = images;
        _l = localizer;
        _logger = logger;
    }

    // ------------------------------------------------------------------ common

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading), nameof(IsImage), nameof(IsPdf), nameof(IsText), nameof(IsMedia), nameof(IsMessage), nameof(HasZoom))]
    public partial PreviewMode Mode { get; set; }

    public bool IsLoading => Mode == PreviewMode.Loading;

    public bool IsImage => Mode == PreviewMode.Image;

    public bool IsPdf => Mode == PreviewMode.Pdf;

    public bool IsText => Mode == PreviewMode.Text;

    public bool IsMedia => Mode == PreviewMode.Media;

    public bool IsMessage => Mode == PreviewMode.Message;

    public bool HasZoom => Mode is PreviewMode.Image or PreviewMode.Pdf;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PositionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanGoPrevious { get; set; }

    [ObservableProperty]
    public partial bool CanGoNext { get; set; }

    [ObservableProperty]
    public partial string ZoomText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanOpenExternally { get; set; }

    [ObservableProperty]
    public partial bool CanShowInFolder { get; set; }

    /// <summary>Bytes come from a source that was checked just now; for referenced files changed since the last scan.</summary>
    [ObservableProperty]
    public partial string SourceNote { get; set; } = string.Empty;

    public ObservableCollection<FactRow> Facts { get; } = [];

    // ------------------------------------------------------------------ image

    [ObservableProperty]
    public partial object? Image { get; set; }

    public int ImagePixelWidth { get; private set; }

    public int ImagePixelHeight { get; private set; }

    public int DecodedWidth { get; private set; }

    public int DecodedHeight { get; private set; }

    [ObservableProperty]
    public partial string ImageNote { get; set; } = string.Empty;

    // ------------------------------------------------------------------ PDF

    [ObservableProperty]
    public partial object? PageImage { get; set; }

    [ObservableProperty]
    public partial double PageDisplayWidth { get; set; }

    [ObservableProperty]
    public partial double PageDisplayHeight { get; set; }

    [ObservableProperty]
    public partial int PageCount { get; set; }

    /// <summary>Zero-based.</summary>
    [ObservableProperty]
    public partial int PageIndex { get; set; }

    [ObservableProperty]
    public partial string PageText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsRendering { get; set; }

    public double PdfZoom { get; private set; } = 1.0;

    // ------------------------------------------------------------------ text

    public ObservableCollection<TextLine> TextLines { get; } = [];

    public TextLanguage TextLanguage { get; private set; }

    [ObservableProperty]
    public partial bool WordWrap { get; set; }

    [ObservableProperty]
    public partial string TextStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanLoadMore { get; set; }

    [ObservableProperty]
    public partial string FindText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FindStatus { get; set; } = string.Empty;

    // ------------------------------------------------------------------ media

    [ObservableProperty]
    public partial object? Poster { get; set; }

    [ObservableProperty]
    public partial bool CanPlay { get; set; }

    public string MediaMimeType { get; private set; } = "application/octet-stream";

    // ------------------------------------------------------------------ messages (unsupported, unavailable, failures)

    [ObservableProperty]
    public partial string MessageGlyph { get; set; } = "";

    [ObservableProperty]
    public partial string MessageTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MessageText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool NeedsPassword { get; set; }

    [ObservableProperty]
    public partial string PasswordError { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool NeedsDownloadConsent { get; set; }

    // ================================================================== open / close

    /// <param name="position">Zero-based position in the current list, for the "3 / 120" indicator.</param>
    public async Task OpenAsync(Guid itemId, string name, string extension, int position, int count, PreviewOptions? options = null)
    {
        // Releasing the previous session can really wait (a PDF page still rendering). If another open or a close starts
        // meanwhile, this request is obsolete: it must not go on to overwrite the newer one's state and session.
        var request = ++_openRequest;
        await ReleaseSessionAsync();
        if (request != _openRequest)
        {
            return;
        }

        _openCts = new CancellationTokenSource();
        var ct = _openCts.Token;
        _itemId = itemId;
        _extension = extension;
        _position = position;
        _count = count;
        _referencedPath = null;
        IsOpen = true;
        Mode = PreviewMode.Loading;
        Title = Domain.Search.UntrustedText.ForDisplay(name);
        Subtitle = string.Empty;
        SourceNote = string.Empty;
        ZoomText = string.Empty;
        PositionText = count > 0 ? string.Format(CultureInfo.CurrentCulture, "{0:N0} / {1:N0}", position + 1, count) : string.Empty;
        CanGoPrevious = position > 0;
        CanGoNext = position >= 0 && position < count - 1;
        CanOpenExternally = false;
        CanShowInFolder = false;
        Facts.Clear();
        ResetContent();

        PreviewOpenResult result;
        try
        {
            result = await Task.Run(() => _preview.OpenAsync(itemId, options ?? PreviewOptions.Default, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException or PreviewException)
            && (request != _openRequest || ct.IsCancellationRequested))
        {
            // Audit AUD-011: a failure that arrives after a newer open (or a close) belongs to an obsolete request; showing it
            // would put this item's error under the other item's title, or reopen a closed preview as an error.
            _logger.LogDebug(ex, "An obsolete preview request for item {ItemId} failed", itemId);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException or PreviewException)
        {
            _logger.LogWarning(ex, "Preview could not be opened for item {ItemId}", itemId);
            ShowMessage("", _l.GetString("Preview_FailedTitle"), ErrorText.Describe(ex, _l));
            return;
        }

        if (ct.IsCancellationRequested || request != _openRequest)
        {
            if (result.Session is not null)
            {
                await result.Session.DisposeAsync();
            }

            return;
        }

        if (result.Source is { } source)
        {
            _referencedPath = source.Kind == StorageKind.Referenced ? source.Path : null;
            CanShowInFolder = _referencedPath is not null && result.SourceStatus == SourceStatus.Available;
            CanOpenExternally = result.SourceStatus == SourceStatus.Available && !ExternalOpen.IsBlocked(extension, result.Type);
            SourceNote = source.ChangedSinceScan ? _l.GetString("Preview_ChangedSinceScan") : string.Empty;
            Subtitle = ByteSizeFormatter.Format(source.Length, CultureInfo.CurrentCulture);
            if (result.Type.Format is not (ContentFormat.Unknown or ContentFormat.Empty or ContentFormat.Text))
            {
                Subtitle = PreviewText.FormatName(result.Type) + " · " + Subtitle;
            }
        }

        try
        {
            switch (result.Status)
            {
                case PreviewOpenStatus.Opened:
                    _session = result.Session;
                    await ShowSessionAsync(result.Session!, ct);
                    break;
                case PreviewOpenStatus.NeedsDownloadConsent:
                    ShowMessage("", _l.GetString("Preview_OnlineOnlyTitle"), _l.GetString("Preview_OnlineOnlyText"));
                    NeedsDownloadConsent = true;
                    break;
                case PreviewOpenStatus.SourceUnavailable:
                    ShowMessage("", _l.GetString("Preview_UnavailableTitle"), _l.GetString("SourceStatusDetail_" + result.SourceStatus));
                    break;
                case PreviewOpenStatus.NotSupported:
                    ShowMessage("", _l.GetString("Preview_NotSupportedTitle"),
                        ExternalOpen.IsBlocked(extension, result.Type) ? _l.GetString("Preview_ExecutableText") : _l.GetString("Preview_NotSupportedText"));
                    AddFacts(PreviewText.Facts(result.Type, MediaFacts.Empty, extension, _l));
                    break;
                default:
                    ShowFailure(result.Failure ?? PreviewFailure.Corrupt, result.Type);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // another item was opened meanwhile
        }
        catch (PreviewException ex)
        {
            ShowFailure(ex.Reason, result.Type);
        }
    }

    private int _openRequest;

    public async Task CloseAsync()
    {
        _openRequest++;
        await ReleaseSessionAsync();
        ResetContent();
        IsOpen = false;
    }

    private async Task ReleaseSessionAsync()
    {
        _openCts?.Cancel();
        _openCts?.Dispose();
        _openCts = null;
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = null;
        var session = _session;
        _session = null;
        if (session is not null)
        {
            await session.DisposeAsync();
        }
    }

    private void ResetContent()
    {
        Image = null;
        PageImage = null;
        Poster = null;
        TextLines.Clear();
        _matches = [];
        _matchIndex = -1;
        FindStatus = string.Empty;
        TextStatus = string.Empty;
        CanLoadMore = false;
        CanPlay = false;
        NeedsPassword = false;
        PasswordError = string.Empty;
        NeedsDownloadConsent = false;
        ImageNote = string.Empty;
        PageCount = 0;
        PageIndex = 0;
        PageText = string.Empty;
    }

    private async Task ShowSessionAsync(IPreviewSession session, CancellationToken ct)
    {
        switch (session)
        {
            case IImagePreviewSession image:
                ImagePixelWidth = image.PixelWidth;
                ImagePixelHeight = image.PixelHeight;
                DecodedWidth = image.Image.Width;
                DecodedHeight = image.Image.Height;
                var picture = image.CanAnimate
                    ? await _images.AnimatedAsync(await image.ReadAnimationAsync(ct))
                    : _images.FromRaster(image.Image);
                ct.ThrowIfCancellationRequested(); // another item was opened while the animation was read: show nothing of this one
                Image = picture;
                Subtitle += string.Format(CultureInfo.CurrentCulture, " · {0:N0} × {1:N0} px", image.PixelWidth, image.PixelHeight);
                ImageNote = image.IsDownsampled
                    ? _l.Format("Preview_Downsampled", image.Image.Width.ToString("N0", CultureInfo.CurrentCulture), image.Image.Height.ToString("N0", CultureInfo.CurrentCulture))
                    : string.Empty;
                AddFacts(PreviewText.Facts(session.Type, session.Facts, _extension, _l));
                Mode = PreviewMode.Image;
                break;

            case IPdfPreviewSession pdf:
                PageCount = pdf.PageCount;
                PageIndex = 0;
                PdfZoom = 1.0;
                AddFacts(PreviewText.Facts(session.Type, session.Facts, _extension, _l));
                Subtitle += " · " + _l.Format("Preview_PageCount", pdf.PageCount.ToString("N0", CultureInfo.CurrentCulture));
                Mode = PreviewMode.Pdf;
                break;

            case ITextPreviewSession text:
                TextLanguage = text.Language;
                AddFacts(PreviewText.Facts(session.Type, session.Facts, _extension, _l));
                AppendLines(text, 0);
                UpdateTextStatus(text);
                Mode = PreviewMode.Text;
                break;

            case IMediaPreviewSession media:
                Poster = media.Poster is { } poster ? _images.FromRaster(poster) : null;
                CanPlay = media.IsPlayable;
                MediaMimeType = media.Type.MimeType;
                AddFacts(PreviewText.Facts(media.Type, media.Facts, _extension, _l));
                if (media.Facts.Duration is { } d)
                {
                    Subtitle += " · " + PreviewText.Duration(d);
                }

                Mode = PreviewMode.Media;
                break;

            default:
                ShowMessage("", _l.GetString("Preview_NotSupportedTitle"), _l.GetString("Preview_NotSupportedText"));
                break;
        }
    }

    private void ShowFailure(PreviewFailure failure, FileTypeInfo type)
    {
        switch (failure)
        {
            case PreviewFailure.PasswordRequired:
            case PreviewFailure.PasswordIncorrect:
                ShowMessage("", _l.GetString("Preview_PasswordTitle"), _l.GetString("Preview_PasswordText"));
                NeedsPassword = true;
                PasswordError = failure == PreviewFailure.PasswordIncorrect ? _l.GetString("Preview_PasswordWrong") : string.Empty;
                break;
            default:
                ShowMessage("", _l.GetString("Preview_FailedTitle"), PreviewText.Failure(failure, _l));
                AddFacts(PreviewText.Facts(type, MediaFacts.Empty, _extension, _l));
                break;
        }
    }

    private void ShowMessage(string glyph, string title, string text)
    {
        MessageGlyph = glyph;
        MessageTitle = title;
        MessageText = text;
        Mode = PreviewMode.Message;
    }

    private void AddFacts(IEnumerable<FactRow> rows)
    {
        foreach (var row in rows)
        {
            Facts.Add(row);
        }
    }

    // ================================================================== actions

    /// <summary>The password is used for this one attempt only; it is not stored or logged.</summary>
    public Task SubmitPasswordAsync(string password) =>
        OpenAgainAsync(PreviewOptions.Default with { Password = password });

    public Task DownloadAndOpenAsync() => OpenAgainAsync(PreviewOptions.Default with { AllowOnlineOnlyDownload = true });

    private int _position;
    private int _count;

    private Task OpenAgainAsync(PreviewOptions options) => OpenAsync(_itemId, Title, _extension, _position, _count, options);

    /// <returns>An error message to show, or null.</returns>
    public async Task<string?> OpenExternallyAsync()
    {
        try
        {
            await _external.OpenAsync(_itemId, _extension);
            return null;
        }
        catch (Exception ex) when (ex is PreviewException or InvalidOperationException)
        {
            return _l.Format("Preview_OpenExternallyFailed", ErrorText.Describe(ex, _l));
        }
    }

    public void ShowInFolder()
    {
        if (_referencedPath is not null)
        {
            _external.ShowInFolder(_referencedPath);
        }
    }

    /// <summary>A new read-only stream for the media player (the caller disposes it).</summary>
    /// <remarks>
    /// Audit AUD-007: the file (or its drive) can disappear between opening the preview and pressing Play. That is reported
    /// as a message in the preview; it used to throw out of the page's click handler.
    /// </remarks>
    /// <returns>The stream, or null with <paramref name="error"/> set to a message for the user.</returns>
    public Stream? TryOpenPlaybackStream(out string? error)
    {
        error = null;
        if (_session is not IMediaPreviewSession media)
        {
            return null;
        }

        try
        {
            return media.OpenPlaybackStream();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PreviewException or ObjectDisposedException)
        {
            _logger.LogWarning(ex, "Playback could not open item {ItemId}", _itemId);
            error = ex is ObjectDisposedException ? _l.GetString("Error_Missing") : ErrorText.Describe(ex, _l);
            return null;
        }
    }

    // ================================================================== PDF

    /// <param name="zoom">1.0 = 96 DPI (100 %).</param>
    /// <param name="rasterScale">The window's DPI scale, so pages are sharp on high-DPI screens.</param>
    public async Task RenderPdfAsync(int pageIndex, double zoom, double rasterScale)
    {
        if (_session is not IPdfPreviewSession pdf || pdf.PageCount == 0)
        {
            return;
        }

        pageIndex = Math.Clamp(pageIndex, 0, pdf.PageCount - 1);
        PdfZoom = Math.Clamp(zoom, MinPdfZoom, MaxPdfZoom);
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        var ct = _renderCts.Token;
        PageIndex = pageIndex;
        PageText = _l.Format("Preview_PageOf", (pageIndex + 1).ToString("N0", CultureInfo.CurrentCulture), pdf.PageCount.ToString("N0", CultureInfo.CurrentCulture));
        ZoomText = string.Format(CultureInfo.CurrentCulture, "{0:0} %", PdfZoom * 100);
        IsRendering = true;
        try
        {
            var (width, height) = pdf.GetPageSize(pageIndex);
            var raster = await Task.Run(() => pdf.RenderPageAsync(pageIndex, PdfZoom * rasterScale, ct), ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            PageDisplayWidth = width * PdfZoom;
            PageDisplayHeight = height * PdfZoom;
            PageImage = _images.FromRaster(raster);
        }
        catch (OperationCanceledException)
        {
        }
        catch (PreviewException ex)
        {
            ShowFailure(ex.Reason, pdf.Type);
        }
        catch (ObjectDisposedException)
        {
            // the preview was closed while rendering
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsRendering = false;
            }
        }
    }

    /// <summary>Zoom at which the current page fills <paramref name="viewportWidth"/> (minus the page margin).</summary>
    public double FitWidthZoom(double viewportWidth)
    {
        if (_session is not IPdfPreviewSession { PageCount: > 0 } pdf || viewportWidth <= 0)
        {
            return 1.0;
        }

        try
        {
            var (width, _) = pdf.GetPageSize(PageIndex);
            return Math.Clamp((viewportWidth - 56) / width, MinPdfZoom, MaxPdfZoom);
        }
        catch (Exception ex) when (ex is PreviewException or ObjectDisposedException)
        {
            return 1.0;
        }
    }

    // ================================================================== text

    public async Task LoadMoreTextAsync()
    {
        if (_session is not ITextPreviewSession text || !CanLoadMore)
        {
            return;
        }

        var ct = _openCts?.Token ?? CancellationToken.None;
        CanLoadMore = false;
        try
        {
            var before = text.Lines.Count;
            await Task.Run(() => text.LoadMoreAsync(ct), ct);
            if (!ReferenceEquals(_session, text))
            {
                return; // another item was opened meanwhile: these lines belong to the previous one
            }

            AppendLines(text, before);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (PreviewException ex)
        {
            TextStatus = PreviewText.Failure(ex.Reason, _l);
            return;
        }

        UpdateTextStatus(text);
        if (FindText.Length > 0)
        {
            Find(forward: true, restart: true);
        }
    }

    private void AppendLines(ITextPreviewSession text, int from)
    {
        for (var i = from; i < text.Lines.Count; i++)
        {
            TextLines.Add(text.Lines[i]);
        }
    }

    private void UpdateTextStatus(ITextPreviewSession text)
    {
        var c = CultureInfo.CurrentCulture;
        var lines = text.Lines.Count == 0 ? 0 : text.Lines[^1].Number;
        var status = _l.Format("Preview_TextStatus", lines.ToString("N0", c), text.EncodingName);
        if (!text.IsComplete)
        {
            status += " · " + _l.Format("Preview_TextPartial", ByteSizeFormatter.Format(text.BytesLoaded, c), ByteSizeFormatter.Format(text.TotalBytes, c));
        }

        if (text.LimitReached)
        {
            status += " · " + _l.GetString("Preview_TextLimit");
        }

        if (text.Lines.Count == 0)
        {
            status = _l.GetString("Preview_TextEmpty");
        }

        TextStatus = status;
        CanLoadMore = !text.IsComplete && !text.LimitReached;
    }

    /// <summary>Moves to the next/previous match in the loaded text. Returns the index of the line to show, or -1.</summary>
    public int Find(bool forward, bool restart = false)
    {
        if (restart || _matches.Count == 0)
        {
            _matches = [];
            if (FindText.Length > 0)
            {
                for (var i = 0; i < TextLines.Count; i++)
                {
                    if (TextLines[i].Text.Contains(FindText, StringComparison.CurrentCultureIgnoreCase))
                    {
                        _matches.Add(i);
                    }
                }
            }

            _matchIndex = forward ? -1 : _matches.Count;
        }

        if (_matches.Count == 0)
        {
            FindStatus = FindText.Length == 0 ? string.Empty : _l.GetString("Preview_FindNone");
            return -1;
        }

        _matchIndex = forward ? (_matchIndex + 1) % _matches.Count : (_matchIndex - 1 + _matches.Count) % _matches.Count;
        FindStatus = string.Format(CultureInfo.CurrentCulture, "{0:N0} / {1:N0}", _matchIndex + 1, _matches.Count);
        return _matches[_matchIndex];
    }

    partial void OnFindTextChanged(string value) => _matches = [];

    // ================================================================== image zoom text (set by the view)

    public void ReportImageZoom(double displayedOverOriginal) =>
        ZoomText = string.Format(CultureInfo.CurrentCulture, "{0:0} %", displayedOverOriginal * 100);
}
