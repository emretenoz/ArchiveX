using ArchiveX.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Versioning;

/// <summary>One ArchiveX version that opened this data directory.</summary>
public sealed record DataVersionEntry(string AppVersion, int SchemaVersion, DateTimeOffset OpenedUtc);

/// <summary>
/// Written to the data root (<c>archivex-data.json</c>) after the library opened successfully. It records which ArchiveX
/// versions used the data so that an older build can recognise data written by a newer one before touching anything.
/// </summary>
public sealed record DataVersionMarker(
    int FormatVersion,
    string LastAppVersion,
    string HighestAppVersion,
    int SchemaVersion,
    DateTimeOffset LastOpenedUtc,
    IReadOnlyList<DataVersionEntry> History);

public enum DataVersionMarkerStatus
{
    Missing = 0,
    Read = 1,
    Unreadable = 2,
}

public sealed record DataVersionMarkerRead(DataVersionMarkerStatus Status, DataVersionMarker? Marker = null, string? Problem = null)
{
    public static DataVersionMarkerRead Missing { get; } = new(DataVersionMarkerStatus.Missing);
}

/// <summary>Persists the <see cref="DataVersionMarker"/>. Implementations write atomically and never delete user data.</summary>
public interface IDataVersionMarkerStore
{
    string Location { get; }

    DataVersionMarkerRead Read();

    void Write(DataVersionMarker marker);
}

public enum DataCompatibilityKind
{
    /// <summary>No library and no marker: first start in this data directory.</summary>
    NewDataDirectory = 0,

    /// <summary>The same version opened this data last time.</summary>
    SameVersion = 1,

    /// <summary>This version is newer than every version that used the data. Migrations may run (with a backup first).</summary>
    Upgrade = 2,

    /// <summary>An older version on data last used by a newer one, but the schema and data layout are still understood.</summary>
    CompatibleDowngrade = 3,

    /// <summary>The data was written in a format or schema this version does not know. Nothing is opened or modified.</summary>
    BlockedNewerData = 4,

    /// <summary>A library exists without a readable marker (data from before Phase 7, or the marker was removed or damaged).</summary>
    UnknownHistory = 5,
}

public sealed record DataCompatibilityResult(DataCompatibilityKind Kind, AppVersion Current, string? PreviousVersion, string Explanation)
{
    /// <summary>False only when opening the library could misread or damage data written by a newer ArchiveX.</summary>
    public bool CanOpen => Kind != DataCompatibilityKind.BlockedNewerData;
}

/// <summary>
/// Decides whether this ArchiveX build may open an existing data directory (ADR-056). Pure function; the schema check in
/// the migration runner remains the final guard (a newer database is never modified even without a marker).
/// </summary>
public static class DataCompatibilityPolicy
{
    /// <summary>
    /// Layout version of the data root (settings file, <c>library\</c>, <c>vault\</c>, <c>cache\</c>). Bump it only for a
    /// change that older builds would misinterpret; older builds then refuse the directory instead of guessing.
    /// </summary>
    public const int CurrentDataFormatVersion = 1;

    public static DataCompatibilityResult Evaluate(AppVersion current, int supportedSchemaVersion, DataVersionMarkerRead read, bool libraryExists)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(read);

        if (read.Status == DataVersionMarkerStatus.Unreadable || (read.Status == DataVersionMarkerStatus.Missing && libraryExists))
        {
            return new(DataCompatibilityKind.UnknownHistory, current, null,
                read.Status == DataVersionMarkerStatus.Unreadable
                    ? $"The data version record could not be read ({read.Problem}). The library is opened; the database schema check still protects newer data."
                    : "The library has no data version record yet (created before version tracking). It is recorded from now on.");
        }

        if (read.Status == DataVersionMarkerStatus.Missing || read.Marker is null)
        {
            return new(DataCompatibilityKind.NewDataDirectory, current, null, "New data directory.");
        }

        var marker = read.Marker;
        if (marker.FormatVersion > CurrentDataFormatVersion)
        {
            return Blocked(current, marker,
                $"this data uses data format {marker.FormatVersion}, but ArchiveX {current.ToDisplayString()} understands format {CurrentDataFormatVersion} at most");
        }

        if (marker.SchemaVersion > supportedSchemaVersion)
        {
            return Blocked(current, marker,
                $"the library database uses schema version {marker.SchemaVersion}, but ArchiveX {current.ToDisplayString()} supports up to {supportedSchemaVersion}");
        }

