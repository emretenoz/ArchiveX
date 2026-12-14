using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace ArchiveX.App.Services;

// WinUI implementations of the ArchiveX.Presentation seams (Phase 11, ADR-081).

/// <summary>The main window's <see cref="DispatcherQueue"/>. Created on the UI thread (DI singleton resolved by the first page).</summary>
public sealed class WinUiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread()
        ?? throw new InvalidOperationException("The UI dispatcher must be created on the UI thread.");

    public bool TryEnqueue(Action action) => _queue.TryEnqueue(() => action());

    public IUiTimer CreateTimer(TimeSpan interval) => new Timer(_queue.CreateTimer(), interval);

    private sealed class Timer : IUiTimer
    {
        private readonly DispatcherQueueTimer _timer;

        public Timer(DispatcherQueueTimer timer, TimeSpan interval)
        {
            _timer = timer;
            _timer.Interval = interval;
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) => Tick?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler? Tick;

        public void Restart()
        {
            _timer.Stop();
            _timer.Start();
        }

        public void Cancel() => _timer.Stop();
    }
}

/// <summary>Turns preview engine output into XAML image sources. Must be called on the UI thread.</summary>
public sealed class XamlImageFactory : IImageFactory
{
    public async Task<object> FromEncodedAsync(ReadOnlyMemory<byte> encoded, int decodePixelWidth)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = decodePixelWidth, DecodePixelType = DecodePixelType.Physical };
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(encoded.ToArray().AsBuffer());
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    public object FromRaster(RasterImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var bitmap = new WriteableBitmap(image.Width, image.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(image.Pixels.Span);
        }

        bitmap.Invalidate();
        return bitmap;
    }

    public async Task<object> AnimatedAsync(ReadOnlyMemory<byte> bytes)
    {
        var bitmap = new BitmapImage { AutoPlay = true };
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.ToArray().AsBuffer());
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}

/// <summary>Creates collections that a XAML ListView/GridView pages through as it scrolls.</summary>
public sealed class XamlIncrementalCollectionFactory : IncrementalCollectionFactory
{
    public override IncrementalCollection<T> Create<T>(PageLoader<T> loadPage, CancellationToken cancellationToken) =>
        new XamlIncrementalCollection<T>(loadPage, cancellationToken);

    private sealed class XamlIncrementalCollection<T> : IncrementalCollection<T>, ISupportIncrementalLoading
    {
        public XamlIncrementalCollection(PageLoader<T> loadPage, CancellationToken cancellationToken)
            : base(loadPage, cancellationToken)
        {
        }

        public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) =>
            AsyncInfo.Run(async _ => new LoadMoreItemsResult { Count = (uint)await LoadNextPageAsync() });
    }
}

/// <summary>x:Bind helper functions for view-model values that need a WinUI type.</summary>
public static class Ui
{
    public static InfoBarSeverity Severity(NoticeSeverity severity) => (InfoBarSeverity)(int)severity;

    /// <summary>Phase 12: matched words in a snippet are bold.</summary>
    public static Windows.UI.Text.FontWeight Bold(bool bold) => bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;

    /// <summary>Phase 17: visibility from a flag (used where the flag comes through a nullable path, with a FallbackValue).</summary>
    public static Microsoft.UI.Xaml.Visibility Visible(bool value) => value ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>Phase 17: visible when the flag is false (empty states).</summary>
    public static Microsoft.UI.Xaml.Visibility Not(bool value) => value ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>Check #2 (CHECK2-027): accessible name of a row button that names its row ("Resume: Move of 3 files …").</summary>
    public static string RowAction(string actionKey, string? rowText) =>
        RowActionNames.For(App.Services.GetRequiredService<ILocalizer>(), actionKey, rowText);

    /// <summary>Same, for a button whose action text is already localized (the Undo button shows its own text).</summary>
    public static string RowActionText(string? action, string? rowText) =>
        RowActionNames.ForText(App.Services.GetRequiredService<ILocalizer>(), action, rowText);
}
