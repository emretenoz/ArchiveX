using System.Diagnostics;
using System.Runtime.InteropServices;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.Services;

/// <summary>
/// "Open with the default app", only ever after a click. ArchiveX never starts programs or scripts this way:
/// executable types (by name, by the launched path or by content) are refused and can only be shown in their folder.
/// Managed items open through a read-only temporary copy (see <see cref="IPreviewService.PrepareExternalOpenAsync"/>).
/// The decision is repeated on the exact path handed to Windows, immediately before launch (Phase 9, docs/SECURITY.md).
/// </summary>
public sealed class ExternalOpen
{
    private readonly IPreviewService _preview;
    private readonly ILogger<ExternalOpen> _logger;

    public ExternalOpen(IPreviewService preview, ILogger<ExternalOpen> logger)
    {
        _preview = preview;
        _logger = logger;
    }

    /// <summary>UI hint only (whether to show the button). <see cref="OpenAsync"/> decides again on the real path.</summary>
    public static bool IsBlocked(string? extension, FileTypeInfo? type) =>
        LaunchPolicy.IsBlockedExtension(extension) || IsDangerousToWindows(extension) || type?.Category == ContentCategory.Executable;

    /// <exception cref="PreviewException">No readable copy, the file may not be launched, or the temporary copy failed.</exception>
    public async Task OpenAsync(Guid itemId, string extension)
    {
        if (IsBlocked(extension, null))
        {
            throw new InvalidOperationException("ArchiveX does not start programs or scripts.");
        }

        var path = await _preview.PrepareExternalOpenAsync(itemId);
        var refused = LaunchPolicy.WhyRefused(path, null);
        if (refused is null && IsDangerousToWindows(Path.GetExtension(path)))
        {
            refused = "Windows classifies this file type as unsafe to open. ArchiveX does not start programs or scripts.";
        }

        if (refused is not null)
        {
            _logger.LogWarning("Open with the default app refused for item {ItemId}: {Reason}", itemId, refused);
            throw new PreviewException(PreviewFailure.NotSupported, refused);
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            _logger.LogInformation("Item {ItemId} opened with the default application", itemId);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Opening item {ItemId} with the default application failed", itemId);
            throw new PreviewException(PreviewFailure.NotSupported, ex.Message, ex);
        }
    }

    /// <summary>Selects a referenced file in File Explorer (the path is passed as one argument; nothing is executed).</summary>
    public void ShowInFolder(string path)
    {
        if (!PathPolicy.Check(path).IsValid)
        {
            _logger.LogWarning("Show in folder refused: not an ordinary file path");
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + path }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Showing {Path} in File Explorer failed", path);
        }
    }

    /// <summary>Windows' own list of risky file types (<c>AssocIsDangerous</c>, which also honours administrator policy).</summary>
    internal static bool IsDangerousToWindows(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var ext = "." + extension.Trim().TrimStart('.');
        try
        {
            return AssocIsDangerous(ext);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false; // the block list still applies
        }
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocIsDangerous", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssocIsDangerous(string association);
}
