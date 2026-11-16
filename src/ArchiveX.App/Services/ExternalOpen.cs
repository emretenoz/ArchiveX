using System.Diagnostics;
using ArchiveX.Application.Preview;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.Services;

/// <summary>
/// "Open with the default app", only ever after a click. ArchiveX never starts programs or scripts this way:
/// executable types (by name or by content) are refused and can only be shown in their folder.
/// Managed items open through a read-only temporary copy (see <see cref="IPreviewService.PrepareExternalOpenAsync"/>).
/// </summary>
public sealed class ExternalOpen
{
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "com", "bat", "cmd", "ps1", "psm1", "psd1", "ps1xml", "psc1", "vbs", "vbe", "vb", "js", "jse", "wsf", "wsh", "ws",
        "msi", "msp", "mst", "scr", "pif", "lnk", "url", "hta", "cpl", "reg", "jar", "appx", "appxbundle", "msix", "msixbundle",
        "application", "appref-ms", "gadget", "inf", "scf", "chm", "dll", "sys", "ocx", "drv", "efi", "msc", "settingcontent-ms",
    };

    private readonly IPreviewService _preview;
    private readonly ILogger<ExternalOpen> _logger;

    public ExternalOpen(IPreviewService preview, ILogger<ExternalOpen> logger)
    {
        _preview = preview;
        _logger = logger;
    }

    public static bool IsBlocked(string? extension, FileTypeInfo? type) =>
        (extension is not null && Blocked.Contains(extension)) || type?.Category == ContentCategory.Executable;

    /// <exception cref="PreviewException">No readable copy, or the temporary copy failed.</exception>
    public async Task OpenAsync(Guid itemId, string extension)
    {
        if (IsBlocked(extension, null))
        {
            throw new InvalidOperationException("ArchiveX does not start programs or scripts.");
        }

        var path = await _preview.PrepareExternalOpenAsync(itemId);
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
        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + path }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Showing {Path} in File Explorer failed", path);
        }
    }
}
