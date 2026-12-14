using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Settings;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Settings;

/// <summary>
/// Stores <see cref="AppSettings"/> as JSON.
/// Writes go to a temporary file which then atomically replaces the target, keeping the
/// previous version as <c>.bak</c>. Corrupt files are renamed aside, never overwritten.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    private readonly string _path;
    private readonly IClock _clock;
    private readonly ILogger<JsonSettingsStore> _logger;

    public JsonSettingsStore(IAppPaths paths, IClock clock, ILogger<JsonSettingsStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _path = paths.SettingsFile;
        _clock = clock;
        _logger = logger;
    }

    internal string BackupPath => _path + ".bak";

    internal string TempPath => _path + ".tmp";

    public AppSettings Load()
    {
        if (TryRead(_path, out var settings))
        {
            return settings;
        }

        if (File.Exists(BackupPath) && TryRead(BackupPath, out var backup))
        {
            _logger.LogWarning("Settings restored from backup file {BackupPath}", BackupPath);
            return backup;
        }

        return new AppSettings();
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
        };

        await using (var stream = new FileStream(TempPath, options))
        {
            await JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(_path))
        {
            File.Replace(TempPath, _path, BackupPath, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(TempPath, _path);
        }
    }

    /// <summary>Upper bound for settings.json (Phase 9): a real file is well under 1 KiB; larger files are quarantined, not parsed.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    private bool TryRead(string path, out AppSettings settings)
    {
        settings = new AppSettings();
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxFileBytes)
            {
                _logger.LogWarning("Settings file {Path} is larger than {Max} bytes", path, MaxFileBytes);
                stream.Dispose();
                Quarantine(path, "file too large");
                return false;
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(stream, SerializerOptions);
            if (loaded is null)
            {
                Quarantine(path, "file contained JSON null");
                return false;
            }

            settings = Normalize(loaded);
            return true;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Settings file {Path} is not valid", path);
            Quarantine(path, "invalid JSON");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable but possibly intact: leave the file in place.
            _logger.LogError(ex, "Settings file {Path} could not be read; defaults are used for this session", path);
            return false;
        }
    }

    private static AppSettings Normalize(AppSettings loaded) => WorkspaceRules.Normalize(loaded) with
    {
        Theme = Enum.IsDefined(loaded.Theme) ? loaded.Theme : ThemePreference.System,
        LibraryLayout = Enum.IsDefined(loaded.LibraryLayout) ? loaded.LibraryLayout : LibraryLayout.List,
        Language = Enum.IsDefined(loaded.Language) ? loaded.Language : LanguagePreference.System,
    };

    private void Quarantine(string path, string reason)
    {
        var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var target = $"{path}.corrupt-{stamp}";
        for (var i = 1; File.Exists(target); i++)
        {
            target = $"{path}.corrupt-{stamp}-{i}";
        }

        try
        {
            File.Move(path, target);
            _logger.LogWarning("Settings file {Path} moved to {Target} ({Reason})", path, target, reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Corrupt settings file {Path} could not be moved aside", path);
        }
    }
}
