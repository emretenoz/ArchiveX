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

    /// <exception cref="PickerUnavailableException">The system dialog could not be shown.</exception>
    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        try
        {
            var picker = new FileOpenPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List };
            picker.FileTypeFilter.Add("*");
            var results = await picker.PickMultipleFilesAsync();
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
            var result = await picker.PickSaveFileAsync();
            return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
        }
        catch (COMException ex)
        {
            _logger.LogError(ex, "Save picker failed (0x{HResult:X8})", ex.HResult);
            throw new PickerUnavailableException(ex.Message, ex);
        }
    }

    /// <exception cref="PickerUnavailableException">The system dialog could not be shown.</exception>
    public async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker(WindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            var result = await picker.PickSingleFolderAsync();
            return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
        }
        catch (COMException ex)
        {
            _logger.LogError(ex, "Folder picker failed (0x{HResult:X8})", ex.HResult);
            throw new PickerUnavailableException(ex.Message, ex);
        }
    }
}

/// <summary>Results of work done at startup that the UI should surface.</summary>
public sealed class StartupState
{
    public RecoveryReport? Recovery { get; set; }

    /// <summary>Outcome of a database restore applied at this start (scheduled and confirmed in the previous session).</summary>
    public ArchiveX.Application.Persistence.RestoreOutcome? Restore { get; set; }
}
