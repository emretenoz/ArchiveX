using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Workflows;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Workflows;

/// <summary>
/// Phase 20 (ADR-153): the user's presets in <c>workflows.json</c> next to the settings file, in the import/export format and read with
/// the same strict validation as an imported file. Writes go to a temporary file that replaces the target (the previous version is
/// kept as <c>.bak</c>). A file that does not validate is moved aside (<c>.corrupt-…</c>), never overwritten, and no presets are offered.
/// </summary>
public sealed class JsonWorkflowPresetStore : IWorkflowPresetStore
{
    private readonly string _path;
    private readonly IClock _clock;
    private readonly ILogger<JsonWorkflowPresetStore> _logger;

    public JsonWorkflowPresetStore(IAppPaths paths, IClock clock, ILogger<JsonWorkflowPresetStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = Path.Combine(Path.GetDirectoryName(paths.SettingsFile)!, "workflows.json");
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal string FilePath => _path;

    public async Task<WorkflowConfiguration> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
        {
            return WorkflowConfiguration.Empty;
        }

        string text;
        try
        {
            if (new FileInfo(_path).Length > WorkflowConfiguration.MaxBytes)
            {
                Quarantine("file too large");
                return WorkflowConfiguration.Empty;
            }

            text = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Workflow presets {Path} could not be read; none are offered this time", _path);
            return WorkflowConfiguration.Empty;
        }

        try
        {
            return WorkflowConfigurationSerializer.Parse(text);
        }
        catch (WorkflowConfigurationException ex)
        {
            _logger.LogWarning(ex, "Workflow presets {Path} are not valid ({Problem})", _path, ex.Problem);
            Quarantine(ex.Problem.ToString());
            return WorkflowConfiguration.Empty;
        }
    }

    public async Task SaveAsync(WorkflowConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var json = WorkflowConfigurationSerializer.Serialize(configuration);
        _ = WorkflowConfigurationSerializer.Parse(json); // never store what could not be read back
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.WriteThrough };
        await using (var stream = new FileStream(temp, options))
        {
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(_path))
        {
            File.Replace(temp, _path, _path + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, _path);
        }
    }

    private void Quarantine(string reason)
    {
        var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var target = $"{_path}.corrupt-{stamp}";
        for (var i = 1; File.Exists(target); i++)
        {
            target = $"{_path}.corrupt-{stamp}-{i}";
        }

        try
        {
            File.Move(_path, target);
            _logger.LogWarning("Workflow presets moved to {Target} ({Reason})", target, reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Invalid workflow presets {Path} could not be moved aside", _path);
        }
    }
}
