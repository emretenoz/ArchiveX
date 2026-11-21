using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Plugins;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Plugins;

/// <summary>
/// The plugin registry file (<c>plugins\registry.json</c>, ADR-134): installation state, grants, file hashes and failure history. It lives
/// outside the catalog on purpose: restoring a catalog backup must not re-grant a permission or re-enable a plugin. Written atomically
/// (temporary file, flush, replace; the previous version kept as <c>.bak</c>). An unreadable file is set aside as <c>.corrupt-&lt;UTC&gt;</c>
/// and the backup is used; with neither, ArchiveX starts with no plugins registered — every plugin is then disabled, which is the safe
/// side (their files and data stay on disk).
/// </summary>
internal sealed class JsonPluginRegistryStore : IPluginRegistryStore, IDisposable
{
    public void Dispose() => _lock.Dispose();

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        MaxDepth = 16,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly PluginLayout _layout;
    private readonly IClock _clock;
    private readonly ILogger<JsonPluginRegistryStore> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private PluginRegistry? _cached;

    public JsonPluginRegistryStore(IAppPaths paths, IClock clock, ILogger<JsonPluginRegistryStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _layout = PluginLayout.For(paths.Root);
        _clock = clock;
        _logger = logger;
    }

    private sealed record FileModel(int FormatVersion, IReadOnlyList<PluginRecord> Plugins);

    public async Task<PluginRegistry> LoadAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _cached ??= await ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<PluginRegistry> ReadAsync(CancellationToken ct)
    {
        var file = _layout.RegistryFile;
        if (!File.Exists(file))
        {
            return PluginRegistry.Empty;
        }

        if (await TryReadAsync(file, ct).ConfigureAwait(false) is { } registry)
        {
            return registry;
        }

        var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        try
        {
            File.Move(file, file + ".corrupt-" + stamp);
        }
        catch (IOException)
        {
        }

        _logger.LogWarning("The plugin registry could not be read and was set aside; trying the previous version");
        if (File.Exists(file + ".bak") && await TryReadAsync(file + ".bak", ct).ConfigureAwait(false) is { } previous)
        {
            return previous;
        }

        return PluginRegistry.Empty;
    }

    private static async Task<PluginRegistry?> TryReadAsync(string path, CancellationToken ct)
    {
        try
        {
            if (new FileInfo(path).Length > 16 * 1024 * 1024)
            {
                return null;
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var model = await JsonSerializer.DeserializeAsync<FileModel>(stream, Options, ct).ConfigureAwait(false);
            if (model is null || model.FormatVersion != PluginRegistry.FormatVersion || model.Plugins is null)
            {
                return null;
            }

            // Ids must be unique (a duplicate would make the registry ambiguous; refuse the whole file rather than guess).
            return model.Plugins.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() == model.Plugins.Count ? new PluginRegistry(model.Plugins) : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public async Task SaveAsync(PluginRegistry registry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registry);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_layout.Root);
            var file = _layout.RegistryFile;
            var temp = file + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, new FileModel(PluginRegistry.FormatVersion, registry.Plugins), Options, CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(file))
            {
                File.Replace(temp, file, file + ".bak", ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, file);
            }

            _cached = registry;
        }
        finally
        {
            _lock.Release();
        }
    }
}
