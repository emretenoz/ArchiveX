using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Windows.ApplicationModel.Resources;

namespace ArchiveX.App.Services;

/// <summary>Localized strings for code. XAML uses x:Uid against the same Resources.resw files.</summary>
public interface ILocalizer
{
    string GetString(string key);

    string Format(string key, params object[] args);
}

public sealed class ResourceLocalizer : ILocalizer
{
    private readonly ResourceLoader _loader = new();
    private readonly ILogger<ResourceLocalizer> _logger;

    public ResourceLocalizer(ILogger<ResourceLocalizer> logger) => _logger = logger;

    public string GetString(string key)
    {
        var value = _loader.GetString(key);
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
