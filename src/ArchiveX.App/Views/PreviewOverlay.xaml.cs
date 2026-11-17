using System.ComponentModel;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.System;
using Windows.UI.ViewManagement;

namespace ArchiveX.App.Views;

/// <summary>
/// Full preview over the library page. Keyboard: Esc closes, ←/→ previous/next item, Ctrl +/−/0 zoom,
/// Page Up/Down change PDF pages, Ctrl+F finds in text. Playback only starts after the Play button is pressed.
/// </summary>
public sealed partial class PreviewOverlay : UserControl
{
    private const double ZoomStep = 1.25;

    private readonly Dictionary<TokenKind, Brush> _brushes = [];
    private PreviewViewModel? _viewModel;
    private bool _fitImagePending;
    private bool _panning;
    private Windows.Foundation.Point _panStart;
    private double _panH;
    private double _panV;
    private MediaSource? _mediaSource;
    private Stream? _playbackStream;
    private bool _settingPageBox;

    public PreviewOverlay()
    {
        InitializeComponent();
        ImageView.AddHandler(PointerPressedEvent, new PointerEventHandler(OnImagePointerPressed), true);
        ImageView.AddHandler(PointerMovedEvent, new PointerEventHandler(OnImagePointerMoved), true);
        ImageView.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnImagePointerReleased), true);
        PdfScroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnPdfPointerWheelChanged), true);
        ActualThemeChanged += (_, _) => _brushes.Clear();
    }

    public event EventHandler? CloseRequested;

    /// <summary>−1 previous item, +1 next item.</summary>
    public event EventHandler<int>? NavigateRequested;

    public PreviewViewModel ViewModel
    {
        get => _viewModel ?? throw new InvalidOperationException("ViewModel not set.");
        set
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _viewModel = value;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            Bindings.Update();
        }
    }

    /// <summary>Stops playback and releases its stream (before another item opens or the preview closes).</summary>
    public void StopMedia()
    {
        if (Player.MediaPlayer is { } player)
        {
            player.Pause();
        }

        Player.Source = null;
        Player.Visibility = Visibility.Collapsed;
        _mediaSource?.Dispose();
        _mediaSource = null;
        _playbackStream?.Dispose();
        _playbackStream = null;
        ActionInfo.IsOpen = false;
    }

    public void FocusDefault() => CloseButton.Focus(FocusState.Programmatic);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PreviewViewModel.Mode) when ViewModel.Mode == PreviewMode.Image:
                ImageView.Width = ViewModel.DecodedWidth;
                ImageView.Height = ViewModel.DecodedHeight;
                _fitImagePending = true;
                _fitAttempts = 0;
                DispatcherQueue.TryEnqueue(FitImage);
                break;
            case nameof(PreviewViewModel.Mode) when ViewModel.Mode == PreviewMode.Pdf:
                SetPageBox(1);
                DispatcherQueue.TryEnqueue(() => _ = RenderPdfAsync(0, ViewModel.FitWidthZoom(PdfScroller.ViewportWidth)));
                break;
            case nameof(PreviewViewModel.PageIndex):
                SetPageBox(ViewModel.PageIndex + 1);
                break;
        }
    }

    // ------------------------------------------------------------------ keyboard

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Escape)
        {
            if (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), FindBox) && ViewModel.FindText.Length > 0)
            {
                ViewModel.FindText = string.Empty;
                RefreshRealizedLines();
            }
            else
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }

            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == VirtualKey.F && ViewModel.IsText)
        {
            FindBox.Focus(FocusState.Keyboard);
            e.Handled = true;
            return;
        }

        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or PasswordBox or NumberBox)
        {
            return; // typing, not navigating
        }

        switch (e.Key)
        {
            case VirtualKey.Left when ViewModel.CanGoPrevious:
                NavigateRequested?.Invoke(this, -1);
                e.Handled = true;
                break;
            case VirtualKey.Right when ViewModel.CanGoNext:
                NavigateRequested?.Invoke(this, +1);
                e.Handled = true;
                break;
            case VirtualKey.PageDown when ViewModel.IsPdf:
                _ = RenderPdfAsync(ViewModel.PageIndex + 1, ViewModel.PdfZoom);
                e.Handled = true;
                break;
            case VirtualKey.PageUp when ViewModel.IsPdf:
                _ = RenderPdfAsync(ViewModel.PageIndex - 1, ViewModel.PdfZoom);
                e.Handled = true;
                break;
            case VirtualKey.Add or (VirtualKey)187 when ctrl:
                Zoom(ZoomStep);
                e.Handled = true;
                break;
            case VirtualKey.Subtract or (VirtualKey)189 when ctrl:
                Zoom(1 / ZoomStep);
                e.Handled = true;
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when ctrl:
                Fit();
                e.Handled = true;
                break;
        }
    }

    // ------------------------------------------------------------------ toolbar

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnPreviousClick(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke(this, -1);

    private void OnNextClick(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke(this, +1);

    private void OnZoomInClick(object sender, RoutedEventArgs e) => Zoom(ZoomStep);

    private void OnZoomOutClick(object sender, RoutedEventArgs e) => Zoom(1 / ZoomStep);

    private void OnFitClick(object sender, RoutedEventArgs e) => Fit();

    private void OnActualSizeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsImage && ViewModel.DecodedWidth > 0)
        {
            ZoomImageTo(ViewModel.ImagePixelWidth / (double)ViewModel.DecodedWidth);
        }
        else if (ViewModel.IsPdf)
        {
            _ = RenderPdfAsync(ViewModel.PageIndex, 1.0);
        }
    }

    private async void OnOpenExternallyClick(object sender, RoutedEventArgs e)
    {
        var error = await ViewModel.OpenExternallyAsync();
        if (error is not null)
        {
            ActionInfo.Message = error;
            ActionInfo.IsOpen = true;
        }
    }

    private void OnShowInFolderClick(object sender, RoutedEventArgs e) => ViewModel.ShowInFolder();

    private void Zoom(double factor)
    {
        if (ViewModel.IsImage)
        {
            ZoomImageTo(ImageScroller.ZoomFactor * factor);
        }
        else if (ViewModel.IsPdf)
        {
            _ = RenderPdfAsync(ViewModel.PageIndex, ViewModel.PdfZoom * factor);
        }
    }

    private void Fit()
    {
        if (ViewModel.IsImage)
        {
            _fitImagePending = true;
            _fitAttempts = 0;
            FitImage();
        }
        else if (ViewModel.IsPdf)
        {
            _ = RenderPdfAsync(ViewModel.PageIndex, ViewModel.FitWidthZoom(PdfScroller.ViewportWidth));
        }
    }

    // ------------------------------------------------------------------ image

    /// <summary>Zooms around the centre of the visible area (buttons and keys), keeping that point in place.</summary>
    private void ZoomImageTo(double zoom)
    {
        var old = ImageScroller.ZoomFactor;
        zoom = Math.Clamp(zoom, ImageScroller.MinZoomFactor, ImageScroller.MaxZoomFactor);
        var centerX = (ImageScroller.HorizontalOffset + (ImageScroller.ViewportWidth / 2)) / old;
        var centerY = (ImageScroller.VerticalOffset + (ImageScroller.ViewportHeight / 2)) / old;
        ImageScroller.ChangeView(
            Math.Max(0, (centerX * zoom) - (ImageScroller.ViewportWidth / 2)),
            Math.Max(0, (centerY * zoom) - (ImageScroller.ViewportHeight / 2)),
            (float)zoom);
    }

    /// <summary>Fits the image into the viewport; small images are not enlarged beyond 100 %.</summary>
    private void FitImage()
    {
        if (!_fitImagePending || ViewModel.DecodedWidth == 0)
        {
            return;
        }

        // The new image's size must be laid out first, or the zoom request is applied to the previous extent.
        ImageScroller.UpdateLayout();
        if (ImageScroller.ViewportWidth <= 0 || ImageScroller.ViewportHeight <= 0)
        {
            return; // retried from SizeChanged once the scroller is visible
        }

        _fitImagePending = false;
        var fit = Math.Min(ImageScroller.ViewportWidth / ViewModel.DecodedWidth, ImageScroller.ViewportHeight / ViewModel.DecodedHeight);
        var actual = ViewModel.ImagePixelWidth / (double)ViewModel.DecodedWidth;
        var zoom = Math.Clamp(Math.Min(fit, actual), ImageScroller.MinZoomFactor, ImageScroller.MaxZoomFactor);
        var applied = ImageScroller.ChangeView(0, 0, (float)zoom, disableAnimation: true);
        ViewModel.ReportImageZoom(zoom / actual);
        if (!applied && Math.Abs(ImageScroller.ZoomFactor - zoom) > 0.005 && ++_fitAttempts < 3)
        {
            // Rejected (layout still in progress): try again after the next layout pass (bounded).
            _fitImagePending = true;
            void Retry(object? s, object e)
            {
                ImageScroller.LayoutUpdated -= Retry;
                FitImage();
            }

            ImageScroller.LayoutUpdated += Retry;
        }
    }

    private int _fitAttempts;

    private void OnImageScrollerSizeChanged(object sender, SizeChangedEventArgs e) => FitImage();

    private void OnImageViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (ViewModel.IsImage && ViewModel.ImagePixelWidth > 0)
        {
            ViewModel.ReportImageZoom(ImageScroller.ZoomFactor * ViewModel.DecodedWidth / ViewModel.ImagePixelWidth);
        }
    }

    private void OnImagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !e.GetCurrentPoint(ImageScroller).Properties.IsLeftButtonPressed)
        {
            return; // touch and pen pan through the ScrollViewer itself
        }

        _panning = ImageView.CapturePointer(e.Pointer);
        _panStart = e.GetCurrentPoint(ImageScroller).Position;
        _panH = ImageScroller.HorizontalOffset;
        _panV = ImageScroller.VerticalOffset;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }

    private void OnImagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        var p = e.GetCurrentPoint(ImageScroller).Position;
        ImageScroller.ChangeView(_panH - (p.X - _panStart.X), _panV - (p.Y - _panStart.Y), null, disableAnimation: true);
    }

    private void OnImagePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_panning)
        {
            ImageView.ReleasePointerCapture(e.Pointer);
            _panning = false;
            ProtectedCursor = null;
        }
    }

    // ------------------------------------------------------------------ PDF

    private async Task RenderPdfAsync(int pageIndex, double zoom)
    {
        if (pageIndex < 0 || pageIndex >= ViewModel.PageCount)
        {
            return;
        }

        var pageChanged = pageIndex != ViewModel.PageIndex;
        await ViewModel.RenderPdfAsync(pageIndex, zoom, XamlRoot?.RasterizationScale ?? 1.0);
        if (pageChanged)
        {
            PdfScroller.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private void OnPreviousPageClick(object sender, RoutedEventArgs e) => _ = RenderPdfAsync(ViewModel.PageIndex - 1, ViewModel.PdfZoom);

    private void OnNextPageClick(object sender, RoutedEventArgs e) => _ = RenderPdfAsync(ViewModel.PageIndex + 1, ViewModel.PdfZoom);

    private void OnPageBoxValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_settingPageBox || double.IsNaN(args.NewValue))
        {
            return;
        }

        var index = (int)Math.Round(args.NewValue) - 1;
        if (index != ViewModel.PageIndex)
        {
            _ = RenderPdfAsync(index, ViewModel.PdfZoom);
        }
    }

    private void SetPageBox(int value)
    {
        _settingPageBox = true;
        PageBox.Value = value;
        _settingPageBox = false;
    }

    private void OnPdfPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            return;
        }

        var delta = e.GetCurrentPoint(PdfScroller).Properties.MouseWheelDelta;
        _ = RenderPdfAsync(ViewModel.PageIndex, ViewModel.PdfZoom * (delta > 0 ? ZoomStep : 1 / ZoomStep));
        e.Handled = true;
    }

    // ------------------------------------------------------------------ text

    private void OnTextContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not TextLine line || args.ItemContainer.ContentTemplateRoot is not Grid root)
        {
            return;
        }

        Render(root, line);
        args.Handled = true;
    }

    private void Render(Grid root, TextLine line)
    {
        var number = (TextBlock)root.Children[0];
        var content = (TextBlock)root.Children[1];
        number.Text = line.IsContinuation ? "↪" : line.Number.ToString(CultureInfo.InvariantCulture);
        content.TextWrapping = ViewModel.WordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        content.Inlines.Clear();

        var tokens = new List<SyntaxToken>();
        var state = line.SyntaxState;
        SyntaxTokenizer.Tokenize(line.Text, ViewModel.TextLanguage, ref state, tokens);
        var position = 0;
        foreach (var token in tokens)
        {
            if (token.Start < position)
            {
                continue;
            }

            if (token.Start > position)
            {
                content.Inlines.Add(new Run { Text = line.Text[position..token.Start] });
            }

            content.Inlines.Add(new Run { Text = line.Text.Substring(token.Start, token.Length), Foreground = BrushFor(token.Kind) });
            position = token.Start + token.Length;
        }

        if (position < line.Text.Length)
        {
            content.Inlines.Add(new Run { Text = line.Text[position..] });
        }

        content.TextHighlighters.Clear();
        var find = ViewModel.FindText;
        if (find.Length > 0)
        {
            var highlighter = new TextHighlighter { Background = (Brush)ResolveThemeResource("FindHighlightBrush") };
            for (var i = line.Text.IndexOf(find, StringComparison.CurrentCultureIgnoreCase); i >= 0;
                 i = line.Text.IndexOf(find, i + find.Length, StringComparison.CurrentCultureIgnoreCase))
            {
                highlighter.Ranges.Add(new TextRange { StartIndex = i, Length = find.Length });
            }

            if (highlighter.Ranges.Count > 0)
            {
                content.TextHighlighters.Add(highlighter);
            }
        }
    }

    /// <summary>Re-renders the visible lines (after the find text or word wrap changed).</summary>
    private void RefreshRealizedLines()
    {
        if (TextList.ItemsPanelRoot is not ItemsStackPanel panel || panel.FirstVisibleIndex < 0)
        {
            return;
        }

        for (var i = Math.Max(0, panel.FirstCacheIndex); i <= panel.LastCacheIndex && i < ViewModel.TextLines.Count; i++)
        {
            if (TextList.ContainerFromIndex(i) is ListViewItem { ContentTemplateRoot: Grid root })
            {
                Render(root, ViewModel.TextLines[i]);
            }
        }
    }

    private void OnWordWrapToggled(object sender, RoutedEventArgs e) => RefreshRealizedLines();

    private void OnFindBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            FindAndShow(!shift);
            e.Handled = true;
        }
    }

    private void OnFindNextClick(object sender, RoutedEventArgs e) => FindAndShow(true);

    private void OnFindPreviousClick(object sender, RoutedEventArgs e) => FindAndShow(false);

    private void FindAndShow(bool forward)
    {
        var index = ViewModel.Find(forward);
        RefreshRealizedLines();
        if (index >= 0)
        {
            TextList.SelectedIndex = index;
            TextList.ScrollIntoView(ViewModel.TextLines[index], ScrollIntoViewAlignment.Leading);
            DispatcherQueue.TryEnqueue(RefreshRealizedLines);
        }
    }

    private async void OnLoadMoreClick(object sender, RoutedEventArgs e) => await ViewModel.LoadMoreTextAsync();

    private Brush BrushFor(TokenKind kind)
    {
        if (!_brushes.TryGetValue(kind, out var brush))
        {
            brush = (Brush)ResolveThemeResource(kind switch
            {
                TokenKind.Keyword => "SyntaxKeywordBrush",
                TokenKind.StringLiteral => "SyntaxStringBrush",
                TokenKind.Comment => "SyntaxCommentBrush",
                TokenKind.Number => "SyntaxNumberBrush",
                TokenKind.Tag => "SyntaxTagBrush",
                TokenKind.Key => "SyntaxKeyBrush",
                _ => "SyntaxHeadingBrush",
            });
            _brushes[kind] = brush;
        }

        return brush;
    }

    /// <summary>Theme resources by the element's actual theme (the app sets themes per window, not per application).</summary>
    private object ResolveThemeResource(string key)
    {
        var theme = new AccessibilitySettings().HighContrast ? "HighContrast" : ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        foreach (var dictionary in Microsoft.UI.Xaml.Application.Current.Resources.MergedDictionaries.Prepend(Microsoft.UI.Xaml.Application.Current.Resources))
        {
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out var themed) && themed is ResourceDictionary d && d.TryGetValue(key, out var value))
            {
                return value;
            }
        }

        return Microsoft.UI.Xaml.Application.Current.Resources[key];
    }

    // ------------------------------------------------------------------ media

    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        StopMedia();
        try
        {
            // Opening the file can fail as well (the file or its drive disappeared since the preview was opened).
            var stream = ViewModel.TryOpenPlaybackStream(out var error);
            if (stream is null)
            {
                if (error is not null)
                {
                    ActionInfo.Message = error;
                    ActionInfo.IsOpen = true;
                }

                return;
            }

            _playbackStream = stream;
            _mediaSource = MediaSource.CreateFromStream(stream.AsRandomAccessStream(), ViewModel.MediaMimeType);
            Player.Source = _mediaSource;
            Player.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException
            or IOException or UnauthorizedAccessException or ArchiveX.Application.Preview.PreviewException)
        {
            StopMedia();
            ActionInfo.Message = ErrorText.Describe(ex, App.Services.GetRequiredService<ILocalizer>());
            ActionInfo.IsOpen = true;
        }
    }

    // ------------------------------------------------------------------ messages

    private async void OnPasswordSubmitClick(object sender, RoutedEventArgs e) => await SubmitPasswordAsync();

    private async void OnPasswordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SubmitPasswordAsync();
        }
    }

    private async Task SubmitPasswordAsync()
    {
        var password = PasswordInput.Password;
        PasswordInput.Password = string.Empty; // not kept in the control
        if (password.Length > 0)
        {
            await ViewModel.SubmitPasswordAsync(password);
            if (ViewModel.NeedsPassword)
            {
                PasswordInput.Focus(FocusState.Programmatic);
            }
        }
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e) => await ViewModel.DownloadAndOpenAsync();
}
