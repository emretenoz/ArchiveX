using System.Runtime.InteropServices;
using ArchiveX.Application.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;

namespace ArchiveX.App.Services;

/// <summary>The window picker dialogs are parented to could not show a dialog.</summary>
public sealed class PickerUnavailableException : Exception
{
    public PickerUnavailableException()
    {
    }

    public PickerUnavailableException(string message)
        : base(message)
    {
    }

    public PickerUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Main window identity and file/folder pickers. Uses the Windows App SDK pickers
/// (<see cref="Microsoft.Windows.Storage.Pickers"/>), which are designed for desktop apps and return plain paths;
/// the legacy <c>Windows.Storage.Pickers</c> failed with E_FAIL in this unpackaged app during verification.
/// </summary>
public sealed class WindowContext
{
    private readonly ILogger<WindowContext> _logger;

    public WindowContext(ILogger<WindowContext> logger) => _logger = logger;

    public WindowId WindowId { get; set; }

    /// <summary>The main window's XAML root (set by MainWindow once loaded); used to give focus back after a picker.</summary>
    public Microsoft.UI.Xaml.XamlRoot? XamlRoot { get; set; }

    /// <summary>
    /// Phase 18: a system picker hands focus back to the window, and WinUI then focuses the first tab stop (the Back button), so a
    /// keyboard or screen-reader user lost their place after every Import, Add folder or Export. The control that had focus
    /// before the picker gets it back (ADR-136).
    /// </summary>
    private async Task<T> KeepingFocusAsync<T>(Func<Task<T>> pick)
    {
        var before = XamlRoot is { } root ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as Microsoft.UI.Xaml.Controls.Control : null;
        try
        {
            return await pick();
        }
        finally
        {
            if (before is not null)
            {
                before.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => RestoreFocus(before));
            }
        }
    }

    private void RestoreFocus(Microsoft.UI.Xaml.Controls.Control before)
    {
        if (!before.IsLoaded || before.Visibility != Microsoft.UI.Xaml.Visibility.Visible || XamlRoot is not { } root)
        {
            return;
        }

        if (before.IsEnabled)
        {
            before.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            return;
        }

        // The button is disabled while the work it started runs (Export…): give focus back when it is enabled again, unless the
        // user has moved focus in the meantime.
        var landed = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root);
        Microsoft.UI.Xaml.DependencyPropertyChangedEventHandler? handler = null;
        handler = (_, _) =>
        {
            if (!before.IsEnabled)
            {
                return;
            }

            before.IsEnabledChanged -= handler;
            if (before.IsLoaded && ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root), landed))
            {
                before.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            }
        };
        before.IsEnabledChanged += handler;
    }

    /// <exception cref="PickerUnavailableException">The system dialog could not be shown.</exception>
    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        try
        {
            var picker = new FileOpenPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List };
            picker.FileTypeFilter.Add("*");
            var results = await KeepingFocusAsync(async () => await picker.PickMultipleFilesAsync());
            return results is null ? [] : results.Select(r => r.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
        }
        catch (COMException ex)
        {
            _logger.LogError(ex, "File picker failed (0x{HResult:X8})", ex.HResult);
            throw new PickerUnavailableException(ex.Message, ex);
        }
    }

    /// <summary>Save dialog for a file ArchiveX writes (diagnostic reports). Returns null when cancelled.</summary>
    /// <exception cref="PickerUnavailableException">The system dialog could not be shown.</exception>
    public async Task<string?> PickSaveFileAsync(string suggestedName, string typeLabel, string extension)
    {
        try
        {
            var picker = new FileSavePicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = suggestedName };
            picker.FileTypeChoices.Add(typeLabel, [extension]);
            var result = await KeepingFocusAsync(async () => await picker.PickSaveFileAsync());
            return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
        }
        catch (COMException ex)
        {
            _logger.LogError(ex, "Save picker failed (0x{HResult:X8})", ex.HResult);
            throw new PickerUnavailableException(ex.Message, ex);
        }
    }

    /// <summary>Phase 20: one file of a given type (presets import). Returns null when cancelled.</summary>
    /// <exception cref="PickerUnavailableException">The system dialog could not be shown.</exception>
    public async Task<string?> PickOpenFileAsync(string extension)
    {
        try
        {
            var picker = new FileOpenPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List };
            picker.FileTypeFilter.Add(extension);
            var result = await KeepingFocusAsync(async () => await picker.PickSingleFileAsync());
            return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
        }
        catch (COMException ex)
        {
            _logger.LogError(ex, "File picker failed (0x{HResult:X8})", ex.HResult);
            throw new PickerUnavailableException(ex.Message, ex);
        }
    }

    /// <exception cref="PickerUnavailableException">The system dialog could not be shown.</exception>
    public async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            var result = await KeepingFocusAsync(async () => await picker.PickSingleFolderAsync());
            return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
        }
        catch (COMException ex)
        {
            _logger.LogError(ex, "Folder picker failed (0x{HResult:X8})", ex.HResult);
            throw new PickerUnavailableException(ex.Message, ex);
        }
    }
}
