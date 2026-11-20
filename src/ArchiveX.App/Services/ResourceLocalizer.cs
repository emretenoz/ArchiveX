using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Windows.ApplicationModel.Resources;

namespace ArchiveX.App.Services;

/// <summary>MRT implementation of <see cref="ILocalizer"/> (the interface lives in ArchiveX.Presentation).</summary>
public sealed class ResourceLocalizer : ILocalizer
{
    private readonly ResourceLoader _loader = new();
    private readonly ILogger<ResourceLocalizer> _logger;

    public ResourceLocalizer(ILogger<ResourceLocalizer> logger) => _logger = logger;

    public string GetString(string key)
    {
        string value;
        try
        {
            value = _loader.GetString(key);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            // MRT Core throws for a resource that does not exist (0x80073B17). A missing text must never end the app (Phase 15
            // walk: an activity kind without a matching resource name crashed the Activity page); show the key instead.
            _logger.LogWarning(ex, "Missing localized string {Key}", key);
            return $"[{key}]";
        }

        if (string.IsNullOrEmpty(value))
        {
            _logger.LogWarning("Missing localized string {Key}", key);
            return $"[{key}]";
        }

        return value;
    }

    public string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, GetString(key), args);
}