        if (!AppVersion.TryParse(marker.HighestAppVersion, out var highest) || !AppVersion.TryParse(marker.LastAppVersion, out var last))
        {
            return new(DataCompatibilityKind.UnknownHistory, current, marker.LastAppVersion,
                "The data version record contains an unrecognised version. The library is opened; the schema check still applies.");
        }

        if (current < highest)
        {
            return new(DataCompatibilityKind.CompatibleDowngrade, current, highest.ToDisplayString(),
                $"This data was last used by the newer ArchiveX {highest.ToDisplayString()}. The schema is still compatible, so it is opened; " +
                "features of the newer version are not available here.");
        }

        return current == last
            ? new(DataCompatibilityKind.SameVersion, current, last.ToDisplayString(), "Same version as last time.")
            : new(DataCompatibilityKind.Upgrade, current, last.ToDisplayString(),
                $"Upgraded from ArchiveX {last.ToDisplayString()}. Pending database migrations run after a verified backup.");
    }

    /// <summary>The marker to write after the library opened at <paramref name="schemaVersion"/>.</summary>
    public static DataVersionMarker NextMarker(DataVersionMarker? previous, AppVersion current, int schemaVersion, DateTimeOffset nowUtc, int historyLimit = 50)
    {
        ArgumentNullException.ThrowIfNull(current);
        var display = current.ToDisplayString();
        var highest = display;
        if (previous is not null && AppVersion.TryParse(previous.HighestAppVersion, out var previousHighest) && previousHighest > current)
        {
            highest = previousHighest.ToDisplayString();
        }

        var history = previous?.History.ToList() ?? [];
        if (history.Count == 0 || history[^1].AppVersion != display || history[^1].SchemaVersion != schemaVersion)
        {
            history.Add(new DataVersionEntry(display, schemaVersion, nowUtc));
        }

        if (history.Count > historyLimit)
        {
            history.RemoveRange(0, history.Count - historyLimit);
        }

        return new DataVersionMarker(CurrentDataFormatVersion, display, highest, schemaVersion, nowUtc, history);
    }

    private static DataCompatibilityResult Blocked(AppVersion current, DataVersionMarker marker, string reason) =>
        new(DataCompatibilityKind.BlockedNewerData, current, marker.HighestAppVersion,
            $"This library was last used by ArchiveX {marker.HighestAppVersion}: {reason}. It was not opened and nothing was changed. " +
            $"Install ArchiveX {marker.HighestAppVersion} or newer to use it.");
}

/// <summary>Applies <see cref="DataCompatibilityPolicy"/> at startup and records successful opens.</summary>
public sealed class DataCompatibilityService
{
    private readonly IDataVersionMarkerStore _store;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<DataCompatibilityService> _logger;
    private DataVersionMarker? _marker;

    public DataCompatibilityService(IDataVersionMarkerStore store, IAppPaths paths, IClock clock, ILogger<DataCompatibilityService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Result of the last <see cref="Check"/>; null before startup ran it.</summary>
    public DataCompatibilityResult? LastResult { get; private set; }

    public DataCompatibilityResult Check(AppVersion current, int supportedSchemaVersion)
    {
        var read = _store.Read();
        _marker = read.Marker;
        var result = DataCompatibilityPolicy.Evaluate(current, supportedSchemaVersion, read, File.Exists(_paths.DatabaseFile));
        LastResult = result;
        if (result.Kind == DataCompatibilityKind.BlockedNewerData)
        {
            _logger.LogError("Data compatibility: {Kind}. {Explanation}", result.Kind, result.Explanation);
        }
        else if (result.Kind is DataCompatibilityKind.CompatibleDowngrade or DataCompatibilityKind.UnknownHistory)
        {
            _logger.LogWarning("Data compatibility: {Kind}. {Explanation}", result.Kind, result.Explanation);
        }
        else
        {
            _logger.LogInformation("Data compatibility: {Kind} (previous {Previous}, current {Current})", result.Kind, result.PreviousVersion, current);
        }

        return result;
    }

    /// <summary>Records that <paramref name="current"/> opened the library at <paramref name="schemaVersion"/>. Failures are logged only.</summary>
    public void RecordOpened(AppVersion current, int schemaVersion)
    {
        try
        {
            var next = DataCompatibilityPolicy.NextMarker(_marker, current, schemaVersion, _clock.UtcNow);
            _store.Write(next);
            _marker = next;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The data version record could not be written to {Location}", _store.Location);
        }
    }
}
